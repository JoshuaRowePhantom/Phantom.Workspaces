using System.Text.Json;
using AgentSchema;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task LocalBodies_NormalInitialNativeCutLiveVersionsAndDurablePromotionKeepExactOwners()
        => this.fixture.InvokeAsync(async () =>
        {
            var costs = new Dictionary<(int Rows, int Body),
                (long Native, long Capture, long Metadata, long Visits, long Disclosure)>();
            foreach (var rows in new[] { 64, 128 })
                foreach (var size in new[] { 65536, 131072 })
                {
                    var store = new InMemoryAgentPersistenceStore();
                    var session = $"local-native-{rows}-{size}";
                    await store.StoreAsync(new()
                    {
                        Agent = new() { AgentSessionId = session },
                        NewMessages = Enumerable.Range(0, rows)
                            .Select(index => new ChatMessage(ChatRole.User, $"complete local ordinary row {index:D4}")).ToArray(),
                    });
                    await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                    {
                        AgentSessionId = session,
                        ConfiguredStore = store,
                        ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                        AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                            """{"kind":"prompt","name":"local-native","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                    });
                    await chat.HistoryPopulated;
                    var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
                    AIContent[] Bodies(int revision) =>
                    [
                        new FunctionCallContent("actual-local-call", "synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string((char)('a' + revision), size) }),
                        new FunctionResultContent("actual-local-call",
                            JsonSerializer.SerializeToElement(new { complete = new string((char)('A' + revision), size) })),
                    ];
                    var original = Bodies(0);
                    var run = new AgentChatRunningItem { AssistantRunId = "actual-local-run" };
                    run.Items.Add(new() { Role = ChatRole.Assistant, Contents = original });
                    chat.RunningItems.Add(run);
                    using var logger = new ObservableLoggerFactory();
                    var recipient = await this.OpenNativeBodyRecipientAsync(chat);
                    await using var viewModel = new AgentViewModel(chat, session, "", logger,
                        TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: recipient.Startup);
                    try
                    {
                        var owner = Assert.IsType<LocalAgentToolBodyOwner>(recipient.Model.LocalToolBodies);
                        Assert.Equal(rows, recipient.Model.LogicalHistoryCount);
                        Assert.Equal(1, recipient.Model.CapturedRunningInputRows);
                        Assert.Equal(2, owner.CurrentReferences().Length);
                        Assert.Same(original[0], run.Items[0].Contents[0]);
                        Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(original[0]));
                        var initialWork = JsonSerializer.Deserialize<JsonElement>(
                            Assert.IsType<string>(await recipient.Browser.InvokeScript("nativeRecipientWork")));
                        costs.Add((rows, size), (initialWork.GetProperty("bytes").GetInt64(),
                            recipient.Model.CapturedRunningInputBytes, owner.ProjectedMetadataByteEstimate,
                            recipient.Model.HistoryMetadataVisits + owner.ProjectedContents, 0));
                        Assert.Equal("false", await recipient.Browser.InvokeScript(
                            $"document.body.textContent.includes({JsonSerializer.Serialize(new string('a', size))})"));
                        recipient.Startup.CompleteReady(viewModel);
                        await recipient.Model.DrainHistoryAsync();
                        await recipient.AssertOwnersAsync();
                        var beforeDisclosure = JsonSerializer.Deserialize<JsonElement>(
                            Assert.IsType<string>(await recipient.Browser.InvokeScript("nativeRecipientWork")))
                            .GetProperty("bytes").GetInt64();
                        await recipient.ExpandAsync(original);
                        await recipient.Model.DrainHistoryAsync();
                        var afterDisclosure = JsonSerializer.Deserialize<JsonElement>(
                            Assert.IsType<string>(await recipient.Browser.InvokeScript("nativeRecipientWork")))
                            .GetProperty("bytes").GetInt64();
                        var firstCut = costs[(rows, size)];
                        costs[(rows, size)] = (firstCut.Native, firstCut.Capture, firstCut.Metadata, firstCut.Visits,
                            afterDisclosure - beforeDisclosure);
                        await recipient.CloseBodiesAsync();
                        await recipient.Model.DrainHistoryAsync();
                        await recipient.CaptureInteractionAsync();
                        var frozen = owner.CurrentReferences();
                        using var originalCall = owner.RetainReference(frozen[0]);
                        using var originalResult = owner.RetainReference(frozen[1]);
                        var pins = frozen.Select(owner.RetainReference).ToList();
                        var pressure = false;
                        try
                        {
                            for (var revision = 1; revision <= 24; revision++)
                            {
                                var capacity = chat.History.WaitForProjectionCapacityAsync();
                                if (!capacity.IsCompleted)
                                {
                                    Assert.True(owner.SupersededBytes >= LocalAgentToolBodyOwner.MaximumSupersededBytes);
                                    pressure = true;
                                    Assert.Equal(JsonSerializer.Serialize(original[0]),
                                        JsonSerializer.Serialize(await owner.ReadAsync(frozen[0], TestContext.Current.CancellationToken)));
                                    await recipient.ExpandAsync(Bodies(revision - 1));
                                    await recipient.CloseBodiesAsync();
                                    foreach (var pin in pins) pin.Dispose();
                                    pins.Clear();
                                }
                                await capacity;
                                var values = Bodies(revision);
                                var tokens = run.OwnedItems.CaptureTokens()[0];
                                if (revision == 1) await recipient.Browser.InvokeScript("window.holdNativeAck = true;");
                                run.OwnedItems.ApplyDeltas(new(run.OwnedItems.Revision, run.OwnedItems.Revision + 1,
                                [
                                    new(tokens.Message, RunningMessageChangeKind.Replace, 0, 0, null,
                                        values.Select((value, index) => new RunningContentDelta(tokens.Contents[index],
                                            RunningContentChangeKind.Replace, index, value)).ToArray(), true),
                                ]));
                                if (revision == 1)
                                {
                                    await recipient.NativeAckHeld.WaitAsync(TestContext.Current.CancellationToken);
                                    Assert.False(recipient.Model.DrainHistoryAsync().IsCompleted);
                                    Assert.Equal(JsonSerializer.Serialize(original[1]),
                                        JsonSerializer.Serialize(await owner.ReadAsync(frozen[1], TestContext.Current.CancellationToken)));
                                    await recipient.Browser.InvokeScript("releaseNativeAcks()");
                                }
                                await recipient.Model.DrainHistoryAsync();
                                pins.AddRange(owner.CurrentReferences().Select(owner.RetainReference));
                                await recipient.AssertOwnersAsync();
                                await recipient.AssertInteractionAsync();
                                Assert.Same(values[0], run.Items[0].Contents[0]);
                            }
                            if (size == 131072) Assert.True(pressure);
                            await recipient.ExpandAsync(Bodies(24));
                        }
                        finally
                        {
                            await recipient.Browser.InvokeScript("releaseNativeAcks()");
                            foreach (var pin in pins) pin.Dispose();
                        }
                        chat.CompleteRunningItem(run);
                        await recipient.Model.DrainHistoryAsync();
                        await recipient.AssertOwnersAsync();
                        await recipient.AssertBodiesAsync(Bodies(24));
                        Assert.Equal(JsonSerializer.Serialize(original[0]),
                            JsonSerializer.Serialize(await owner.ReadAsync(frozen[0], TestContext.Current.CancellationToken)));
                        Assert.Equal(JsonSerializer.Serialize(original[1]),
                            JsonSerializer.Serialize(await owner.ReadAsync(frozen[1], TestContext.Current.CancellationToken)));
                        originalCall.Dispose();
                        originalResult.Dispose();
                        Assert.Equal(0, owner.RetainedCount);
                        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
                        this.output.WriteLine($"LOCAL first-cut rows={rows}; body={size}; immutable-capture={costs[(rows, size)].Capture}; " +
                            $"metadata-estimate={costs[(rows, size)].Metadata}; source-visits={costs[(rows, size)].Visits}; " +
                            $"native-UTF8={costs[(rows, size)].Native}; " +
                            $"first-complete-disclosure-native-UTF8={costs[(rows, size)].Disclosure}; pressure={pressure}");
                    }
                    finally { await recipient.DisposeAsync(); }
                }
            foreach (var rows in new[] { 64, 128 })
            {
                Assert.InRange(Math.Abs(costs[(rows, 131072)].Native - costs[(rows, 65536)].Native), 0, 4096);
                Assert.True(costs[(rows, 131072)].Capture > costs[(rows, 65536)].Capture * 1.8);
                Assert.InRange(Math.Abs(costs[(rows, 131072)].Metadata - costs[(rows, 65536)].Metadata), 0, 1024);
                Assert.True(costs[(rows, 65536)].Disclosure > 65536 * 2);
                Assert.True(costs[(rows, 131072)].Disclosure > costs[(rows, 65536)].Disclosure * 1.8);
            }
            foreach (var size in new[] { 65536, 131072 })
            {
                Assert.InRange(costs[(128, size)].Native, costs[(64, size)].Native,
                    costs[(64, size)].Native * 2);
                Assert.InRange(costs[(128, size)].Visits, costs[(64, size)].Visits,
                    costs[(64, size)].Visits * 2);
                Assert.InRange(Math.Abs(costs[(128, size)].Disclosure - costs[(64, size)].Disclosure), 0, 4096);
            }
        });
}
