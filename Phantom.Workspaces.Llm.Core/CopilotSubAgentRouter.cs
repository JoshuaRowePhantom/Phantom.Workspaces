using AgentSchema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Interfaces;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Interprets the routed <see cref="ChatResponseUpdate"/> stream produced by
/// <see cref="CopilotSdkStreamAdapter"/> for <see cref="CopilotSdkChatClient"/> (issues #808,
/// #1109, #1110).
///
/// Unified single-path routing (issue #1109): every sub-agent is created via
/// <see cref="IRunningAgentChatFactory"/> and registered with <see cref="ISubAgentTable"/> — the
/// old two-path split (registry vs factory) is gone, and both dependencies are required at
/// construction. Child sinks are inserted synchronously into an internal dictionary the moment
/// either a start-lifecycle signal or a routed child update is observed; updates that arrive
/// before the async <c>factory.CreateAsync</c> completes are buffered on the child sink and
/// flushed in order once the real <see cref="ICopilotSubAgentReceiver"/> is attached (issue #1110:
/// sub-agent output must never leak into the parent transcript).
///
/// This class consumes only <see cref="ChatResponseUpdate"/> items — never raw Copilot SDK event
/// types — so its routing logic is testable with pre-recorded annotated streams.
/// </summary>
internal sealed class CopilotSubAgentRouter : ISubAgentChat
{
    // Fix #1187: hosted Copilot sub-agents are now constructed with a full, per-sub-agent
    // AgentDefinition (name/displayName/description/model.id) built by
    // CopilotSubAgentDefinitionDefaults.Create so save/restore round-trip a complete document
    // rather than the old two-field synthetic
    // {"kind":"prompt","model":{"provider":"github-copilot-subagent"}} that produced the
    // empty-definition regression behind #1186.

    private readonly ChannelWriter<ChatResponseUpdate> rootWriter;
    private readonly IRunningAgentChatFactory factory;
    private readonly ISubAgentTable subAgentTable;
    private readonly ILogger? logger;
    private readonly Action<string, string?, SubAgent>? registerChild;
    private readonly Func<string, SubAgent?>? resolveChild;
    private readonly Func<string, SubAgent?>? resolveTaskChild;
    private readonly Action<string, string?>? invocationFinished;
    private readonly Func<FunctionResultContent, ValueTask<bool>>? canFinishInvocation;
    private readonly Func<FunctionResultContent, Action<string>, bool>? tryCompleteInvocation;
    private readonly Action<Func<Task>>? enqueueCompletion;

    // Tool starts arriving on the root stream, keyed by CallId, buffered so they can be injected
    // as the first history message when the corresponding sub-agent-started lifecycle signal
    // arrives later.
    private readonly Dictionary<string, FunctionCallContent> bufferedToolStarts =
        new(StringComparer.Ordinal);

    // Sub-agent starts observed before their spawning tool call arrived, keyed by parent
    // tool-call id. When the tool call arrives the buffered start is drained here and its prompt
    // injected as the child's first message.
    private readonly Dictionary<string, ChildRoutingEntry> pendingChildrenByToolCall =
        new(StringComparer.Ordinal);

    // Fix #1139: pending sinks whose SubagentStartedEvent lacked an AgentId, keyed by the
    // spawning tool-call id. These entries are unbound from a routing AgentId at start time
    // and bind through spawning tool-call correlation, or an unambiguous single pending
    // spawn when the SDK omits that correlation. Also consulted
    // by HandleSubAgentResultAsync when a completed/failed lifecycle carries only the
    // tool-call id (the SDK falls back to it as CallId for the same reason).
    private readonly Dictionary<string, ChildRoutingEntry> pendingChildSinksByToolCall =
        new(StringComparer.Ordinal);
    private readonly LinkedList<string> pendingChildSinksToolCallOrder = new();

    // Fix #1109/#1110: single unified table of per-child sinks keyed by agentId. A ChildRoutingEntry
    // is created synchronously on the FIRST observation of an agentId (either a lifecycle start or
    // a routed update); it buffers updates until the async factory.CreateAsync completes and the
    // real receiver is attached, then flushes in order. This guarantees no sub-agent update is
    // ever misattributed to the parent transcript, even during the async-create race window.
    private readonly Dictionary<string, ChildRoutingEntry> childSinks =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FunctionResultContent>> unresolvedChildResults =
        new(StringComparer.Ordinal);
    private readonly HashSet<(string Agent, string Call)> registeredAliases = [];
    private readonly bool canonicalLifecycle;
    // EOF belongs to the ordered content lane, including registration before receiver attachment.
    private readonly ConcurrentDictionary<AgentChat, ChildRoutingEntry> routedChats = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<(bool Agent, string Id), int> pendingContent = new();

    internal bool HasPendingContent(string? agentId, string? invocation)
    {
        if (agentId is not null && this.pendingContent.ContainsKey((true, agentId))
            || invocation is not null && this.pendingContent.ContainsKey((false, invocation))) return true;
        lock (this.childSinks)
        {
            if (agentId is not null && this.childSinks.TryGetValue(agentId, out var owned)
                && owned.HasBufferedContent) return true;
            lock (this.pendingChildSinksByToolCall)
            {
                if (invocation is null || !this.pendingChildSinksByToolCall.ContainsKey(invocation)) return false;
                // An unaliased runtime's data can still belong to this original pending
                // receiver. Releasing SDK queue accounting is not owner delivery.
                foreach (var pair in this.childSinks)
                    if (pair.Value.IsUnbound
                        && (pair.Value.InvocationToolCallId is not { } source || source == invocation)
                        && (pair.Value.HasBufferedContent || this.unresolvedChildResults.ContainsKey(pair.Key)))
                        return true;
                return this.pendingContent.Keys.Any(key => key.Agent && !this.childSinks.ContainsKey(key.Id));
            }
        }
    }

