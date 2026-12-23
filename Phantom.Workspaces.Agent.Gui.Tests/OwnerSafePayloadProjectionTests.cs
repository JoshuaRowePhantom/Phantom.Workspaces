using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class OwnerSafePayloadProjectionTests
{
    [AvaloniaTheory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedOpaquePayload_CaptureAndByteAccounting_DoNotSerializeOnOwner(bool running)
    {
        PayloadConverter.Threads.Clear();
        var source = new ObservableCollection<AgentChatHistoryItem>
        {
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("baseline")] },
        };
        var run = new AgentChatRunningItem();
        var sink = new RecordingChatOutputHtmlSink();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source,
            running ? new ObservableCollection<AgentChatRunningItem> { run } : [],
            () => false, sink, beforeDispatchHistoryChunk: () =>
            {
                entered.TrySetResult();
                release.Wait();
            });
        var owner = Environment.CurrentManagedThreadId;
        try
        {
            await entered.Task;
            var value = new Payload { Values = ["owned-before"], RawRepresentation = ["raw-before"] };
            (running ? run.Items : source).Add(new()
            {
                Role = ChatRole.Tool, Contents = [new FunctionResultContent("opaque-call", value)],
            });
            Assert.Empty(PayloadConverter.Threads);
            value.Values[0] = "mutated-after";
            value.RawRepresentation[0] = "raw-after";
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var html = string.Concat(sink.Commands.Select(command => command.Content));
        Assert.Contains("owned-before", html);
        Assert.Contains("raw-before", html);
        Assert.DoesNotContain("mutated-after", html);
        Assert.DoesNotContain("raw-after", html);
        Assert.NotEmpty(PayloadConverter.Threads);
        Assert.All(PayloadConverter.Threads, thread => Assert.NotEqual(owner, thread));
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task UnserializableOpaqueLeaf_IsDiagnosedOnWorkerWithoutLosingSurroundingMessages()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>
        {
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("before-message")] },
            new()
            {
                Role = ChatRole.Tool, Contents =
                [
                    new FunctionResultContent("failed-leaf", new Unserializable { Callback = static () => { } }),
                ],
            },
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("after-message")] },
        };
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(3, model.HistorySlots.Count);
        var html = string.Concat(sink.Commands.Select(command => command.Content));
        Assert.Contains("History payload capture failed", html);
        Assert.Contains("NotSupportedException", html);
        Assert.Contains("before-message", html);
        Assert.Contains("after-message", html);
    }

    [JsonConverter(typeof(PayloadConverter))]
    public sealed class Payload
    {
        public List<string> Values { get; set; } = [];
        public List<string> RawRepresentation { get; set; } = [];
    }

    public sealed class PayloadConverter : JsonConverter<Payload>
    {
        internal static readonly ConcurrentQueue<int> Threads = new();
        public override Payload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, Payload value, JsonSerializerOptions options)
        {
            Threads.Enqueue(Environment.CurrentManagedThreadId);
            writer.WriteStartObject();
            writer.WriteString("value", value.Values[0]);
            writer.WriteString("raw", value.RawRepresentation[0]);
            writer.WriteEndObject();
        }
    }

    public sealed class Unserializable
    {
        public Action? Callback { get; set; }
    }
}
