extern alias ProductionRecovery;

using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed record GenericHistoricalCost(long FirstCapture, long FirstContentCharacters,
        long SourceCapture, long LeaseCapture, long NewContentCharacters, long StructuralCharacters,
        long ContentVisits, long ModelIndexVisits, long ReferencedParts, long ReferencedProjectionCharacters,
        long Main, long Native, long GuiMetadata, long Disclosure);

    [Fact]
    public Task GenericHistoricalReplacement_ImmutableNeighborsAndSameInstanceEditsKeepExactNativeOwnersAndFrozenVersions()
        => this.fixture.InvokeAsync(async () =>
        {
            var costs = new Dictionary<(int Count, int Size), GenericHistoricalCost>();
            foreach (var count in new[] { 64, 128 })
                foreach (var size in new[] { 65536, 131072 })
                    await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(false, size, async scenario =>
                    {
                        var token = TestContext.Current.CancellationToken;
                        await using var native = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                        var firstCapture = scenario.RunningCaptureEstimate();
                        var beforePromotion = scenario.GenericHistoryWork();
                        await scenario.PromoteAsync();
                        await native.Model.DrainHistoryAsync();
                        Assert.Empty(native.Model.RunningModels);
                        var firstContentCharacters = scenario.GenericHistoryWork().ContentCharacters - beforePromotion.ContentCharacters;
                        await native.CaptureInteractionAsync();
                        await using var frozen = await scenario.CaptureFrozenCanonicalAsync();
                        var frozenPage = await frozen.Store.ReadDisplayHistoryAsync(new() { Snapshot = frozen.Snapshot }, token);
                        var frozenRow = Assert.Single(frozenPage.Messages, row => row.ToolPayloads.Length == count * 2);
                        var originalNative = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                        var originalReferences = originalNative[^1].Contents.Select(content =>
                            Assert.IsType<AgentDisplayToolPayloadReference>(
                                AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
                        var originalContents = scenario.ReadProducerContents();
                        var originalTargetJson = JsonSerializer.Serialize<AIContent>(originalContents[^2], AIJsonUtilities.DefaultOptions);
                        var models = native.Model.HistorySlots.Select(slot => slot.Model).ToArray();
                        var groups = native.Model.HistorySlots.Select(slot => slot.Group).ToArray();
                        var classification = native.Model.HistoryMetadataVisits;
                        var indexed = models.Sum(model => model.ContentIndexVisits);
                        var rendered = models.Sum(model => model.ToolBindingRenderCount);
                        await native.Browser.InvokeScript("""
                            window.genericOwners = {
                              calls: Array.from(document.querySelectorAll('.chat-tool-call')),
                              results: Array.from(document.querySelectorAll('.chat-tool-result'))
                            };
                            window.genericBodyExposures = 0;
                            observeNativeReceiver(message => {
                              if (['b', 'r', 'c', 'd'].some(marker => message.includes(marker.repeat(65536))))
                                genericBodyExposures++;
                            });
                            """);
                        Assert.Equal(count.ToString(), await native.Browser.InvokeScript("genericOwners.calls.length"));
                        var rowIndex = Assert.Single(native.Model.HistorySlots,
                            slot => slot.Model.SourceIndex == 64).Model.SourceIndex;
                        var before = scenario.GenericHistoryWork();
                        var captureBefore = scenario.CanonicalSourceWork();
                        var mainBefore = scenario.SourceEncoding().Main;
                        var nativeBefore = await NativeBytesAsync();
                        var guiBefore = native.Model.CapturedDisplayAppendByteEstimate;
                        AgentDisplayToolPayloadReference? firstChangedReference = null;
                        string? firstChangedJson = null;
                        AIContent? final = null;
                        for (var edit = 0; edit < 2; edit++)
                        {
                            this.output.WriteLine($"GENERIC INTERACTION count={count}; body={size}; edit={edit}");
                            final = await scenario.ReplaceHistoricalContentAsync(rowIndex, count * 2 - 2, edit != 0);
                            await native.Model.DrainHistoryAsync();
                            var current = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                            Assert.Equal(65, current.Length);
                            Assert.Equal(count * 2, current[^1].Contents.Count);
                            for (var index = 0; index < current[^1].Contents.Count; index++)
                                if (index != count * 2 - 2)
                                    Assert.Equal(originalReferences[index],
                                        AgentDisplayHistorySerialization.LazyPayloadReference(current[^1].Contents[index]));
                            var subscription = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(
                                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                            var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                                AgentDisplayHistorySerialization.LazyPayloadReference(current[^1].Contents[^2]));
                            var complete = await subscription.ReadDisplayToolPayloadAsync(new()
                            {
                                AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = reference,
                            }, token);
                            AssertContent(final, complete);
                            Assert.Equal(originalTargetJson, JsonSerializer.Serialize(await frozen.Store.ReadDisplayToolPayloadAsync(new()
                            {
                                AgentSessionId = frozen.Snapshot.AgentSessionId, Payload = frozenRow.ToolPayloads[^2],
                            }, token), AIJsonUtilities.DefaultOptions));
                            if (edit == 0)
                            {
                                firstChangedReference = reference;
                                firstChangedJson = JsonSerializer.Serialize(complete, AIJsonUtilities.DefaultOptions);
                            }
                            else Assert.Equal(firstChangedJson, JsonSerializer.Serialize(await subscription.ReadDisplayToolPayloadAsync(new()
                            {
                                AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = firstChangedReference!,
                            }, token), AIJsonUtilities.DefaultOptions));
                            Assert.Equal(models, native.Model.HistorySlots.Select(slot => slot.Model));
                            Assert.Equal(groups, native.Model.HistorySlots.Select(slot => slot.Group));
                            Assert.Equal(classification, native.Model.HistoryMetadataVisits);
                            // A generic complete row still carries all structural content positions.
                            Assert.Equal(indexed + (long)(edit + 1) * count * 2,
                                models.Sum(model => model.ContentIndexVisits));
                            Assert.Equal(rendered, models.Sum(model => model.ToolBindingRenderCount));
                            await native.AssertOwnersAsync();
                            await native.AssertInteractionAsync();
                            Assert.Equal("true", await native.Browser.InvokeScript("""
                                genericOwners.calls.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                                genericOwners.results.every(node => node.isConnected && node === document.getElementById(node.id))
                                """));
                        }
                        var after = scenario.GenericHistoryWork();
                        var sourceCapture = scenario.CanonicalSourceWork().Capture - captureBefore.Capture;
                        var leaseCapture = after.LeaseCapture - before.LeaseCapture;
                        var contentCharacters = after.ContentCharacters - before.ContentCharacters;
                        var structuralCharacters = scenario.CanonicalSourceWork().SerializedCharacters -
                            captureBefore.SerializedCharacters - contentCharacters;
                        var contentVisits = after.SourceVisits - before.SourceVisits;
                        var referenced = after.ReferencedParts - before.ReferencedParts;
                        var referencedProjectionCharacters = after.ReferencedProjectionCharacters - before.ReferencedProjectionCharacters;
                        var main = scenario.SourceEncoding().Main - mainBefore;
                        var nativeBytes = await NativeBytesAsync() - nativeBefore;
                        var guiMetadata = native.Model.CapturedDisplayAppendByteEstimate - guiBefore;
                        Assert.Equal(count * 4, contentVisits);
                        Assert.Equal((count * 2 - 1) * 2, referenced);
                        Assert.Equal("0", await native.Browser.InvokeScript("genericBodyExposures"));
                        var again = await frozen.Store.ReadDisplayHistoryAsync(new() { Snapshot = frozen.Snapshot }, token);
                        Assert.Equal(JsonSerializer.Serialize(frozenPage), JsonSerializer.Serialize(again));
                        await native.Model.DrainHistoryAsync();
                        await native.Browser.EndBatchAsync();
                        var beforeDisclosure = await NativeBytesAsync();
                        var target = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                            await native.Browser.InvokeScript("genericOwners.calls[genericOwners.calls.length - 1].id")))!;
                        await native.Browser.InvokeScript($$"""
                            for (let node = document.getElementById('{{target}}'); node;
                              node = node.parentElement?.closest('details')) node.open = true;
                            """);
                        Assert.NotNull(final);
                        var completeBody = Assert.IsType<FunctionCallContent>(final).Arguments!["complete"]!.ToString()!;
                        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
                        await WaitForNativeHistoryConditionAsync(native.Browser,
                            $"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target') === " +
                            JsonSerializer.Serialize(JsonSerializer.Serialize(final, options)));
                        await AssertNativeToolPayloadAsync(native.Browser, target, final, "complete: " + completeBody);
                        await native.Browser.InvokeScript($$"""
                            nativeRecipientCopy = undefined;
                            document.getElementById('{{target}}').querySelector('.copy-gutter-btn').click();
                            """);
                        await WaitForNativeHistoryConditionAsync(native.Browser, "nativeRecipientCopy !== undefined");
                        Assert.Equal("true", await native.Browser.InvokeScript($$"""
                            (() => {
                              const complete = document.getElementById('{{target}}').cloneNode(true);
                              complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                              return nativeRecipientCopy === complete.innerText &&
                                nativeRecipientCopy.includes({{JsonSerializer.Serialize(completeBody)}});
                            })()
                            """));
                        await native.Model.DrainHistoryAsync();
                        await native.Browser.EndBatchAsync();
                        var disclosure = await NativeBytesAsync() - beforeDisclosure;
                        await native.AssertOwnersAsync();
                        var cost = new GenericHistoricalCost(firstCapture, firstContentCharacters, sourceCapture,
                            leaseCapture, contentCharacters, structuralCharacters, contentVisits,
                            models.Sum(model => model.ContentIndexVisits) - indexed, referenced, referencedProjectionCharacters,
                            main, nativeBytes, guiMetadata, disclosure);
                        costs.Add((count, size), cost);
                        this.output.WriteLine($"GENERIC ACTUAL count={count}; body={size}; {cost}; " +
                            "real historical Replace and mutable same-instance edit; first full work and intentional disclosure separate; " +
                            "canonical characters are not UTF8/heap; whole-row structural visits are explicit");

                        async Task<long> NativeBytesAsync() => JsonSerializer.Deserialize<long>(
                            Assert.IsType<string>(await native.Browser.InvokeScript("nativeRecipientWork.bytes")));
                    }, normalInitial: true, retainOriginalBodies: false, ordinaryCount: 64,
                        toolCount: count, immutableBodies: true);
            foreach (var size in new[] { 65536, 131072 })
            {
                var n = costs[(64, size)];
                var twice = costs[(128, size)];
                Assert.InRange(twice.FirstCapture, n.FirstCapture, n.FirstCapture * 2 + 4096);
                Assert.InRange(twice.FirstContentCharacters, n.FirstContentCharacters, n.FirstContentCharacters * 2 + 4096);
                Assert.InRange(twice.SourceCapture - n.SourceCapture, -4096, 4096);
                Assert.InRange(twice.LeaseCapture - n.LeaseCapture, -4096, 4096);
                Assert.InRange(twice.NewContentCharacters - n.NewContentCharacters, -4096, 4096);
                Assert.Equal(n.ContentVisits * 2, twice.ContentVisits);
                Assert.Equal(n.ModelIndexVisits * 2, twice.ModelIndexVisits);
                Assert.InRange(twice.StructuralCharacters, n.StructuralCharacters, n.StructuralCharacters * 2 + 4096);
                Assert.InRange(twice.ReferencedProjectionCharacters, n.ReferencedProjectionCharacters,
                    n.ReferencedProjectionCharacters * 2 + 4096);
                Assert.InRange(twice.Main, n.Main, n.Main * 2 + 4096);
                Assert.InRange(twice.GuiMetadata, n.GuiMetadata, n.GuiMetadata * 2 + 4096);
                Assert.InRange(twice.Native, n.Native, n.Native * 2 + 16384);
            }
            foreach (var count in new[] { 64, 128 })
            {
                var n = costs[(count, 65536)];
                var twice = costs[(count, 131072)];
                Assert.True(twice.SourceCapture > n.SourceCapture * 1.8);
                Assert.True(twice.LeaseCapture > n.LeaseCapture * 1.8);
                Assert.True(twice.NewContentCharacters > n.NewContentCharacters * 1.8);
                Assert.Equal(n.ContentVisits, twice.ContentVisits);
                Assert.Equal(n.ModelIndexVisits, twice.ModelIndexVisits);
                Assert.InRange(twice.StructuralCharacters - n.StructuralCharacters, -4096, 4096);
                Assert.InRange(twice.ReferencedProjectionCharacters - n.ReferencedProjectionCharacters, -4096, 4096);
                Assert.InRange(twice.Main - n.Main, -4096, 4096);
                Assert.InRange(twice.GuiMetadata - n.GuiMetadata, -4096, 4096);
                Assert.InRange(twice.Native - n.Native, -16384, 16384);
                Assert.True(twice.Disclosure > n.Disclosure * 1.8);
            }
        });
}