    internal bool OwnsChild(AgentChat chat, string? agentId, string? invocation) =>
        this.routedChats.ContainsKey(chat) || this.HasPendingContent(agentId, invocation);

    internal void EnqueueCompletion(Func<Task> completion) =>
        (this.enqueueCompletion ?? throw new InvalidOperationException("The router has no ordered completion owner."))(completion);

    internal void EnqueueContent((bool Agent, string Id) key) =>
        this.pendingContent.AddOrUpdate(key, 1, static (_, count) => checked(count + 1));

    internal void ReleaseContent((bool Agent, string Id) key)
    {
        while (this.pendingContent.TryGetValue(key, out var count))
        {
            if (count == 1
                ? this.pendingContent.TryRemove(new KeyValuePair<(bool Agent, string Id), int>(key, count))
                : this.pendingContent.TryUpdate(key, count - 1, count)) return;
        }
    }

    private void TrackChild(AgentChat chat, ChildRoutingEntry entry)
    {
        entry.TrackChat(chat);
        this.routedChats[chat] = entry;
    }

    private void UntrackChild(ChildRoutingEntry entry)
    {
        if (entry.Chat is { } chat) this.routedChats.TryRemove(new KeyValuePair<AgentChat, ChildRoutingEntry>(chat, entry));
    }

    internal CopilotSubAgentRouter(
        ChannelWriter<ChatResponseUpdate> rootWriter,
        IRunningAgentChatFactory factory,
        ISubAgentTable subAgentTable,
        ILogger? logger = null,
        Action<string, string?, SubAgent>? registerChild = null,
        Func<string, SubAgent?>? resolveChild = null,
        Func<string, SubAgent?>? resolveTaskChild = null,
        Action<string, string?>? invocationFinished = null,
        Func<FunctionResultContent, ValueTask<bool>>? canFinishInvocation = null,
        bool canonicalLifecycle = false,
        Func<FunctionResultContent, Action<string>, bool>? tryCompleteInvocation = null,
        Action<Func<Task>>? enqueueCompletion = null)
    {
        ArgumentNullException.ThrowIfNull(rootWriter);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(subAgentTable);

        this.rootWriter = rootWriter;
        this.factory = factory;
        this.subAgentTable = subAgentTable;
        this.logger = logger;
        this.registerChild = registerChild;
        this.resolveChild = resolveChild;
        this.resolveTaskChild = resolveTaskChild;
        this.invocationFinished = invocationFinished;
        this.canFinishInvocation = canFinishInvocation;
        this.tryCompleteInvocation = tryCompleteInvocation;
        this.enqueueCompletion = enqueueCompletion;
        this.canonicalLifecycle = canonicalLifecycle;
    }

    internal void ApplyTaskState(string toolCallId, string state)
    {
        if (this.resolveTaskChild?.Invoke(toolCallId)?.AgentChat is not { } child) return;
        child.ApplySubAgentLifecycleState(new(child.AgentSessionId, CopilotSubAgentLifecycleLayer.Task, state,
            InvocationToolCallId: toolCallId));
    }

