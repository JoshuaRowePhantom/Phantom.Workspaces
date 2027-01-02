using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class RemoteAgentChatTests
{
    private readonly ITestOutputHelper promotionOutput;

    public RemoteAgentChatTests(ITestOutputHelper output) => this.promotionOutput = output;

    [Theory]
    [InlineData(512)]
    [InlineData(1024)]
    public async Task DisplayPromotions_QueryVisitsOnlyRequestedOwnersAndPreservesWireOrder(int count)
    {
        var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        var opening = AgentSessionProtocolCodecTests.Open();
        var connecting = client.ConnectAsync(opening);
        await transport.SendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await connecting;
        var operations = new AgentRunningItems(new());
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("same")] };
        var owners = Enumerable.Range(0, count)
            .Select(index => operations.Create(index == 0 ? [item, item] : [item])).ToArray();
        var identities = owners.Select((owner, index) => (owner, index))
            .ToDictionary(value => $"wire-owner-{value.index}", value => value.owner, StringComparer.Ordinal);
        var rows = Enumerable.Range(0, count + 1).Select(index =>
        {
            var ownerIndex = index == count ? 0 : index;
            var receipt = operations.CapturePromotions(owners[ownerIndex], index == count ? 1 : 0, 1)[0];
            var projection = new AgentDisplayHistoryMessage
            {
                Position = new() { Sequence = count - index, Occurrence = $"receipt-{index}" },
                Message = new(ChatRole.Assistant, "same"),
                ToolPayloads = [],
            };
            return new RemoteDisplayHistoryPromotion(count - index, new(
                JsonSerializer.SerializeToElement(projection, AIJsonUtilities.DefaultOptions), 1,
                new($"wire-owner-{ownerIndex}", receipt.Revision, receipt.Tokens)));
        }).ToArray();
        var binding = new RemoteDisplayHistoryBinding("synthetic-binding", new()
        {
            AgentSessionId = opening.AgentSessionId, SnapshotId = "immutable-promotion-cut",
            Count = count + 1, LastPosition = new() { Sequence = count, Occurrence = "receipt-0" },
        }, rows);
        var source = new RemoteAgentChatPresentationSubscription(client, binding,
            (receipt, _) => new(identities[receipt.RunId], receipt.Revision, receipt.Tokens),
            (_, _) => null, action => { action(); return Task.CompletedTask; });
        try
        {
            var expected = source.ActivePromotions([owners[^1], owners[0], owners[0]]);
            Assert.Equal([count, 1, 0], expected.Select(row => row.Index));
            Assert.Equal(["receipt-0", $"receipt-{count - 1}", $"receipt-{count}"],
                expected.Select(row => row.Row.Position.Occurrence));
            Assert.Same(owners[0], expected[0].Row.Promotion!.Owner);
            Assert.Same(owners[^1], expected[1].Row.Promotion!.Owner);
            Assert.Same(owners[0], expected[2].Row.Promotion!.Owner);
            Assert.NotEqual(expected[0].Row.Promotion!.Tokens.Message, expected[2].Row.Promotion!.Tokens.Message);
            Assert.All(expected, row => Assert.Equal(JsonSerializer.Serialize(item, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(row.Row.Item, AIJsonUtilities.DefaultOptions)));
            var before = source.PromotionQueryWork;
            for (var index = 0; index < count; index++)
                Assert.Equal(expected, source.ActivePromotions([owners[^1], owners[0], owners[0]]));
            var queryWork = source.PromotionQueryWork - before;
            this.promotionOutput.WriteLine($"Remote: binding-rows={count + 1}, queries={count}, requested-owners=3, unique-owners=2, returned-rows=3, metadata-visits-and-sort-comparisons={queryWork}");
            Assert.InRange(queryWork, count, 16L * count);
            before = source.PromotionQueryWork;
            Assert.Empty(source.ActivePromotions([]));
            Assert.Equal(before, source.PromotionQueryWork);
            Assert.Empty(source.ActivePromotions([operations.Create(item)]));
            Assert.Throws<RemoteAgentProtocolException>(() => new RemoteAgentChatPresentationSubscription(
                client, binding with { Promotions = [rows[0] with { Row = rows[0].Row with { Promotion = null } }] },
                (_, _) => throw new InvalidOperationException("Missing receipt must not resolve an owner."),
                (_, _) => null, action => { action(); return Task.CompletedTask; }));
        }
        finally
        {
            var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.FrameReceived += (_, frame) =>
            {
                if (frame.Type == "session-terminal") terminal.TrySetResult();
            };
            await transport.SendAsync(Frame(2, new SessionTerminalEvent
            {
                Reason = "synthetic-complete", CompletionState = JsonSerializer.SerializeToElement(true),
            }));
            await terminal.Task;
            await source.DisposeAsync();
        }
    }
}
