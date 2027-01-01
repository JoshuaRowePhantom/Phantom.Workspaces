using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class RemoteAgentChatTests
{
    [Theory]
    [InlineData("unknown-owner")]
    [InlineData("unknown-message")]
    [InlineData("future-revision")]
    [InlineData("different-contents")]
    [InlineData("different-last")]
    [InlineData("payload-count")]
    public async Task StreamingCompleted_InvalidPromotionPreservesAllOwnersAndHistory(string kind)
    {
        var transport = new TestTransport();
        var client = new RemoteAgentSessionClient(transport);
        var scheduler = new ManuallyReversedTaskScheduler();
        var attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = client, OpenRequest = AgentSessionProtocolCodecTests.Open(), ForegroundScheduler = scheduler,
        });
        await transport.SendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await scheduler.Queued;
        scheduler.RunNewest();
        var chat = await attaching;
        var starting = StartCompletionRunAsync(transport, chat);
        await scheduler.Queued;
        scheduler.RunNewest();
        await scheduler.Queued;
        scheduler.RunNewest();
        var owner = await starting;
        var before = chat.History.ToArray();
        var changes = 0;
        ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, _) => changes++;
        ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) => changes++;
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) =>
        {
            if (frame.Sequence == 4) admitted.TrySetResult();
        };
        var token = owner.OwnedItems.CaptureTokens()[0];
        if (kind == "unknown-message") token = token with { Message = new(token.Message.Value + 1) };
        if (kind == "different-contents")
            token = token with { Contents = [new(2)], LastContent = 2 };
        if (kind == "different-last") token = token with { LastContent = token.LastContent + 1 };
        var row = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = kind == "payload-count" ? [new TextContent("one"), new TextContent("two")] : [new TextContent("one")],
        };
        var json = JsonSerializer.SerializeToElement(row, AIJsonUtilities.DefaultOptions);
        await transport.SendAsync(Frame(4, new StreamingCompletedEvent
        {
            RunId = "completion", Item = json, Items = [json],
            Promotions = [new(kind == "unknown-owner" ? "foreign" : "completion",
                kind == "future-revision" ? owner.OwnedItems.Revision + 1 : owner.OwnedItems.Revision, token)],
        }));
        await admitted.Task;
        await scheduler.Queued;
        scheduler.RunNewest();
        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => chat.DisposeAsync().AsTask());
        Assert.Equal(kind == "unknown-owner" ? "A promotion referenced an unknown source owner." :
            "A promotion requires its authoritative source occurrence.", error.Message);
        Assert.Equal(0, changes);
        Assert.Equal(before, chat.History.ToArray());
        Assert.Same(owner, Assert.Single(chat.RunningItems));
    }

    [Theory]
    [InlineData("negative-revision")]
    [InlineData("zero-message")]
    [InlineData("zero-content")]
    [InlineData("duplicate-content")]
    [InlineData("past-last")]
    [InlineData("null-tokens")]
    [InlineData("unaligned-rows")]
    public void StreamingCompleted_MalformedPromotionRejectsAtProtocolIngress(string kind)
    {
        var tokens = new RunningMessageTokens(new(1), [new(1)], 1);
        if (kind == "zero-message") tokens = tokens with { Message = new(0) };
        if (kind == "zero-content") tokens = tokens with { Contents = [new(0)] };
        if (kind == "duplicate-content") tokens = tokens with { Contents = [new(1), new(1)] };
        if (kind == "past-last") tokens = tokens with { LastContent = 0 };
        if (kind == "null-tokens") tokens = null!;
        var json = JsonSerializer.SerializeToElement(new AgentChatHistoryItem());
        var promotion = new RemoteHistoryPromotion("owner", kind == "negative-revision" ? -1 : 0, tokens);
        Assert.Throws<RemoteAgentProtocolException>(() => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            AgentSessionProtocolCodecTests.Epoch(), 2, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "owner", Item = json, Items = [json],
                Promotions = kind == "unaligned-rows" ? [] : [promotion],
            })));
    }

    [Fact]
    public async Task StreamingCompleted_PromotionTicketsResolveEachOwnerBeforeAnyRetirement()
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("identical")] };
            var json = JsonSerializer.SerializeToElement(row, AIJsonUtilities.DefaultOptions);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) =>
            {
                if (chat.RunningItems.Count == 2) started.TrySetResult();
            };
            await transport.SendAsync(Frame(2, new StreamingStartedEvent
            {
                RunId = "first-owner", Item = json, Revision = 3,
                Tokens = [new(new(7), [new(11)], 11)],
            }));
            await transport.SendAsync(Frame(3, new StreamingStartedEvent
            {
                RunId = "second-owner", Item = json, Revision = 5,
                Tokens = [new(new(7), [new(11)], 11)],
            }));
            await started.Task;
            var first = chat.RunningItems[0];
            var second = chat.RunningItems[1];
            AgentChatHistoryPromotionEventArgs? promotion = null;
            ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, change) =>
            {
                promotion = Assert.IsType<AgentChatHistoryPromotionEventArgs>(change);
                Assert.Contains(first, chat.RunningItems);
                Assert.Contains(second, chat.RunningItems);
            };
            var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, change) =>
            {
                if (change.Action != NotifyCollectionChangedAction.Remove) return;
                Assert.NotNull(promotion);
                retired.TrySetResult();
            };
            await transport.SendAsync(Frame(4, new StreamingCompletedEvent
            {
                RunId = "first-owner", Item = json, Items = [json, json, json],
                Promotions =
                [
                    new("second-owner", 5, new(new(7), [new(11)], 11)),
                    null,
                    new("first-owner", 3, new(new(7), [new(11)], 11)),
                ],
            }));
            await retired.Task;
            Assert.Same(second, promotion!.Promotions[0]!.Owner);
            Assert.Null(promotion.Promotions[1]);
            Assert.Same(first, promotion.Promotions[2]!.Owner);
            Assert.Same(second, Assert.Single(chat.RunningItems));
        }
    }

    [Fact]
    public async Task HistoryAppended_PrefixPromotionCarriesTokensWhileRunContinues()
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("prefix")] };
            var json = JsonSerializer.SerializeToElement(row, AIJsonUtilities.DefaultOptions);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) => started.TrySetResult();
            await transport.SendAsync(Frame(2, new StreamingStartedEvent
            {
                RunId = "owner", Item = json, Revision = 8, Tokens = [new(new(19), [new(23)], 23)],
            }));
            await started.Task;
            var owner = Assert.Single(chat.RunningItems);
            var admitted = new TaskCompletionSource<AgentChatHistoryPromotionEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, change) =>
                admitted.TrySetResult(Assert.IsType<AgentChatHistoryPromotionEventArgs>(change));
            await transport.SendAsync(Frame(3, new HistoryAppendedEvent
            {
                Item = json, Promotion = new("owner", 8, new(new(19), [new(23)], 23)),
            }));
            var promotion = Assert.Single((await admitted.Task).Promotions)!;
            Assert.Same(owner, promotion.Owner);
            Assert.Equal(new MessageOccurrence(19), promotion.Tokens.Message);
            Assert.Equal([new ContentOccurrence(23)], promotion.Tokens.Contents);
            Assert.Same(owner, Assert.Single(chat.RunningItems));
        }
    }

    [Theory]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("null", false)]
    [InlineData("null", true)]
    [InlineData("absent", false)]
    [InlineData("absent", true)]
    [InlineData("nonempty", false)]
    [InlineData("nonempty", true)]
    public async Task StreamingCompleted_ExplicitListOrLegacyFallback_PreservesOrderedOccurrences(
        string listKind, bool diagnostic)
        => await AssertCompletionAsync(listKind, diagnostic ? "diag" : "assistant");

    [Theory]
    [InlineData("empty")]
    [InlineData("nonempty")]
    [InlineData("null")]
    [InlineData("absent")]
    public async Task StreamingCompleted_AuthoritativeItems_ExcludesLegacyFallbackWithoutFilteringDiagnostics(
        string listKind)
        => await AssertCompletionAsync(listKind, AgentChatHistoryItem.DiagnosticChatRole.Value);

    [Theory]
    [InlineData("""{"run-id":"complete","item":null}""", false)]
    [InlineData("""{"run-id":"complete","item":42}""", true)]
    [InlineData("""{"run-id":"complete","item":{},"items":[null]}""", false)]
    [InlineData("""{"run-id":"complete","item":{},"items":[42]}""", true)]
    [InlineData("""{"run-id":"complete","items":[]}""", true)]
    public void StreamingCompleted_InvalidSelectedPayload_Rejects(string payload, bool jsonError)
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            AgentSessionProtocolCodecTests.Epoch(), 2, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "complete",
                Item = JsonSerializer.SerializeToElement(new { }),
            });
        using var document = JsonDocument.Parse(payload);
        if (jsonError)
            Assert.Throws<JsonException>(
                () => RemoteAgentChat.PrepareFrame(frame with { Payload = document.RootElement }));
        else
            Assert.Equal("A AgentChatHistoryItem payload was null.",
                Assert.Throws<RemoteAgentProtocolException>(
                    () => RemoteAgentChat.PrepareFrame(frame with { Payload = document.RootElement })).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    public void StreamingCompleted_BlankRunId_RejectsBeforeHistoryPreparation(string runId)
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            AgentSessionProtocolCodecTests.Epoch(), 2, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "complete",
                Item = JsonSerializer.SerializeToElement(new { }),
            });
        using var document = JsonDocument.Parse(
            $$"""{"run-id":{{JsonSerializer.Serialize(runId)}},"item":{},"items":[]}""");
        var error = Assert.Throws<ArgumentException>(
            () => RemoteAgentChat.PrepareFrame(frame with { Payload = document.RootElement }));
        Assert.Equal("RunId", error.ParamName);
    }

    [Theory]
    [InlineData("""{"run-id":"completion","item":null}""", false)]
    [InlineData("""{"run-id":"completion","item":42}""", true)]
    [InlineData("""{"run-id":"completion","item":null,"items":null}""", false)]
    [InlineData("""{"run-id":"completion","item":42,"items":null}""", true)]
    [InlineData("""{"run-id":"completion","item":{},"items":[null]}""", false)]
    [InlineData("""{"run-id":"completion","item":{},"items":[42]}""", true)]
    [InlineData("""{"run-id":"completion","item":{},"items":[{"role":"assistant","contents":[]},null]}""", false)]
    [InlineData("""{"run-id":"completion","item":{},"items":[{"role":"assistant","contents":[]},42]}""", true)]
    public async Task StreamingCompleted_InvalidSelectedPayload_ReceivePathPreservesState(
        string payload, bool jsonError)
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var running = await StartCompletionRunAsync(transport, chat);
            var prior = chat.History.ToArray();
            var runningItems = running.Items.ToArray();
            var completed = new List<AgentChatHistoryItem>();
            chat.TurnCompleted += (_, item) => completed.Add(item);
            var pending = chat.InterruptAsync(CancellationToken.None);
            _ = await transport.Outgoing.ReadAsync();
            await transport.SendAsync(CompletionWire(payload));
            if (jsonError)
                await Assert.ThrowsAsync<JsonException>(() => pending);
            else
                Assert.Equal("A AgentChatHistoryItem payload was null.",
                    (await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => pending)).Message);
            Assert.True(transport.ChannelDisposed);
            Assert.Equal(prior, chat.History.ToArray());
            Assert.Same(running, Assert.Single(chat.RunningItems));
            Assert.Equal(runningItems, running.Items.ToArray());
            Assert.Empty(completed);
        }
    }

    [Theory]
    [InlineData("""{"run-id":"","item":{},"items":[]}""", "RunId")]
    [InlineData("""{"run-id":" \t","item":{},"items":[]}""", "RunId")]
    [InlineData("""{"item":{},"items":[]}""", "run-id")]
    [InlineData("""{"run-id":"completion","items":[]}""", "item")]
    [InlineData("""{"run-id":"completion","item":{},"items":[],"extra":true}""", "extra")]
    [InlineData("""{"run-id":"completion","item":{},"items":[]}""", "envelope-extra")]
    public async Task StreamingCompleted_InvalidWire_RejectsAtClientIngress(string payload, string member)
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var running = await StartCompletionRunAsync(transport, chat);
            var prior = chat.History.ToArray();
            var items = running.Items.ToArray();
            var completed = new List<AgentChatHistoryItem>();
            chat.TurnCompleted += (_, item) => completed.Add(item);
            var pending = chat.InterruptAsync(CancellationToken.None);
            _ = await transport.Outgoing.ReadAsync();
            var wire = CompletionWire(payload);
            if (member == "envelope-extra")
            {
                var envelope = System.Text.Json.Nodes.JsonNode.Parse(wire.GetRawText())!;
                envelope["extra"] = true;
                wire = JsonSerializer.SerializeToElement(envelope);
            }
            await transport.SendAsync(wire);
            if (member == "RunId")
                Assert.Equal(member, (await Assert.ThrowsAsync<ArgumentException>(() => pending)).ParamName);
            else if (member == "envelope-extra")
                Assert.Equal("Unknown member 'extra'.",
                    (await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => pending)).Message);
            else
                Assert.Contains(member, (await Assert.ThrowsAsync<JsonException>(() => pending)).Message);
            Assert.True(transport.ChannelDisposed);
            Assert.Equal(prior, chat.History.ToArray());
            Assert.Same(running, Assert.Single(chat.RunningItems));
            Assert.Equal(items, running.Items.ToArray());
            Assert.Empty(completed);
        }
    }

    [Fact]
    public async Task StreamingCompleted_UnknownRun_RejectsWithoutHistoryOrCompletionMutation()
    {
        var transport = new TestTransport();
        var client = new RemoteAgentSessionClient(transport);
        var scheduler = new ManuallyReversedTaskScheduler();
        var attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = client,
            OpenRequest = AgentSessionProtocolCodecTests.Open(),
            ForegroundScheduler = scheduler,
        });
        await transport.SendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await scheduler.Queued;
        scheduler.RunNewest();
        var chat = await attaching;
        var starting = StartCompletionRunAsync(transport, chat);
        await scheduler.Queued;
        scheduler.RunNewest();
        await scheduler.Queued;
        scheduler.RunNewest();
        var running = await starting;
        var prior = chat.History.ToArray();
        var items = running.Items.ToArray();
        var completed = new List<AgentChatHistoryItem>();
        chat.TurnCompleted += (_, item) => completed.Add(item);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) =>
        {
            if (frame.Sequence == 4) admitted.TrySetResult();
        };
        await transport.SendAsync(CompletionWire(
            """{"run-id":"unknown","item":{},"items":[{"role":"assistant","contents":[]}]}"""));
        await admitted.Task;
        await scheduler.Queued;
        scheduler.RunNewest();
        // Disposal drains the admitted projection and preserves its original failure.
        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => chat.DisposeAsync().AsTask());
        Assert.Equal("A streaming completion referenced an unknown run.", error.Message);
        Assert.True(transport.ChannelDisposed);
        Assert.Equal(prior, chat.History.ToArray());
        Assert.Same(running, Assert.Single(chat.RunningItems));
        Assert.Equal(items, running.Items.ToArray());
        Assert.Empty(completed);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("42", false)]
    [InlineData("null", true)]
    [InlineData("42", true)]
    public async Task StreamingCompleted_AuthoritativeItems_IgnoresUnusedFallbackContent(
        string fallback, bool nonempty)
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            _ = await StartCompletionRunAsync(transport, chat, seedHistory: false);
            var completed = new List<AgentChatHistoryItem>();
            chat.TurnCompleted += (_, item) => completed.Add(item);
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.UsageChanged += (_, _) => applied.TrySetResult();
            var expected = nonempty ? $"[{ItemJson("assistant", "selected")}]" : "[]";
            await transport.SendAsync(CompletionWire(
                $$"""{"run-id":"completion","item":{{fallback}},"items":{{expected}}}"""));
            await transport.SendAsync(Frame(5, new UsageChangedEvent { Usage = new Usage() }));
            await applied.Task;
            Assert.Empty(chat.RunningItems);
            JsonPayloadAssert.Equal(expected,
                JsonSerializer.SerializeToElement(chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
            JsonPayloadAssert.Equal(expected,
                JsonSerializer.SerializeToElement(completed.ToArray(), AIJsonUtilities.DefaultOptions));
        }
    }

    private static JsonElement CompletionWire(string payload)
    {
        // Only the valid envelope is serialized; invalid payloads enter the real channel unchanged.
        var wire = System.Text.Json.Nodes.JsonNode.Parse(Frame(4, new BusyChangedEvent { IsBusy = false }).GetRawText())!;
        wire["type"] = "streaming-completed";
        wire["payload"] = System.Text.Json.Nodes.JsonNode.Parse(payload);
        return JsonSerializer.SerializeToElement(wire);
    }

    private static async Task<AgentChatRunningItem> StartCompletionRunAsync(
        TestTransport transport, RemoteAgentChat chat, bool seedHistory = true)
    {
        if (seedHistory)
        {
            var first = new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("prior-first")] };
            var last = first with { Contents = [new TextContent("prior-last")] };
            chat.History.AddRange([first, last, first]);
        }
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.UsageChanged += OnUsageChanged;
        try
        {
            await transport.SendAsync(Frame(2, new StreamingStartedEvent
            {
                RunId = "completion",
                Item = JsonSerializer.SerializeToElement(new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextContent("running")],
                }, AIJsonUtilities.DefaultOptions),
            }));
            await transport.SendAsync(Frame(3, new UsageChangedEvent { Usage = new Usage() }));
            await applied.Task;
            return Assert.Single(chat.RunningItems);
        }
        finally { chat.UsageChanged -= OnUsageChanged; }
        void OnUsageChanged(object? sender, EventArgs args) => applied.TrySetResult();
    }

    private static async Task AssertCompletionAsync(string listKind, string role)
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var fallback = new AgentChatHistoryItem
            {
                Role = new ChatRole(role),
                Timestamp = DateTimeOffset.UnixEpoch,
                Contents = [new TextContent("fallback")],
            };
            var first = fallback with { Contents = [new TextContent("first")] };
            var equal = first with { };
            var last = fallback with { Contents = [new TextContent("last")] };
            Assert.NotSame(first, equal);
            Assert.Equal(first, equal);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) => started.TrySetResult();
            await transport.SendAsync(Frame(2, new StreamingStartedEvent
            {
                RunId = "completion",
                Item = JsonSerializer.SerializeToElement(first, AIJsonUtilities.DefaultOptions),
            }));
            await started.Task;
            Assert.Single(chat.RunningItems);
            var initial = chat.History.ToArray();
            Assert.Empty(initial);
            var completed = new List<AgentChatHistoryItem>();
            chat.TurnCompleted += (_, item) => completed.Add(item);
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.UsageChanged += (_, _) => applied.TrySetResult();
            var frame = Frame(3, new StreamingCompletedEvent
            {
                RunId = "completion",
                Item = JsonSerializer.SerializeToElement(fallback, AIJsonUtilities.DefaultOptions),
                Items = listKind == "empty" ? [] : listKind == "nonempty"
                    ? new[] { first, last, first, equal }.Select(item =>
                        JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions)).ToArray()
                    : null,
            });
            // Typed null properties are omitted; explicit wire null needs its own payload.
            if (listKind == "null")
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(frame.GetRawText())!;
                json["payload"]!["items"] = null;
                frame = JsonSerializer.SerializeToElement(json);
            }
            var hasItems = frame.GetProperty("payload").TryGetProperty("items", out var wireItems);
            Assert.Equal(listKind != "absent", hasItems);
            if (listKind == "null")
                Assert.Equal(JsonValueKind.Null, wireItems.ValueKind);
            else if (hasItems)
            {
                Assert.Equal(JsonValueKind.Array, wireItems.ValueKind);
                JsonPayloadAssert.Equal(listKind == "empty" ? "[]" : OrderedItemsJson(role), wireItems);
            }
            JsonPayloadAssert.Equal(ItemJson(role, "fallback"), frame.GetProperty("payload").GetProperty("item"));
            await transport.SendAsync(frame);
            await transport.SendAsync(Frame(4, new UsageChangedEvent { Usage = new Usage() }));
            await applied.Task;

            var expected = listKind == "empty" ? Array.Empty<AgentChatHistoryItem>()
                : listKind == "nonempty" ? [first, last, first, equal] : [fallback];
            Assert.Empty(chat.RunningItems);
            var expectedJson = listKind == "empty" ? "[]" : listKind == "nonempty"
                ? OrderedItemsJson(role) : $"[{ItemJson(role, "fallback")}]";
            JsonPayloadAssert.Equal(expectedJson,
                JsonSerializer.SerializeToElement(chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
            JsonPayloadAssert.Equal(expectedJson,
                JsonSerializer.SerializeToElement(completed.ToArray(), AIJsonUtilities.DefaultOptions));
            Assert.Equal(initial.Length + expected.Length, chat.History.Count);
        }
    }

    private static string OrderedItemsJson(string role) =>
        $"[{ItemJson(role, "first")},{ItemJson(role, "last")},{ItemJson(role, "first")},{ItemJson(role, "first")}]";

    private static string ItemJson(string role, string text) => $$"""
        {"role":"{{role}}","timestamp":"1970-01-01T00:00:00+00:00","contents":[{"$type":"text","text":"{{text}}"}]}
        """;
}