    internal async Task RetireChildAsync(AgentChat chat)
    {
        var retired = new HashSet<ChildRoutingEntry>();
        lock (this.childSinks)
            foreach (var pair in this.childSinks.Where(p => p.Value.Chat == chat).ToArray())
            {
                this.childSinks.Remove(pair.Key);
                this.unresolvedChildResults.Remove(pair.Key);
                retired.Add(pair.Value);
            }
        lock (this.pendingChildSinksByToolCall)
            foreach (var pair in this.pendingChildSinksByToolCall.Where(p => p.Value.Chat == chat).ToArray())
            {
                this.pendingChildSinksByToolCall.Remove(pair.Key);
                this.pendingChildSinksToolCallOrder.Remove(pair.Key);
                retired.Add(pair.Value);
            }
        lock (this.pendingChildrenByToolCall)
            foreach (var pair in this.pendingChildrenByToolCall.Where(p => retired.Contains(p.Value)).ToArray())
                this.pendingChildrenByToolCall.Remove(pair.Key);
        foreach (var entry in retired)
        {
            this.UntrackChild(entry);
            await entry.RetireAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fix #1193: force every still-running child sub-agent to a terminal (failed) state.
    /// Called by the parent's cancellation/interrupt path (see
    /// <see cref="CopilotSdkChatClient.AbortAndInvalidateSessionAsync"/>) after the SDK session has
    /// been ordered to abort — at which point the SDK will not deliver the
    /// <c>SubagentCompleted</c>/<c>SubagentFailed</c> events that normally terminalize each
    /// <see cref="ChildRoutingEntry"/> through <see cref="HandleSubAgentResultAsync"/>. Without
    /// this sweep the surviving <see cref="AgentChat"/>s stay non-terminal and the UI's
    /// running-item / pulsating-brain indicators never clear.
    ///
    /// Idempotent with any late real completion event: the router's dictionaries are cleared here
    /// so a queued <c>SubagentCompleted</c> arriving after the abort finds no matching entry and
    /// is a no-op; and even if the same entry were completed twice,
    /// <see cref="AgentChat.SetCompletionState(AgentChatCompletionState)"/> already returns early
    /// when the state is unchanged so <c>CompletionStateChanged</c> is not re-raised.
    /// </summary>
    internal async Task TerminalizeRemainingChildrenAsync(Exception cancellationReason)
    {
        ArgumentNullException.ThrowIfNull(cancellationReason);
        this.routedChats.Clear();
        this.pendingContent.Clear();

        List<ChildRoutingEntry> entries;
        lock (this.childSinks)
        {
            entries = this.childSinks.Values.ToList();
            this.childSinks.Clear();
            this.unresolvedChildResults.Clear();
        }

        lock (this.pendingChildSinksByToolCall)
        {
            foreach (var pending in this.pendingChildSinksByToolCall.Values)
            {
                if (!entries.Contains(pending))
                {
                    entries.Add(pending);
                }
            }

            this.pendingChildSinksByToolCall.Clear();
            this.pendingChildSinksToolCallOrder.Clear();
        }

        foreach (var entry in entries)
        {
            try
            {
                await entry.CompleteAsFailedAsync(cancellationReason).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger?.LogDebug(
                    ex,
                    "Terminalizing remaining sub-agent on parent interrupt failed.");
            }
        }
    }

    /// <summary>
    /// Disposes all leases held for sub-agents that have not yet completed or failed. Called by
    /// the owning turn when the turn's subscription is torn down so no leases are leaked across
    /// turns.
    /// </summary>
    internal async Task DisposeRemainingLeasesAsync()
    {
        this.routedChats.Clear();
        this.pendingContent.Clear();
        List<ChildRoutingEntry> entries;
        lock (this.childSinks)
        {
            entries = this.childSinks.Values.ToList();
            this.childSinks.Clear();
            this.unresolvedChildResults.Clear();
        }

        lock (this.pendingChildSinksByToolCall)
        {
            entries.AddRange(this.pendingChildSinksByToolCall.Values);
            this.pendingChildSinksByToolCall.Clear();
            this.pendingChildSinksToolCallOrder.Clear();
        }

        foreach (var entry in entries)
        {
            await entry.DisposeAsync(new OperationCanceledException("Sub-agent disposed without completing")).ConfigureAwait(false);
        }
    }

    // ISubAgentChat — root sink
    public void Push(ChatResponseUpdate update) => this.rootWriter.TryWrite(update);
    public void Complete() { }
    public void Fail(Exception ex) { }

    /// <summary>
    /// Routes a single translated update to the correct sink, handling sub-agent lifecycle
    /// signals and buffering root tool-call starts for prompt injection.
    /// </summary>
    internal async Task RouteAsync(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (TryGetLifecycleContent(update, out var lifecycleContent))
        {
            switch (lifecycleContent)
            {
                case FunctionCallContent { Name: CopilotSdkStreamAdapter.SubAgentStartLifecycleName } start:
                    await this.HandleSubAgentStartedAsync(start).ConfigureAwait(false);
                    break;

                case FunctionResultContent result:
                    await this.HandleSubAgentResultAsync(result).ConfigureAwait(false);
                    break;
            }

            await this.ReconcileUnresolvedChildrenAsync().ConfigureAwait(false);
            return;
        }

        var agentId = update.Contents
            .Select(CopilotSdkStreamAdapter.GetParentToolCallId)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));
        var sourceToolCallId = update.Contents
            .Select(CopilotSdkStreamAdapter.GetSourceToolCallId)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

        await this.PushUpdateAsync(agentId, sourceToolCallId, update).ConfigureAwait(false);

        if (string.IsNullOrEmpty(agentId))
        {
            // Root-level tool starts are buffered so any subsequent sub-agent-started lifecycle
            // signal can inject them as the child's first history message.
            foreach (var toolStart in update.Contents.OfType<FunctionCallContent>())
            {
                var matchedExistingChild = this.BufferRootToolStart(toolStart);
                if (!matchedExistingChild
                    && TryCreateBackgroundTaskStart(toolStart, out var backgroundTaskStart))
                {
                    await this.HandleSubAgentStartedAsync(backgroundTaskStart).ConfigureAwait(false);
                }
            }
        }
        await this.ReconcileUnresolvedChildrenAsync().ConfigureAwait(false);
    }

    private async Task ReconcileUnresolvedChildrenAsync()
    {
        KeyValuePair<string, ChildRoutingEntry>[] pending;
        lock (this.childSinks)
        {
            pending = this.childSinks.Where(pair =>
                pair.Value.IsUnbound || this.unresolvedChildResults.ContainsKey(pair.Key)).ToArray();
        }
        foreach (var pair in pending)
        {
            var entry = this.GetChildSink(pair.Key, null, pair.Value);
            if (entry is null || entry.IsUnbound) continue;
            this.RegisterExistingAlias(pair.Key, null, entry);
            List<FunctionResultContent>? results;
            lock (this.childSinks)
            {
                if (!this.childSinks.TryGetValue(pair.Key, out var current) || !ReferenceEquals(current, entry)
                    || !this.unresolvedChildResults.Remove(pair.Key, out results))
                    continue;
            }
            // Revalidate the original evidence after binding. Replays are pinned to this
            // receiver, so a duplicate cannot fall back onto a different pending child.
            foreach (var result in results)
                await this.HandleSubAgentResultAsync(result, entry).ConfigureAwait(false);
        }
    }

    private static bool TryGetLifecycleContent(ChatResponseUpdate update, out AIContent lifecycleContent)
    {
        foreach (var content in update.Contents)
        {
            if (CopilotSdkStreamAdapter.IsSubAgentLifecycleContent(content))
            {
                lifecycleContent = content;
                return true;
            }
        }

        lifecycleContent = null!;
        return false;
    }

