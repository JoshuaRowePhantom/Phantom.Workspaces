using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBodyLive_FailedViewerReceiptStillRequestsActualOriginRetirement(bool failOriginSend)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(_ => { });
        var running = new AgentChatRunningItem();
        running.Items.Add(new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionResultContent("exact", "original")],
        });
        var fixture = await ProductionRecoveryFixture.CreateAsync(wire,
            normalProductionRequests: true, prepareRuntime: async runtime =>
            {
                var chat = Assert.IsType<AgentChat>(runtime.Chat);
                await chat.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) chat.RunningItems.Add(running);
                await chat.History.WaitForProjectionCapacityAsync();
            });
        var local = Assert.IsType<AgentChatPresentationSource>(
            fixture.Runtime.Chat.GetService(typeof(IAgentChatPresentationSource)));
        var failure = new InvalidOperationException("synthetic failed native publication receipt");
        var cleanupFailure = new IOException("synthetic failed origin retirement send");
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodySource = Assert.IsAssignableFrom<IAgentToolBodySource>(
            fixture.Remote.GetService(typeof(IAgentChatPresentationSource)));
        var viewer = bodySource.RetainToolBodyOwner(new(
            () => { captured.TrySetResult(); return Task.FromException(failure); }, _ => { }));
        var originReleases = 0;
        long retainedAtFailedSend = -1;
        wire.BeforeClientSendAsync = frame =>
        {
            if (frame.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } payload &&
                payload.TryGetProperty("type", out var type) && type.GetString() == "release-tool-body-origin")
            {
                Interlocked.Increment(ref originReleases);
                if (failOriginSend)
                {
                    retainedAtFailedSend = local.PrivateToolPayloadOwnership.Records;
                    throw cleanupFailure;
                }
            }
            return Task.CompletedTask;
        };
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type == "streaming-updated") received.TrySetResult();
        }
        fixture.Client.FrameReceived += Observe;
        try
        {
            var chat = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
            await chat.History.WaitForProjectionCapacityAsync();
            using (AgentChatProjectionBatch.Begin())
                running.Items[0] = running.Items[0] with
                {
                    Contents = [new FunctionResultContent("exact", "changed")],
                };
            await received.Task.WaitAsync(TestContext.Current.CancellationToken);
            await fixture.Remote.DrainAdmittedFramesAsync();
            await captured.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => fixture.Client.ToolBodies.DrainReferencesAsync()));
            await viewer.DisposeAsync();
            var actualFailure = await Assert.ThrowsAnyAsync<Exception>(
                () => fixture.Remote.DisposeAsync().AsTask());
            AssertOnlyInjectedFailure(actualFailure);
            if (failOriginSend)
                Assert.Contains(cleanupFailure, Leaves(actualFailure));
            Assert.Equal(1, originReleases);
            if (failOriginSend) Assert.Equal(2, retainedAtFailedSend);
            else
            {
                Assert.Equal(0, local.PrivateToolPayloadOwnership.Records);
                Assert.Equal(0, local.PrivateToolPayloadLeaseOwnership.Records);
            }
        }
        finally
        {
            fixture.Client.FrameReceived -= Observe;
            await viewer.DisposeAsync();
            AssertOnlyInjectedFailure(await Assert.ThrowsAnyAsync<Exception>(
                () => fixture.DisposeAsync().AsTask()));
            Assert.Equal(0, local.PrivateToolPayloadOwnership.Records);
            Assert.Equal(0, local.PrivateToolPayloadLeaseOwnership.Records);
        }

        void AssertOnlyInjectedFailure(Exception error)
        {
            var failures = Leaves(error).ToArray();
            Assert.Contains(failure, failures);
            Assert.All(failures, value => Assert.True(ReferenceEquals(failure, value) ||
                failOriginSend && ReferenceEquals(cleanupFailure, value)));
        }

        static IEnumerable<Exception> Leaves(Exception error)
            => error is AggregateException aggregate ? aggregate.InnerExceptions.SelectMany(Leaves)
                : error.InnerException is { } inner ? Leaves(inner) : [error];
    }
}
