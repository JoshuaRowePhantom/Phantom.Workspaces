#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Channels;
using AgentSchema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.SlashCommands;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;
using ProtocolReplayCursor = Phantom.Workspaces.Llm.Remote.ReplayCursor;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteAgentSessionHostTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConditionalDetach_ConcurrentSubmissionOrder_OnlyIdleExactEpochReleases(bool submitFirst, bool keepAttached)
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"release","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        var held = chat.QueueManager.CreateInputQueue("Held", AgentInputQueueImmediacy.Held);
        await using var runtime = new RemoteAgentSessionLease("session", 1,
            new RuntimeEpoch { Value = Guid.NewGuid() }, chat, false, Snapshot);
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "idle-close", Channel = channel,
        });
        var command = new DetachIfIdleCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = runtime.Epoch,
            KeepAttached = keepAttached,
        };
        if (submitFirst)
            chat.EnqueueUserMessage("accepted first", held);
        Assert.False(await attachment.TryReleaseIdleAsync(command with
        {
            RuntimeEpoch = new RuntimeEpoch { Value = Guid.NewGuid() },
        }));
        Assert.Equal(1, runtime.ViewerCount);
        var released = await attachment.TryReleaseIdleAsync(command);
        Assert.Equal(!submitFirst, released);
        Assert.Equal(submitFirst || keepAttached ? 1 : 0, runtime.ViewerCount);
        if (!submitFirst)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync());
            Assert.Equal("command-completed", frame.Type);
            if (keepAttached)
            {
                chat.EnqueueUserMessage("other viewer remains", held);
                Assert.Single(held.Queue.Items);
                Assert.False(runtime.HasTerminated);
            }
            else
            {
                Assert.Throws<ObjectDisposedException>(() => chat.EnqueueUserMessage("too late", held));
                Assert.True(runtime.HasTerminated);
            }
        }
        else
            Assert.Single(held.Queue.Items);
    }

    [Fact]
    public async Task OpenAsync_Start_CreatesOneRuntimeAndSnapshot()
    {
        await using var fixture = new HostFixture(started: false);
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Start));
        Assert.Equal(1, fixture.FactoryStarts);
        Assert.Equal(1, fixture.Runtime.ViewerCount);
        Assert.Contains("session-snapshot", (await fixture.Channel.Output.ReadAsync()).GetRawText());
    }

    [Fact]
    public async Task OpenAsync_StartOrAttachConcurrent_CreatesOneRuntime()
    {
        await using var fixture = new HostFixture(started: false);
        var first = fixture.Host.OpenAsync(fixture.Request(
            AgentSessionOpenIntent.StartOrAttach, new DuplexChannel(), "first"));
        var second = fixture.Host.OpenAsync(fixture.Request(
            AgentSessionOpenIntent.StartOrAttach, new DuplexChannel(), "second"));
        await using var a = await first;
        await using var b = await second;
        Assert.Equal(1, fixture.FactoryStarts);
        Assert.Equal(2, fixture.Runtime.ViewerCount);
    }

    [Fact]
    public async Task GetStatusAsync_AuthorizedPeer_ReturnsRunningOrNotRunningWithoutAttaching()
    {
        await using var fixture = new HostFixture(started: false);
        Assert.Equal(AgentSessionRemoteStatus.NotRunning, await fixture.Host.GetStatusAsync(
            Peer(), Open(AgentSessionOpenIntent.Status)));
        await fixture.StartRuntimeAsync();
        Assert.Equal(AgentSessionRemoteStatus.Running, await fixture.Host.GetStatusAsync(
            Peer(), Open(AgentSessionOpenIntent.Status)));
        Assert.Equal(0, fixture.Runtime.ViewerCount);
    }

    [Fact]
    public async Task OpenAsync_ReconnectCoveredCursor_ReplaysWithoutSnapshotOrRelaunch()
    {
        await using var fixture = new HostFixture();
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true });
        var cursor = new ProtocolReplayCursor { Epoch = fixture.Runtime.Epoch, Sequence = 0 };
        await using var attachment = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, cursor: cursor));
        var wire = (await fixture.Channel.Output.ReadAsync()).GetRawText();
        Assert.Contains("busy-changed", wire);
        Assert.DoesNotContain("session-snapshot", wire);
        Assert.Equal(0, fixture.FactoryStarts);
    }

    [Fact]
    public async Task OpenAsync_ReconnectUnprovenCursor_ReturnsSnapshotWithoutRestartHandoffOrRelaunch()
    {
        await using var fixture = new HostFixture();
        var cursor = new ProtocolReplayCursor { Epoch = new RuntimeEpoch { Value = Guid.NewGuid() }, Sequence = 0 };
        await using var attachment = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, cursor: cursor));
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("session-snapshot", frame.Type);
        Assert.Equal(fixture.Runtime.Epoch, frame.RuntimeEpoch);
        Assert.Null(frame.ReplayResetCursor);
        Assert.Equal(0, fixture.FactoryStarts);
    }

    [Fact]
    public async Task OpenAsync_InitialWriteBlocked_DeltaAndTerminalArePublishedAfterSnapshotInSequence()
    {
        await using var fixture = new HostFixture();
        await using var channel = new InitialWriteBlockingChannel();
        var request = new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with
            {
                AttachmentToken = "staged",
            },
            Channel = channel,
        };

        var open = fixture.Host.OpenAsync(request);
        await channel.InitialWriteStarted;

        var delta = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true }).AsTask();
        var terminal = fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "runtime-stopped",
            CompletionState = JsonSerializer.SerializeToElement(new { stopped = true }),
        }).AsTask();

        Assert.False(channel.Output.TryRead(out _));
        channel.AllowInitialWrite();
        await using var attachment = await open;
        await Task.WhenAll(delta, terminal);

        var frames = new[]
        {
            AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync()),
            AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync()),
            AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync()),
        };
        Assert.Collection(
            frames,
            frame => Assert.Equal("session-snapshot", frame.Type),
            frame => Assert.Equal("busy-changed", frame.Type),
            frame => Assert.Equal("session-terminal", frame.Type));
        Assert.Equal(
            frames.Select(frame => frame.Sequence).Order().ToArray(),
            frames.Select(frame => frame.Sequence).ToArray());
    }

    [Fact]
    public async Task OpenAsync_MultipleStagedAttachments_EachPublishesInitialFrameFirst()
    {
        await using var fixture = new HostFixture();
        await using var firstChannel = new InitialWriteBlockingChannel();
        await using var secondChannel = new InitialWriteBlockingChannel();
        var firstOpen = fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with { AttachmentToken = "first-staged" },
            Channel = firstChannel,
        });
        await firstChannel.InitialWriteStarted;
        var secondOpen = fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with { AttachmentToken = "second-staged" },
            Channel = secondChannel,
        });
        await secondChannel.InitialWriteStarted;
        var delta = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true }).AsTask();

        Assert.False(firstChannel.Output.TryRead(out _));
        Assert.False(secondChannel.Output.TryRead(out _));
        secondChannel.AllowInitialWrite();
        firstChannel.AllowInitialWrite();
        await using var first = await firstOpen;
        await using var second = await secondOpen;
        await delta;

        var firstFrames = await ReadFramesAsync(firstChannel.Output, 4);
        var secondFrames = await ReadFramesAsync(secondChannel.Output, 2);
        Assert.Equal("session-snapshot", firstFrames[0].Type);
        Assert.Equal("busy-changed", firstFrames[^1].Type);
        Assert.Equal("session-snapshot", secondFrames[0].Type);
        Assert.Equal("busy-changed", secondFrames[^1].Type);
        AssertOrdered(firstFrames);
        AssertOrdered(secondFrames);
    }

    [Fact]
    public async Task OpenAsync_InitialWriteFails_ReleasesStagedViewer()
    {
        await using var fixture = new HostFixture();
        await using var channel = new InitialWriteThrowingChannel();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
            {
                Peer = Peer(),
                OpenRequest = Open(AgentSessionOpenIntent.Attach) with
                {
                    AttachmentToken = "failed-staged",
                },
                Channel = channel,
            }));

        Assert.Equal(0, fixture.Runtime.ViewerCount);
        Assert.False(fixture.Runtime.IsFenced);
    }

    [Fact]
    public async Task OpenAsync_InitialWriteCancelled_ReleasesStagedViewer()
    {
        await using var fixture = new HostFixture();
        await using var channel = new InitialWriteBlockingChannel();
        using var cancellation = new CancellationTokenSource();
        var open = fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with
            {
                AttachmentToken = "cancelled-staged",
            },
            Channel = channel,
        }, cancellation.Token);
        await channel.InitialWriteStarted;

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
        Assert.Equal(0, fixture.Runtime.ViewerCount);
        Assert.False(fixture.Runtime.IsFenced);
    }

    [Fact]
    public Task OpenAsync_BufferedWriteFailsAfterSnapshot_ReleasesStagedViewer()
        => AssertBufferedWriteFailureAsync(pausePreparation: false, afterActivation: false);

    [Fact]
    public Task OpenAsync_DelayedDeltaPreparation_WaitsForStagedAdmissionBeforeReleasingSnapshot()
        => AssertBufferedWriteFailureAsync(pausePreparation: true, afterActivation: false);

    [Fact]
    public Task OpenAsync_DeltaWriteFailsAfterActivation_FaultsPublicationWithoutRetroactivelyFailingOpen()
        => AssertBufferedWriteFailureAsync(pausePreparation: false, afterActivation: true);

    private static async Task AssertBufferedWriteFailureAsync(bool pausePreparation, bool afterActivation)
    {
        var fixture = new HostFixture();
        var channel = new BufferedWriteThrowingChannel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var allowPreparation = new ManualResetEventSlim(!pausePreparation);
        var preparationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faults = new ConcurrentQueue<RemoteSessionFaultRecord>();
        fixture.Host.FaultObservations = faults;
        Task<RemoteAgentAttachmentLease>? open = null;
        Task? delta = null;
        CancellationTokenRegistration disconnectRegistration = default;
        var cleanupFailures = new List<Exception>();
        var correlationId = Guid.NewGuid();
        var value = new BusyChangedEvent { IsBusy = true };
        var primary = await Record.ExceptionAsync(async () =>
        {
            open = fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
            {
                Peer = Peer(),
                OpenRequest = Open(AgentSessionOpenIntent.Attach) with
                {
                    AttachmentToken = "buffer-failed-staged",
                },
                Channel = channel,
            }, cancellation.Token);
            await channel.InitialWriteStarted.WaitAsync(cancellation.Token);
            disconnectRegistration = fixture.Runtime.GetReceiveCancellationToken("buffer-failed-staged", 1)
                .Register(() => disconnected.TrySetResult());

            if (afterActivation)
            {
                channel.AllowInitialWrite();
                var attachment = await open;
                Assert.True(open.IsCompletedSuccessfully);
                Assert.Equal(1, attachment.Generation);
                Assert.Equal(1, fixture.Runtime.ViewerCount);
            }

            fixture.Runtime.BeforePublicationSerialization = held =>
            {
                Assert.False(held);
                preparationEntered.TrySetResult();
                // This seam runs on the ordered worker outside the lease gate, never the UI thread.
                allowPreparation.Wait(cancellation.Token);
            };
            delta = fixture.Runtime.PublishAsync(value, correlationId, cancellation.Token).AsTask();
            await preparationEntered.Task.WaitAsync(cancellation.Token);
            var prepared = fixture.Runtime.DrainPublicationsAsync();
            if (pausePreparation)
            {
                Assert.False(prepared.IsCompleted);
                Assert.False(open.IsCompleted);
                Assert.False(delta.IsCompleted);
                Assert.False(channel.Output.TryRead(out _));
                allowPreparation.Set();
            }

            // This drains preparation/QueueUnderLock, not transport writes blocked by the snapshot.
            await prepared.WaitAsync(cancellation.Token);
            fixture.Runtime.BeforePublicationSerialization = null;
            if (!afterActivation)
            {
                Assert.False(open.IsCompleted);
                Assert.False(delta.IsCompleted);
                Assert.False(channel.Output.TryRead(out _));
                channel.AllowInitialWrite();
                Assert.Same(channel.Failure, await Assert.ThrowsAsync<InvalidOperationException>(() => open));
            }

            Assert.Same(channel.Failure, await Assert.ThrowsAsync<InvalidOperationException>(() => delta));
            await disconnected.Task.WaitAsync(cancellation.Token);
            var publisherFault = Assert.Single(faults, item => item.Boundary == "lease-publisher");
            Assert.Same(channel.Failure, publisherFault.Error);
            Assert.Same(channel, publisherFault.Channel);
            Assert.Equal("buffer-failed-staged", publisherFault.AttachmentToken);
            Assert.Equal(1, publisherFault.AttachmentGeneration);
            Assert.Equal(1, publisherFault.OwnershipGeneration);
            Assert.Equal(fixture.Runtime.Epoch, publisherFault.Epoch);
            Assert.NotNull(publisherFault.PublicationReceipt);
            Assert.Same(channel.Failure, Assert.Single(publisherFault.PublicationReceipt.Exception!.InnerExceptions));
            Assert.NotNull(publisherFault.Receipt);
            await publisherFault.Receipt.WaitAsync(cancellation.Token);
            Assert.True(publisherFault.Receipt.IsCompletedSuccessfully);
            Assert.Equal(channel.FailedFrame.GetRawText(), publisherFault.Raw!.Value.GetRawText());

            var snapshot = AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync(cancellation.Token));
            var failed = AgentSessionProtocolCodec.DeserializeFrame(channel.FailedFrame);
            Assert.Equal("session-snapshot", snapshot.Type);
            Assert.Equal(fixture.Runtime.Epoch, snapshot.RuntimeEpoch);
            Assert.Equal(snapshot.Sequence + 1, failed.Sequence);
            Assert.Equal(correlationId, failed.CorrelationId);
            Assert.Equal(
                AgentSessionProtocolCodec.SerializeFrame(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                        fixture.Runtime.Epoch, failed.Sequence, correlationId, value)).GetRawText(),
                channel.FailedFrame.GetRawText());
            Assert.False(channel.Output.TryRead(out _));
            Assert.Equal(0, fixture.Runtime.ViewerCount);
            Assert.False(fixture.Runtime.IsFenced);
            Assert.False(fixture.Runtime.HasTerminated);
            Assert.Equal(AgentSessionRemoteStatus.Running, await fixture.Host.GetStatusAsync(
                Peer(), Open(AgentSessionOpenIntent.Status), cancellation.Token));
            if (afterActivation)
            {
                Assert.True(open.IsCompletedSuccessfully);
                Assert.DoesNotContain(faults, item => item.Boundary == "host-open/pre-abort");
                var attachment = await open;
                Assert.Throws<ObjectDisposedException>(attachment.EnsureConnected);
                var released = attachment.Released;
                await attachment.ReleaseExplicitlyAsync();
                await released.WaitAsync(cancellation.Token);
            }
            else
                Assert.Same(channel.Failure, Assert.Single(
                    faults, item => item.Boundary == "host-open/pre-abort").Error);
        });
        try
        {
            if (primary is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
        finally
        {
            fixture.Runtime.BeforePublicationSerialization = null;
            allowPreparation.Set();
            channel.AllowInitialWrite();
            cancellation.Cancel();
            disconnectRegistration.Dispose();
            foreach (var task in new Task?[] { open, delta })
            {
                if (task is null) continue;
                var error = await Record.ExceptionAsync(() => task);
                if (error is not null && !ReferenceEquals(error, channel.Failure)
                    && !(error is OperationCanceledException canceled
                        && canceled.CancellationToken == cancellation.Token))
                    cleanupFailures.Add(error);
            }
            if (open?.IsCompletedSuccessfully == true)
            {
                var attachment = await open;
                var error = await Record.ExceptionAsync(() => attachment.DisposeAsync().AsTask());
                if (error is not null) cleanupFailures.Add(error);
            }
            foreach (var dispose in new Func<Task>[]
            {
                () => fixture.DisposeAsync().AsTask(),
                () => channel.DisposeAsync().AsTask(),
            })
            {
                var error = await Record.ExceptionAsync(dispose);
                if (error is not null) cleanupFailures.Add(error);
            }
            if (cleanupFailures.Count != 0)
                throw new AggregateException("Buffered-write test cleanup failed.",
                    primary is null ? cleanupFailures : new[] { primary }.Concat(cleanupFailures));
        }
    }

    [Fact]
    public async Task AttachAndCapture_DetachedDuringStaging_DropsQueuedFramesAndReservation()
    {
        await using var runtime = Runtime(background: true);
        await using var channel = new DuplexChannel();
        var initial = await runtime.AttachAndCaptureInitialStateAsync(
            new AttachRemoteAgentSessionRequest
            {
                AttachmentToken = "detached-staged",
                Channel = channel,
            });
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforePublicationSerialization = _ => preparing.TrySetResult();
        var queued = runtime.PublishAsync(new BusyChangedEvent { IsBusy = true }).AsTask();
        await preparing.Task;
        await runtime.DrainPublicationsAsync();
        runtime.BeforePublicationSerialization = null;

        await initial.Attachment.ReleaseExplicitlyAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => initial.Attachment.ActivateAsync().AsTask());
        Assert.Equal(0, runtime.ViewerCount);
        Assert.False(runtime.IsFenced);
    }

    [Fact]
    public async Task AttachAndCapture_TransportLostDuringStaging_AbortsQueuedFramesAndReservation()
    {
        await using var runtime = Runtime(background: true);
        await using var channel = new DuplexChannel();
        var initial = await runtime.AttachAndCaptureInitialStateAsync(
            new AttachRemoteAgentSessionRequest
            {
                AttachmentToken = "lost-staged",
                Channel = channel,
            });
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforePublicationSerialization = _ => preparing.TrySetResult();
        var queued = runtime.PublishAsync(new BusyChangedEvent { IsBusy = true }).AsTask();
        await preparing.Task;
        await runtime.DrainPublicationsAsync();
        runtime.BeforePublicationSerialization = null;

        await initial.Attachment.MarkTransportLostAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => initial.Attachment.ActivateAsync().AsTask());
        await initial.Attachment.AbortOpenAsync();
        Assert.Equal(0, runtime.ViewerCount);
        Assert.False(runtime.IsFenced);
    }

    [Fact]
    public async Task OpenAsync_RuntimeFencedDuringInitialWrite_FlushesTerminalThenRejectsOldLease()
    {
        await using var runtime = Runtime(background: true);
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(runtime));
        var host = new RemoteAgentSessionHost(
            Allow(), registry, Mock.Of<IAgentSessionRuntimeHostFactory>());
        await using var channel = new InitialWriteBlockingChannel();
        var open = host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with
            {
                AttachmentToken = "fenced-staged",
            },
            Channel = channel,
        });
        await channel.InitialWriteStarted;

        var termination = runtime.TryTerminateAsync().AsTask();
        Assert.False(termination.IsCompleted);
        channel.AllowInitialWrite();

        await Assert.ThrowsAsync<AgentSessionUnavailableException>(() => open);
        await termination;
        var frames = await ReadFramesAsync(channel.Output, 2);
        Assert.Collection(
            frames,
            frame => Assert.Equal("session-snapshot", frame.Type),
            frame => Assert.Equal("session-terminal", frame.Type));
        AssertOrdered(frames);
        Assert.Equal(0, runtime.ViewerCount);
        Assert.True(runtime.IsFenced);
    }

    [Fact]
    public async Task AttachAndCapture_ActivationIsIdempotentAndFlushesQueuedFrameOnce()
    {
        await using var runtime = Runtime(background: true);
        await using var channel = new DuplexChannel();
        var initial = await runtime.AttachAndCaptureInitialStateAsync(
            new AttachRemoteAgentSessionRequest
            {
                AttachmentToken = "activate-once",
                Channel = channel,
            });
        var queued = runtime.PublishAsync(new BusyChangedEvent { IsBusy = true }).AsTask();
        await channel.Writer.WriteAsync(
            AgentSessionProtocolCodec.SerializeFrame(Assert.Single(initial.Frames)));

        var firstActivation = initial.Attachment.ActivateAsync().AsTask();
        var secondActivation = initial.Attachment.ActivateAsync().AsTask();
        Assert.True(await firstActivation);
        Assert.True(await secondActivation);
        await queued;

        var frames = await ReadFramesAsync(channel.Output, 2);
        Assert.Collection(
            frames,
            frame => Assert.Equal("session-snapshot", frame.Type),
            frame => Assert.Equal("busy-changed", frame.Type));
        Assert.False(channel.Output.TryRead(out _));
        await initial.Attachment.DisposeAsync();
    }

    [Fact]
    public async Task OpenAsync_ChildSubagent_ReauthorizesMembership()
    {
        await using var fixture = new HostFixture();
        fixture.Subagents.Add(new SubAgent(new AgentSessionId("child"), null));
        var childIntent = Intent() with { AgentSessionId = "child" };
        await using var childRuntime = Runtime(background: true, sessionId: "child");
        fixture.Factory.Setup(value => value.LoadIntentAsync("child", It.IsAny<CancellationToken>()))
            .ReturnsAsync(childIntent);
        fixture.Factory.Setup(value => value.StartAsync(childIntent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(childRuntime);
        var childChecks = 0;
        fixture.Authorizer.Setup(value => value.AuthorizeAsync(
                It.IsAny<TransportPeerIdentity>(),
                It.Is<AgentSessionAuthorizationRequest>(request =>
                    request.Operation == AgentSessionAuthorizationOperation.OpenSubagent
                    && request.ChildAgentId == "child"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AgentSessionAuthorizationDecision
            {
                IsAllowed = ++childChecks == 1,
            });
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        var command = new OpenSubagentCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = fixture.Runtime.Epoch,
            AgentId = "child",
        };
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment, command);
        var first = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync()));
        Assert.IsType<CommandCompletedEvent>(first);
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment,
            command with { CommandId = Guid.NewGuid() });
        var denied = Assert.IsType<OperationErrorEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync())));
        Assert.Equal("unauthorized", denied.Error.Code);
        Assert.Equal(2, childChecks);
    }

    [Fact]
    public async Task RemoteAgentSessionLease_ExistingChildBecomesIdle_PublishesUpdatedSubagents()
    {
        await using var fixture = new HostFixture();
        var child = new MutableRunningSubagent("child");
        fixture.Subagents.Add(child);
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        var initial = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync())));
        Assert.Equal(AgentChatCompletionState.Running,
            initial.Snapshot.Subagents.Single().GetProperty("completionState")
                .Deserialize<AgentChatCompletionState>(AgentSessionProtocolCodec.Options));
        child.SetState(AgentChatCompletionState.Succeeded);
        var update = Assert.IsType<SubagentsChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync())));
        Assert.Equal(AgentChatCompletionState.Succeeded,
            update.Subagents.Single().GetProperty("completionState")
                .Deserialize<AgentChatCompletionState>(AgentSessionProtocolCodec.Options));
        Assert.Same(child, Assert.Single(fixture.Subagents));

        await using var reconnected = new DuplexChannel();
        await using var reconnect = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, channel: reconnected, token: "reconnect"));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await reconnected.Output.ReadAsync())));
        Assert.Equal(AgentChatCompletionState.Succeeded,
            snapshot.Snapshot.Subagents.Single().GetProperty("completionState")
                .Deserialize<AgentChatCompletionState>(AgentSessionProtocolCodec.Options));
    }

    [Fact]
    public async Task RemoteAgentSessionLease_ConcurrentAttachmentAndChildMutation_UsesConsistentSnapshots()
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new HostFixture(beforeLease: items =>
            items.CollectionChanged += (_, _) => changed.TrySetResult());
        var first = new MutableRunningSubagent("first");
        fixture.Subagents.Add(first);
        var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRead = new ManualResetEvent(false);
        first.OnStateRead = () =>
        {
            enteredRead.TrySetResult();
            releaseRead.WaitOne();
        };
        var attach = Task.Run(() => fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach)));
        await enteredRead.Task;
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var add = Task.Run(() => fixture.Subagents.Add(new MutableRunningSubagent("second")));
        await changed.Task;
        releaseRead.Set();
        await using var attachment = await attach;
        await add;
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync())));
        Assert.Equal("first", snapshot.Snapshot.Subagents[0].GetProperty("agentId").GetString());
        Assert.Contains(fixture.Subagents, child => child.AgentId == "second");
    }

    [Fact]
    public async Task RemoteAgentSessionLease_RemovalNestedReplacementAndDispose_DetachesHandlers()
    {
        await using var fixture = new HostFixture();
        var parent = new MutableRunningSubagent("parent");
        var first = new MutableRunningSubagent("first");
        parent.Children.Add(first);
        fixture.Subagents.Add(parent);
        Assert.Equal(1, parent.SubscriberCount);
        Assert.Equal(1, first.SubscriberCount);
        var second = new MutableRunningSubagent("second");
        parent.Children.Clear();
        parent.Children.Add(second);
        Assert.Equal(0, first.SubscriberCount);
        Assert.Equal(1, second.SubscriberCount);
        fixture.Subagents.Clear();
        Assert.Equal(0, parent.SubscriberCount);
        Assert.Equal(0, second.SubscriberCount);
        fixture.Subagents.Add(parent);
        Assert.Equal(1, parent.SubscriberCount);
        await fixture.Runtime.TryTerminateAsync();
        Assert.Equal(0, parent.SubscriberCount);
        Assert.Equal(0, second.SubscriberCount);
        parent.SetState(AgentChatCompletionState.Succeeded);
    }

    [Fact]
    public async Task RemoteAgentSessionLease_ValueEqualChildReplacement_UnsubscribesOriginalInstance()
    {
        await using var fixture = new HostFixture();
        var old = new MutableRunningSubagent("same");
        var replacement = new MutableRunningSubagent("same");
        fixture.Subagents.Add(old);
        Assert.Equal(1, old.SubscriberCount);
        fixture.Subagents[0] = replacement;
        Assert.Equal(0, old.SubscriberCount);
        Assert.Equal(1, replacement.SubscriberCount);
    }

    [Fact]
    public async Task RemoteAgentSessionLease_InFlightCollectionEventAfterCleanup_CannotResubscribe()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEvent(false);
        await using var fixture = new HostFixture(beforeLease: items =>
            items.CollectionChanged += (_, _) =>
            {
                entered.TrySetResult();
                release.WaitOne();
            });
        var child = new MutableRunningSubagent("child");
        var add = Task.Run(() => fixture.Subagents.Add(child));
        await entered.Task;
        await fixture.Runtime.TryTerminateAsync();
        release.Set();
        await add;
        Assert.Equal(0, child.SubscriberCount);
    }

    [Fact]
    public async Task RemoteAgentSessionLease_NestedMutationDuringSubscription_IsCapturedOrRelayed()
    {
        await using var fixture = new HostFixture();
        var parent = new AtomicNestedSubagent("parent");
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEvent(false);
        parent.OnCapture = () =>
        {
            capturing.TrySetResult();
            release.WaitOne();
        };
        var registration = Task.Run(() => fixture.Subagents.Add(parent));
        await capturing.Task;
        var nested = new MutableRunningSubagent("nested");
        var additionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addition = Task.Run(() =>
        {
            additionStarted.TrySetResult();
            parent.AddChild(nested);
        });
        await additionStarted.Task;
        release.Set();
        await registration;
        await addition;
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync())));
        var children = snapshot.Snapshot.Subagents.Single().GetProperty("subAgents");
        Assert.Equal("nested", children.EnumerateArray().Single().GetProperty("agentId").GetString());
        Assert.Equal(1, nested.SubscriberCount);
    }

    private sealed class AtomicNestedSubagent(string id) : IRunningSubAgent, IAgentChatSubagentsSnapshotProvider
    {
        private readonly object gate = new();
        private readonly ObservableCollection<IRunningSubAgent> children = [];
        public string AgentId => id;
        public string DisplayName => id;
        public string Description => string.Empty;
        public AgentChatCompletionState CompletionState => AgentChatCompletionState.Running;
        public DateTime LastUpdatedAt => DateTime.UtcNow;
        public IReadOnlyList<IRunningSubAgent> SubAgents => this.children;
        public Action? OnCapture { get; set; }
        public void AddChild(IRunningSubAgent child)
        {
            lock (this.gate) this.children.Add(child);
        }
        void IAgentChatSubagentsSnapshotProvider.SubscribeAndCaptureSubagents(
            NotifyCollectionChangedEventHandler changed, Action<IReadOnlyList<IRunningSubAgent>> initialize)
        {
            lock (this.gate)
            {
                this.OnCapture?.Invoke();
                this.children.CollectionChanged += changed;
                initialize(this.children.ToArray());
            }
        }
        void IAgentChatSubagentsSnapshotProvider.UnsubscribeSubagents(NotifyCollectionChangedEventHandler changed)
            => this.children.CollectionChanged -= changed;
    }

    private sealed class MutableRunningSubagent(string agentId) : IRunningSubAgent
    {
        public override bool Equals(object? obj)
            => obj is MutableRunningSubagent other && other.AgentId == this.AgentId;
        public override int GetHashCode() => this.AgentId.GetHashCode(StringComparison.Ordinal);
        public string AgentId => agentId;
        public string DisplayName => agentId;
        public string Description => string.Empty;
        private AgentChatCompletionState state = AgentChatCompletionState.Running;
        public AgentChatCompletionState CompletionState
        {
            get
            {
                this.OnStateRead?.Invoke();
                return this.state;
            }
        }
        public Action? OnStateRead { get; set; }
        public DateTime LastUpdatedAt => DateTime.UtcNow;
        public ObservableCollection<IRunningSubAgent> Children { get; } = [];
        public IReadOnlyList<IRunningSubAgent> SubAgents => this.Children;
        public event EventHandler? CompletionStateChanged;
        public int SubscriberCount => this.CompletionStateChanged?.GetInvocationList().Length ?? 0;
        public void SetState(AgentChatCompletionState state)
        {
            this.state = state;
            this.CompletionStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [Fact]
    public async Task OpenSubagentCommand_AuthorizedChild_StartsChildRuntimeAndReturnsAttachDescriptor()
    {
        await using var fixture = new HostFixture();
        fixture.Subagents.Add(new SubAgent(new AgentSessionId("child"), null));
        var childIntent = Intent() with { AgentSessionId = "child" };
        await using var childRuntime = Runtime(background: true, sessionId: "child");
        fixture.Factory.Setup(value => value.LoadIntentAsync("child", It.IsAny<CancellationToken>()))
            .ReturnsAsync(childIntent);
        fixture.Factory.Setup(value => value.StartAsync(childIntent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(childRuntime);
        await using var attachment = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        var command = new OpenSubagentCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = fixture.Runtime.Epoch,
            AgentId = "child",
        };

        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment, command);

        var frame = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        var completed = Assert.IsType<CommandCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
        var descriptor = JsonSerializer.Deserialize<RemoteSubagentDescriptor>(
            completed.Result!.Value.GetRawText(),
            AgentSessionProtocolCodec.Options);
        Assert.NotNull(descriptor);
        Assert.Equal("child", descriptor.AgentSessionId);
        Assert.Equal("child", descriptor.AgentId);
        Assert.Equal(childIntent.OwningProfileEntityId, descriptor.OwningProfileEntityId);
        Assert.Equal(childIntent.OwnershipGeneration, descriptor.OwnershipGeneration);
        Assert.Equal(childRuntime.Epoch, descriptor.RuntimeEpoch);
        fixture.Factory.Verify(value => value.LoadIntentAsync("child", It.IsAny<CancellationToken>()), Times.Once);

        await using var childChannel = new DuplexChannel();
        await using var childAttachment = await fixture.Host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.Attach) with
            {
                AgentSessionId = descriptor.AgentSessionId,
                ExpectedOwningProfileEntityId = descriptor.OwningProfileEntityId,
                ExpectedOwnershipGeneration = descriptor.OwnershipGeneration,
                AttachmentToken = "child-viewer",
            },
            Channel = childChannel,
        });
        var childSnapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await childChannel.Output.ReadAsync())));
        Assert.Equal("child", childSnapshot.Snapshot.Information.AgentSessionId);
        Assert.Equal(1, childRuntime.ViewerCount);
    }

    private sealed record TestRunningSubagent(string AgentId) : IRunningSubAgent
    {
        public string DisplayName => AgentId;
        public string Description => string.Empty;
        public AgentChatCompletionState CompletionState => AgentChatCompletionState.Running;
        public DateTime LastUpdatedAt => DateTime.UtcNow;
        public IReadOnlyList<IRunningSubAgent> SubAgents => [];
    }

    [Fact]
    public async Task ModalResponseCommand_ConcurrentViewers_AcceptsFirstAndRejectsStaleSecond()
    {
        await using var fixture = new HostFixture();
        var responses = 0;
        fixture.Chat.Setup(value => value.RespondToModalAsync(
                "modal", It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref responses) != 1)
                    throw new InvalidOperationException("The modal is no longer pending.");
                return Task.CompletedTask;
            });
        await using var firstChannel = new DuplexChannel();
        await using var secondChannel = new DuplexChannel();
        await using var first = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, firstChannel, "first"));
        await firstChannel.Output.ReadAsync();
        await using var second = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, secondChannel, "second"));
        await firstChannel.Output.ReadAsync();
        await firstChannel.Output.ReadAsync();
        await secondChannel.Output.ReadAsync();
        var firstCommand = new ModalResponseCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = fixture.Runtime.Epoch,
            ModalId = "modal",
            Response = JsonSerializer.SerializeToElement(new { choice = "accept" }),
        };
        var secondCommand = firstCommand with
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
        };

        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, first, firstCommand);
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, second, secondCommand);

        Assert.IsType<CommandCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await firstChannel.Output.ReadAsync())));
        Assert.IsType<CommandCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await secondChannel.Output.ReadAsync())));
        var stale = Assert.IsType<OperationErrorEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await secondChannel.Output.ReadAsync())));
        Assert.Equal("internal-error", stale.Error.Code);
        Assert.Equal(2, responses);
    }

    [Fact]
    public async Task DetachCommand_ReleasesAttachmentImmediatelyWithoutReplyFrame()
    {
        await using var fixture = new HostFixture();
        await using var attachment = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        var command = new DetachCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = fixture.Runtime.Epoch,
        };

        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment, command);

        Assert.Equal(0, fixture.Runtime.ViewerCount);
        Assert.False(fixture.Channel.Output.TryRead(out _));
    }

    [Fact]
    public async Task Command_DuplicateIdSamePayload_ReturnsCachedResultWithoutMutation()
    {
        await using var fixture = new HostFixture();
        var command = Command();
        var mutations = 0;
        Task<AgentSessionServerEvent> Execute(CancellationToken _)
        {
            mutations++;
            return Task.FromResult<AgentSessionServerEvent>(
                new CommandCompletedEvent { CommandId = command.CommandId });
        }
        var first = await fixture.Runtime.ExecuteCommandOnceAsync(command, Execute, default);
        var second = await fixture.Runtime.ExecuteCommandOnceAsync(command, Execute, default);
        Assert.Same(first, second);
        Assert.Equal(1, mutations);
    }

    [Fact]
    public async Task Command_CachedErrorRetry_RebindsCorrelationWithoutReexecuting()
    {
        await using var fixture = new HostFixture();
        var command = Command();
        var original = new OperationErrorEvent
        {
            Error = new RemoteAgentOperationError
            {
                Code = "conflict", Operation = command.Type, IsRetryable = true,
                Message = "The queue changed before this command was applied.",
                CorrelationId = command.CorrelationId,
            },
        };
        var executions = 0;
        Task<AgentSessionServerEvent> Execute(CancellationToken _)
        {
            executions++;
            return Task.FromResult<AgentSessionServerEvent>(original);
        }

        var first = Assert.IsType<OperationErrorEvent>(
            await fixture.Runtime.ExecuteCommandOnceAsync(command, Execute, default));
        var retry = command with { CorrelationId = Guid.NewGuid() };
        var second = Assert.IsType<OperationErrorEvent>(
            await fixture.Runtime.ExecuteCommandOnceAsync(retry, Execute, default));

        Assert.Equal(1, executions);
        Assert.Equal(command.CorrelationId, first.Error.CorrelationId);
        Assert.Equal(retry.CorrelationId, second.Error.CorrelationId);
        Assert.Equal(original.Error with { CorrelationId = retry.CorrelationId }, second.Error);
        Assert.Equal(command.CorrelationId, original.Error.CorrelationId);
    }

    [Fact]
    public async Task Command_DuplicateIdDifferentPayload_ReturnsConflict()
    {
        await using var fixture = new HostFixture();
        var command = Command();
        await fixture.Runtime.ExecuteCommandOnceAsync(command, _ => Task.FromResult<AgentSessionServerEvent>(
            new CommandCompletedEvent { CommandId = command.CommandId }), default);
        var conflicting = command with { ExpectedRevision = 2 };
        var result = await fixture.Runtime.ExecuteCommandOnceAsync(conflicting, _ => throw new Xunit.Sdk.XunitException("must not mutate"), default);
        Assert.Equal("conflict", Assert.IsType<OperationErrorEvent>(result).Error.Code);
    }

    [Fact]
    public async Task QueueCommand_StaleExpectedRevision_ReturnsConflictWithoutMutation()
    {
        await using var fixture = new HostFixture();
        fixture.Queues.Setup(value => value.CreateQueueAsync(
                It.IsAny<CreateAgentInputQueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateAgentInputQueueRequest request, CancellationToken _) =>
                new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Conflict,
                    Revision = 2,
                    ErrorCode = "stale-revision",
                });
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment,
            Command(fixture.Runtime.Epoch));
        var result = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        Assert.Equal("conflict", Assert.IsType<OperationErrorEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(result)).Error.Code);
        fixture.Queues.Verify(value => value.CreateQueueAsync(
            It.Is<CreateAgentInputQueueRequest>(request => request.ExpectedRevision == 1),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task QueueCommand_InvalidQueueOrItem_ReturnsRejectedWithoutDelta()
    {
        await using var fixture = new HostFixture();
        fixture.Queues.Setup(value => value.CreateQueueAsync(
                It.IsAny<CreateAgentInputQueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateAgentInputQueueRequest request, CancellationToken _) =>
                new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Rejected,
                    Revision = 1,
                    ErrorCode = "invalid-queue",
                });
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        var before = fixture.Runtime.Replay.HighWaterMark;
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment,
            Command(fixture.Runtime.Epoch));
        var result = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        Assert.Equal("rejected", Assert.IsType<OperationErrorEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(result)).Error.Code);
        Assert.Equal(before + 1, fixture.Runtime.Replay.HighWaterMark);
    }

    [Fact]
    public async Task SetToolEnabledCommand_EachMutation_ReauthorizesAndBroadcastsToolsEvent()
    {
        await using var fixture = new HostFixture();
        fixture.Chat.Setup(value => value.SetToolEnabledAsync("tool", true, It.IsAny<CancellationToken>()))
            .Callback(() => fixture.Chat.Raise(value => value.ToolsChanged += null, EventArgs.Empty))
            .Returns(Task.CompletedTask);
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment,
            new SetToolEnabledCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = fixture.Runtime.Epoch,
            ToolId = "tool",
            Enabled = true,
        });
        var frames = new[]
        {
            AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync()),
            AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync()),
        };
        Assert.Contains(frames, frame =>
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is ToolsChangedEvent);
        fixture.Authorizer.Verify(value => value.AuthorizeAsync(
            It.IsAny<TransportPeerIdentity>(),
            It.Is<AgentSessionAuthorizationRequest>(request =>
                request.Operation == AgentSessionAuthorizationOperation.SetToolState),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task QueueCommand_Applied_BroadcastsOneOrderedDeltaToEveryViewer()
    {
        await using var fixture = new HostFixture();
        var secondChannel = new DuplexChannel();
        SetupAppliedQueue(fixture, 4);
        await using var first = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, token: "a"));
        await using var second = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, secondChannel, "b"));
        await fixture.Channel.Output.ReadAsync();
        await fixture.Channel.Output.ReadAsync();
        await fixture.Channel.Output.ReadAsync();
        await secondChannel.Output.ReadAsync();
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, first,
            Command(fixture.Runtime.Epoch) with { ExpectedRevision = fixture.Queues.Object.Snapshot.Revision });
        var firstDelta = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        var secondDelta = AgentSessionProtocolCodec.DeserializeFrame(await secondChannel.Output.ReadAsync());
        Assert.Equal(firstDelta.Sequence, secondDelta.Sequence);
        Assert.Equal(4, Assert.IsType<QueueChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(firstDelta)).Revision);
        await secondChannel.DisposeAsync();
    }

    [Fact]
    public async Task QueueCommand_Applied_TaskCompletesAfterAuthoritativeRevisionApplied()
    {
        await using var fixture = new HostFixture();
        SetupAppliedQueue(fixture, 3);
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        await fixture.Host.DispatchCommandAsync(
            Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment,
            Command(fixture.Runtime.Epoch) with { ExpectedRevision = fixture.Queues.Object.Snapshot.Revision });
        var delta = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        var completed = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync());
        Assert.IsType<QueueChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(delta));
        Assert.IsType<CommandCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(completed));
        Assert.True(delta.Sequence < completed.Sequence);
    }

    [Fact]
    public async Task QueueConsumption_CurrentRun_BroadcastsOwnerRevisionAfterEnqueue()
    {
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue(new AgentInputQueue.Parameters
        {
            Priority = 1,
            Immediacy = AgentInputQueueImmediacy.Queue,
        });
        manager.RegisterInputQueue(queue);
        using var queues = new LocalAgentInputQueuesAdapter(manager, queue);
        var chat = Chat(queues);
        await using var runtime = new RemoteAgentSessionLease(
            "session", 1, new RuntimeEpoch { Value = Guid.NewGuid() }, chat.Object, true, Snapshot);
        var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "owner",
            Channel = channel,
        });
        var host = new RemoteAgentSessionHost(
            Allow(), Mock.Of<IRemoteAgentSessionRuntimeRegistry>(), Mock.Of<IAgentSessionRuntimeHostFactory>());
        var enqueueRevision = queues.Snapshot.Revision;
        var command = new EnqueueInputCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = runtime.Epoch,
            ExpectedRevision = enqueueRevision,
            TargetQueueId = queue.QueueId,
            Messages = JsonSerializer.SerializeToElement(new[] { new ChatMessage(ChatRole.User, "run") }),
        };

        await host.DispatchCommandAsync(Peer(), Open(AgentSessionOpenIntent.Attach), runtime, attachment, command);
        var enqueued = Assert.IsType<QueueChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync())));
        Assert.Equal(enqueueRevision + 1, enqueued.Revision);
        Assert.IsType<CommandCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync())));

        Assert.True(manager.TryDequeueNextImmediateOrQueued(out var consumed));
        var consumedDelta = Assert.IsType<QueueChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync())));
        Assert.Equal("run", consumed.Messages!.Single().Text);
        Assert.Equal(enqueued.Revision + 1, consumedDelta.Revision);
        Assert.Empty(consumedDelta.Queues.Single(value => value.QueueId == queue.QueueId).Items);
    }

    [Fact]
    public async Task Command_EachMutation_ReauthorizesPeer()
    {
        await using var fixture = new HostFixture();
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        AgentSessionCommand[] commands =
        [
            Command(fixture.Runtime.Epoch),
            new SetToolEnabledCommand
            {
                CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
                RuntimeEpoch = fixture.Runtime.Epoch, ToolId = "tool", Enabled = true,
            },
            new InterruptCommand
            {
                CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
                RuntimeEpoch = fixture.Runtime.Epoch,
            },
        ];
        foreach (var command in commands)
            await fixture.Host.DispatchCommandAsync(
                Peer(), Open(AgentSessionOpenIntent.Attach), fixture.Runtime, attachment, command);
        foreach (var operation in new[]
                 {
                     AgentSessionAuthorizationOperation.Send,
                     AgentSessionAuthorizationOperation.SetToolState,
                     AgentSessionAuthorizationOperation.Interrupt,
                 })
        {
            fixture.Authorizer.Verify(value => value.AuthorizeAsync(
                It.IsAny<TransportPeerIdentity>(),
                It.Is<AgentSessionAuthorizationRequest>(request => request.Operation == operation),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task TakeOverAsync_ConfirmedOldTermination_AdvancesGenerationThenStartsNewEpoch()
    {
        await using var fixture = new HostFixture();
        var replacement = Runtime();
        var takeover = Takeover();
        fixture.Factory.Setup(value => value.TryTakeOverAsync(
            It.IsAny<AgentSessionTakeoverRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        fixture.Factory.Setup(value => value.LoadIntentAsync("session", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Intent() with
            {
                OwningProfileEntityId = takeover.NewOwningProfileEntityId,
                OwnershipGeneration = 2,
            });
        fixture.Factory.Setup(value => value.StartAsync(
                It.Is<PersistedAgentSessionRuntimeIntent>(intent => intent.OwnershipGeneration == 2),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(replacement);
        await fixture.Host.TakeOverAsync(Peer(), takeover);
        Assert.True(fixture.Runtime.IsFenced);
        Assert.Same(replacement, await fixture.Registry.TryGetAsync("session", 2));
        fixture.Factory.Verify(value => value.TryTakeOverAsync(
            It.Is<AgentSessionTakeoverRequest>(request => request.ExpectedOwnershipGeneration == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.Factory.Verify(value => value.StartAsync(
            It.Is<PersistedAgentSessionRuntimeIntent>(intent =>
                intent.OwnershipGeneration == 2
                && intent.OwningProfileEntityId == takeover.NewOwningProfileEntityId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TakeOverAsync_UnconfirmedLiveLease_FailsClosed()
    {
        var registry = new Mock<IRemoteAgentSessionRuntimeRegistry>();
        var runtime = Runtime();
        registry.Setup(value => value.TryGetAsync("session", 1, It.IsAny<CancellationToken>())).ReturnsAsync(runtime);
        registry.Setup(value => value.TryTerminateAsync(
            It.IsAny<TerminateAgentSessionRuntimeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var host = new RemoteAgentSessionHost(Allow(), registry.Object, Mock.Of<IAgentSessionRuntimeHostFactory>());
        await Assert.ThrowsAsync<AgentSessionTakeoverBlockedException>(() => host.TakeOverAsync(Peer(), Takeover()));
        Assert.False(runtime.IsFenced);
        await runtime.DisposeAsync();
    }

    [Fact]
    public async Task TakeOverAsync_WaitsForOldTerminalPersistenceBeforeOwnershipExchange()
    {
        var persistenceStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersistence = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var oldRuntime = Runtime(persistTerminalAsync: async _ =>
        {
            persistenceStarted.SetResult();
            await allowPersistence.Task;
        });
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(oldRuntime));
        var factory = new Mock<IAgentSessionRuntimeHostFactory>();
        var replacement = Runtime();
        var request = Takeover();
        factory.Setup(value => value.TryTakeOverAsync(
                request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        factory.Setup(value => value.LoadIntentAsync(
                request.AgentSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Intent() with
            {
                OwningProfileEntityId = request.NewOwningProfileEntityId,
                OwnershipGeneration = 2,
            });
        factory.Setup(value => value.StartAsync(
                It.IsAny<PersistedAgentSessionRuntimeIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(replacement);
        var host = new RemoteAgentSessionHost(Allow(), registry, factory.Object);

        var takeover = host.TakeOverAsync(Peer(), request);
        await persistenceStarted.Task;

        factory.Verify(value => value.TryTakeOverAsync(
            It.IsAny<AgentSessionTakeoverRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        allowPersistence.SetResult();
        await takeover;

        factory.Verify(value => value.TryTakeOverAsync(
            request, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Same(replacement, await registry.TryGetAsync("session", 2));
    }

    [Fact]
    public async Task OwnershipLease_HostCrashExpires_RecoveryMarksOldEpochStoppedBeforeRestart()
    {
        var order = new List<string>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        await using var ownership = new AgentSessionOwnershipLease(
            time, _ => ValueTask.FromResult<AgentSessionOwnershipLeasePeriod?>(null),
            _ => { order.Add("stopped"); stopped.SetResult(); return ValueTask.CompletedTask; },
            _ => ValueTask.CompletedTask);
        ownership.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(14), time.GetTimestamp()));
        time.Advance(TimeSpan.FromSeconds(10));
        await stopped.Task;
        order.Add("replacement");
        Assert.Equal(["stopped", "replacement"], order);
    }

    [Fact]
    public async Task DisposeAsync_HostShutdown_DisposesAllRuntimeTrees()
    {
        await using var fixture = new HostFixture();
        await fixture.Host.DisposeAsync();
        Assert.True(fixture.Runtime.IsFenced);
        fixture.Chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task OpenAsync_AttachRacesLastViewerStop_WinnerDeterminesExistingOrFreshEpoch()
    {
        var attachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseAttach = new ManualResetEventSlim();
        var snapshots = 0;
        AgentSessionSnapshot BlockingSnapshot()
        {
            if (Interlocked.Increment(ref snapshots) == 1)
            {
                attachEntered.SetResult();
                releaseAttach.Wait();
            }
            return Snapshot();
        }
        await using var attachWinningRuntime = Runtime(background: false, snapshotFactory: BlockingSnapshot);
        var originalEpoch = attachWinningRuntime.Epoch;
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(attachWinningRuntime));
        var attachWinningFactory = new Mock<IAgentSessionRuntimeHostFactory>();
        attachWinningFactory.Setup(value => value.LoadIntentAsync("session", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Intent());
        var attachWinningHost = new RemoteAgentSessionHost(
            Allow(), registry, attachWinningFactory.Object);
        var first = attachWinningRuntime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "first",
            Channel = new DuplexChannel(),
        });
        var winningAttachTask = Task.Run(() => attachWinningHost.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(),
            OpenRequest = Open(AgentSessionOpenIntent.StartOrAttach) with { AttachmentToken = "winner" },
            Channel = new DuplexChannel(),
        }));
        var attachStarted = await Task.WhenAny(attachEntered.Task, winningAttachTask);
        if (ReferenceEquals(attachStarted, winningAttachTask))
            await winningAttachTask;
        var losingStopTask = Task.Run(async () => await first.DisposeAsync());
        releaseAttach.Set();
        await using var winningAttach = await winningAttachTask;
        await losingStopTask;
        Assert.False(attachWinningRuntime.IsFenced);
        Assert.Equal(originalEpoch, attachWinningRuntime.Epoch);
        Assert.Equal(1, attachWinningRuntime.ViewerCount);
    }

    [Fact]
    public async Task RuntimeRegistry_LastViewerStopWins_WaitsForCleanupBeforeStartingFreshEpoch()
    {
        var terminalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTerminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalPersisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stopWinningRuntime = Runtime(
            background: false,
            persistTerminalAsync: async _ =>
            {
                terminalEntered.SetResult();
                await releaseTerminal.Task;
                terminalPersisted.SetResult();
            });
        await using var stopWinningRegistry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await stopWinningRegistry.GetOrStartAsync(Intent(), _ => Task.FromResult(stopWinningRuntime));
        stopWinningRuntime.Terminated += (_, _) => terminated.SetResult();
        var lastViewer = stopWinningRuntime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "last",
            Channel = new DuplexChannel(),
        });
        var stopTask = lastViewer.DisposeAsync().AsTask();
        await terminalEntered.Task;

        await using var fresh = Runtime(background: false);
        var freshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementTask = stopWinningRegistry.GetOrStartAsync(
            Intent(),
            _ =>
            {
                freshStarted.SetResult();
                return Task.FromResult(fresh);
            }).AsTask();
        var replacementCompletedBeforeCleanup = replacementTask.IsCompleted;
        var freshStartedBeforeCleanup = freshStarted.Task.IsCompleted;

        releaseTerminal.SetResult();
        await stopTask;
        await terminated.Task;
        await freshStarted.Task;
        Assert.False(replacementCompletedBeforeCleanup);
        Assert.False(freshStartedBeforeCleanup);
        Assert.True(terminalPersisted.Task.IsCompleted);
        Assert.Same(fresh, await replacementTask);
        await using var freshAttachment = fresh.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "fresh",
            Channel = new DuplexChannel(),
        });
        Assert.Equal(1, fresh.ViewerCount);
        Assert.NotEqual(stopWinningRuntime.Epoch, fresh.Epoch);
    }

    [Fact]
    public async Task OpenAsync_ReconnectAfterGrace_ReturnsNotFoundWithoutStartingRuntime()
    {
        var time = new FakeTimeProvider();
        var runtime = Runtime(background: false, time);
        await using var registry = new RemoteAgentSessionRuntimeRegistry(time);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(runtime));
        var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "lost", Channel = new DuplexChannel(),
        });
        await attachment.MarkTransportLostAsync();
        var released = attachment.Released;
        time.Advance(TimeSpan.FromSeconds(5));
        await released;
        var host = new RemoteAgentSessionHost(Allow(), registry, Mock.Of<IAgentSessionRuntimeHostFactory>());
        await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
            host.OpenAsync(new OpenAgentSessionHostRequest
            {
                Peer = Peer(), OpenRequest = Open(AgentSessionOpenIntent.Attach) with { AttachmentToken = "lost" },
                Channel = new DuplexChannel(),
            }));
    }

    [Fact]
    public async Task OpenAsync_UnauthorizedPeer_DoesNotSerializeDefinitionOrSessionMetadata()
    {
        var registry = new Mock<IRemoteAgentSessionRuntimeRegistry>();
        var authorizer = new Mock<IAgentSessionAttachAuthorizer>();
        authorizer.Setup(value => value.AuthorizeAsync(
            It.IsAny<TransportPeerIdentity>(), It.IsAny<AgentSessionAuthorizationRequest>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = false });
        var host = new RemoteAgentSessionHost(authorizer.Object, registry.Object, Mock.Of<IAgentSessionRuntimeHostFactory>());
        await Assert.ThrowsAsync<AgentSessionUnavailableException>(() => host.OpenAsync(new OpenAgentSessionHostRequest
        {
            Peer = Peer(), OpenRequest = Open(AgentSessionOpenIntent.Attach), Channel = new DuplexChannel(),
        }));
        registry.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_ZeroViewersFalse_StopsImmediately()
    {
        await using var runtime = Runtime(background: true);
        await runtime.SetContinueInBackgroundAsync(false);
        Assert.True(runtime.IsFenced);
    }

    [Fact]
    public async Task OwnerStreamingLifecycle_BroadcastsStartedUpdatedAndCompleted()
    {
        await using var fixture = new HostFixture();
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync();
        var running = new AgentChatRunningItem();
        fixture.RunningItems.Add(running);
        running.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        fixture.RunningItems.Remove(running);

        var types = new List<string>();
        for (var index = 0; index < 5; index++)
            types.Add(AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync()).Type);
        Assert.Contains("streaming-started", types);
        Assert.Contains("streaming-updated", types);
        Assert.Contains("streaming-completed", types);
    }

    [Theory]
    [InlineData(256, 1)]
    [InlineData(512, 1)]
    [InlineData(256, 8)]
    [InlineData(512, 8)]
    public async Task OwnerStreamingLifecycle_GrowingOrderedSnapshot_VisitsOnlyChangedOccurrences(int count, int batchSize)
    {
        await using var fixture = new HostFixture();
        var manager = new AgentRunningItems(fixture.RunningItems);
        var running = manager.Create([]);
        var items = new List<AgentChatHistoryItem>();
        var visits = fixture.Runtime.RunningMetadataVisits;
        for (var start = 0; start < count; start += batchSize)
        {
            for (var index = start; index < Math.Min(count, start + batchSize); index++)
                items.Add(new() { Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}")] });
            manager.Update(running, items.ToArray());
        }
        Assert.Equal(count, fixture.Runtime.RunningMetadataVisits - visits);
        var snapshot = Assert.Single((await fixture.Runtime.CaptureSnapshotAsync()).RunningItems);
        var wireItems = snapshot.GetProperty("items");
        Assert.Equal(count, wireItems.GetArrayLength());
        Assert.Equal(JsonSerializer.SerializeToElement(new { Items = items.ToImmutableArray() },
            AIJsonUtilities.DefaultOptions).GetProperty("items").GetRawText(),
            wireItems.GetRawText());
        running.Items.Move(count - 1, 0);
        Assert.Equal(count + 1, fixture.Runtime.RunningMetadataVisits - visits);
        Assert.Equal(JsonSerializer.SerializeToElement(new { Items = running.Items.ToImmutableArray() },
            AIJsonUtilities.DefaultOptions).GetProperty("items").GetRawText(),
            Assert.Single((await fixture.Runtime.CaptureSnapshotAsync()).RunningItems).GetProperty("items").GetRawText());
        manager.Update(running, []);
        Assert.Equal(count * 2 + 1, fixture.Runtime.RunningMetadataVisits - visits);
        Assert.Empty(Assert.Single((await fixture.Runtime.CaptureSnapshotAsync()).RunningItems).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerStreamingLifecycle_BulkClearPublishesPromotedHistoryExactlyOnce(bool promoteBeforeClear)
    {
        await using var fixture = new HostFixture();
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken);
        var manager = new AgentRunningItems(fixture.RunningItems);
        var answers = new[]
        {
            new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("first-answer")] },
            new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("second-answer")] },
        };
        var running = manager.Create(answers[1], answers[0]);
        var history = Assert.IsType<AgentChatHistoryCollection>(fixture.Chat.Object.History);
        if (promoteBeforeClear)
            foreach (var answer in answers)
                history.Add(answer);
        manager.Update(running, []);
        if (!promoteBeforeClear)
            foreach (var answer in answers)
                history.Add(answer);
        manager.Remove(running);
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "regression-barrier",
            CompletionState = JsonSerializer.SerializeToElement(new { completed = true }),
        });

        var frames = new List<AgentSessionServerFrame>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(await fixture.Channel.Output.ReadAsync(cancellation.Token));
            if (frame.Type == "session-terminal")
                break;
            frames.Add(frame);
        }
        var appended = frames.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(2, appended.Length);
        Assert.Contains("first-answer", appended[0].Payload.GetRawText());
        Assert.Contains("second-answer", appended[1].Payload.GetRawText());
        AssertOrdered(frames);
        Assert.Contains(frames, frame => frame.Type == "streaming-updated");
        Assert.Contains(frames, frame => frame.Type == "streaming-completed");
    }

    [Fact]
    public async Task OwnerStreamingLifecycle_SharedRepeatedOccurrences_ReleaseOnlyAfterLastOwner()
    {
        await using var fixture = new HostFixture();
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach));
        await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken);
        var manager = new AgentRunningItems(fixture.RunningItems);
        var shared = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("shared-answer")] };
        var first = manager.Create(shared, shared);
        var second = manager.Create(shared);
        var history = Assert.IsType<AgentChatHistoryCollection>(fixture.Chat.Object.History);
        history.Add(shared);
        history.Add(shared);
        manager.Update(first, [shared]);
        manager.Update(first, []);
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "first-owner-barrier", CompletionState = JsonSerializer.SerializeToElement(new { completed = false }),
        });
        async Task<List<AgentSessionServerFrame>> ReadThroughBarrierAsync()
        {
            var frames = new List<AgentSessionServerFrame>();
            while (true)
            {
                var frame = AgentSessionProtocolCodec.DeserializeFrame(
                    await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
                if (frame.Type == "session-terminal") return frames;
                frames.Add(frame);
            }
        }
        Assert.DoesNotContain(await ReadThroughBarrierAsync(), frame => frame.Type == "history-appended");
        manager.Update(second, []);
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "last-owner-barrier", CompletionState = JsonSerializer.SerializeToElement(new { completed = true }),
        });
        var released = await ReadThroughBarrierAsync();
        Assert.Equal(2, released.Count(frame => frame.Type == "history-appended"));
        AssertOrdered(released);
    }

    [Fact]
    public async Task CaptureSnapshot_RunningItemRegistrationLag_AssignsStableRunId()
    {
        await using var fixture = new HostFixture();
        var running = new AgentChatRunningItem();
        running.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("initializing")],
        });
        fixture.RunningItems.Add(running);
        var registrationsField = typeof(RemoteAgentSessionLease).GetField(
            "runningItemIds",
            System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "Remote running-item registration field was not found.");
        var registrations =
            Assert.IsAssignableFrom<IDictionary<AgentChatRunningItem, string>>(
                registrationsField.GetValue(fixture.Runtime));
        registrations.Clear();

        var first = await fixture.Runtime.CaptureSnapshotAsync();
        var second = await fixture.Runtime.CaptureSnapshotAsync();
        var firstRunId = Assert.Single(first.RunningItems)
            .GetProperty("runId")
            .GetString();
        var secondRunId = Assert.Single(second.RunningItems)
            .GetProperty("runId")
            .GetString();

        Assert.False(string.IsNullOrWhiteSpace(firstRunId));
        Assert.Equal(firstRunId, secondRunId);
    }

    [Fact]
    public async Task Construction_OuterMutationDuringSynchronizedCapture_PreservesOrderAndContent()
    {
        await using var runtime = RuntimeWithCaptureMutation(
            (operations, _) => operations.Create(RunningText("outer-added")));

        var first = await runtime.CaptureSnapshotAsync();
        var second = await runtime.CaptureSnapshotAsync();

        Assert.Equal(
            ["initial", "outer-added"],
            first.RunningItems.Select(item => Assert.Single(RunningTexts(item))));
        Assert.Equal(
            first.RunningItems.Select(RunId),
            second.RunningItems.Select(RunId));
    }

    [Fact]
    public async Task Construction_InnerMutationDuringSynchronizedCapture_PreservesOrderAndContent()
    {
        await using var runtime = RuntimeWithCaptureMutation(
            (operations, initial) => operations.Update(
                initial,
                [RunningText("initial"), RunningText("inner-added")]));

        var first = await runtime.CaptureSnapshotAsync();
        var second = await runtime.CaptureSnapshotAsync();

        Assert.Equal(
            ["initial", "inner-added"],
            RunningTexts(Assert.Single(first.RunningItems)));
        Assert.Equal(
            RunId(Assert.Single(first.RunningItems)),
            RunId(Assert.Single(second.RunningItems)));
    }

    private static async Task AssertQueueResultAsync(string code, bool changed)
    {
        await using var fixture = new HostFixture();
        var before = fixture.Runtime.Replay.HighWaterMark;
        var error = new OperationErrorEvent
        {
            Error = new RemoteAgentOperationError
            {
                Code = code, Operation = "enqueue-input", IsRetryable = false,
                Message = "Rejected.", CorrelationId = Guid.NewGuid(),
            },
        };
        var result = await fixture.Runtime.ExecuteCommandOnceAsync(Command(), _ => Task.FromResult<AgentSessionServerEvent>(error), default);
        Assert.Equal(code, Assert.IsType<OperationErrorEvent>(result).Error.Code);
        Assert.Equal(before, fixture.Runtime.Replay.HighWaterMark);
        Assert.False(changed);
    }

    private static void SetupAppliedQueue(HostFixture fixture, long revision)
    {
        var currentRevision = revision - 1;
        fixture.Queues.SetupGet(value => value.Snapshot).Returns(() =>
            new AgentInputQueuesSnapshot { Revision = currentRevision, Queues = [] });
        fixture.Queues.Setup(value => value.CreateQueueAsync(
                It.IsAny<CreateAgentInputQueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateAgentInputQueueRequest request, CancellationToken _) =>
            {
                Assert.Equal(currentRevision, request.ExpectedRevision);
                currentRevision = revision;
                fixture.Queues.Raise(value => value.Changed += null, EventArgs.Empty);
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    Revision = revision,
                    QueueId = "queue",
                };
            });
    }

    private static async Task<AgentSessionServerFrame[]> ReadFramesAsync(
        ChannelReader<JsonElement> reader,
        int count)
    {
        var frames = new AgentSessionServerFrame[count];
        for (var index = 0; index < frames.Length; index++)
            frames[index] = AgentSessionProtocolCodec.DeserializeFrame(await reader.ReadAsync());
        return frames;
    }

    private static void AssertOrdered(IReadOnlyList<AgentSessionServerFrame> frames)
        => Assert.Equal(
            frames.Select(frame => frame.Sequence).Order().ToArray(),
            frames.Select(frame => frame.Sequence).ToArray());

    private const string Owner = "22222222-2222-2222-2222-222222222222";

    private static CreateQueueCommand Command(RuntimeEpoch? epoch = null) => new()
    {
        CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
        RuntimeEpoch = epoch ?? new RuntimeEpoch { Value = Guid.NewGuid() }, ExpectedRevision = 1,
        Configuration = new AgentInputQueueConfiguration
        {
            Name = "queue", Immediacy = AgentInputQueueImmediacy.Queue, Priority = 0,
        },
    };

    private static AgentSessionTakeoverRequest Takeover() => new()
    {
        AgentSessionId = "session", ExpectedOwningProfileEntityId = Owner,
        ExpectedOwnershipGeneration = 1, NewOwningProfileEntityId = Guid.NewGuid().ToString(),
        CorrelationId = Guid.NewGuid(),
    };

    private static IAgentSessionAttachAuthorizer Allow()
    {
        var mock = new Mock<IAgentSessionAttachAuthorizer>();
        mock.Setup(value => value.AuthorizeAsync(
                It.IsAny<TransportPeerIdentity>(), It.IsAny<AgentSessionAuthorizationRequest>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
        return mock.Object;
    }

    private static PersistedAgentSessionRuntimeIntent Intent() => new()
    {
        AgentSessionId = "session", OwningProfileEntityId = Owner, OwnershipGeneration = 1,
        ExecutorBindings = new ExecutorBindings
        {
            SessionExecutor = JsonDocument.Parse("""{"type":"local"}""").RootElement.Clone(),
        },
    };

    private static RemoteAgentSessionLease Runtime(
        bool background = true,
        TimeProvider? time = null,
        Func<AgentSessionSnapshot>? snapshotFactory = null,
        Func<CancellationToken, ValueTask>? persistTerminalAsync = null,
        string sessionId = "session")
    {
        var queues = new Mock<IAgentInputQueues>();
        queues.SetupGet(value => value.Snapshot).Returns(new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
        return new RemoteAgentSessionLease(sessionId, 1, new RuntimeEpoch { Value = Guid.NewGuid() },
            Chat(queues).Object, background, snapshotFactory ?? (() => Snapshot() with
            {
                Information = Snapshot().Information with { AgentSessionId = sessionId },
            }),
            persistTerminalAsync: persistTerminalAsync, timeProvider: time);
    }

    private static RemoteAgentSessionLease RuntimeWithCaptureMutation(
        Action<AgentRunningItems, AgentChatRunningItem> mutateDuringCapture)
    {
        var queues = new Mock<IAgentInputQueues>();
        queues.SetupGet(value => value.Snapshot).Returns(
            new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
        var runningItems = new AgentChatRunningItemCollection();
        var operations = new AgentRunningItems(runningItems);
        var initial = operations.Create(RunningText("initial"));
        var chat = new SnapshotMutationChat(
            Chat(queues, runningItems).Object,
            operations,
            initial,
            mutateDuringCapture);

        return new RemoteAgentSessionLease(
            "session",
            1,
            new RuntimeEpoch { Value = Guid.NewGuid() },
            chat,
            continueInBackground: true,
            Snapshot);
    }

    private static AgentChatHistoryItem RunningText(string text) => new()
    {
        Role = ChatRole.Assistant,
        Contents = [new TextContent(text)],
    };

    private static string RunId(JsonElement runningItem)
        => runningItem.GetProperty("runId").GetString()
            ?? throw new InvalidOperationException("Running item id was missing.");

    private static string[] RunningTexts(JsonElement runningItem)
        => (runningItem.GetProperty("items").Deserialize<AgentChatHistoryItem[]>(
                Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)
            ?? throw new InvalidOperationException("Running items were missing."))
            .SelectMany(item => item.Contents.OfType<TextContent>())
            .Select(content => content.Text)
            .ToArray();

    private sealed class SnapshotMutationChat(
        IAgentChat inner,
        AgentRunningItems operations,
        AgentChatRunningItem initial,
        Action<AgentRunningItems, AgentChatRunningItem> mutateDuringCapture)
        : IAgentChat, IAgentChatRunningItemsSnapshotProvider
    {
        public AgentInformation Information => inner.Information;
        public Usage Usage => inner.Usage;
        public bool IsBusy => inner.IsBusy;
        public AgentChatHistoryCollection History => inner.History;
        public Task HistoryPopulated => inner.HistoryPopulated;
        public AgentChatRunningItemCollection RunningItems => inner.RunningItems;
        public IAgentInputQueues InputQueues => inner.InputQueues;
        public ReadOnlyObservableCollection<IRunningSubAgent> SubAgents => inner.SubAgents;
        public ReadOnlyObservableCollection<AgentChatModal> Modals => inner.Modals;
        public ISlashCommandRegistry SlashCommands => inner.SlashCommands;

        public event EventHandler? InformationChanged
        {
            add => inner.InformationChanged += value;
            remove => inner.InformationChanged -= value;
        }

        public event EventHandler? ToolsChanged
        {
            add => inner.ToolsChanged += value;
            remove => inner.ToolsChanged -= value;
        }

        public event EventHandler? UsageChanged
        {
            add => inner.UsageChanged += value;
            remove => inner.UsageChanged -= value;
        }

        public event EventHandler<AgentChatHistoryItem>? TurnCompleted
        {
            add => inner.TurnCompleted += value;
            remove => inner.TurnCompleted -= value;
        }

        public IReadOnlyList<AgentChatToolItem> GetToolSnapshot()
            => inner.GetToolSnapshot();

        public Task SetToolEnabledAsync(
            string toolId,
            bool enabled,
            CancellationToken ct = default)
            => inner.SetToolEnabledAsync(toolId, enabled, ct);

        public Task RespondToModalAsync(
            string modalId,
            JsonElement response,
            CancellationToken ct = default)
            => inner.RespondToModalAsync(modalId, response, ct);

        public void EnqueueSystemNote(string text) => inner.EnqueueSystemNote(text);
        public void EnqueueHelpNote(string text) => inner.EnqueueHelpNote(text);
        public void EnqueueTransientDiagnostic(string text)
            => inner.EnqueueTransientDiagnostic(text);
        public Task InterruptAsync(CancellationToken ct = default)
            => inner.InterruptAsync(ct);
        public object? GetService(Type serviceType) => inner.GetService(serviceType);
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        void IAgentChatRunningItemsSnapshotProvider.SubscribeAndCaptureRunningItems(
            NotifyCollectionChangedEventHandler runningItemsChanged,
            NotifyCollectionChangedEventHandler runningItemChanged,
            Action<ImmutableArray<AgentChatRunningItemSnapshot>> initialize)
            => operations.SubscribeAndCapture(
                runningItemsChanged,
                runningItemChanged,
                snapshots =>
                {
                    initialize(snapshots);
                    mutateDuringCapture(operations, initial);
                });

        void IAgentChatRunningItemsSnapshotProvider.UnsubscribeRunningItems(
            NotifyCollectionChangedEventHandler runningItemsChanged,
            NotifyCollectionChangedEventHandler runningItemChanged,
            IReadOnlyList<AgentChatRunningItem> subscribedItems)
            => operations.Unsubscribe(
                runningItemsChanged,
                runningItemChanged,
                subscribedItems);
    }

    private static Mock<IAgentChat> Chat(
        Mock<IAgentInputQueues> queues,
        AgentChatRunningItemCollection? runningItems = null,
        ObservableCollection<IRunningSubAgent>? subagents = null)
        => Chat(queues.Object, runningItems, subagents);

    private static Mock<IAgentChat> Chat(
        IAgentInputQueues queues,
        AgentChatRunningItemCollection? runningItems = null,
        ObservableCollection<IRunningSubAgent>? subagents = null)
    {
        var chat = new Mock<IAgentChat>();
        chat.SetupGet(value => value.InputQueues).Returns(queues);
        chat.SetupGet(value => value.History).Returns(new AgentChatHistoryCollection());
        chat.SetupGet(value => value.RunningItems).Returns(runningItems ?? new AgentChatRunningItemCollection());
        chat.SetupGet(value => value.SubAgents).Returns(
            new ReadOnlyObservableCollection<IRunningSubAgent>(
                subagents ?? new ObservableCollection<IRunningSubAgent>()));
        chat.SetupGet(value => value.Modals).Returns(
            new ReadOnlyObservableCollection<AgentChatModal>(new ObservableCollection<AgentChatModal>()));
        chat.Setup(value => value.GetToolSnapshot()).Returns([]);
        chat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return chat;
    }

    private static AgentSessionSnapshot Snapshot() => new()
    {
        Information = new AgentInformation
        {
            AgentSessionId = "session", AgentId = "agent", Name = "agent", DisplayName = "Agent",
            Description = "Description", AcceptsUserInput = true,
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"agent","model":{"id":"echo","provider":"echo","apiType":"Echo"}}"""),
        },
        Usage = new Usage(), InputQueues = new AgentInputQueuesSnapshot { Revision = 0, Queues = [] },
        IsBusy = false, History = [], RunningItems = [], Tools = [], Subagents = [], Modals = [],
        ContinueInBackground = false, ViewerCount = 0,
    };

    internal sealed class HostFixture : IAsyncDisposable
    {
        internal readonly Mock<IAgentInputQueues> Queues = new();
        internal readonly Mock<IAgentChat> Chat;
        internal readonly ObservableCollection<IRunningSubAgent> Subagents = [];
        internal readonly RemoteAgentSessionRuntimeRegistry Registry = new(TimeProvider.System);
        internal readonly Mock<IAgentSessionRuntimeHostFactory> Factory = new();
        internal readonly Mock<IAgentSessionAttachAuthorizer> Authorizer = new();
        internal readonly AgentChatRunningItemCollection RunningItems = new();
        internal readonly DuplexChannel Channel = new();
        internal readonly RemoteAgentSessionLease Runtime;
        internal readonly RemoteAgentSessionHost Host;
        internal int FactoryStarts;

        internal HostFixture(bool started = true, Action<ObservableCollection<IRunningSubAgent>>? beforeLease = null,
            Action<AgentChatHistoryCollection>? beforeHistoryLease = null)
        {
            beforeLease?.Invoke(this.Subagents);
            this.Queues.SetupGet(value => value.Snapshot).Returns(new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
            this.Chat = RemoteAgentSessionHostTests.Chat(this.Queues, this.RunningItems, this.Subagents);
            beforeHistoryLease?.Invoke(this.Chat.Object.History);
            this.Runtime = new RemoteAgentSessionLease(
                "session", 1, new RuntimeEpoch { Value = Guid.NewGuid() }, this.Chat.Object, true,
                () => Snapshot() with { InputQueues = this.Queues.Object.Snapshot });
            this.Factory.Setup(value => value.LoadIntentAsync("session", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Intent());
            this.Factory.Setup(value => value.StartAsync(It.IsAny<PersistedAgentSessionRuntimeIntent>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    this.FactoryStarts++;
                    return Task.FromResult(this.Runtime);
                });
            this.Authorizer.Setup(value => value.AuthorizeAsync(
                    It.IsAny<TransportPeerIdentity>(), It.IsAny<AgentSessionAuthorizationRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
            this.Host = new RemoteAgentSessionHost(this.Authorizer.Object, this.Registry, this.Factory.Object);
            if (started) _ = this.StartRuntimeAsync();
        }

        internal Task StartRuntimeAsync() => this.Registry.GetOrStartAsync(
            Intent(), _ => Task.FromResult(this.Runtime)).AsTask();

        internal OpenAgentSessionHostRequest Request(
            AgentSessionOpenIntent intent,
            DuplexChannel? channel = null,
            string token = "attachment",
            ProtocolReplayCursor? cursor = null) => new()
        {
            Peer = Peer(),
            OpenRequest = Open(intent) with { AttachmentToken = token, ReplayCursor = cursor },
            Channel = channel ?? this.Channel,
        };

        public async ValueTask DisposeAsync()
        {
            await this.Host.DisposeAsync();
            await this.Channel.DisposeAsync();
        }
    }

    internal sealed class DuplexChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> output = Channel.CreateUnbounded<JsonElement>();
        public ChannelWriter<JsonElement> Writer => this.output.Writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;
        internal ChannelReader<JsonElement> Output => this.output.Reader;
        internal ValueTask SendAsync(AgentSessionCommand command)
            => this.input.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeCommand(command));
        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            this.output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InitialWriteBlockingChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> output = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource initialWriteStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource allowInitialWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly BlockingFirstWriter writer;
        private readonly Func<JsonElement, bool>? blockWrite;
        private int writes;

        internal InitialWriteBlockingChannel(Func<JsonElement, bool>? blockWrite = null)
        {
            this.blockWrite = blockWrite;
            this.writer = new BlockingFirstWriter(this);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;
        internal ChannelReader<JsonElement> Output => this.output.Reader;
        internal Task InitialWriteStarted => this.initialWriteStarted.Task;
        internal JsonElement InitialFrame { get; private set; }
        internal void AllowInitialWrite() => this.allowInitialWrite.SetResult();
        internal void FailInitialWrite(Exception error) => this.allowInitialWrite.SetException(error);

        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            this.output.Writer.TryComplete();
            this.allowInitialWrite.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private sealed class BlockingFirstWriter(InitialWriteBlockingChannel owner)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null)
                => owner.output.Writer.TryComplete(error);

            public override bool TryWrite(JsonElement item)
                => owner.output.Writer.TryWrite(item);

            public override ValueTask<bool> WaitToWriteAsync(
                CancellationToken cancellationToken = default)
                => owner.output.Writer.WaitToWriteAsync(cancellationToken);

            public override ValueTask WriteAsync(
                JsonElement item,
                CancellationToken cancellationToken = default)
                => (owner.blockWrite?.Invoke(item) ?? true)
                    && Interlocked.Increment(ref owner.writes) == 1
                    ? new(owner.WriteInitialAsync(item, cancellationToken))
                    : owner.output.Writer.WriteAsync(item, cancellationToken);
        }

        private async Task WriteInitialAsync(JsonElement item, CancellationToken cancellationToken)
        {
            this.InitialFrame = item;
            this.initialWriteStarted.TrySetResult();
            await this.allowInitialWrite.Task.WaitAsync(cancellationToken);
            await this.output.Writer.WriteAsync(item, cancellationToken);
        }
    }

    private sealed class InitialWriteThrowingChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly ThrowingWriter writer = new();

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;

        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private sealed class ThrowingWriter : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => true;
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(
                CancellationToken cancellationToken = default)
                => ValueTask.FromException<bool>(
                    new InvalidOperationException("snapshot write failed"));
            public override ValueTask WriteAsync(
                JsonElement item,
                CancellationToken cancellationToken = default)
                => ValueTask.FromException(
                    new InvalidOperationException("snapshot write failed"));
        }
    }

    private sealed class BufferedWriteThrowingChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> output = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource initialWriteStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource allowInitialWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FirstWriteOnlyWriter writer;
        private int writes;

        internal BufferedWriteThrowingChannel()
        {
            this.writer = new FirstWriteOnlyWriter(this);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;
        internal ChannelReader<JsonElement> Output => this.output.Reader;
        internal Task InitialWriteStarted => this.initialWriteStarted.Task;
        internal InvalidOperationException Failure { get; } = new("buffered write failed");
        internal JsonElement FailedFrame { get; private set; }
        internal void AllowInitialWrite() => this.allowInitialWrite.TrySetResult();

        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            this.output.Writer.TryComplete();
            this.allowInitialWrite.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private sealed class FirstWriteOnlyWriter(BufferedWriteThrowingChannel owner)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null)
                => owner.output.Writer.TryComplete(error);
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(
                CancellationToken cancellationToken = default)
                => new(true);
            public override ValueTask WriteAsync(
                JsonElement item,
                CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref owner.writes) == 1)
                    return new(owner.WriteInitialAsync(item, cancellationToken));
                owner.FailedFrame = item;
                return ValueTask.FromException(owner.Failure);
            }
        }

        private async Task WriteInitialAsync(JsonElement item, CancellationToken cancellationToken)
        {
            this.initialWriteStarted.TrySetResult();
            await this.allowInitialWrite.Task.WaitAsync(cancellationToken);
            await this.output.Writer.WriteAsync(item, cancellationToken);
        }
    }
}
