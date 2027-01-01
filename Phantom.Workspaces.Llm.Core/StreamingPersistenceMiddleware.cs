using AgentSchema;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// An <see cref="IChatClient"/> middleware that incrementally persists streaming response messages
/// as soon as they stabilise (i.e. as soon as the next message starts arriving), instead of waiting
/// for the entire LLM sub-call to complete. This means a process crash mid-stream loses at most the
/// currently-streaming message, not the entire in-flight response.
/// <para>
/// The middleware is the sole writer for response messages. The corresponding
/// <see cref="IncrementalPersistenceChatHistoryProvider.StoreChatHistoryAsync"/> is a no-op, so
/// there is no double-writing or deduplication bookkeeping required.
/// </para>
/// </summary>
internal sealed class StreamingPersistenceMiddleware : IChatClient
{
    private readonly IChatClient inner;
    private readonly IncrementalPersistenceChatHistoryProvider provider;
    private readonly IAgentPersistenceStore store;
    private AgentSession? currentSession;
    private string? currentAssistantRunId;
    private AgentDocumentOrigin? documentOrigin;
    private long acceptedUpdates;
    private long inputContents;
    private long coalescedUpdates;
    private long coalescedContents;
    private long messageMaterializations;

    internal long AcceptedUpdates => Interlocked.Read(ref this.acceptedUpdates);
    internal long InputContents => Interlocked.Read(ref this.inputContents);
    internal long CoalescedUpdates => Interlocked.Read(ref this.coalescedUpdates);
    internal long CoalescedContents => Interlocked.Read(ref this.coalescedContents);
    internal long MessageMaterializations => Interlocked.Read(ref this.messageMaterializations);

    internal event Action<ChatMessage>? MessagePersisted;
    internal const string SecondaryCleanupExceptionDataKey = "StreamingPersistenceMiddleware.SecondaryCleanupException";

    public StreamingPersistenceMiddleware(
        IChatClient inner,
        IncrementalPersistenceChatHistoryProvider provider,
        IAgentPersistenceStore store)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// Sets the current <see cref="AgentSession"/> so that store writes can include the correct
    /// session metadata. Must be called before each streaming invocation (wired via
    /// <see cref="AgentFrameworkChatHistoryProvider.InvocationStarting"/>).
    /// </summary>
    public void SetCurrentSession(AgentSession session)
    {
        this.currentSession = session;
    }

