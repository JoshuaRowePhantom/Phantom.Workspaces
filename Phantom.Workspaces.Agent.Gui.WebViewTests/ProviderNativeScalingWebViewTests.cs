using System.Reflection;
using System.Collections.Specialized;
using System.Text.Json;
using AgentSchema;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed record ProviderNativeCost(long FirstCapture, long GuiCapture, long CanonicalCapture,
        long Metadata, long Visits, long IndexVisits, long BindingRenders, long Native,
        long PromotionMetadata, long PromotionNative, long Disclosure,
        long UpstreamUpdates, long UpstreamContents, long CoalescedUpdates, long CoalescedContents,
        long PersistenceMaterializations, AddressedSourceCost Source);

    [Fact]
    public Task LocalProvider_IndividuallyAcknowledgedGrowingMessageHasLinearFirstCaptureAndNativeWork()
        => this.fixture.InvokeAsync(async () =>
        {
            var costs = new Dictionary<(int Count, int Body), ProviderNativeCost>();
            foreach (var count in new[] { 64, 128 })
                foreach (var size in new[] { 65536, 131072 })
                    costs.Add((count, size), await this.RunProviderNativeCellAsync(count, size));
            foreach (var size in new[] { 65536, 131072 })
            {
                var n = costs[(64, size)];
                var twice = costs[(128, size)];
                Assert.Equal(n.UpstreamUpdates * 2, twice.UpstreamUpdates);
                Assert.Equal(n.UpstreamContents * 2, twice.UpstreamContents);
                Assert.Equal(n.CoalescedUpdates * 2, twice.CoalescedUpdates);
                Assert.Equal(n.CoalescedContents * 2, twice.CoalescedContents);
                Assert.Equal(n.PersistenceMaterializations, twice.PersistenceMaterializations);
                Assert.Equal(n.Source.InitialRows * 2, twice.Source.InitialRows);
                Assert.InRange(twice.Source.InitialCapture, n.Source.InitialCapture, n.Source.InitialCapture * 2 + 4096);
                Assert.InRange(twice.Source.InitialMetadata, n.Source.InitialMetadata, n.Source.InitialMetadata * 2 + 4096);
                Assert.InRange(twice.Source.InitialNative, n.Source.InitialNative, n.Source.InitialNative * 2 + 16384);
                Assert.InRange(twice.Source.ChangedCapture - n.Source.ChangedCapture, -4096, 4096);
                Assert.InRange(twice.Source.ChangedMetadata - n.Source.ChangedMetadata, -4096, 4096);
                Assert.InRange(twice.Source.ChangedNative - n.Source.ChangedNative, -4096, 4096);
                Assert.InRange(twice.Source.Structural.Capture - n.Source.Structural.Capture, -4096, 4096);
                Assert.InRange(twice.Source.Structural.Metadata - n.Source.Structural.Metadata, -4096, 4096);
                Assert.InRange(twice.Source.Structural.Native - n.Source.Structural.Native, -16384, 16384);
                Assert.Equal(n.Source.Structural.Classifications, twice.Source.Structural.Classifications);
                Assert.InRange(twice.Source.Structural.GroupVisits,
                    n.Source.Structural.GroupVisits, n.Source.Structural.GroupVisits * 2 + 16);
                Assert.Equal(n.Source.Structural.OrdinalVisits, twice.Source.Structural.OrdinalVisits);
                Assert.InRange(twice.Source.Structural.Disclosure - n.Source.Structural.Disclosure, -4096, 4096);
                Assert.InRange(twice.FirstCapture, n.FirstCapture, n.FirstCapture * 2 + 4096);
                Assert.InRange(twice.GuiCapture, n.GuiCapture, n.GuiCapture * 2 + 4096);
                Assert.InRange(twice.CanonicalCapture, n.CanonicalCapture, n.CanonicalCapture * 2 + 4096);
                Assert.InRange(twice.Metadata, n.Metadata, n.Metadata * 2 + 4096);
                Assert.InRange(twice.Visits, n.Visits, n.Visits * 2 + 16);
                Assert.InRange(twice.IndexVisits, n.IndexVisits, n.IndexVisits * 2 + 16);
                Assert.InRange(twice.BindingRenders, n.BindingRenders, n.BindingRenders * 2 + 4);
                Assert.InRange(twice.Native, n.Native, n.Native * 2 + 16384);
                Assert.InRange(twice.PromotionMetadata, n.PromotionMetadata, n.PromotionMetadata * 2 + 4096);
                Assert.InRange(twice.PromotionNative, n.PromotionNative, n.PromotionNative * 2 + 16384);
            }
            foreach (var count in new[] { 64, 128 })
            {
                var n = costs[(count, 65536)];
                var twice = costs[(count, 131072)];
                Assert.Equal(n.UpstreamUpdates, twice.UpstreamUpdates);
                Assert.Equal(n.UpstreamContents, twice.UpstreamContents);
                Assert.Equal(n.CoalescedUpdates, twice.CoalescedUpdates);
                Assert.Equal(n.CoalescedContents, twice.CoalescedContents);
                Assert.Equal(n.PersistenceMaterializations, twice.PersistenceMaterializations);
                Assert.Equal(n.Source.InitialRows, twice.Source.InitialRows);
                Assert.True(twice.Source.InitialCapture > n.Source.InitialCapture * 1.8);
                Assert.True(twice.Source.ChangedCapture > n.Source.ChangedCapture * 1.8);
                Assert.True(twice.Source.Structural.Capture > n.Source.Structural.Capture * 1.8);
                Assert.True(twice.Source.Structural.Disclosure > n.Source.Structural.Disclosure * 1.8);
                Assert.True(twice.FirstCapture > n.FirstCapture * 1.8);
                Assert.True(twice.GuiCapture > n.GuiCapture * 1.8);
                Assert.True(twice.CanonicalCapture > n.CanonicalCapture * 1.8);
                // Process-wide occurrence/version counters need not have equal decimal widths in separate cells.
                var opaqueIdentityWidthBudget = (long)count * 2 * 4 * long.MaxValue.ToString().Length * 6;
                Assert.InRange(twice.Source.InitialMetadata - n.Source.InitialMetadata,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.Source.InitialNative - n.Source.InitialNative,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.Source.ChangedMetadata - n.Source.ChangedMetadata,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.Source.ChangedNative - n.Source.ChangedNative,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.Source.Structural.Metadata - n.Source.Structural.Metadata,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.Source.Structural.Native - n.Source.Structural.Native,
                    -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.Equal(n.Source.Structural.Classifications, twice.Source.Structural.Classifications);
                Assert.Equal(n.Source.Structural.GroupVisits, twice.Source.Structural.GroupVisits);
                Assert.Equal(n.Source.Structural.OrdinalVisits, twice.Source.Structural.OrdinalVisits);
                Assert.InRange(twice.Metadata - n.Metadata, -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.Equal(n.Visits, twice.Visits);
                Assert.Equal(n.IndexVisits, twice.IndexVisits);
                Assert.Equal(n.BindingRenders, twice.BindingRenders);
                Assert.InRange(twice.Native - n.Native, -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.PromotionMetadata - n.PromotionMetadata, -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.InRange(twice.PromotionNative - n.PromotionNative, -opaqueIdentityWidthBudget, opaqueIdentityWidthBudget);
                Assert.True(twice.Disclosure > n.Disclosure * 1.8);
            }
        });

    private async Task<ProviderNativeCost> RunProviderNativeCellAsync(int count, int size)
    {
        var token = TestContext.Current.CancellationToken;
        var session = $"provider-native-{count}-{size}";
        var store = new InMemoryAgentPersistenceStore();
        var provider = new DeterministicTestChatClient();
        var stream = provider.EnqueueStreamingResponse(isReady: false);
        var calls = Enumerable.Range(0, count).Select(index => new FunctionCallContent(
            $"provider-call-{index:D4}", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('a', size), ["index"] = index })).ToArray();
        var results = calls.Select(call => new FunctionResultContent(call.CallId,
            JsonSerializer.SerializeToElement(new { complete = new string('r', size) }))).ToArray();
        var gates = calls.Select((call, index) => stream.EnqueueUpdate(new()
        {
            Role = ChatRole.Assistant,
            MessageId = "one-growing-provider-message",
            Contents = [call, results[index]],
        }, isReady: false)).ToArray();
        var terminal = stream.Complete(isReady: false);
        var browser = new ControllableWebViewControl { EnableRenderCompletionGating = false };
        browser.AddStartupScript(NativeReceiverObservationScript + """
            window.providerWork = { bytes: 0, closed: true, exposedBodies: 0 };
            observeNativeReceiver(message => {
              providerWork.bytes += new TextEncoder().encode(message).length;
              if (providerWork.closed && ['a', 'r', 'c', 's'].some(marker => message.includes(marker.repeat(65536))))
                providerWork.exposedBodies++;
            });
            Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
              writeText: text => { window.providerCopy = text; return Promise.resolve(); }
            } });
            """);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Ready += (_, _) => ready.TrySetResult();
        var creations = 0;
        var previousFactory = ControllableBrowserFactory.Create;
        ControllableBrowserFactory.Create = () => { Assert.Equal(1, ++creations); return browser; };
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        using var logger = new ObservableLoggerFactory();
        var editor = new AgentChatEditorControl { StartupProgress = progress };
        var window = CreateOffscreenWindow(editor);
        AgentChat? chat = null;
        AgentViewModel? agent = null;
        ChatOutputHtmlModel? model = null;
        try
        {
            window.Show();
            await ready.Task.WaitAsync(token);
            var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
            await control.BrowserReadyCompleted;
            ChatOutputHtmlModel CurrentModel() => Assert.IsType<ChatOutputHtmlModel>(
                typeof(AgentChatOutputControl).GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(control));
            model = CurrentModel();
            await model.DrainHistoryAsync();
            await browser.InvokeScript("window.providerDocument = document");
            chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = session,
                ConfiguredStore = store,
                ClientOverride = provider,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"provider-native","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            }, progress.Observe);
            await model.InitialDisplayReady.WaitAsync(token);
            agent = new AgentViewModel(chat, session, "", logger,
                TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
            progress.CompleteReady(agent);
            var graph = model.GraphRetirement;
            Assert.False(graph.IsCompleted);
            var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
            var persistence = Assert.IsType<StreamingPersistenceMiddleware>(chat.StreamingPersistence);
            var input = Assert.IsType<InputQueueViewModel>(agent.InputQueue);
            input.DefaultComposer.InputText = "actual provider scaling input";
            Assert.True(await input.DefaultComposer.SubmitAsync(token));
            stream.MarkReady();
            ChatMessageHtmlModel? firstModel = null;
            long firstIndexVisits = 0;
            long firstRenders = 0;
            for (var index = 0; index < count; index++)
            {
                gates[index].MarkReady();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.querySelectorAll('.chat-tool-call').length === {index + 1} && " +
                    $"document.querySelectorAll('.chat-tool-result').length === {index + 1}");
                await model.DrainHistoryAsync();
                Assert.Same(model, CurrentModel());
                Assert.Same(graph, model.GraphRetirement);
                Assert.False(graph.IsCompleted);
                var slots = Assert.Single(model.RunningModels).MessageSlots;
                var message = Assert.IsType<ChatMessageHtmlModel>(
                    Assert.Single(slots, slot => slot.HasDomElement).Model);
                Assert.All(slots.Where(slot => !slot.HasDomElement),
                    slot => Assert.True(slot.Model.ProducesNoVisibleContent));
                firstModel ??= message;
                Assert.Same(firstModel, message);
                if (index == 0)
                {
                    firstIndexVisits = message.ContentIndexVisits;
                    firstRenders = message.ToolBindingRenderCount;
                    await browser.InvokeScript("""
                        window.providerOwners = {
                          call: document.querySelector('.chat-tool-call'),
                          result: document.querySelector('.chat-tool-result'),
                          focus: document.querySelector('#chat-history-container .chat-message')
                        };
                        providerOwners.focus.tabIndex = 0;
                        providerOwners.focus.focus({preventScroll: true});
                        window.getSelection().selectAllChildren(providerOwners.focus);
                        window.providerSelection = window.getSelection().toString();
                        """);
                }
                var interaction = await browser.InvokeScript("""
                    ({ document: document === providerDocument,
                       call: providerOwners.call.isConnected &&
                         providerOwners.call === document.getElementById(providerOwners.call.id),
                       result: providerOwners.result.isConnected &&
                         providerOwners.result === document.getElementById(providerOwners.result.id),
                       focus: document.activeElement === providerOwners.focus,
                       selection: window.getSelection().toString() === providerSelection })
                    """);
                Assert.True(await browser.InvokeScript("""
                    document === providerDocument &&
                    providerOwners.call.isConnected && providerOwners.result.isConnected &&
                    providerOwners.call === document.getElementById(providerOwners.call.id) &&
                    providerOwners.result === document.getElementById(providerOwners.result.id) &&
                    providerOwners.focus.isConnected &&
                    document.activeElement === providerOwners.focus &&
                    window.getSelection().toString() === providerSelection
                    """) == "true", $"provider update {index}: {interaction}");
                Assert.Equal((index + 1) * 2, chat.StreamingContentVisits);
                Assert.Equal(index + 1, chat.StreamingAcceptedUpdates);
                Assert.Equal(0, chat.StreamingFullViewMaterializations);
                Assert.Equal(index + 1, persistence.AcceptedUpdates);
                Assert.Equal((index + 1) * 2, persistence.InputContents);
                Assert.Equal(0, persistence.CoalescedUpdates);
                Assert.Equal(0, persistence.MessageMaterializations);
                Assert.DoesNotContain(await store.ReadMessagesAsync(new() { AgentSessionId = session }, token),
                    item => item.Contents.Any(content => content is FunctionCallContent or FunctionResultContent));
            }
            Assert.NotNull(firstModel);
            Assert.InRange(firstModel.ContentIndexVisits - firstIndexVisits, 0, (count - 1) * 2);
            Assert.InRange(firstModel.ToolBindingRenderCount - firstRenders, 0, (count - 1) * 2);
            var local = Assert.IsType<LocalAgentToolBodyOwner>(model.LocalToolBodies);
            Assert.Equal(count * 2, local.CurrentReferences().Length);
            Assert.All(calls, call => Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(call)));
            var native = JsonSerializer.Deserialize<long>(Assert.IsType<string>(
                await browser.InvokeScript("providerWork.bytes")));
            var firstCapture = chat.StreamingCapturedInputBytes;
            var guiCapture = model.CapturedRunningInputBytes;
            var metadata = local.ProjectedMetadataByteEstimate;
            var visits = local.ProjectedContents;
            var turnRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) =>
            {
                if (chat.RunningItems.Count == 0) turnRetired.TrySetResult();
            };
            terminal.MarkReady();
            await turnRetired.Task.WaitAsync(token);
            await model.DrainHistoryAsync();
            await WaitForNativeHistoryConditionAsync(browser,
                $"document.querySelectorAll('#chat-history-container .chat-tool-call').length === {count}");
            await model.DrainHistoryAsync();
            await model.DisplayHistoryHydrated;
            Assert.Same(model, CurrentModel());
            Assert.Same(graph, model.GraphRetirement);
            Assert.False(graph.IsCompleted);
            Assert.Empty(model.RunningModels);
            Assert.Equal("true", await browser.InvokeScript("""
                providerOwners.call.isConnected && providerOwners.result.isConnected &&
                providerOwners.call === document.getElementById(providerOwners.call.id) &&
                providerOwners.result === document.getElementById(providerOwners.result.id) &&
                providerOwners.focus.isConnected &&
                document.activeElement === providerOwners.focus &&
                window.getSelection().toString() === providerSelection
                """));
            var contents = chat.History.SelectMany(item => item.Contents).ToArray();
            Assert.Equal(calls.Select(call => JsonSerializer.Serialize<AIContent>(call)),
                contents.OfType<FunctionCallContent>().Select(call => JsonSerializer.Serialize<AIContent>(call)));
            Assert.Equal(results.Select(result => JsonSerializer.Serialize<AIContent>(result)),
                contents.OfType<FunctionResultContent>().Select(result => JsonSerializer.Serialize<AIContent>(result)));
            var persistedContents = (await store.ReadMessagesAsync(new() { AgentSessionId = session }, token))
                .SelectMany(item => item.Contents).ToArray();
            Assert.Equal(calls.Select(call => JsonSerializer.Serialize<AIContent>(call)),
                persistedContents.OfType<FunctionCallContent>().Select(call => JsonSerializer.Serialize<AIContent>(call)));
            Assert.Equal(results.Select(result => JsonSerializer.Serialize<AIContent>(result)),
                persistedContents.OfType<FunctionResultContent>().Select(result => JsonSerializer.Serialize<AIContent>(result)));
            Assert.Equal(count, persistence.AcceptedUpdates);
            Assert.Equal(count * 2, persistence.InputContents);
            Assert.Equal(count, persistence.CoalescedUpdates);
            Assert.Equal(count * 2, persistence.CoalescedContents);
            Assert.Equal(1, persistence.MessageMaterializations);
            Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
            Assert.Equal(0, local.RetainedCount);
            Assert.Equal("0", await browser.InvokeScript("providerWork.exposedBodies"));
            var promoted = JsonSerializer.Deserialize<long>(Assert.IsType<string>(
                await browser.InvokeScript("providerWork.bytes")));
            var promotionMetadata = model.CapturedDisplayAppendByteEstimate;
            Assert.Equal(source.CapturedSourceRows, model.CapturedDisplayAppendRows);
            await browser.InvokeScript("""
                providerWork.closed = false;
                for (const body of [providerOwners.call, providerOwners.result])
                  for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                """);
            for (var index = 0; index < 2; index++)
            {
                var target = Assert.IsType<string>(JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript(index == 0 ? "providerOwners.call.id" : "providerOwners.result.id"))));
                AIContent complete = index == 0 ? calls[0] : results[0];
                var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
                await WaitForNativeHistoryConditionAsync(browser,
                    $"ChatDomStream.read(document.getElementById({JsonSerializer.Serialize(target)}), 'data-details-target') === " +
                    JsonSerializer.Serialize(JsonSerializer.Serialize(complete, options)));
                await AssertNativeToolPayloadAsync(browser, target, complete,
                    "complete: " + new string(index == 0 ? 'a' : 'r', size) + (index == 0 ? "\nindex   : 0" : ""));
                await browser.InvokeScript($$"""
                    window.providerCopy = undefined;
                    document.getElementById('{{target}}').querySelector('.copy-gutter-btn').click();
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "providerCopy !== undefined");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const complete = document.getElementById('{{target}}').cloneNode(true);
                      complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                      return providerCopy === complete.innerText;
                    })()
                    """));
            }
            await model.DrainHistoryAsync();
            var disclosed = JsonSerializer.Deserialize<long>(Assert.IsType<string>(
                await browser.InvokeScript("providerWork.bytes")));
            var canonicalCapture = source.CapturedSourceByteEstimate;
            var addressedCost = await this.ExerciseAcknowledgedSourceReplacementAsync(chat, model, browser, count, size);
            var cost = new ProviderNativeCost(firstCapture, guiCapture, canonicalCapture,
                metadata, visits, firstModel.ContentIndexVisits, firstModel.ToolBindingRenderCount, native,
                promotionMetadata, promoted - native, disclosed - promoted,
                persistence.AcceptedUpdates, persistence.InputContents, persistence.CoalescedUpdates,
                persistence.CoalescedContents, persistence.MessageMaterializations, addressedCost);
            this.output.WriteLine($"PROVIDER count={count}; body={size}; first-capture-estimate={cost.FirstCapture}; " +
                $"GUI-capture-estimate={cost.GuiCapture}; canonical-capture-estimate={cost.CanonicalCapture}; " +
                $"tool-metadata-estimate={cost.Metadata}; tool-visits={cost.Visits}; index-visits={cost.IndexVisits}; " +
                $"binding-renders={cost.BindingRenders}; first-through-live-native-UTF8={cost.Native}; " +
                $"canonical-GUI-append-estimate={cost.PromotionMetadata}; promotion-native-UTF8={cost.PromotionNative}; " +
                $"intentional-demand-native-UTF8={cost.Disclosure}; immutable producer bodies complete; original owners retained.");
            this.output.WriteLine($"PROMOTION SOURCE-OWNED IMMUTABLE REFERENCES count={count}; body={size}; " +
                $"referenced-body-bytes={model.ReferencedDisplayAppendImmutableBodyBytes}; " +
                $"captured-metadata-bytes={cost.PromotionMetadata}");
            this.output.WriteLine($"UPSTREAM provider-count={count}; body={size}; accepted={cost.UpstreamUpdates}; " +
                $"input-contents={cost.UpstreamContents}; actual-SDK-coalesced-updates={cost.CoalescedUpdates}; " +
                $"actual-SDK-coalesced-contents={cost.CoalescedContents}; stable-message-materializations={cost.PersistenceMaterializations}; " +
                "no active-body persistence or full-prefix materialization before EOF; complete persisted bodies equal.");
            Assert.Equal(1, creations);
            return cost;
        }
        catch (Exception error)
        {
            this.output.WriteLine($"PROVIDER primary={error.GetType().FullName}; rows={count}; body={size}; " +
                $"chat-running={chat?.RunningItems.Count}; chat-history={chat?.History.Count}; " +
                $"model-running={model?.RunningModels.Count}; logical-history={model?.LogicalHistoryCount}; " +
                $"graph-completed={model?.GraphRetirement.IsCompleted}; " +
                $"logs={string.Join(Environment.NewLine, logger.Entries.TakeLast(4))}; " +
                $"native={await browser.InvokeScript("""
                    ({ calls: document.querySelectorAll('.chat-tool-call').length,
                       historicalCalls: document.querySelectorAll('#chat-history-container .chat-tool-call').length,
                       results: document.querySelectorAll('.chat-tool-result').length,
                       first: (() => {
                         const target = window.providerOwners?.call;
                         const placeholder = target?.querySelector('[data-display-tool-payload]');
                         const details = ChatDomStream.read(target, 'data-details-target');
                         return { open: target?.open, inspectorLength: details?.length,
                           inspectorStart: details?.slice(0, 100),
                           inspectorEnd: details?.slice(-200),
                           reference: placeholder?.getAttribute('data-display-tool-payload'),
                           placeholderText: placeholder?.textContent?.slice(0, 256) };
                       })(),
                       loading: document.getElementById('history-loading-state')?.textContent })
                    """)}");
            throw;
        }
        finally
        {
            window.Close();
            if (model is not null) await model.HistoryProjectionSettled;
            ControllableBrowserFactory.Create = previousFactory;
            if (agent is not null) await agent.DisposeAsync();
            else if (chat is not null) await chat.DisposeAsync();
        }
    }
}
