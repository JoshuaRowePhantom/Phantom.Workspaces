extern alias ProductionRecovery;

using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed record SparseProducerCost(long FirstCapture, long InitialNative, long InitialMain, long InitialReplay,
        long CorrectionCapture, long CorrectionMetadata, long CorrectionReplay, long CorrectionNative,
        long CorrectionGuiCapture, long CorrectionContents,
        long PromotionNative, long PromotionCapture, long PromotionSerializedCharacters,
        long PromotionMain, long PromotionReplay, long ReorderNative, long ReorderMetadata, long ReorderReplay,
        long Disclosure);

    [Fact]
    public Task ProductionOwnedProducer_SparseMultiContentCorrectionsPreserveEveryNativeOwnerAndExactFrontier()
        => this.fixture.InvokeAsync(async () =>
        {
            var costs = new Dictionary<(int Count, int Size), SparseProducerCost>();
            var bodyCosts = new Dictionary<(int Count, int Size, int Index), (long Main, long Wire)>();
            foreach (var count in new[] { 64, 128 })
                foreach (var size in new[] { 65536, 131072 })
                    await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(false, size, async scenario =>
                    {
                        await using var native = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                        var token = TestContext.Current.CancellationToken;
                        var source = Assert.IsAssignableFrom<IAgentToolBodySource>(
                            scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                        await using var reader = source.RetainToolBodyOwner(referencesOnly: true);
                        var original = References(scenario.Remote);
                        Assert.Equal(count * 2, original.Length);
                        var producer = scenario.ReadProducerContents();
                        var pins = original.Select(reader.RetainReference).ToArray();
                        try
                        {
                            await native.Browser.InvokeScript("""
                                window.sparseOwners = {
                                  calls: Array.from(document.querySelectorAll('.chat-tool-call')),
                                  results: Array.from(document.querySelectorAll('.chat-tool-result'))
                                };
                                window.sparseBodyExposures = 0;
                                observeNativeReceiver(message => {
                                  if (['b', 'r', 'c', 's'].some(marker => message.includes(marker.repeat(65536))))
                                    sparseBodyExposures++;
                                });
                                """);
                            Assert.Equal(count.ToString(), await native.Browser.InvokeScript("sparseOwners.calls.length"));
                            Assert.Equal(count.ToString(), await native.Browser.InvokeScript("sparseOwners.results.length"));
                            await native.CaptureInteractionAsync();
                            var firstCapture = scenario.RunningCaptureEstimate();
                            var initialNative = await NativeBytesAsync();
                            var firstSource = scenario.SourceEncoding();
                            var canonicalBeforeCorrections = scenario.CanonicalSourceWork();
                            var guiCapture = native.Model.CapturedRunningInputBytes;
                            var deltaContents = native.Model.CapturedRunningDeltaContents;
                            var changed = new Dictionary<int, AIContent>();
                            var correctionBodyBytes = 0L;
                            foreach (var index in new[] { (count - 1) * 2, count * 2 - 1 })
                            {
                                var delivery = await scenario.MeasureOwnedCorrectionAsync(index);
                                changed.Add(index, delivery.Content);
                                correctionBodyBytes += delivery.MainBodyBytes;
                                bodyCosts.Add((count, size, index), (delivery.MainBodyBytes, delivery.WireBodyBytes));
                                this.output.WriteLine($"SPARSE LIVE count={count}; body={size}; index={index}; " +
                                    $"streaming-delta content MAIN={delivery.MainBodyBytes}; wire={delivery.WireBodyBytes}");
                                await native.Model.DrainHistoryAsync();
                                var current = References(scenario.Remote);
                                for (var content = 0; content < current.Length; content++)
                                    if (!changed.ContainsKey(content)) Assert.Equal(original[content], current[content]);
                                await native.AssertOwnersAsync();
                                await native.AssertInteractionAsync();
                                Assert.Equal("true", await native.Browser.InvokeScript("""
                                    sparseOwners.calls.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                                    sparseOwners.results.every(node => node.isConnected && node === document.getElementById(node.id))
                                    """));
                            }
                            var correctionCapture = scenario.RunningCaptureEstimate() - firstCapture;
                            var correctionMain = scenario.SourceEncoding().Main - firstSource.Main;
                            var correctionMetadata = correctionMain - correctionBodyBytes;
                            Assert.True(correctionMetadata > 0);
                            this.output.WriteLine($"SPARSE MAIN count={count}; body={size}; " +
                                $"total={correctionMain}; verified live content={correctionBodyBytes}; metadata={correctionMetadata}");
                            var correctionReplay = scenario.SourceEncoding().Replay - firstSource.Replay;
                            var correctionNative = await NativeBytesAsync() - initialNative;
                            var correctionGuiCapture = native.Model.CapturedRunningInputBytes - guiCapture;
                            var correctionContents = native.Model.CapturedRunningDeltaContents - deltaContents;
                            Assert.Equal(2, correctionContents);
                            Assert.Equal(canonicalBeforeCorrections, scenario.CanonicalSourceWork());
                            var currentReferences = References(scenario.Remote);
                            var disclosure = 0L;
                            foreach (var (index, value) in changed)
                            {
                                var old = await reader.ReadAsync(original[index], token);
                                AssertContent(producer[index], old);
                                var current = await reader.ReadAsync(currentReferences[index], token);
                                AssertContent(value, current);
                                disclosure += System.Text.Encoding.UTF8.GetByteCount(
                                    JsonSerializer.Serialize(old, AIJsonUtilities.DefaultOptions));
                                disclosure += System.Text.Encoding.UTF8.GetByteCount(
                                    JsonSerializer.Serialize(current, AIJsonUtilities.DefaultOptions));
                            }
                            var beforePromotion = await NativeBytesAsync();
                            var sourceBeforePromotion = scenario.SourceEncoding();
                            var canonicalBeforePromotion = scenario.CanonicalSourceWork();
                            await scenario.PromoteAsync();
                            await native.Model.DrainHistoryAsync();
                            var promotionNative = await NativeBytesAsync() - beforePromotion;
                            var canonicalAfterPromotion = scenario.CanonicalSourceWork();
                            var promotionCapture = canonicalAfterPromotion.Capture - canonicalBeforePromotion.Capture;
                            var promotionSerialized = canonicalAfterPromotion.SerializedCharacters -
                                canonicalBeforePromotion.SerializedCharacters;
                            var promotionMain = scenario.SourceEncoding().Main - sourceBeforePromotion.Main;
                            var promotionReplay = scenario.SourceEncoding().Replay - sourceBeforePromotion.Replay;
                            await native.AssertOwnersAsync();
                            await native.AssertInteractionAsync();
                            Assert.Empty(native.Model.RunningModels);
                            var history = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                            Assert.Equal(65, history.Length);
                            for (var index = 0; index < 64; index++)
                                Assert.Equal($"complete ordinary row {index:D4}",
                                    Assert.IsType<TextContent>(Assert.Single(history[index].Contents)).Text);
                            Assert.Equal(count * 2, history[^1].Contents.Count);
                            var subscription = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(
                                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                            for (var index = 0; index < producer.Length; index++)
                            {
                                var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                                    AgentDisplayHistorySerialization.LazyPayloadReference(history[^1].Contents[index]));
                                var complete = await subscription.ReadDisplayToolPayloadAsync(new()
                                {
                                    AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = reference,
                                }, token);
                                AssertContent(changed.GetValueOrDefault(index, producer[index]), complete);
                            }
                            foreach (var (index, _) in changed)
                                AssertContent(producer[index], await reader.ReadAsync(original[index], token));
                            var beforeReorder = await NativeBytesAsync();
                            var sourceBeforeReorder = scenario.SourceEncoding();
                            await scenario.ReorderCanonicalAsync(64, 0);
                            await native.Model.DrainHistoryAsync();
                            var moved = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                            Assert.Equal(count * 2, moved[0].Contents.Count);
                            Assert.Equal("complete ordinary row 0000",
                                Assert.IsType<TextContent>(Assert.Single(moved[1].Contents)).Text);
                            await native.AssertOwnersAsync();
                            await scenario.ReorderCanonicalAsync(0, 64);
                            await native.Model.DrainHistoryAsync();
                            Assert.Equal(canonicalAfterPromotion, scenario.CanonicalSourceWork());
                            var reordered = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                            Assert.Equal(JsonSerializer.Serialize(history), JsonSerializer.Serialize(reordered));
                            await native.AssertOwnersAsync();
                            await native.AssertInteractionAsync();
                            Assert.Equal("true", await native.Browser.InvokeScript("""
                                sparseOwners.calls.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                                sparseOwners.results.every(node => node.isConnected && node === document.getElementById(node.id))
                                """));
                            var reorderNative = await NativeBytesAsync() - beforeReorder;
                            var reorderMetadata = scenario.SourceEncoding().Main - sourceBeforeReorder.Main;
                            var reorderReplay = scenario.SourceEncoding().Replay - sourceBeforeReorder.Replay;
                            Assert.Equal("0", await native.Browser.InvokeScript("sparseBodyExposures"));
                            var cost = new SparseProducerCost(firstCapture, initialNative,
                                firstSource.Main, firstSource.Replay, correctionCapture,
                                correctionMetadata, correctionReplay, correctionNative, correctionGuiCapture, correctionContents,
                                promotionNative, promotionCapture, promotionSerialized,
                                promotionMain, promotionReplay, reorderNative, reorderMetadata, reorderReplay, disclosure);
                            costs.Add((count, size), cost);
                            this.output.WriteLine($"SPARSE ACTUAL count={count}; body={size}; {cost}; " +
                                "first immutable capture, sparse corrections and terminal promotion separate; " +
                                "accepted canonical serialized characters are not UTF8/heap bytes; " +
                                "full canonical disclosure follows the measured seam; not heap or total-history bounds");
                        }
                        finally
                        {
                            foreach (var pin in pins) pin.Dispose();
                        }

                        async Task<long> NativeBytesAsync()
                            => JsonSerializer.Deserialize<long>(Assert.IsType<string>(
                                await native.Browser.InvokeScript("nativeRecipientWork.bytes")));
                    }, normalInitial: true, retainOriginalBodies: false, ordinaryCount: 64, toolCount: count);
            foreach (var size in new[] { 65536, 131072 })
            {
                var n = costs[(64, size)];
                var twice = costs[(128, size)];
                Assert.InRange(twice.FirstCapture, n.FirstCapture, n.FirstCapture * 2 + 4096);
                Assert.InRange(twice.InitialNative, n.InitialNative, n.InitialNative * 2 + 16384);
                Assert.InRange(twice.InitialMain, n.InitialMain, n.InitialMain * 2 + 4096);
                Assert.InRange(twice.InitialReplay, n.InitialReplay, n.InitialReplay * 2 + 4096);
                Assert.InRange(twice.CorrectionCapture - n.CorrectionCapture, -4096, 4096);
                Assert.InRange(twice.CorrectionGuiCapture - n.CorrectionGuiCapture, -4096, 4096);
                Assert.InRange(twice.CorrectionMetadata - n.CorrectionMetadata, -4096, 4096);
                Assert.InRange(twice.CorrectionReplay - n.CorrectionReplay, -4096, 4096);
                Assert.InRange(twice.CorrectionNative - n.CorrectionNative, -16384, 16384);
                Assert.Equal(n.CorrectionContents, twice.CorrectionContents);
                Assert.InRange(twice.PromotionNative, n.PromotionNative, n.PromotionNative * 2 + 16384);
                Assert.InRange(twice.PromotionMain, n.PromotionMain, n.PromotionMain * 2 + 4096);
                Assert.InRange(twice.PromotionReplay, n.PromotionReplay, n.PromotionReplay * 2 + 4096);
                Assert.InRange(twice.PromotionCapture, n.PromotionCapture, n.PromotionCapture * 2 + 4096);
                Assert.InRange(twice.PromotionSerializedCharacters, n.PromotionSerializedCharacters,
                    n.PromotionSerializedCharacters * 2 + 4096);
                Assert.InRange(twice.ReorderNative, n.ReorderNative, n.ReorderNative * 2 + 16384);
                Assert.InRange(twice.ReorderMetadata - n.ReorderMetadata, -4096, 4096);
                Assert.InRange(twice.ReorderReplay - n.ReorderReplay, -4096, 4096);
            }
            foreach (var count in new[] { 64, 128 })
            {
                var n = costs[(count, 65536)];
                var twice = costs[(count, 131072)];
                foreach (var index in new[] { (count - 1) * 2, count * 2 - 1 })
                {
                    var small = bodyCosts[(count, 65536, index)];
                    var large = bodyCosts[(count, 131072, index)];
                    Assert.Equal(65536, large.Main - small.Main);
                    Assert.Equal(65536, large.Wire - small.Wire);
                }
                Assert.True(twice.FirstCapture > n.FirstCapture * 1.8);
                Assert.True(twice.CorrectionCapture > n.CorrectionCapture * 1.8);
                Assert.True(twice.PromotionCapture > n.PromotionCapture * 1.8);
                Assert.True(twice.PromotionSerializedCharacters > n.PromotionSerializedCharacters * 1.8);
                Assert.InRange(twice.CorrectionGuiCapture - n.CorrectionGuiCapture, -4096, 4096);
                Assert.InRange(twice.CorrectionMetadata - n.CorrectionMetadata, -4096, 4096);
                Assert.InRange(twice.CorrectionReplay - n.CorrectionReplay, -4096, 4096);
                Assert.InRange(twice.CorrectionNative - n.CorrectionNative, -16384, 16384);
                Assert.InRange(twice.PromotionMain - n.PromotionMain, -4096, 4096);
                Assert.InRange(twice.PromotionReplay - n.PromotionReplay, -4096, 4096);
                Assert.InRange(twice.ReorderMetadata - n.ReorderMetadata, -4096, 4096);
                Assert.InRange(twice.ReorderReplay - n.ReorderReplay, -4096, 4096);
                Assert.InRange(twice.ReorderNative - n.ReorderNative, -16384, 16384);
                Assert.True(twice.Disclosure > n.Disclosure * 1.8);
            }
        });
}
