using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

internal sealed class FaultCapture1792 : ILogger<Phantom.Workspaces.Services.AgentSessions.AgentSessionTransportListener>, IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<object, int> identities = new(ReferenceEqualityComparer.Instance);
    private readonly string? path = Environment.GetEnvironmentVariable("PHANTOM_1792_CAPTURE") is { Length: > 0 } directory
        ? Path.Combine(directory, $"{Guid.NewGuid():N}.jsonl") : null;
    private long sequence;
    private readonly Guid captureId = Guid.NewGuid();
    internal ConcurrentQueue<RemoteSessionFaultRecord> Faults { get; } = new();
    internal ConcurrentQueue<RemoteSessionApplicationReceipt> Applications { get; } = new();
    internal List<string> Records { get; } = [];
    internal List<(string? Text, byte[]? Expected)> TextSentinels { get; } = [];
    internal Exception? LastLoggedError { get; private set; }
    internal string? LastLoggedText { get; private set; }
    private byte[]? lastLoggedExpected;

    private int? Identity(object? value)
    {
        if (value is null) return null;
        if (!this.identities.TryGetValue(value, out var id))
            this.identities.Add(value, id = this.identities.Count + 1);
        return id;
    }

    internal void Record(string boundary, object? owner = null, Exception? error = null,
        JsonElement? raw = null, string? context = null, Task? receipt = null)
    {
        lock (this.gate)
        {
            var text = error?.ToString();
            var expected = text is null ? null : System.Text.Encoding.UTF8.GetBytes(text);
            this.TextSentinels.Add((text, expected));
            var line = JsonSerializer.Serialize(new
            {
                CaptureId = this.captureId, Sequence = ++this.sequence, UTC = DateTime.UtcNow, Boundary = boundary,
                Owner = this.Identity(owner), Error = this.Identity(error), FullError = text,
                ExpectedFullError = expected is null ? null : System.Text.Encoding.UTF8.GetString(expected),
                InnerError = this.Identity(error?.InnerException),
                ErrorGraph = error is null ? null : this.ExceptionGraph(error),
                Raw = raw?.GetRawText(), Context = context,
                Receipt = this.Identity(receipt), ReceiptStatus = receipt?.Status.ToString(),
            });
            this.Records.Add(line);
            if (this.path is not null) File.AppendAllText(this.path, line + Environment.NewLine);
        }
    }

    private object ExceptionGraph(Exception error) => new
    {
        Identity = this.Identity(error), FullError = error.ToString(),
        Inners = (error is AggregateException aggregate ? aggregate.InnerExceptions
            : error.InnerException is { } inner ? new[] { inner } : Enumerable.Empty<Exception>())
            .Select(this.ExceptionGraph).ToArray(),
    };

    internal void AssertImmutableTexts()
    {
        foreach (var (text, expected) in this.TextSentinels)
            Assert.Equal(expected, text is null ? null : System.Text.Encoding.UTF8.GetBytes(text));
        Assert.Equal(this.lastLoggedExpected, this.LastLoggedText is null ? null
            : System.Text.Encoding.UTF8.GetBytes(this.LastLoggedText));
    }

    internal void Drain()
    {
        lock (this.gate)
        {
            while (this.Applications.TryDequeue(out var application))
                this.Record("chat-application/assignment", application.DispatchIdentity, receipt: application.Receipt);
            while (this.Faults.TryDequeue(out var record))
            {
                var frame = record.Frame;
                var context = JsonSerializer.Serialize(new
                {
                    Request = record.Request ?? frame?.Request,
                    Channel = this.Identity(record.Channel ?? frame?.Channel),
                    record.Epoch, record.SessionId, record.OwnershipGeneration,
                    record.AttachmentToken, record.AttachmentGeneration,
                    PrecedingCursor = frame?.PrecedingCursor, PrecedingEpoch = frame?.PrecedingEpoch,
                    DecodedFrame = frame?.Frame,
                    OpenReceipt = this.Identity(frame?.OpenReceipt),
                    PublicationReceipt = this.Identity(record.PublicationReceipt),
                    PublicationStatus = record.PublicationReceipt?.Status.ToString(),
                    CapturedReceiptStatus = record.ReceiptStatus?.ToString(),
                    DispatchIdentity = this.Identity(record.DispatchIdentity),
                    record.CancellationRequested, CanBeCanceled = record.Cancellation.CanBeCanceled,
                    CancellationIdentity = record.Cancellation.GetHashCode(),
                }, AgentSessionProtocolCodec.Options);
                this.Record(record.Boundary, record.Owner, record.Error, record.Raw ?? frame?.Raw,
                    context, record.Receipt);
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        this.LastLoggedError = exception;
        var text = exception?.ToString();
        this.LastLoggedText = text;
        this.lastLoggedExpected = text is null ? null : System.Text.Encoding.UTF8.GetBytes(text);
        this.Record("listener-logger", error: exception, context: formatter(state, exception));
    }

    public void Dispose()
    {
        this.Drain();
        this.Faults.Clear();
        this.Applications.Clear();
        this.identities.Clear();
        this.TextSentinels.Clear();
        this.LastLoggedError = null;
        this.LastLoggedText = null;
        this.lastLoggedExpected = null;
    }

    internal sealed class Channel(IMessageChannel inner, FaultCapture1792 capture, string context) : IMessageChannel
    {
        public ChannelReader ReaderCore { get; } = new(inner.Reader, capture, context);
        public System.Threading.Channels.ChannelReader<JsonElement> Reader => this.ReaderCore;
        public System.Threading.Channels.ChannelWriter<JsonElement> Writer => inner.Writer;
        public async ValueTask DisposeAsync()
        {
            capture.Drain();
            capture.Record("client-channel/pre-dispose", this, context: context, receipt: inner.Reader.Completion);
            try { await inner.DisposeAsync(); }
            catch (Exception error) { capture.Record("client-channel/dispose-fault", this, error, context: context); throw; }
            finally { capture.Drain(); }
        }
    }

    internal sealed class ChannelReader(
        System.Threading.Channels.ChannelReader<JsonElement> inner, FaultCapture1792 capture, string context)
        : System.Threading.Channels.ChannelReader<JsonElement>
    {
        public override Task Completion => inner.Completion;
        public override bool TryRead(out JsonElement item)
        {
            if (!inner.TryRead(out item)) return false;
            capture.Record("client-read/before-admission", this, raw: item, context: context);
            return true;
        }
        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            try { return await inner.WaitToReadAsync(cancellationToken); }
            catch (Exception error)
            {
                capture.Record("client-read/fault", this, error, context: context, receipt: inner.Completion);
                throw;
            }
        }
    }
}