    private bool BufferRootToolStart(FunctionCallContent toolStart)
    {
        var toolCallId = toolStart.CallId;
        if (string.IsNullOrEmpty(toolCallId))
        {
            return false;
        }

        ChildRoutingEntry? pendingChild;
        lock (this.pendingChildrenByToolCall)
        {
            if (this.pendingChildrenByToolCall.Remove(toolCallId, out pendingChild))
            {
                // fall through — inject below
            }
            else
            {
                this.bufferedToolStarts[toolCallId] = toolStart;
                return false;
            }
        }

        InjectToolCallPrompt(pendingChild!, toolStart);
        return true;
    }

    private static bool TryCreateBackgroundTaskStart(
        FunctionCallContent toolStart,
        out FunctionCallContent lifecycleStart)
    {
        lifecycleStart = null!;
        if (!string.Equals(toolStart.Name, "task", StringComparison.Ordinal)
            || !string.Equals(GetStringArgument(toolStart, "mode"), "background", StringComparison.Ordinal)
            || string.IsNullOrEmpty(toolStart.CallId))
        {
            return false;
        }

        lifecycleStart = new FunctionCallContent(
            string.Empty,
            CopilotSdkStreamAdapter.SubAgentStartLifecycleName,
            new Dictionary<string, object?>
            {
                [CopilotSdkStreamAdapter.ParentToolCallIdArgumentName] = toolStart.CallId,
                [CopilotSdkStreamAdapter.AgentNameArgumentName] = GetStringArgument(toolStart, "name"),
                [CopilotSdkStreamAdapter.DescriptionArgumentName] = GetStringArgument(toolStart, "description"),
            })
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ContentTypePropertyName] =
                    CopilotSdkStreamAdapter.SubAgentLifecycleContentType,
            },
        };
        return true;
    }

    private async Task HandleSubAgentStartedAsync(FunctionCallContent start)
    {
        var agentId = start.CallId;
        var parentToolCallId = GetArgument(start, CopilotSdkStreamAdapter.ParentToolCallIdArgumentName);

        // Fix #1139: the SDK sometimes omits AgentId on SubagentStartedEvent (e.g. root-parent
        // spawn). In that case we cannot key the sink by the child AgentId yet, but we still
        // create the ChildRoutingEntry now and register it in pendingChildSinksByToolCall so
        // that later tool-call correlation can bind the original receiver to its runtime AgentId.
        if (string.IsNullOrEmpty(agentId) && string.IsNullOrEmpty(parentToolCallId))
        {
            return;
        }

        // Fix #1133: read the caller-provided sub-agent name/description packed into the
        // lifecycle-start arguments by CopilotSdkStreamAdapter, so we can propagate them onto
        // the sub-agent's AgentChat below and avoid falling back to the session GUID for the
        // display name. Whitespace-only values degrade gracefully to null so AgentChat uses the
        // client-info default.
        var providedDisplayName = GetArgument(start, CopilotSdkStreamAdapter.DisplayNameArgumentName);
        var providedDescription = GetArgument(start, CopilotSdkStreamAdapter.DescriptionArgumentName);
        var providedName = GetArgument(start, CopilotSdkStreamAdapter.AgentNameArgumentName);
        var displayNameOverride = string.IsNullOrWhiteSpace(providedDisplayName) ? null : providedDisplayName;
        var descriptionOverride = string.IsNullOrWhiteSpace(providedDescription) ? null : providedDescription;
        // Fix #1151: caller-supplied name/id (e.g. fix-crash1142) flows through independently of
        // the type-level DisplayName; whitespace degrades to null so downstream falls back
        // gracefully.
        var nameOverride = string.IsNullOrWhiteSpace(providedName) ? null : providedName;

        // Fix #1109: synchronously insert (or reuse) the child sink BEFORE any await, so any
        // routed update that races us cannot fall through to the parent transcript.
        ChildRoutingEntry entry;
        if (!string.IsNullOrEmpty(agentId))
        {
            entry = this.GetChildSink(agentId, parentToolCallId);
        }
        else
        {
            // AgentId-less start: park the sink under the spawning tool-call id until the first
            // content update reveals the child AgentId.
            lock (this.pendingChildSinksByToolCall)
            {
                if (!this.pendingChildSinksByToolCall.TryGetValue(parentToolCallId!, out entry!))
                {
                    entry = new ChildRoutingEntry(parentToolCallId!, this.logger, parentToolCallId);
                    this.pendingChildSinksByToolCall[parentToolCallId!] = entry;
                    this.pendingChildSinksToolCallOrder.AddLast(parentToolCallId!);
                }
            }
        }

        if (!entry.TryBeginCreation())
        {
            this.RegisterExistingAlias(agentId, parentToolCallId, entry);
            return;
        }

        // Handle parent-tool-call prompt injection: if the tool start already arrived, inject
        // now; otherwise register the pending child so BufferRootToolStart can inject when it
        // does arrive.
        if (!string.IsNullOrEmpty(parentToolCallId))
        {
            FunctionCallContent? buffered;
            lock (this.pendingChildrenByToolCall)
            {
                if (this.bufferedToolStarts.Remove(parentToolCallId, out buffered))
                {
                    // fall through — inject below
                }
                else
                {
                    this.pendingChildrenByToolCall[parentToolCallId] = entry;
                }
            }

            if (buffered is not null)
            {
                InjectToolCallPrompt(entry, buffered);
            }

            if (!string.IsNullOrEmpty(agentId) && this.resolveChild?.Invoke(agentId) is { } restored)
            {
                RunningAgentChatLease? restoredLease = null;
                var existing = restored.AgentChat;
                if (existing is null)
                {
                    restoredLease = await restored.AcquireLeaseAsync().ConfigureAwait(false);
                    existing = restoredLease.LocalAgentChat;
                }
                var receiver = existing?.GetService(typeof(ICopilotSubAgentReceiver)) as ICopilotSubAgentReceiver;
                if (!this.canonicalLifecycle && receiver is CopilotSubAgentChatClient reusable && reusable.BeginInvocation())
                    existing!.RequestHostedFollowUp();
                if (receiver is not null)
                {
                    this.TrackChild(existing!, entry);
                    if (this.canonicalLifecycle) this.registerChild?.Invoke(agentId, parentToolCallId, restored);
                    else existing!.SetCompletionState(AgentChatCompletionState.Running);
                    if (restoredLease is not null) entry.Attach(restoredLease, receiver);
                    else entry.AttachExisting(existing!, receiver);
                    return;
                }
                if (restoredLease is not null) await restoredLease.DisposeAsync().ConfigureAwait(false);
            }

        }

        try
        {
            var sessionId = CopilotSubAgentIdentity.Create(
                string.IsNullOrEmpty(agentId) ? parentToolCallId! : agentId,
                parentToolCallId);
            var subAgentDefinition = CopilotSubAgentDefinitionDefaults.Create(
                subAgentSessionId: sessionId.Value,
                displayName: displayNameOverride,
                description: descriptionOverride,
                name: nameOverride);
            var lease = await this.factory.CreateAsync(
                    subAgentDefinition,
                    sessionId,
                    services: null,
                    displayNameOverride: displayNameOverride,
                    descriptionOverride: descriptionOverride,
                    nameOverride: nameOverride)
                .ConfigureAwait(false);
            var agentChat = lease.LocalAgentChat;

            var receiver = agentChat.GetService(typeof(ICopilotSubAgentReceiver)) as ICopilotSubAgentReceiver
                ?? throw new InvalidOperationException(
                    "Sub-agent AgentChat does not expose ICopilotSubAgentReceiver. " +
                    "Ensure the AgentDefinition uses the 'github-copilot-subagent' provider.");

            this.TrackChild(agentChat, entry);
            var child = await this.subAgentTable.Add(agentChat);
            this.registerChild?.Invoke(agentId, parentToolCallId, child);

            entry.Attach(lease, receiver);
        }
        catch (InvalidOperationException)
        {
            // Rethrow: this is a wiring bug (see receiver-null throw above) and callers expect it.
            throw;
        }
        catch (Exception ex)
        {
            entry.Fail(ex);
        }
    }

    private async Task HandleSubAgentResultAsync(FunctionResultContent result, ChildRoutingEntry? expectedEntry = null)
    {
        if (this.canFinishInvocation is { } guard && !await guard(result).ConfigureAwait(false)) return;
        var agentId = result.CallId;
        if (string.IsNullOrEmpty(agentId))
        {
            return;
        }

        var (failed, cancelled, error) = ParseLifecycleResult(result);

        ChildRoutingEntry? entry;
        var sourceInvocation = result.AdditionalProperties?.GetValueOrDefault(
            CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName) as string;
        bool removeFromChildSinks = false;
        bool removeFromPendingToolCall = false;
        lock (this.childSinks)
        {
            if (expectedEntry is not null &&
                (!this.childSinks.TryGetValue(agentId, out var expected) || !ReferenceEquals(expected, expectedEntry)))
                return;
            if (this.childSinks.TryGetValue(agentId, out entry))
            {
                removeFromChildSinks = true;
            }
            else if (sourceInvocation is not null && this.TryTakePendingSink(sourceInvocation, out entry!))
            {
                this.childSinks[agentId] = entry;
                removeFromChildSinks = true;
            }
        }
        if (entry is { IsUnbound: true })
            entry = this.GetChildSink(agentId, sourceInvocation);

        AgentChat? correlatedChat = null;
        if (entry is null && string.IsNullOrEmpty(sourceInvocation))
        {
            // Fix #1139: if the started signal lacked an AgentId, the entry was parked in
            // pendingChildSinksByToolCall keyed by the spawning tool-call id. Copilot SDK
            // completed/failed events fall back to ToolCallId as CallId in the same case, so
            // this lookup completes the correlation.
            lock (this.pendingChildSinksByToolCall)
            {
                if (this.pendingChildSinksByToolCall.TryGetValue(agentId, out entry))
                {
                    removeFromPendingToolCall = true;
                }
            }
        }

        if (entry is null && string.IsNullOrEmpty(sourceInvocation))
        {
            // Fix #1139 corner case: SubagentStartedEvent lacked an AgentId AND no content
            // arrived between start and complete, so the pending sink is still keyed by
            // tool-call id. The SDK's completion event carries the child AgentId at event
            // level (SessionEvent.AgentId is populated on completed events even when it was
            // absent on the paired started event), so adopt a sole pending entry now.
            var knownChild = this.resolveChild?.Invoke(agentId);
            lock (this.childSinks)
            {
                if (this.TryAdoptPendingSink(knownChild, out entry!))
                {
                    this.childSinks[agentId] = entry;
                    removeFromChildSinks = true;
                }
                else
                {
                    entry = null;
                }
            }
        }

        if (entry is null)
        {
            if (this.canonicalLifecycle
                && result.AdditionalProperties?.TryGetValue(CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName,
                    out var invocationId) == true
                && invocationId is string call
                && this.resolveTaskChild?.Invoke(call)?.AgentChat is { } correlated)
            {
                if (!this.routedChats.TryGetValue(correlated, out entry))
                {
                    this.invocationFinished?.Invoke(agentId, call);
                    return;
                }
                correlatedChat = correlated;
            }
            else
            {
                bool hasPending;
                lock (this.pendingChildSinksByToolCall) hasPending = this.pendingChildSinksByToolCall.Count != 0;
                if (hasPending) entry = this.GetChildSink(agentId, sourceInvocation);
                else
                {
                    this.logger?.LogWarning(
                        "Received {Lifecycle} for unknown sub-agent ID '{AgentId}'; ignoring.",
                        failed ? "SubagentFailed" : "SubagentCompleted",
                        agentId);
                    return;
                }
            }
        }

        if (entry.IsUnbound)
        {
            lock (this.childSinks)
            {
                if (!this.childSinks.TryGetValue(agentId, out var current)
                    || !ReferenceEquals(current, entry)) return;
                if (!this.unresolvedChildResults.TryGetValue(agentId, out var results))
                    this.unresolvedChildResults[agentId] = results = [];
                results.Add(result);
            }
            return;
        }

        this.RegisterExistingAlias(agentId, sourceInvocation, entry);
        if (this.tryCompleteInvocation is { } complete)
        {
            if (!complete(result, state => entry.SignalCompletion(state == "cancelled"
                    ? new OperationCanceledException("Sub-agent execution was cancelled.")
                    : state == "failed" ? new AgentSubagentFailedException(error) : null))) return;
            await entry.RetireAsync().ConfigureAwait(false);
        }
        else if (this.canonicalLifecycle)
        {
            await entry.RetireAsync().ConfigureAwait(false);
        }
        else if (cancelled)
        {
            await entry.CompleteAsFailedAsync(new OperationCanceledException("Sub-agent execution was cancelled.")).ConfigureAwait(false);
        }
        else if (failed)
        {
            await entry.CompleteAsFailedAsync(new AgentSubagentFailedException(error)).ConfigureAwait(false);
        }
        else
        {
            await entry.CompleteAsync().ConfigureAwait(false);
        }
        this.UntrackChild(entry);
        if (correlatedChat is not null) await this.RetireChildAsync(correlatedChat).ConfigureAwait(false);
        this.invocationFinished?.Invoke(agentId,
            result.AdditionalProperties?.TryGetValue(CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName,
                out var invocation) == true ? invocation as string : null);

        if (removeFromChildSinks)
        {
            lock (this.childSinks)
            {
                if (this.childSinks.TryGetValue(agentId, out var current)
                    && ReferenceEquals(current, entry))
                {
                    this.childSinks.Remove(agentId);
                    this.unresolvedChildResults.Remove(agentId);
                }
            }
        }

        if (removeFromPendingToolCall)
        {
            lock (this.pendingChildSinksByToolCall)
            {
                this.pendingChildSinksByToolCall.Remove(agentId);
                this.pendingChildSinksToolCallOrder.Remove(agentId);
            }
        }
    }

    // Fix #1109/#1110/#1139: push an update to the correct sink. For a non-empty agentId we
    // always route to a per-child ChildRoutingEntry. If no entry exists under that AgentId,
    // we can adopt a sole pendingChildSinksByToolCall entry (which was registered by a
    // SubagentStartedEvent that lacked an AgentId), re-keying it under this AgentId.
    // Otherwise we create a fresh buffering entry on first sight (start lifecycle has not yet
    // arrived). Sub-agent output is NEVER pushed to the parent transcript.
    private async Task PushUpdateAsync(string? agentId, string? sourceToolCallId, ChatResponseUpdate update)
    {
        if (string.IsNullOrEmpty(agentId))
        {
            this.rootWriter.TryWrite(update);
            return;
        }

        var entry = this.GetChildSink(agentId, sourceToolCallId);
        this.RegisterExistingAlias(agentId, sourceToolCallId, entry);
        entry.Push(update);
        if (this.resolveChild?.Invoke(agentId) is { } child && entry.TryBeginCreation())
        {
            RunningAgentChatLease? lease = null;
            var chat = child.AgentChat;
            if (chat is null)
            {
                lease = await child.AcquireLeaseAsync().ConfigureAwait(false);
                chat = lease.LocalAgentChat;
            }
            if (chat?.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver receiver)
            {
                this.TrackChild(chat, entry);
                if (!this.canonicalLifecycle && receiver is CopilotSubAgentChatClient reusable && reusable.BeginInvocation())
                    chat.RequestHostedFollowUp();
                if (lease is null) entry.AttachExisting(chat, receiver);
                else entry.Attach(lease, receiver);
            }
            else if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private ChildRoutingEntry GetChildSink(string agentId, string? sourceToolCallId)
        => this.GetChildSink(agentId, sourceToolCallId, null)!;

    private ChildRoutingEntry? GetChildSink(
        string agentId, string? sourceToolCallId, ChildRoutingEntry? expectedEntry)
    {
        var knownChild = this.resolveChild?.Invoke(agentId);
        lock (this.childSinks)
        {
            this.childSinks.TryGetValue(agentId, out var entry);
            if (expectedEntry is not null && !ReferenceEquals(entry, expectedEntry)) return null;
            if (entry is null || entry.IsUnbound)
            {
                var invocation = string.IsNullOrEmpty(sourceToolCallId)
                    ? entry?.InvocationToolCallId : sourceToolCallId;
                ChildRoutingEntry? correlated = null;
                if (!string.IsNullOrEmpty(invocation))
                {
                    if (this.TryTakePendingSink(invocation, out var exact)) correlated = exact;
                }
                else if (this.TryAdoptPendingSink(knownChild, out var sole))
                    correlated = sole;
                if (correlated is not null)
                {
                    entry?.TransferPendingTo(correlated);
                    this.childSinks[agentId] = entry = correlated;
                }
                else
                {
                    // An unmatched explicit spawn is not permission to adopt a different
                    // sole pending child on a later AgentId-only update.
                    entry?.RecordInvocation(invocation);
                }
            }
            if (entry is null)
            {
                entry = new ChildRoutingEntry(agentId, this.logger, sourceToolCallId);
                this.childSinks[agentId] = entry;
            }
            return entry;
        }
    }

    private void RegisterExistingAlias(string agentId, string? invocation, ChildRoutingEntry entry)
    {
        if (string.IsNullOrEmpty(invocation)) invocation = entry.InvocationToolCallId;
        if (!string.IsNullOrEmpty(agentId) && !string.IsNullOrEmpty(invocation)
            && this.resolveChild?.Invoke(agentId) is null
            && entry.Chat is { } chat && this.resolveTaskChild?.Invoke(invocation) is { } child
            && ReferenceEquals(child.AgentChat, chat) && this.registeredAliases.Add((agentId, invocation)))
        {
            this.registerChild?.Invoke(agentId, invocation, child);
        }
    }

    private bool TryTakePendingSink(string toolCallId, out ChildRoutingEntry entry)
    {
        lock (this.pendingChildSinksByToolCall)
        {
            if (this.pendingChildSinksByToolCall.Remove(toolCallId, out entry!))
            {
                this.pendingChildSinksToolCallOrder.Remove(toolCallId);
                return true;
            }
        }

        entry = null!;
        return false;
    }

    // A single pending spawn is unambiguous. Concurrent spawns require an explicit tool-call
    // correlation; usage or other uncorrelated content cannot establish their ownership by FIFO.
    private bool TryAdoptPendingSink(SubAgent? knownChild, out ChildRoutingEntry entry)
    {
        lock (this.pendingChildSinksByToolCall)
        {
            var node = this.pendingChildSinksToolCallOrder.First;
            if (node is null || this.pendingChildSinksByToolCall.Count != 1)
            {
                entry = null!;
                return false;
            }
            if (knownChild is not null && (knownChild.AgentChat is not { } knownChat ||
                !ReferenceEquals(knownChat, this.pendingChildSinksByToolCall[node.Value].Chat)))
            {
                entry = null!;
                return false;
            }

            var toolCallId = node.Value;
            this.pendingChildSinksToolCallOrder.RemoveFirst();
            if (this.pendingChildSinksByToolCall.Remove(toolCallId, out entry!))
            {
                return true;
            }
        }

        entry = null!;
        return false;
    }

    private static void InjectToolCallPrompt(ChildRoutingEntry entry, FunctionCallContent toolStart)
    {
        entry.Push(new ChatResponseUpdate
        {
            Role = ChatRole.User,
            Contents = [toolStart],
        });
    }

    private static (bool Failed, bool Cancelled, string? Error) ParseLifecycleResult(FunctionResultContent result)
    {
        if (result.Result is string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var failed = document.RootElement.TryGetProperty("event", out var eventElement)
                        && eventElement.ValueKind == JsonValueKind.String
                        && eventElement.GetString() == "failed";
                    var cancelled = eventElement.ValueKind == JsonValueKind.String
                        && eventElement.GetString() == "cancelled";
                    var error = document.RootElement.TryGetProperty("error", out var errorElement)
                        && errorElement.ValueKind == JsonValueKind.String
                        ? errorElement.GetString()
                        : null;
                    return (failed, cancelled, error);
                }
            }
            catch (JsonException)
            {
                // Fall through: treat unparseable lifecycle payloads as completion.
            }
        }

        return (false, false, null);
    }

    private static string? GetArgument(FunctionCallContent call, string name)
        => call.Arguments?.TryGetValue(name, out var value) == true ? value as string : null;

    private static string? GetStringArgument(FunctionCallContent call, string name)
    {
        if (call.Arguments?.TryGetValue(name, out var value) != true)
        {
            return null;
        }

        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
    }

    /// <summary>
    /// Per-child routing entry. Owns the (optional) buffer of updates that arrived before the
    /// async factory-create completed, the real <see cref="ICopilotSubAgentReceiver"/> once
    /// attached, and the <see cref="RunningAgentChatLease"/> that must be disposed on completion
    /// or dispose. Guarantees ordered flush and end-of-lifecycle propagation even if
    /// <see cref="Attach"/> races with <see cref="CompleteAsync"/> / <see cref="CompleteAsFailedAsync"/>.
    /// </summary>
    private sealed class ChildRoutingEntry
    {
        internal AgentChat? Chat { get { lock (this.gate) return this.existingChat ?? this.lease?.LocalAgentChat; } }
        internal string? InvocationToolCallId { get { lock (this.gate) return this.invocationToolCallId; } }
        internal void RecordInvocation(string? invocation)
        {
            if (!string.IsNullOrEmpty(invocation))
                lock (this.gate) this.invocationToolCallId ??= invocation;
        }
        internal void TrackChat(AgentChat chat) { lock (this.gate) this.existingChat = chat; }
        internal bool IsUnbound { get { lock (this.gate) return !this.creationStarted && !this.disposed; } }
        internal bool HasBufferedContent { get { lock (this.gate) return !this.disposed && this.pending.Count != 0; } }

        internal void TransferPendingTo(ChildRoutingEntry target)
        {
            ChatResponseUpdate[] updates;
            lock (this.gate)
            {
                if (this.creationStarted || this.receiver is not null || this.disposed)
                    throw new InvalidOperationException("An owned child receiver cannot be rebound.");
                updates = this.pending.ToArray();
                this.pending.Clear();
                this.disposed = true;
            }
            foreach (var update in updates) target.Push(update);
        }

        internal async Task RetireAsync()
        {
            RunningAgentChatLease? retained;
            lock (this.gate)
            {
                this.disposed = true;
                retained = this.lease;
                this.lease = null;
                this.pending.Clear();
            }
            if (retained is not null) await retained.DisposeAsync().ConfigureAwait(false);
        }

        private readonly object gate = new();
        private readonly string agentId;
        private string? invocationToolCallId;
        private readonly ILogger? logger;
        private readonly List<ChatResponseUpdate> pending = new();
        private ICopilotSubAgentReceiver? receiver;
        private RunningAgentChatLease? lease;
        private AgentChat? existingChat;
        private bool completedSucceeded;
        private Exception? completedFailure;
        private bool endSignalled;
        private bool disposed;
        private bool creationStarted;

        internal ChildRoutingEntry(string agentId, ILogger? logger, string? invocationToolCallId = null)
        {
            this.agentId = agentId;
            this.logger = logger;
            this.invocationToolCallId = string.IsNullOrEmpty(invocationToolCallId) ? null : invocationToolCallId;
        }

        internal bool TryBeginCreation()
        {
            lock (this.gate)
            {
                if (this.creationStarted)
                {
                    return false;
                }

                this.creationStarted = true;
                return true;
            }
        }

        internal void Push(ChatResponseUpdate update)
        {
            ICopilotSubAgentReceiver? target;
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                if (this.receiver is null)
                {
                    this.pending.Add(update);
                    return;
                }

                target = this.receiver;
            }

            target.Push(update);
        }

        internal void Attach(RunningAgentChatLease lease, ICopilotSubAgentReceiver receiver)
        {
            List<ChatResponseUpdate> flushed;
            bool completedSucceeded;
            Exception? failure;
            lock (this.gate)
            {
                if (this.disposed)
                {
                    // Router was torn down while we were creating; dispose the lease we just built.
                    _ = lease.DisposeAsync();
                    return;
                }

                this.receiver = receiver;
                this.lease = lease;
                flushed = new List<ChatResponseUpdate>(this.pending);
                this.pending.Clear();
                completedSucceeded = this.completedSucceeded;
                failure = this.completedFailure;
                if (this.endSignalled)
                {
                    // We're about to propagate the end signal now; make sure we don't double it.
                    this.endSignalled = false;
                }
            }

            foreach (var update in flushed)
            {
                receiver.Push(update);
            }

            if (failure is not null)
            {
                receiver.Fail(failure);
            }
            else if (completedSucceeded)
            {
                receiver.Complete();
            }
        }

        internal void AttachExisting(AgentChat chat, ICopilotSubAgentReceiver receiver)
        {
            List<ChatResponseUpdate> updates;
            lock (this.gate)
            {
                this.existingChat = chat;
                this.receiver = receiver;
                updates = new List<ChatResponseUpdate>(this.pending);
                this.pending.Clear();
            }
            foreach (var update in updates) receiver.Push(update);
        }

        internal void Fail(Exception exception)
        {
            ICopilotSubAgentReceiver? target;
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                this.completedFailure ??= exception;
                target = this.receiver;
                if (target is null)
                {
                    this.endSignalled = true;
                    return;
                }
            }

            target.Fail(exception);
        }

        internal void SignalCompletion(Exception? failure)
        {
            ICopilotSubAgentReceiver? target;
            AgentChat? chat;
            lock (this.gate)
            {
                this.completedSucceeded = failure is null;
                this.completedFailure ??= failure;
                target = this.receiver;
                chat = this.existingChat ?? this.lease?.LocalAgentChat;
                this.endSignalled = target is null;
                this.disposed = true;
            }
            if (target is not null)
            {
                if (failure is null)
                {
                    target.Complete();
                    chat?.SetCompletionState(AgentChatCompletionState.Succeeded);
                }
                else
                {
                    target.Fail(failure);
                    chat?.SetCompletionState(AgentChatCompletionState.Failed, preserveLastUpdatedAt: false,
                        failure is OperationCanceledException ? "cancelled" : "failed");
                }
            }
        }

        internal async Task CompleteAsync()
        {
            this.SignalCompletion(null);
            await this.RetireAsync().ConfigureAwait(false);
        }

        internal async Task CompleteAsFailedAsync(Exception exception)
        {
            this.SignalCompletion(exception);
            await this.RetireAsync().ConfigureAwait(false);
        }

        internal async Task DisposeAsync(Exception cancellationReason)
        {
            ICopilotSubAgentReceiver? target;
            RunningAgentChatLease? leaseToDispose;
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                target = this.receiver;
                leaseToDispose = this.lease;
                this.lease = null;
                this.pending.Clear();
            }

            if (target is not null)
            {
                target.Fail(cancellationReason);
                if (leaseToDispose is { } lease && lease.LocalAgentChat is { } agentChat)
                {
                    agentChat.SetCompletionState(AgentChatCompletionState.Failed);
                }
            }

            if (leaseToDispose is not null)
            {
                await leaseToDispose.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
