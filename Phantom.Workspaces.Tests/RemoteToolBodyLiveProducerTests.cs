using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyLive_HeldPublicationReceiptRetainsExactOldAndNewVersions(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 786432, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentToolBodySource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retired = new System.Collections.Concurrent.ConcurrentQueue<AgentDisplayToolPayloadReference>();
            await using var viewer = source.RetainToolBodyOwner(new(
                () => { captured.TrySetResult(); return receipt.Task; },
                references => { foreach (var reference in references) retired.Enqueue(reference); }));
            await using var reader = source.RetainToolBodyOwner(referencesOnly: true);
            var original = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents
                .Select(content => AgentDisplayHistorySerialization.LazyPayloadReference(content)!).ToArray();
            try
            {
                var changed = await scenario.ChangeBodiesAsync(false);
                await captured.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Empty(retired);
                Assert.Equal(4, scenario.Ownership().Bodies);
                var current = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents;
                AIContent[] originals = [scenario.Call, scenario.Result];
                for (var index = 0; index < original.Length; index++)
                {
                    var reads = await Task.WhenAll(
                        reader.ReadAsync(original[index], TestContext.Current.CancellationToken),
                        reader.ReadAsync(AgentDisplayHistorySerialization.LazyPayloadReference(current[index])!,
                            TestContext.Current.CancellationToken));
                    Assert.Equal(JsonSerializer.Serialize(originals[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(reads[0], AIJsonUtilities.DefaultOptions));
                    Assert.Equal(JsonSerializer.Serialize(changed[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(reads[1], AIJsonUtilities.DefaultOptions));
                }
                receipt.TrySetResult();
                await scenario.DrainBodyRetirementsAsync();
                Assert.Equal(original.OrderBy(reference => reference.ContentIndex),
                    retired.OrderBy(reference => reference.ContentIndex));
                Assert.Equal(2, scenario.Ownership().Bodies);
            }
            finally { receipt.TrySetResult(); }
        }, normalInitial: true, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyLive_PinnedVersionsApplyExplicitPressureWithoutFullBodyFallback(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 786432, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            await using var reader = Assert.IsAssignableFrom<IAgentToolBodySource>(source).RetainToolBodyOwner();
            var original = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents.Select(content =>
                Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
            Assert.Equal(2, scenario.Ownership().Bodies);
            var changed = await scenario.ChangeBodiesAsync(false);
            var current = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents.Select(content =>
                Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
            Assert.Equal(4, scenario.Ownership().Bodies);
            for (var index = 0; index < original.Length; index++)
            {
                var actual = await reader.ReadAsync(original[index], TestContext.Current.CancellationToken);
                AIContent expected = index == 0 ? scenario.Call : scenario.Result;
                Assert.Equal(JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));
            }
            for (var index = 0; index < current.Length; index++)
                Assert.Equal(JsonSerializer.Serialize(changed[index], AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(await reader.ReadAsync(current[index],
                        TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
            var waiting = scenario.ChangeBodiesAsync(true);
            await scenario.BodyPressureAsync().WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(current, Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents
                .Select(AgentDisplayHistorySerialization.LazyPayloadReference).ToArray());
            await reader.DisposeAsync();
            var next = await waiting;
            await scenario.DrainBodyRetirementsAsync();
            Assert.Equal(2, scenario.Ownership().Bodies);
            await using var exact = Assert.IsAssignableFrom<IAgentToolBodySource>(source)
                .RetainToolBodyOwner(referencesOnly: true);
            var admitted = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents;
            for (var index = 0; index < admitted.Count; index++)
                Assert.Equal(JsonSerializer.Serialize(next[index], AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(await exact.ReadAsync(
                        AgentDisplayHistorySerialization.LazyPayloadReference(admitted[index])!,
                        TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
        }, normalInitial: true, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyLive_ExactFrozenPinsAndCurrentModelReclaimSuccessiveVersions(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 131072, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentToolBodySource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            await using var reader = source.RetainToolBodyOwner(referencesOnly: true);
            var original = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents
                .Select(content => AgentDisplayHistorySerialization.LazyPayloadReference(content)!).ToArray();
            using var callPin = reader.RetainReference(original[0]);
            using var resultPin = reader.RetainReference(original[1]);
            for (var revision = 0; revision < 24; revision++)
            {
                var expected = await scenario.ChangeBodiesAsync(revision % 2 == 0);
                await scenario.DrainBodyRetirementsAsync();
                var current = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents;
                Assert.InRange(scenario.Ownership().Bodies, 2, 4);
                for (var index = 0; index < current.Count; index++)
                    Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await reader.ReadAsync(
                            AgentDisplayHistorySerialization.LazyPayloadReference(current[index])!,
                            TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
            }
            AIContent[] originals = [scenario.Call, scenario.Result];
            for (var index = 0; index < original.Length; index++)
                Assert.Equal(JsonSerializer.Serialize(originals[index], AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(await reader.ReadAsync(original[index],
                        TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
            callPin.Dispose();
            resultPin.Dispose();
            await scenario.DrainBodyRetirementsAsync();
            Assert.Equal(2, scenario.Ownership().Bodies);
            Assert.True(await scenario.RetireReferenceAsync(original[0]));
            Assert.True(await scenario.RetireReferenceAsync(original[0]));
            await Assert.ThrowsAsync<Phantom.Workspaces.Llm.Remote.RemoteAgentSessionException>(
                () => scenario.RetireReferenceAsync(original[0] with { ContentIndex = original[0].ContentIndex + 1 }));
            Assert.Equal(2, scenario.Ownership().Bodies);
        }, normalInitial: true, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 65536)]
    [InlineData(false, 131072)]
    [InlineData(true, 65536)]
    [InlineData(true, 131072)]
    public Task ProductionBodyLive_ActiveStartUpdateAndDeltaPublishMetadataBeforeCanonicalEncoding(
        bool reverse, int size)
        => WithNativeToolBodySnapshotAsync(reverse, size, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            var bodies = Assert.IsAssignableFrom<IAgentToolBodySource>(source);
            await using var reader = bodies.RetainToolBodyOwner();
            var references = new List<AgentDisplayToolPayloadReference[]>();
            List<AIContent[]> expected = [[scenario.Call, scenario.Result]];
            AgentDisplayToolPayloadReference[] CaptureReferences()
                => Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents.Select(content =>
                    Assert.IsType<AgentDisplayToolPayloadReference>(
                        AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
            references.Add(CaptureReferences());
            var start = scenario.MeasureStartedBodies();
            var update = await scenario.MeasureChangedBodiesAsync(false);
            expected.Add(update.Contents);
            references.Add(CaptureReferences());
            var delta = await scenario.MeasureChangedBodiesAsync(true);
            expected.Add(delta.Contents);
            references.Add(CaptureReferences());
            Assert.All(Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents, content =>
            {
                if (content is FunctionCallContent call) Assert.Null(call.Arguments);
                else Assert.Null(Assert.IsType<FunctionResultContent>(content).Result);
            });
            for (var version = 1; version < references.Count; version++)
                for (var content = 0; content < references[version].Length; content++)
                {
                    Assert.NotEqual(references[version - 1][content], references[version][content]);
                    Assert.Equal(references[version - 1][content].Revision + 1, references[version][content].Revision);
                    Assert.Equal(references[0][content].OriginId, references[version][content].OriginId);
                }
            var metadataEncoding = scenario.SourceEncoding();
            var metadataWire = scenario.TransportWork();
            var authorizedMainBytes = start.MainBodyBytes + update.MainBodyBytes + delta.MainBodyBytes;
            var authorizedWireBytes = start.WireBodyBytes + update.WireBodyBytes + delta.WireBodyBytes;
            Assert.InRange(metadataEncoding.Main - authorizedMainBytes, 1, 32768);
            Assert.InRange(metadataEncoding.Replay, 1, 16384);
            Assert.InRange(metadataWire.Bytes - authorizedWireBytes, 1, 65536);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"ACTIVE METADATA reverse={reverse}; body={size}; source={metadataEncoding.Main}; " +
                $"replay-encoded={metadataEncoding.Replay}; actual encoded wire=({metadataWire.Frames},{metadataWire.Bytes}); " +
                $"separate immutable running capture estimate={scenario.RunningCaptureEstimate()}; " +
                "initial/start/generic update/owned delta included; before any complete-body or canonical-replay demand");
            for (var version = 0; version < references.Count; version++)
                for (var content = 0; content < references[version].Length; content++)
                {
                    var actual = await reader.ReadAsync(references[version][content], TestContext.Current.CancellationToken);
                    Assert.Equal(JsonSerializer.Serialize(expected[version][content], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));
                }
            Assert.Equal(new string('b', size), scenario.Call.Arguments!["complete"]);
            Assert.Equal(new string('r', size), ((JsonElement)scenario.Result.Result!).GetProperty("complete").GetString());
            var replay = scenario.ReadCompleteCanonicalReplay();
            Assert.Contains(new string('b', size), replay, StringComparison.Ordinal);
            Assert.Contains(new string('r', size), replay, StringComparison.Ordinal);
            Assert.Contains("version-1:" + new string('c', size), replay, StringComparison.Ordinal);
            Assert.Contains("version-2:" + new string('s', size), replay, StringComparison.Ordinal);
            Assert.True(scenario.SourceEncoding().Replay > metadataEncoding.Replay);
            var retainedBodies = scenario.Ownership().Bodies;
            await scenario.PublishUnchangedBodyChangesAsync();
            var reordered = Assert.Single(scenario.Remote.RunningItems);
            Assert.Equal(2, reordered.Items.Count);
            Assert.Equal("complete ordinary live narration",
                Assert.IsType<TextContent>(Assert.Single(reordered.Items[0].Contents)).Text);
            Assert.Equal(references[^1], reordered.Items[1].Contents.Select(content =>
                AgentDisplayHistorySerialization.LazyPayloadReference(content)).ToArray());
            Assert.Equal(retainedBodies, scenario.Ownership().Bodies);
            TestContext.Current.TestOutputHelper.WriteLine(
                $"After explicit complete signed version reads and canonical replay: " +
                $"wire={scenario.TransportWork()}; replay-encoded={scenario.SourceEncoding().Replay}; " +
                "intentional full-body demand accounted separately");
        });
}
