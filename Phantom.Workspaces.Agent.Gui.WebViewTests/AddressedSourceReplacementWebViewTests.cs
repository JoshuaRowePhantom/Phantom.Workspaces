using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed record AddressedSourceCost(long InitialRows, long InitialCapture, long InitialMetadata,
        long InitialNative, long ChangedCapture, long ChangedMetadata, long ChangedNative,
        StructuralSourceCost Structural);

    private async Task<AddressedSourceCost> ExerciseAcknowledgedSourceReplacementAsync(
        AgentChat chat, ChatOutputHtmlModel model, ControllableWebViewControl browser, int count, int size)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
        var graph = model.GraphRetirement;
        var first = chat.History.Count;
        var sourceRows = source.CapturedSourceRows;
        var sourceCapture = source.CapturedSourceByteEstimate;
        var metadata = model.CapturedDisplayAppendByteEstimate;
        async Task<long> NativeBytesAsync()
            => JsonSerializer.Deserialize<long>(Assert.IsType<string>(await browser.InvokeScript("providerWork.bytes")));
        var nativeBytes = await NativeBytesAsync();
        await browser.InvokeScript("providerWork.closed = true");
        for (var index = 0; index < count; index++)
        {
            await chat.History.WaitForProjectionCapacityAsync().WaitAsync(token);
            using (AgentChatProjectionBatch.Begin())
            {
                chat.History.Add(new()
                {
                    Role = ChatRole.Assistant, AssistantRunId = "source-locality",
                    Contents = [new FunctionCallContent($"source-{index}", "source-synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string('a', size) })],
                });
                chat.History.Add(new()
                {
                    Role = ChatRole.Tool, AssistantRunId = "source-locality",
                    Contents = [new FunctionResultContent($"source-{index}",
                        JsonSerializer.SerializeToElement(new { complete = new string('r', size) }))],
                });
            }
            await model.DrainHistoryAsync();
        }
        var initialRows = source.CapturedSourceRows - sourceRows;
        var initialCapture = source.CapturedSourceByteEstimate - sourceCapture;
        var initialMetadata = model.CapturedDisplayAppendByteEstimate - metadata;
        var initialNative = await NativeBytesAsync() - nativeBytes;
        Assert.Equal(count * 2, initialRows);
        var callIndex = first + (count - 1) * 2;
        var originalCall = Assert.IsType<FunctionCallContent>(chat.History[callIndex].Contents[0]);
        var originalResult = Assert.IsType<FunctionResultContent>(chat.History[callIndex + 1].Contents[0]);
        var models = model.HistorySlots.Select(slot => slot.Model).ToArray();
        var groups = model.HistorySlots.Select(slot => slot.Group).ToArray();
        var callSlot = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == callIndex);
        var group = Assert.IsType<ToolCallGroupHtmlModel>(callSlot.Group);
        Assert.Equal(count, group.CallCount);
        var callId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
            $"document.getElementById('{callSlot.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
        var pairId = callId[..^5];
        await browser.InvokeScript($$"""
            window.sourceOwners = {
              document, calls: Array.from(document.querySelectorAll('.chat-tool-call')),
              results: Array.from(document.querySelectorAll('.chat-tool-result')),
              group: document.getElementById('{{group.GroupId}}')
            };
            """);
        await using var frozen = await source.SubscribeAsync(_ => { }, token);
        var frozenPage = await frozen.ReadDisplayHistoryAsync(new() { Snapshot = frozen.Snapshot }, token);
        var frozenCall = Assert.Single(frozenPage.Messages,
            row => row.Message.Contents.OfType<FunctionCallContent>().Any(call => call.CallId == originalCall.CallId));
        var frozenResult = Assert.Single(frozenPage.Messages,
            row => row.Message.Contents.OfType<FunctionResultContent>().Any(result => result.CallId == originalCall.CallId));
        var oldCallReference = Assert.Single(frozenCall.ToolPayloads);
        var oldResultReference = Assert.Single(frozenResult.ToolPayloads);
        AssertContent(originalCall, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldCallReference }, token));
        AssertContent(originalResult, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldResultReference }, token));
        // Find also navigates. Keep its explicit window anchored at the original first row,
        // rather than intentionally evicting the owners whose identity this gate measures.
        Assert.Equal(0, await model.FindHistoryAsync("actual provider scaling input", 0, metadataOnly: true));
        var classification = model.HistoryMetadataVisits;
        var searches = model.HistorySourceSearchVisits;
        sourceCapture = source.CapturedSourceByteEstimate;
        metadata = model.CapturedDisplayAppendByteEstimate;
        nativeBytes = await NativeBytesAsync();
        AIContent[] changed =
        [
            new FunctionCallContent(originalCall.CallId, originalCall.Name,
                new Dictionary<string, object?> { ["complete"] = new string('c', size) }),
            new FunctionResultContent(originalCall.CallId,
                JsonSerializer.SerializeToElement(new { complete = new string('s', size) })),
        ];
        for (var offset = 0; offset < changed.Length; offset++)
        {
            await chat.History.WaitForProjectionCapacityAsync().WaitAsync(token);
            var index = callIndex + offset;
            chat.History.Replace(index, chat.History[index] with { Contents = [changed[offset]] });
            await model.DrainHistoryAsync();
            Assert.Same(graph, model.GraphRetirement);
            Assert.False(graph.IsCompleted);
            Assert.Equal(models, model.HistorySlots.Select(slot => slot.Model));
            Assert.Equal(groups, model.HistorySlots.Select(slot => slot.Group));
            Assert.Equal(count, group.CallCount);
            Assert.Equal(classification, model.HistoryMetadataVisits);
            Assert.Equal(0, await model.FindHistoryAsync("actual provider scaling input", 0, metadataOnly: true));
            Assert.Equal(++searches, model.HistorySourceSearchVisits);
            Assert.Equal("true", await browser.InvokeScript($$"""
                sourceOwners.document === document &&
                sourceOwners.group === document.getElementById('{{group.GroupId}}') &&
                sourceOwners.calls.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                sourceOwners.results.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                providerOwners.call === document.getElementById(providerOwners.call.id) &&
                providerOwners.result === document.getElementById(providerOwners.result.id) &&
                document.activeElement === providerOwners.focus &&
                window.getSelection().toString() === providerSelection
                """));
        }
        var changedCapture = source.CapturedSourceByteEstimate - sourceCapture;
        var changedMetadata = model.CapturedDisplayAppendByteEstimate - metadata;
        var changedNative = await NativeBytesAsync() - nativeBytes;
        Assert.Equal("0", await browser.InvokeScript("providerWork.exposedBodies"));
        AssertContent(originalCall, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldCallReference }, token));
        AssertContent(originalResult, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldResultReference }, token));
        var again = await frozen.ReadDisplayHistoryAsync(new() { Snapshot = frozen.Snapshot }, token);
        Assert.Equal(JsonSerializer.Serialize(frozenPage), JsonSerializer.Serialize(again));
        await using (var current = await source.SubscribeAsync(_ => { }, token))
        {
            var page = await current.ReadDisplayHistoryAsync(new() { Snapshot = current.Snapshot }, token);
            foreach (var (old, value) in new[] { (frozenCall, changed[0]), (frozenResult, changed[1]) })
            {
                var row = Assert.Single(page.Messages, row => row.Position == old.Position);
                Assert.Equal(old.Revision + 1, row.Revision);
                var reference = Assert.Single(row.ToolPayloads);
                Assert.Equal(row.Revision, reference.Revision);
                AssertContent(value, await current.ReadDisplayToolPayloadAsync(new()
                    { AgentSessionId = current.Snapshot.AgentSessionId, Payload = reference }, token));
            }
        }
        Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(originalCall));
        Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(originalResult));
        AssertContent(changed[0], chat.History[callIndex].Contents[0]);
        AssertContent(changed[1], chat.History[callIndex + 1].Contents[0]);
        await browser.InvokeScript($$"""
            providerWork.closed = false;
            for (const id of ['{{pairId}}-call', '{{pairId}}-result'])
              for (let node = document.getElementById(id); node; node = node.parentElement?.closest('details'))
                node.open = true;
            """);
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        for (var offset = 0; offset < changed.Length; offset++)
        {
            var target = pairId + (offset == 0 ? "-call" : "-result");
            await WaitForNativeHistoryConditionAsync(browser,
                $"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target') === " +
                JsonSerializer.Serialize(JsonSerializer.Serialize(changed[offset], options)));
            await AssertNativeToolPayloadAsync(browser, target, changed[offset],
                "complete: " + new string(offset == 0 ? 'c' : 's', size));
            await browser.InvokeScript($$"""
                providerCopy = undefined;
                document.getElementById('{{target}}').querySelector('.copy-gutter-btn').click();
                """);
            await WaitForNativeHistoryConditionAsync(browser, "providerCopy !== undefined");
            Assert.Equal("true", await browser.InvokeScript($$"""
                (() => {
                  const complete = document.getElementById('{{target}}').cloneNode(true);
                  complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                  return providerCopy === complete.innerText &&
                    providerCopy.includes({{JsonSerializer.Serialize("complete: " + new string(offset == 0 ? 'c' : 's', size))}});
                })()
                """));
        }
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        var structural = await this.ExerciseAcknowledgedStructuralSourceAsync(
            chat, model, browser, first, count, size);
        Assert.Equal(JsonSerializer.Serialize(frozenPage), JsonSerializer.Serialize(
            await frozen.ReadDisplayHistoryAsync(new() { Snapshot = frozen.Snapshot }, token)));
        AssertContent(originalCall, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldCallReference }, token));
        AssertContent(originalResult, await frozen.ReadDisplayToolPayloadAsync(new()
            { AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = oldResultReference }, token));
        var cost = new AddressedSourceCost(initialRows, initialCapture, initialMetadata, initialNative,
            changedCapture, changedMetadata, changedNative, structural);
        this.output.WriteLine($"SOURCE-REPLACE count={count}; body={size}; initial-source-rows={cost.InitialRows}; " +
            $"initial-capture-estimate={cost.InitialCapture}; initial-GUI-metadata-estimate={cost.InitialMetadata}; " +
            $"initial-native-UTF8={cost.InitialNative}; two-addressed-capture-estimate={cost.ChangedCapture}; " +
            $"two-addressed-GUI-metadata-estimate={cost.ChangedMetadata}; two-addressed-native-UTF8={cost.ChangedNative}; " +
            "reclassified=0; search-row-repairs=2; original models/groups/all native tool owners retained; exact frozen/current bodies complete.");
        return cost;
    }
}
