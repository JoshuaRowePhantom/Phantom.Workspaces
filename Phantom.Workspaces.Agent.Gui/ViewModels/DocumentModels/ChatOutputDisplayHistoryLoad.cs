using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed class ChatOutputFrontierGapException(
    AgentCanonicalHistoryCursor expected, AgentCanonicalHistoryCursor? projected,
    AgentCanonicalHistoryCursor? applied, string generation)
    : IOException("Display history mutation crossed its actual projected frontier.")
{
    internal AgentCanonicalHistoryCursor Expected { get; } = expected;
    internal AgentCanonicalHistoryCursor? Projected { get; } = projected;
    internal AgentCanonicalHistoryCursor? Applied { get; } = applied;
    internal string Generation { get; } = generation;
}

public sealed partial class ChatOutputHtmlModel
{
    private IAgentChatPresentationSubscription? displaySubscription;
    private readonly Func<Task>? beforeDisplayBaseline;
    internal IAgentChatPresentationSource? AttachedDisplaySource { get; private set; }
    internal AgentCanonicalHistoryCursor? AcknowledgedDisplayCursor => this.displayAppliedCursor;
    internal Func<Task>? BeforeLocalReplayRead { get; set; }
    internal Func<Task>? BeforeInitialDisplayRead { get; set; }
    internal long CapturedUnavailableDisplayRows { get; private set; }
    private IAgentToolBodyOwner? toolBodyOwner;
    private Task<LocalAgentToolBodyOwner>? localToolBodyInitialization;
    private LocalAgentToolBodyOwner? localToolBodies;
    internal LocalAgentToolBodyOwner? LocalToolBodies => this.localToolBodies;
    private void InitializeLocalToolBodies(IAgentChatPresentationSource source)
    {
        if (source is AgentChatPresentationSource local)
            this.localToolBodyInitialization ??= local.OpenLocalToolBodyOwnerAsync(
                this.RetireLocalToolCache, this.cancellation.Token, this.DrainLocalPresentationAsync);
    }