    internal void SetAssistantRunId(string runId, AgentDocumentOrigin? origin = null)
    {
        this.currentAssistantRunId = runId;
        this.documentOrigin = origin;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Retain only the active message's updates. The SDK still owns final content/metadata
        // coalescing, but only when that message stabilizes, never over the growing response prefix.
        // #1327: Enumeration, coalescing and durable writes stay off the UI context, with exactly
        // one provider pull per consumer pull and persistence completed before its triggering yield.
        var pending = new PersistenceMessage();
        var assistantRunId = this.currentAssistantRunId ?? Guid.NewGuid().ToString("n");
        var origin = this.documentOrigin;
        AgentSession? session = null;
        var sessionCaptured = false;
        Exception? primaryFailure = null;
        var completed = false;

        var enumerator = this.inner
            .GetStreamingResponseAsync(messages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        async Task<T> ObservePrimaryAsync<T>(Task<T> operation)
        {
            try { return await operation.ConfigureAwait(false); }
            catch (Exception error)
            {
                primaryFailure = error;
                throw;
            }
        }

        try
        {
            while (true)
            {
                var step = await ObservePrimaryAsync(Task.Run(
                    async () =>
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            return (HasUpdate: false, Update: (ChatResponseUpdate?)null);
                        }

                        var update = enumerator.Current;
                        // InvocationStarting can supply the session during the first provider pull.
                        if (!sessionCaptured)
                        {
                            session = this.currentSession;
                            sessionCaptured = true;
                        }
                        if (pending.StartsNewMessage(update))
                        {
                            await this.PersistPendingAsync(pending, session, assistantRunId, origin).ConfigureAwait(false);
                            pending = new PersistenceMessage();
                        }

                        pending.Append(update);
                        Interlocked.Increment(ref this.acceptedUpdates);
                        Interlocked.Add(ref this.inputContents, update.Contents.Count);
                        if (update.FinishReason is not null)
                            await this.PersistPendingAsync(pending, session, assistantRunId, origin).ConfigureAwait(false);

                        return (HasUpdate: true, Update: (ChatResponseUpdate?)update);
                    },
                    cancellationToken)).ConfigureAwait(false);

                if (!step.HasUpdate)
                {
                    break;
                }

                yield return step.Update!;
            }

            // A provider may end normally without a terminal FinishReason. Its final message is
            // stable once enumeration ends and must be durable along with its matching tool call.
            await ObservePrimaryAsync(Task.Run(async () =>
            {
                await this.PersistPendingAsync(pending, session, assistantRunId, origin).ConfigureAwait(false);
                return true;
            }, cancellationToken)).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            Exception? flushFailure = null;
            if (!completed && pending.NeedsWrite)
            {
                try
                {
                    await Task.Run(async () => await this.PersistPendingAsync(pending, session,
                        assistantRunId, origin, tailOnly: true).ConfigureAwait(false)).ConfigureAwait(false);
                }
                catch (Exception error) { flushFailure = error; }
            }

            Exception? disposalFailure = null;
            try { await enumerator.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { disposalFailure = error; }

            var cleanupFailure = flushFailure is not null && disposalFailure is not null
                ? new AggregateException("Streaming persistence cleanup failed.", flushFailure, disposalFailure)
                : flushFailure ?? disposalFailure;
            if (cleanupFailure is not null)
            {
                if (primaryFailure is not null)
                    primaryFailure.Data[SecondaryCleanupExceptionDataKey] = cleanupFailure;
                else
                    ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => this.inner.GetResponseAsync(messages, options, cancellationToken);

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(StreamingPersistenceMiddleware))
        {
            return this;
        }

        return this.inner.GetService(serviceType, serviceKey);
    }

    /// <inheritdoc />
    public void Dispose() => this.inner.Dispose();

    internal const string AssistantRunIdProperty = "phantomAssistantRunId";

    private async ValueTask PersistPendingAsync(PersistenceMessage pending, AgentSession? session,
        string assistantRunId, AgentDocumentOrigin? origin, bool tailOnly = false)
    {
        if (!pending.NeedsWrite)
            return;

        // A store or observer can fail after committing. Never retry an attempted write.
        pending.WriteAttempted = true;
        // A reopened message can already have a durable prefix. Cleanup only appends its
        // unwritten suffix; normal completion retains the existing SDK coalescing cadence.
        var updates = tailOnly && pending.PersistedCount != 0
            ? pending.Updates.GetRange(pending.PersistedCount, pending.Updates.Count - pending.PersistedCount)
            : pending.Updates;
        if (tailOnly && !updates.Any(static update => update.Contents.Count != 0))
            return;
        Interlocked.Add(ref this.coalescedUpdates, updates.Count);
        Interlocked.Add(ref this.coalescedContents, ReferenceEquals(updates, pending.Updates)
            ? pending.ContentCount : updates.Sum(static update => (long)update.Contents.Count));
        var response = updates.ToChatResponse();
        var message = response.Messages.Single();
        if (!ReferenceEquals(updates, pending.Updates))
            pending.ApplyIdentity(message);
        Interlocked.Increment(ref this.messageMaterializations);
        await this.PersistMessageAsync(message, session, assistantRunId, origin).ConfigureAwait(false);
        pending.PersistedCount = pending.Updates.Count;
        pending.Persisted = true;
        pending.WriteAttempted = false;
    }

    private sealed class PersistenceMessage
    {
        private string? authorName;
        private string? messageId;
        private ChatRole role = ChatRole.Assistant;

        internal List<ChatResponseUpdate> Updates { get; } = [];
        internal long ContentCount { get; private set; }
        internal bool Persisted { get; set; }
        internal int PersistedCount { get; set; }
        internal bool WriteAttempted { get; set; }
        internal bool NeedsWrite => this.Updates.Count > 0 && !this.Persisted && !this.WriteAttempted;

        internal void ApplyIdentity(ChatMessage message)
        {
            message.Role = this.role;
            message.MessageId = this.messageId;
            message.AuthorName = this.authorName;
        }

        // Match Microsoft.Extensions.AI.Abstractions 10.9.0 ToChatResponse. AuthorName's
        // setter normalizes blanks to null; MessageId accepts whitespace but ignores empty
        // IDs during aggregation. A late first author or ID doesn't start a new message.
        internal bool StartsNewMessage(ChatResponseUpdate update)
            => this.Updates.Count != 0 &&
                ((update.AuthorName is { Length: > 0 } author && this.authorName is { Length: > 0 } &&
                    author != this.authorName) ||
                 (update.MessageId is { Length: > 0 } id && this.messageId is { Length: > 0 } &&
                    id != this.messageId) ||
                 (update.Role is { } nextRole && nextRole != this.role));

        internal void Append(ChatResponseUpdate update)
        {
            this.Updates.Add(update);
            this.ContentCount += update.Contents.Count;
            if (update.AuthorName is not null) this.authorName = update.AuthorName;
            if (update.MessageId is { Length: > 0 }) this.messageId = update.MessageId;
            if (update.Role is { } nextRole) this.role = nextRole;
            // Legacy persistence (not SDK grouping): consecutive finish markers on this
            // message don't rewrite it, even with payload. Any nonterminal update reopens
            // it, so the next flush must include the whole message, not just the new tail.
            if (update.FinishReason is null) this.Persisted = false;
        }
    }

    private async ValueTask PersistMessageAsync(ChatMessage message, AgentSession? session,
        string assistantRunId, AgentDocumentOrigin? origin)
    {
        if (session is null)
        {
            return;
        }

        if (message.CreatedAt is null)
        {
            message.CreatedAt = DateTimeOffset.UtcNow;
        }

        message.AdditionalProperties ??= [];
        message.AdditionalProperties[AssistantRunIdProperty] = assistantRunId;
        if (origin is not null)
            message.AdditionalProperties[AgentDocumentOrigin.PropertyName] = origin;
        var agent = this.provider.BuildPersistedAgent(session);
        await this.store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = agent,
                NewMessages = [message],
            },
            CancellationToken.None).ConfigureAwait(false);
        this.MessagePersisted?.Invoke(message);
    }
}
