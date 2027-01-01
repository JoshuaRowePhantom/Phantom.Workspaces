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
    public Task ProductionBodyHistory_CompletionRetiresUnpinnedVersionsAfterActualReplayEviction(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 131072, async scenario =>
        {
            for (var revision = 0; revision < 24; revision++)
            {
                await scenario.ChangeBodiesAsync(revision % 2 == 0);
                await scenario.DrainBodyRetirementsAsync();
            }
            await scenario.PromoteAsync();
            await scenario.DrainBodyRetirementsAsync();
            Assert.Empty(scenario.Remote.RunningItems);
            Assert.Equal(0, scenario.Ownership().Bodies);
            Assert.All(scenario.Remote.History.Last().Contents, content =>
                Assert.Null(Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content)).OriginId));
        }, normalInitial: true, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ProductionBodyHistory_CompletionTransfersToExactCanonicalBodiesWhileFrozenPrivateReadsSurvive(
        bool reverse, bool incremental = false)
        => WithNativeToolBodySnapshotAsync(reverse, 131072, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            await using var oldReader = Assert.IsAssignableFrom<IAgentToolBodySource>(source)
                .RetainToolBodyOwner(referencesOnly: true);
            var original = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents
                .Select(content => AgentDisplayHistorySerialization.LazyPayloadReference(content)!).ToArray();
            using var callPin = oldReader.RetainReference(original[0]);
            using var resultPin = oldReader.RetainReference(original[1]);
            var changed = await scenario.ChangeBodiesAsync(true);
            await scenario.DrainBodyRetirementsAsync();
            var before = scenario.SourceEncoding();
            if (incremental) await scenario.PromotePrefixAsync();
            await scenario.PromoteAsync();
            Assert.Empty(scenario.Remote.RunningItems);
            var completed = scenario.Remote.History.Last();
            var references = completed.Contents
                .Select(content => Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
            Assert.All(references, reference => Assert.Null(reference.OriginId));
            Assert.All(completed.Contents, content =>
            {
                if (content is FunctionCallContent call) Assert.Null(call.Arguments);
                else Assert.Null(Assert.IsType<FunctionResultContent>(content).Result);
            });
            Assert.InRange(scenario.SourceEncoding().Main - before.Main, 1, 16384);
            Assert.InRange(scenario.SourceEncoding().Replay - before.Replay, 0, 8192);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Canonical handoff reverse={reverse}; incremental={incremental}; " +
                $"source MAIN={scenario.SourceEncoding().Main - before.Main}; " +
                $"replay metadata encoder={scenario.SourceEncoding().Replay - before.Replay}; " +
                "before deliberate complete canonical/frozen body reads");
            await using var history = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
            for (var index = 0; index < references.Length; index++)
            {
                var canonical = await history.ReadDisplayToolPayloadAsync(new()
                {
                    AgentSessionId = history.Snapshot.AgentSessionId, Payload = references[index],
                }, TestContext.Current.CancellationToken);
                Assert.Equal(JsonSerializer.Serialize(changed[index], AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(canonical, AIJsonUtilities.DefaultOptions));
                AIContent expected = index == 0 ? scenario.Call : scenario.Result;
                Assert.Equal(JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(await oldReader.ReadAsync(original[index],
                        TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
            }
            await scenario.DrainBodyRetirementsAsync();
            Assert.Equal(2, scenario.Ownership().Bodies);
        }, normalInitial: true, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 65536)]
    [InlineData(false, 131072)]
    [InlineData(true, 65536)]
    [InlineData(true, 131072)]
    public Task ProductionBodyHistory_IndependentAppendUsesExactCanonicalOccurrencesWithoutPrivateCaptures(
        bool reverse, int size)
        => WithNativeToolBodySnapshotAsync(reverse, size, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            await using var history = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
            var ownership = scenario.Ownership();
            var occurrences = new HashSet<string>();
            foreach (var transient in new[] { false, true })
            {
                var before = scenario.SourceEncoding();
                var expected = await scenario.AppendHistoryAsync(transient);
                var appended = scenario.Remote.History.Last();
                Assert.InRange(scenario.SourceEncoding().Main - before.Main, 1, 8192);
                Assert.InRange(scenario.SourceEncoding().Replay - before.Replay, 0, 8192);
                TestContext.Current.TestOutputHelper!.WriteLine(
                    $"Independent history reverse={reverse}; transient={transient}; body={size}; " +
                    $"source MAIN={scenario.SourceEncoding().Main - before.Main}; " +
                    $"replay metadata encoder={scenario.SourceEncoding().Replay - before.Replay}; " +
                    "before deliberate complete canonical body reads");
                for (var index = 0; index < expected.Length; index++)
                {
                    var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                        AgentDisplayHistorySerialization.LazyPayloadReference(appended.Contents[index]));
                    Assert.Null(reference.OriginId);
                    if (index == 0) Assert.True(occurrences.Add(reference.Occurrence));
                    TestContext.Current.TestOutputHelper!.WriteLine(
                        $"Independent history body read entering: transient={transient}; index={index}; occurrence={reference.Occurrence}");
                    var actual = await history.ReadDisplayToolPayloadAsync(new()
                    {
                        AgentSessionId = history.Snapshot.AgentSessionId, Payload = reference,
                    }, TestContext.Current.CancellationToken);
                    TestContext.Current.TestOutputHelper!.WriteLine(
                        $"Independent history body read completed: transient={transient}; index={index}; occurrence={reference.Occurrence}");
                    Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));
                }
                Assert.Equal(ownership, scenario.Ownership());
            }
            TestContext.Current.TestOutputHelper!.WriteLine("Independent history subscription retirement entering");
        }, normalInitial: true, retainOriginalBodies: false, diagnostics: true);
}