    private void RetireLocalToolCache(IReadOnlyList<AgentDisplayToolPayloadReference> references)
    {
        foreach (var reference in references) this.toolPayloads.TryRemove(reference, out _);
    }
    internal void AttachToolBodySource(IAgentToolBodySource source)
        => this.toolBodyOwner ??= source.RetainToolBodyOwner(new(
            this.DrainOwnerAsync,
            references =>
            {
                foreach (var reference in references) this.toolPayloads.TryRemove(reference, out _);
            }));
    private AgentDisplayHistoryLoad? displayLoad;
    private Task? displayAttachment;
    private int displayLiveIndex;
    private bool displaySnapshotReset;
    private bool displayHistoryBinding = true;
    private readonly List<AgentChatPresentationSource.Append> earlyDisplayAppends = [];
    private readonly ConcurrentDictionary<AgentDisplayToolPayloadReference, Lazy<Task<AIContent>>> toolPayloads = new();
    internal int CachedToolPayloadCount => this.toolPayloads.Count;
    private TaskCompletionSource displayReady = NewCompletion();
    private TaskCompletionSource displayHydrated = NewCompletion();
    private bool displaySourceFailed;
    private Task? displayRetry;
    private AgentCanonicalHistoryCursor? displayAppliedCursor;
    private AgentCanonicalHistoryCursor? displayProjectedCursor;
    private CancellationToken displaySubscriptionLifetime;
    private readonly HashSet<Task> toolBodyLoads = [];
    internal Task InitialDisplayReady => this.displayReady.Task;
    internal Task DisplayHistoryHydrated => this.displayHydrated.Task;
    internal async Task<AgentChatHistoryItem[]> CaptureCanonicalDisplayHistoryAsync()
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        return await this.graphOwner!.CaptureCanonicalDisplayHistoryAsync().ConfigureAwait(false);
    }

    internal Task AttachDisplayHistoryAsync(IAgentChatPresentationSource source)
    {
        this.InitializeLocalToolBodies(source);
        return this.displayAttachment ??= this.AttachDisplaySafelyAsync(source);
    }

    internal async Task ReattachLocalDisplayHistoryAsync(IAgentChatPresentationSource replacement)
    {
        await (this.displayAttachment ?? throw new InvalidOperationException("No original display attachment exists."));
        var source = replacement as AgentChatPresentationSource
            ?? throw new InvalidOperationException("Local display adoption requires the actual local runtime source.");
        var original = this.displaySubscription as AgentChatPresentationSource.Subscription
            ?? throw new InvalidOperationException("The retained display has no original local cut.");
        var retiredLifetime = this.displaySubscriptionLifetime;
        await this.DrainLocalPresentationAsync();
        this.Enqueue(() => this.displayHistoryBinding = true);
        await this.DrainOwnerAsync();
        var subscription = await source.SubscribeAsync(this.CaptureDisplayAppend, this.cancellation.Token,
            this.WaitForProjectionCapacityAsync, resumeSnapshot: original.Snapshot);
        var adopted = false;
        try
        {
            this.displaySubscription = subscription;
            var after = this.displayAppliedCursor
                ?? throw new InvalidDataException("The retained local display has no acknowledged canonical frontier.");
            var through = subscription.ResumeThrough
                ?? throw new InvalidDataException("The replacement local source has no covering canonical frontier.");
            if (this.BeforeLocalReplayRead is { } beforeRead) await beforeRead();
            while (after.Version < through.Version)
            {
                var changes = await subscription.ReadCanonicalChangesAsync(after, through, this.cancellation.Token);
                if (changes.Length == 0)
                    throw new InvalidDataException("Local replay ended before its covering frontier.");
                foreach (var change in changes)
                {
                    RemoteAgentChatPresentationSubscription.ValidateReplayChange(change, after, through);
                    var rows = change.Rows.Select(projection =>
                    {
                        AgentDisplayHistorySerialization.MarkLazyPayloads(projection);
                        return RemoteAgentChatPresentationSource.Decode(new(
                            JsonSerializer.SerializeToElement(projection, AIJsonUtilities.DefaultOptions),
                            projection.Revision, null), static (_, _) =>
                                throw new InvalidOperationException("Local replay requires a durable promotion receipt."));
                    }).ToArray();
                    for (var index = 0; index < rows.Length; index++)
                        if (change.Promotions[index] is { } promotion &&
                            this.runningCopies.FirstOrDefault(pair => pair.Key.PresentationOwnerId == promotion.OwnerId)
                                .Value is { } owner)
                        {
                            var tokens = new RunningMessageTokens(new(promotion.MessageOccurrence),
                                promotion.ContentOccurrences.Select(value => new ContentOccurrence(value)).ToArray(),
                                promotion.LastContent);
                            owner.OwnedItems.RestoreCanonicalOccurrence(rows[index].Item, tokens, promotion.OwnerRevision);
                            rows[index] = rows[index] with
                            {
                                Promotion = new(owner, promotion.OwnerRevision, tokens),
                            };
                        }
                    var received = NewCompletion();
                    this.CaptureDisplayAppend(new(rows, change.Action, change.OldIndex, change.NewIndex,
                        change.OldCount, Before: change.Before, After: change.After,
                        Applied: () => received.TrySetResult(), Rejected: error => received.TrySetException(error))
                    {
                        UnavailableRows = change.UnavailableRows,
                        RequireResolvedTransients = change.After == through,
                    }, replay: true);
                    await received.Task.WaitAsync(this.cancellation.Token);
                    after = change.After;
                }
            }
            await source.AdoptLocalToolBodyOwnerAsync(this.localToolBodies
                ?? throw new InvalidOperationException("The retained local display has no original body owner."),
                this.cancellation.Token);
            List<AgentChatPresentationSource.Append> accepted = [];
            List<AgentChatPresentationSource.Append> covered = [];
            this.Enqueue(() =>
            {
                foreach (var append in this.earlyDisplayAppends)
                {
                    if (append.After is { } cursor && this.displayProjectedCursor is { } projected &&
                        cursor.StreamId == projected.StreamId && cursor.Version <= through.Version)
                        covered.Add(append);
                    else if (this.ApplyDisplayAppend(append)) accepted.Add(append);
                }
                this.earlyDisplayAppends.Clear();
                this.displayHistoryBinding = false;
            }, acknowledge: () =>
            {
                // Replay already received native acknowledgement for these exact canonical versions.
                // Release their original delivery receipts without regressing the retained cursor.
                foreach (var append in covered) append.Applied?.Invoke();
                foreach (var append in accepted) this.AcknowledgeDisplayAppend(append);
            });
            await this.DrainOwnerAsync();
            await original.DisposeAsync();
            this.displaySubscriptionLifetime = subscription.LifetimeToken;
            var load = this.displayLoad ?? throw new InvalidOperationException("No retained history reader exists.");
            await load.ReattachStoreAsync(subscription, retiredLifetime, subscription.LifetimeToken);
            this.displayHydrated = NewCompletion();
            _ = this.ObserveDisplayLoadAsync(load, load.HistoryHydrated, this.displayReady, this.displayHydrated);
            _ = this.ObserveDisplaySourceFailureAsync(subscription);
            this.AttachedDisplaySource = replacement;
            adopted = true;
        }
        finally
        {
            if (!adopted) await subscription.DisposeAsync();
        }
    }

    private async Task AttachDisplaySafelyAsync(IAgentChatPresentationSource source)
    {
        try { await this.AttachDisplayCoreAsync(source); }
        catch (OperationCanceledException error) when (this.cancellation.IsCancellationRequested)
        {
            this.displayReady.TrySetCanceled(error.CancellationToken);
            this.displayHydrated.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error) { this.ReportDisplayFailure(error); }
    }

    private void ReportDisplayFailure(Exception error)
    {
        this.displayReady.TrySetException(error);
        this.displayHydrated.TrySetException(error);
        // A terminal worker failure is already surfaced above; that worker cannot render another diagnostic.
        if (this.failure is not null) return;
        this.PublishDisplayProgress((this.displayLoad?.Progress ?? new()) with { Failure = error },
            offerRetry: !this.displaySourceFailed && this.displayLoad?.Progress.CanRetry == true);
    }

    private void PublishDisplayProgress(AgentDisplayHistoryProgress progress, bool complete = false, bool offerRetry = false)
    {
        if (this.displaySnapshotReset && !complete) return;
        if (this.displaySourceFailed && progress.Failure is null) return;
        var html = RenderDisplayProgress(this.GenerationId, progress, complete, offerRetry);
        this.Enqueue(() => new PreparedSink(this, this.sink, null).UpdateContent(
            "history-loading-state", ChatOutputUpdateLocation.Replace, html));
    }

    internal static string RenderDisplayProgress(string generation, AgentDisplayHistoryProgress progress,
        bool complete = false, bool offerRetry = false)
    {
        var counts = progress.TotalCount is { } total
            ? $"{progress.LoadedCount} of {total}" : progress.LoadedCount.ToString();
        var text = progress.Failure is { } error
            ? $"History loading failed ({System.Net.WebUtility.HtmlEncode(error.GetType().Name)}). " +
                $"Loaded {counts} snapshot messages. Loaded content has been retained."
            : complete ? $"History loaded ({progress.LoadedCount} snapshot messages)."
            : progress.ReachedEof ? $"Applying history... loaded {counts} snapshot messages."
            : $"Loading history... loaded {counts} snapshot messages.";
        var retry = offerRetry
            ? $" <button type=\"button\" data-display-history-retry data-history-generation=\"{generation}\">" +
                (progress.TotalCount is { } known
                    ? $"Retry older history from message {known - progress.LoadedCount}" : "Retry history read") + "</button>"
            : "";
        return $"<div id=\"history-loading-state\" role=\"{(progress.Failure is null ? "status" : "alert")}\">{text}{retry}</div>";
    }

    internal Task RetryDisplayHistoryAsync()
    {
        lock (this.gate)
        {
            if (this.displayRetry is { IsCompleted: false }) return this.displayRetry;
            if (this.displaySourceFailed || this.displaySnapshotReset)
                throw new InvalidOperationException("The canonical display source cannot be retried.");
            var load = this.displayLoad ?? throw new InvalidOperationException("No display history reader is attached.");
            var attempt = load.RetryAsync();
            if (!this.displayReady.Task.IsCompletedSuccessfully) this.displayReady = NewCompletion();
            this.displayHydrated = NewCompletion();
            return this.displayRetry = this.ObserveDisplayLoadAsync(load, attempt, this.displayReady, this.displayHydrated);
        }
    }

    private async Task AttachDisplayCoreAsync(IAgentChatPresentationSource source)
    {
        if (source is IAgentToolBodySource bodies) this.AttachToolBodySource(bodies);
        var subscription = await source.SubscribeAsync(this.CaptureDisplayAppend, this.cancellation.Token,
            this.WaitForProjectionCapacityAsync);
        if (!this.IsActive)
        {
            await subscription.DisposeAsync();
            return;
        }
        this.displaySubscription = subscription;
        this.AttachedDisplaySource = source;
        if (subscription is AgentChatPresentationSource.Subscription localSubscription)
            this.displaySubscriptionLifetime = localSubscription.LifetimeToken;
        this.displayProjectedCursor = this.displayAppliedCursor = subscription.Snapshot.CanonicalCursor;
        var activeOwners = this.runningCopies.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (this.beforeDisplayBaseline is { } beforeBaseline)
            await beforeBaseline().WaitAsync(this.cancellation.Token);
        var promotionReceipts = await Task.Run(() => subscription.ActivePromotions(activeOwners.Keys),
            this.cancellation.Token);
        var activePromotions = promotionReceipts
            .Select(row => (row.Index, Row: row.Row with { Promotion = row.Row.Promotion! with
            {
                Owner = activeOwners[row.Row.Promotion!.Owner],
            }})).ToArray();
        List<AgentChatPresentationSource.Append> earlyAccepted = [];
        this.Enqueue(() =>
        {
            this.state!.StartDisplayHistory(checked((int)subscription.Snapshot.Count));
            this.displayLiveIndex = checked((int)subscription.Snapshot.Count + this.history!.Count);
        });
        this.Enqueue(() =>
        {
            foreach (var row in activePromotions)
                this.state!.StageHistoryPromotion(new([row.Row.Item], row.Index, [row.Row.Promotion]),
                    row.Row);
            foreach (var append in this.earlyDisplayAppends)
                if (this.ApplyDisplayAppend(append)) earlyAccepted.Add(append);
            this.earlyDisplayAppends.Clear();
            this.displayHistoryBinding = false;
        }, acknowledge: () =>
        {
            foreach (var append in earlyAccepted) this.AcknowledgeDisplayAppend(append);
        }, reject: error =>
        {
            foreach (var append in this.earlyDisplayAppends) append.Rejected?.Invoke(error);
        });
        await this.DrainOwnerAsync().WaitAsync(this.cancellation.Token);
        await this.graphOwner!.BindDisplayHistorySnapshotAsync(subscription.Snapshot)
            .WaitAsync(this.cancellation.Token);
        if (this.displaySnapshotReset)
        {
            this.displayReady.TrySetResult();
            _ = this.ObserveDisplaySourceFailureAsync(subscription);
            return;
        }
        if (this.BeforeInitialDisplayRead is { } beforeRead)
            await beforeRead().WaitAsync(this.cancellation.Token);
        this.cancellation.Token.ThrowIfCancellationRequested();
        this.displayLoad = new(subscription, subscription.Snapshot.AgentSessionId,
            () => this.IsActive,
            async token =>
            {
                await this.WaitForOutputCapacityAsync(includeToolVersions: false).WaitAsync(token).ConfigureAwait(false);
                await this.graphOwner!.CapacityAvailable().WaitAsync(token).ConfigureAwait(false);
            },
            (batch, token) => this.graphOwner!.AdmitDisplayHistoryBatchAsync(batch, token),
            async token =>
            {
                // Yield to foreground interaction without making display EOF depend on runtime EOF.
                await Dispatcher.UIThread.InvokeAsync(
                    static () => { }, DispatcherPriority.Background, token);
            },
            progress =>
            {
                if (progress.Failure is not null) this.PublishDisplayProgress(progress);
            }, sourceLifetime: this.displaySubscriptionLifetime);
        _ = this.ObserveDisplayLoadAsync(this.displayLoad, this.displayLoad.HistoryHydrated,
            this.displayReady, this.displayHydrated);
        _ = this.ObserveDisplaySourceFailureAsync(subscription);
    }

    private async Task ObserveDisplaySourceFailureAsync(IAgentChatPresentationSubscription subscription)
    {
        var observationLifetime = subscription is AgentChatPresentationSource.Subscription local
            ? local.LifetimeToken : this.cancellation.Token;
        try
        {
            var error = await subscription.Failure.WaitAsync(observationLifetime).ConfigureAwait(false);
            this.displaySourceFailed = true;
            this.ReportDisplayFailure(error);
        }
        catch (OperationCanceledException) when (observationLifetime.IsCancellationRequested)
        {
            if (subscription.Failure.IsCompletedSuccessfully)
            {
                this.displaySourceFailed = true;
                this.ReportDisplayFailure(await subscription.Failure.ConfigureAwait(false));
            }
        }
    }

    private async Task ObserveDisplayLoadAsync(AgentDisplayHistoryLoad load, Task attempt,
        TaskCompletionSource ready, TaskCompletionSource hydrated)
    {
        try
        {
            await load.InitialDisplayReady.ConfigureAwait(false);
            ready.TrySetResult();
            await attempt.ConfigureAwait(false);
            await this.DrainHistoryAsync().WaitAsync(this.cancellation.Token).ConfigureAwait(false);
            if (!this.displaySourceFailed)
            {
                await this.DrainOwnerAsync().WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                hydrated.TrySetResult();
            }
        }
        catch (OperationCanceledException error)
        {
            if (this.displaySnapshotReset) return;
            ready.TrySetCanceled(error.CancellationToken);
            hydrated.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            this.ReportDisplayFailure(error);
        }
    }

    private void CaptureDisplayAppend(AgentChatPresentationSource.Append append)
        => this.CaptureDisplayAppend(append, replay: false);

    private void AcknowledgeDisplayAppend(AgentChatPresentationSource.Append append)
    {
        if (append.After is not null) this.displayAppliedCursor = append.After;
        append.Applied?.Invoke();
    }

    private void CaptureDisplayAppend(AgentChatPresentationSource.Append append, bool replay)
    {
        if (!this.IsActive) return;
        var rows = append.Rows.Select(row =>
        {
            var projection = AgentChatPresentationSource.Subscription.Project(row);
            return row with
            {
                Item = row.Item with { Contents = projection.Message.Contents.ToArray() },
                Projection = projection,
                Promotion = row.Promotion is { } ticket && this.runningCopies.TryGetValue(ticket.Owner, out var owner)
                    ? ticket with
                    {
                        Owner = owner,
                        PayloadReferences = System.Collections.Immutable.ImmutableArray.CreateRange(projection.ToolPayloads),
                    } : null,
            };
        }).ToArray();
        this.ReferencedDisplayAppendImmutableBodyBytes += rows.Sum(row =>
            row.Promotion?.Payloads.Sum(payload => payload?.ByteEstimate ?? 0) ?? 0);
        // The canonical source owns these immutable captures; this queue copies only their handles.
        var bytes = rows.Sum(row => VirtualChatHistoryProjection.EstimateCapturedMessageBytes(row.Item) +
            (long)(row.Promotion?.Payloads.Length ?? 0) * (IntPtr.Size + sizeof(long))) +
            System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(append.UnavailableRows));
        this.CapturedDisplayAppendByteEstimate += bytes;
        this.CapturedDisplayAppendRows += append.RowCount;
        this.CapturedUnavailableDisplayRows += append.UnavailableRows.Length;
        var deferred = false;
        var rejected = false;
        this.Enqueue(() =>
        {
            var captured = append with { Rows = rows };
            if ((!replay && this.displayHistoryBinding) || this.state?.VirtualOwner is null)
            {
                deferred = true;
                this.earlyDisplayAppends.Add(captured);
            }
            else rejected = !this.ApplyDisplayAppend(captured);
        }, bytes,
            Math.Max(1, append.RowCount), retiresOwner: rows.Any(row => row.Promotion is not null), prerequisite: append.Durability,
            acknowledge: () =>
            {
                if (!deferred && !rejected) this.AcknowledgeDisplayAppend(append);
            }, reject: append.Rejected);
    }

    internal long CapturedDisplayAppendByteEstimate { get; private set; }
    internal long ReferencedDisplayAppendImmutableBodyBytes { get; private set; }
    internal long CapturedDisplayAppendRows { get; private set; }

    private bool ApplyDisplayAppend(AgentChatPresentationSource.Append append)
    {
        if (append.Before is not null && append.Before != this.displayProjectedCursor)
            throw new ChatOutputFrontierGapException(append.Before, this.displayProjectedCursor,
                this.displayAppliedCursor, this.GenerationId);
        append = this.PrepareMaterializedPromotions(append);
        var change = append.NewIndex < 0 && append.Action == NotifyCollectionChangedAction.Add
            ? append with { NewIndex = this.displayLiveIndex } : append;
        if (this.state!.VirtualOwner!.ApplyDisplayHistoryMutation(change) is { } rejection)
        {
            append.Rejected?.Invoke(rejection);
            this.ReportDisplayFailure(rejection);
            return false;
        }
        if (append.After is not null) this.displayProjectedCursor = append.After;
        this.displayLiveIndex = this.state.VirtualOwner.Count;
        if (append.Action == NotifyCollectionChangedAction.Reset)
        {
            this.displaySnapshotReset = true;
            _ = this.CompleteDisplayResetAsync();
        }
        return true;
    }

    internal long MaterializedPromotionTransfers { get; private set; }

    private AgentChatPresentationSource.Append PrepareMaterializedPromotions(AgentChatPresentationSource.Append append)
    {
        if (this.localToolBodies is not { } local) return append;
        return append with
        {
            Rows = append.Rows.Select(row =>
            {
                if (row.Promotion is not { } promotion || promotion.Payloads.IsDefaultOrEmpty) return row;
                var projection = AgentChatPresentationSource.Subscription.Project(row);
                var references = projection.ToolPayloads.ToDictionary(payload => payload.ContentIndex);
                var contents = row.Item.Contents.ToArray();
                var transfers = System.Collections.Immutable.ImmutableArray.CreateBuilder<AgentToolBodyPromotionTransfer>();
                for (var index = 0; index < contents.Length; index++)
                {
                    if (!references.TryGetValue(index, out var reference) ||
                        local.ProvePromotion(promotion, index, reference) is not { } proof)
                        continue;
                    contents[index] = projection.Message.Contents[index];
                    AgentDisplayHistorySerialization.MarkLazyPayload(contents[index], reference);
                    var body = local.PromotionBody(proof);
                    AgentLiveToolBody.Bind(contents[index], reference, body.Content, body.Version);
                    transfers.Add(proof);
                    this.MaterializedPromotionTransfers++;
                }
                return row with
                {
                    Item = row.Item with { Contents = contents },
                    Projection = null,
                    Promotion = promotion with { Payloads = [], MaterializedTransfers = transfers.ToImmutable() },
                };
            }).ToArray(),
        };
    }

    private async Task CompleteDisplayResetAsync()
    {
        try
        {
            await this.DrainHistoryAsync().ConfigureAwait(false);
            this.displayHydrated.TrySetResult();
            this.PublishDisplayProgress(new(this.displayLiveIndex, this.displayLiveIndex, ReachedEof: true), complete: true);
            if (this.displayLoad is { } load) await load.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        catch (Exception error) { this.ReportDisplayFailure(error); }
    }

    private readonly ChatOutputLazyToolBody.LiveDisclosure? liveToolDisclosure;

    internal Task LoadToolBodyAsync(string target, AgentDisplayToolPayloadReference reference)
        => this.TrackToolBodyLoad(() => this.LoadToolBodyOwnedAsync(target, reference));

    internal Task FormatLiveToolBodyAsync(string target, ChatOutputLazyToolBody.LiveCapture capture)
        => this.TrackToolBodyLoad(() => this.FormatLiveToolBodyOwnedAsync(target, capture));

    private Task TrackToolBodyLoad(Func<Task> load)
    {
        lock (this.gate)
        {
            var task = load();
            this.toolBodyLoads.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (this.gate) this.toolBodyLoads.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    internal void ObserveToolFormatting(ChatOutputHtmlRenderer.ToolFormattingObserver? observe)
        => (this.liveToolDisclosure ?? throw new InvalidOperationException("Requires native live disclosure."))
            .FormattingObserver = observe;

    internal async Task DrainLocalPresentationAsync()
    {
        Task[] loads;
        lock (this.gate) loads = this.toolBodyLoads.ToArray();
        await Task.WhenAll(loads).ConfigureAwait(false);
        await this.DrainHistoryAsync().ConfigureAwait(false);
    }

    private async Task LoadToolBodyOwnedAsync(string target, AgentDisplayToolPayloadReference reference)
    {
        try
        {
            using var bodyReference = reference.OriginId is null ? null :
                (this.toolBodyOwner ?? throw new InvalidOperationException("The output has no granted tool-body owner."))
                    .RetainReference(reference);
            await this.LoadToolBodyCoreAsync(target, reference).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            var failure = new ChatOutputToolContentPatch(target, target, reference.Revision, "", "", null)
            {
                ExpectedDisplayPayload = JsonSerializer.Serialize(reference),
                DisplayFailureHtml = ChatOutputLazyToolBody.Placeholder(reference, target, error.GetType().Name),
            };
            await this.PublishToolBodyPatchAsync(failure).ConfigureAwait(false);
        }
    }

    private async Task LoadToolBodyCoreAsync(string target, AgentDisplayToolPayloadReference reference)
    {
        var task = this.toolPayloads.GetOrAdd(reference, key => new(() => Task.Run(async () =>
        {
            if (key.OriginId is not null)
                return await (this.toolBodyOwner ??
                    throw new InvalidOperationException("The output has no granted tool-body owner."))
                    .ReadAsync(key, this.cancellation.Token).ConfigureAwait(false);
            var subscription = this.displaySubscription ??
                throw new InvalidOperationException("The output has no bounded tool payload source.");
            return await subscription.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = subscription.Snapshot.AgentSessionId,
                Payload = key,
            }, this.cancellation.Token).ConfigureAwait(false);
        }, this.cancellation.Token)));
        AIContent content;
        try { content = await task.Value.ConfigureAwait(false); }
        catch
        {
            this.toolPayloads.TryRemove(new KeyValuePair<AgentDisplayToolPayloadReference, Lazy<Task<AIContent>>>(reference, task));
            throw;
        }
        await this.FormatToolBodyAsync(target, reference, content).ConfigureAwait(false);
    }

    private async Task FormatLiveToolBodyOwnedAsync(string target, ChatOutputLazyToolBody.LiveCapture capture)
    {
        try
        {
            if (!this.IsActive || this.liveToolDisclosure is not { } disclosure) return;
            var expected = JsonSerializer.Serialize(capture);
            if (disclosure.Find(target, capture) is { } content)
            {
                await this.FormatToolBodyAsync(target, capture.Reference, content, expected).ConfigureAwait(false);
            }
            else
            {
                // Retired replies are ignored by the exact DOM marker check. If the marker is
                // still mounted, settle its request without switching to historical hydration.
                await this.PublishToolBodyPatchAsync(new(target, target, capture.Reference.Revision, "", "", null)
                {
                    ExpectedDisplayPayload = expected,
                    DisplayFailureHtml = ChatOutputLazyToolBody.LiveUnavailable(target, expected),
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        catch (Exception error) { this.ReportDisplayFailure(error); }
    }

    private async Task FormatToolBodyAsync(string target, AgentDisplayToolPayloadReference reference, AIContent content,
        string? expectedLiveCapture = null)
    {
        var patch = await Task.Run(() =>
        {
            if (this.liveToolDisclosure?.FormattingObserver is { } observe)
                ChatOutputHtmlRenderer.DisclosureFormattingObserver.Value = observe;
            return content switch
            {
                FunctionCallContent call when target.EndsWith("-call", StringComparison.Ordinal) =>
                    ChatOutputHtmlRenderer.PrepareToolCallPatch(target[..^5], reference.Revision, call),
                FunctionResultContent result when target.EndsWith("-result", StringComparison.Ordinal) =>
                    ChatOutputHtmlRenderer.PrepareToolResultPatch(target[..^7], reference.Revision, result),
                FunctionResultContent result => ChatOutputHtmlRenderer.PrepareStandaloneResultPatch(target, reference.Revision, result),
                _ => throw new InvalidDataException("Tool payload type does not match its disclosure."),
            };
        }, this.cancellation.Token).ConfigureAwait(false);
        patch = patch with { ExpectedDisplayPayload = expectedLiveCapture ?? JsonSerializer.Serialize(reference) };
        await this.PublishToolBodyPatchAsync(patch).ConfigureAwait(false);
    }

    private async Task PublishToolBodyPatchAsync(ChatOutputToolContentPatch patch)
    {
        var received = NewCompletion();
        this.Enqueue(() => new PreparedSink(this, this.sink, null).PatchToolContent(patch),
            acknowledge: () => received.TrySetResult(), reject: error => received.TrySetException(error),
            bodyRead: true);
        await received.Task.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
    }
}
