using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task ProductionEpochReplacement_RealRestartKeepsCanonicalOwnersAndExactFrozenBodyVersions()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var source = fixture.Source;
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
        var snapshot = root.Snapshot;
        var original = output.HistorySlots.ToArray();
        var graph = output.GraphRetirement;
        var oldEpoch = fixture.CurrentRuntime().Epoch;
        var oldBody = Assert.Single((await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
            .Messages.SelectMany(row => row.ToolPayloads));
        await fixture.ReplaceEpochAsync(history =>
        {
            history.Replace(1, new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = "revision two" })],
            });
            history.Insert(0, new() { Role = ChatRole.User, Contents = [new TextContent("new prefix")] });
            history.Move(3, 1);
        });
        await output.DrainHistoryAsync();
        Assert.NotEqual(oldEpoch, fixture.CurrentRuntime().Epoch);
        Assert.Same(source, fixture.Source);
        Assert.Same(graph, output.GraphRetirement);
        Assert.Equal(snapshot, root.Snapshot);
        Assert.False(root.Failure.IsCompleted);
        Assert.Equal(["new prefix", "last", "first", ""], (await output.CaptureCanonicalDisplayHistoryAsync())
            .Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Same(original[0], output.HistorySlots[2]);
        Assert.Same(original[0].Model, output.HistorySlots[2].Model);
        Assert.Same(original[0].Group, output.HistorySlots[2].Group);
        Assert.Same(original[1], output.HistorySlots[3]);
        Assert.Same(original[1].Model, output.HistorySlots[3].Model);
        Assert.Same(original[1].Group, output.HistorySlots[3].Group);
        var firstBody = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = oldBody,
        }));
        Assert.Equal(new string('x', 8192),
            Assert.IsType<JsonElement>(Assert.Single(firstBody.Arguments!).Value).GetString());
        var secondBody = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = oldBody with { Revision = 2 },
        }));
        Assert.Equal("revision two", Assert.IsType<JsonElement>(Assert.Single(secondBody.Arguments!).Value).GetString());
        await fixture.ReplaceEpochAsync(history =>
            history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("next epoch")] }));
        await output.DrainHistoryAsync();
        Assert.Same(source, fixture.Source);
        Assert.Same(graph, output.GraphRetirement);
        Assert.Same(original[0], output.HistorySlots[2]);
        Assert.Same(original[1], output.HistorySlots[3]);
        Assert.Equal(["new prefix", "last", "first", "", "next epoch"],
            (await output.CaptureCanonicalDisplayHistoryAsync()).Select(row =>
                string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Equal(["first", "", "last"], (await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
            .Messages.Select(row => row.Message.Text));
        output.Dispose();
        await output.HistoryProjectionSettled;
    }
}
