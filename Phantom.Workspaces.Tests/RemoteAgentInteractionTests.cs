using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using System.Text.Json;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionInteraction_MissingGrantUsesLegacyMainAndReplacementNegotiatesIndependently(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.DeclineInteractionControl = true;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true, boundedHistory: false);
        await CreateAsync("Legacy MAIN without grant");
        Assert.Equal(0, fixture.Client.InteractionCommandOwnership.AdmittedRecords);
        Assert.Equal(0, fixture.Client.OwnedInteractionCount);
        Assert.Equal(1, fixture.Runtime.InteractionExecutions);
        wire.DeclineInteractionControl = false;
        await fixture.ReconnectAcrossParentLossAsync();
        await CreateAsync("New admitted generation with grant");
        Assert.Equal(1, fixture.Client.InteractionCommandOwnership.AdmittedRecords);
        Assert.Equal(0, fixture.Client.OwnedInteractionCount);
        Assert.Equal(2, fixture.Runtime.InteractionExecutions);
        Assert.Single(fixture.Runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "Legacy MAIN without grant");
        Assert.Single(fixture.Runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "New admitted generation with grant");

        async Task CreateAsync(string name)
        {
            var result = await fixture.Remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRevision = fixture.Remote.InputQueues.Snapshot.Revision,
                Configuration = new() { Name = name, Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, TestContext.Current.CancellationToken);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionInteraction_CancelledCallerAndConcurrentTeardownJoinActualExecutionOwner(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.ObservePhysicalMainWrites = true;
        var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true, boundedHistory: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeInteractionOutcomeAsync = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        using var caller = new CancellationTokenSource();
        Exception? expectedFailure = null;
        try
        {
            var pending = fixture.Remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRevision = fixture.Remote.InputQueues.Snapshot.Revision,
                Configuration = new() { Name = "Actual retained execution", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, caller.Token);
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, fixture.Runtime.InteractionExecutions);
            Assert.Single(fixture.Runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "Actual retained execution");
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(1, fixture.Client.OwnedInteractionCount);
            wire.Observe("interaction teardown: actual client retirement entering");
            var clientRetirement = fixture.Client.DisposeAsync().AsTask();
            Assert.Same(clientRetirement, fixture.Client.DisposeAsync().AsTask());
            var actualRetirement = fixture.Runtime.Interactions.DisposeAsync();
            Assert.Same(actualRetirement, fixture.Runtime.Interactions.DisposeAsync());
            Assert.False(actualRetirement.IsCompleted);
            release.TrySetResult();
            await actualRetirement;
            wire.Observe("interaction teardown: execution store retired; reply not proven drained");
            expectedFailure = await Record.ExceptionAsync(() => clientRetirement);
            wire.Observe("interaction teardown: actual client retirement settled");
            Assert.NotNull(expectedFailure);
            await Assert.IsType<ProductionRecoveryFixture>(fixture.Owner).DrainReverseRecoveryControlsAsync();
            Assert.Equal(1, fixture.Client.OwnedInteractionCount);
            Assert.Equal(1, fixture.Client.InteractionCommandOwnership.Records);
            Assert.Equal(1, fixture.Runtime.InteractionExecutions);
            Assert.Single(fixture.Runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "Actual retained execution");
            Assert.All(fixture.Runtime.Interactions.PreparedOwnership, value =>
            {
                Assert.Equal(0, value.Records);
                Assert.Equal(0, value.Bytes);
                Assert.Equal(value.AdmittedBytes, value.RetiredBytes);
            });
        }
        finally
        {
            release.TrySetResult();
            var cleanup = await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask());
            if (expectedFailure is null)
            {
                if (cleanup is not null) throw cleanup;
            }
            else
            {
                var expected = expectedFailure is AggregateException aggregate
                    ? aggregate.Flatten().InnerExceptions : [expectedFailure];
                var actual = Assert.IsType<AggregateException>(cleanup).Flatten().InnerExceptions;
                Assert.NotEmpty(actual);
                Assert.All(actual, error => Assert.Contains(expected, value => ReferenceEquals(value, error)));
            }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ProductionInteraction_SelectedReplacementCanEndBeforeItsDeliverySessionIsUsed(bool reverse, bool disposedReceive)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.ForceDisposedMainReceiveAfterAbort = disposedReceive;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true, boundedHistory: false);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selections = 0;
        fixture.Client.BeforeInteractionCarrierRejoinAsync = async () =>
        {
            if (Interlocked.Increment(ref selections) != 1) return;
            selected.TrySetResult();
            await release.Task;
        };
        wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-recovery-result") return ValueTask.FromResult(true);
            var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
            if (reply.Result is not { } raw || !raw.TryGetProperty("command-id", out _))
                return ValueTask.FromResult(true);
            return ValueTask.FromResult(!dropped.TrySetResult());
        };
        var commandId = Guid.NewGuid();
        try
        {
            var pending = fixture.Remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = commandId, ExpectedRevision = fixture.Remote.InputQueues.Snapshot.Revision,
                Configuration = new() { Name = "Consecutive admitted carriers", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, TestContext.Current.CancellationToken);
            await dropped.Task.WaitAsync(TestContext.Current.CancellationToken);
            await fixture.ReconnectAcrossParentLossAsync();
            var selection = await Task.WhenAny(selected.Task, pending).WaitAsync(TestContext.Current.CancellationToken);
            if (ReferenceEquals(selection, pending))
            {
                await pending;
                Assert.Fail("The uncertain interaction completed before selecting its replacement carrier.");
            }
            await selected.Task.WaitAsync(TestContext.Current.CancellationToken);
            var selectedGeneration = fixture.Client.CanonicalAttachmentGeneration;
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, fixture.Client.OwnedInteractionCount);
            await fixture.ReconnectAcrossParentLossAsync();
            Assert.NotEqual(selectedGeneration, fixture.Client.CanonicalAttachmentGeneration);
            Assert.False(pending.IsCompleted);
            release.TrySetResult();
            var outcome = await pending.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, outcome.Status);
            Assert.Equal(commandId, outcome.CommandId);
            Assert.Equal(1, fixture.Runtime.InteractionExecutions);
            Assert.Equal(2, selections);
            Assert.Equal(disposedReceive ? 2 : 0, wire.DisposedMainReceives);
            var recovered = Assert.Single(wire.InteractionRequests, value => value.Operation == "reconcile-agent-interaction");
            Assert.Equal(fixture.Client.CanonicalAttachmentGeneration, recovered.Request.DeliverySession?.AttachmentGenerationId);
            await fixture.Client.DrainInteractionOperationsAsync();
            Assert.Equal(0, fixture.Client.OwnedInteractionCount);
            await fixture.Runtime.DrainPublicationsAsync();
            await fixture.Remote.DrainAdmittedFramesAsync();
        }
        finally
        {
            release.TrySetResult();
            fixture.Client.BeforeInteractionCarrierRejoinAsync = null;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProductionInteraction_PolicyRevocationOrGenuineApplicationFailureRemainsFatalAndOwned(
        bool reverse, bool applicationFailure)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true, boundedHistory: false);
        Exception? expectedFailure = null;
        try
        {
            var commandId = Guid.NewGuid();
            var primary = new EndOfStreamException("Synthetic actual foreground application failed after applying.");
            var actualApply = fixture.Client.ApplyInteractionOutcomeAsync!;
            var applications = 0;
            fixture.Client.ApplyInteractionOutcomeAsync = async (command, completed, generation) =>
            {
                await actualApply(command, completed, generation);
                applications++;
                if (applicationFailure) throw primary;
            };
            var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!applicationFailure)
            {
                wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
                {
                    if (frame.GetProperty("type").GetString() != "channel-recovery-result") return ValueTask.FromResult(true);
                    var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
                    if (reply.Result is not { } raw || !raw.TryGetProperty("command-id", out _))
                        return ValueTask.FromResult(true);
                    var page = raw.Deserialize<AgentSessionInteractionPage>(AgentSessionProtocolCodec.Options)!;
                    return ValueTask.FromResult(page.CommandId != commandId || !dropped.TrySetResult());
                };
                wire.BeforeRecoveryControlAsync = async (request, cancellationToken) =>
                {
                    if (request.GetProperty("type").GetString() == "reconcile-agent-interaction")
                        await Assert.IsType<ProductionRecoveryFixture>(fixture.Owner).SetCallerAuthorizationAsync(allowed: false);
                };
            }
            var pending = fixture.Remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = commandId, ExpectedRevision = fixture.Remote.InputQueues.Snapshot.Revision,
                Configuration = new() { Name = "Retained fatal owner", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, TestContext.Current.CancellationToken);
            if (!applicationFailure)
            {
                await dropped.Task.WaitAsync(TestContext.Current.CancellationToken);
                await fixture.ReconnectAcrossParentLossAsync();
            }
            expectedFailure = applicationFailure
                ? await Assert.ThrowsAsync<EndOfStreamException>(() => pending)
                : await Assert.ThrowsAsync<TransportException>(() => pending);
            if (applicationFailure) Assert.Same(primary, expectedFailure);
            Assert.Equal(applicationFailure ? 1 : 0, applications);
            Assert.Equal(1, fixture.Client.OwnedInteractionCount);
            Assert.Equal(1, fixture.Runtime.InteractionExecutions);
            Assert.Single(fixture.Runtime.Chat.InputQueues.Snapshot.Queues, value => value.Name == "Retained fatal owner");
            Assert.Equal(applicationFailure ? 0 : 1,
                wire.InteractionRequests.Count(value => value.Operation == "reconcile-agent-interaction"));
            Assert.DoesNotContain(wire.InteractionRequests, value => value.Operation == "ack-agent-interaction");
            var first = fixture.Client.DisposeAsync().AsTask();
            Assert.Same(first, fixture.Client.DisposeAsync().AsTask());
            Assert.Same(expectedFailure, await Record.ExceptionAsync(() => first));
            Assert.Equal(1, fixture.Client.OwnedInteractionCount);
        }
        finally
        {
            wire.BeforeRecoveryControlAsync = null;
            var cleanup = await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask());
            if (expectedFailure is null)
            {
                if (cleanup is not null) throw cleanup;
            }
            else
            {
                var errors = Assert.IsType<AggregateException>(cleanup).Flatten().InnerExceptions;
                Assert.NotEmpty(errors);
                Assert.All(errors, error => Assert.Same(expectedFailure, error));
            }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProductionInteraction_SixQueueAndTwoInterruptOwnersSurviveCallerCancellationAndParentTurnover(
        bool reverse, bool physicalParentLoss)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.ReuseMainTransport = !physicalParentLoss;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true,
            boundedHistory: false);
        var commands = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        var arrived = commands.ToDictionary(id => id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var rejoined = commands.ToDictionary(id => id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-recovery-result") return ValueTask.FromResult(true);
            var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
            if (reply.Result is not { } raw || !raw.TryGetProperty("command-id", out _))
                return ValueTask.FromResult(true);
            var page = raw.Deserialize<AgentSessionInteractionPage>(AgentSessionProtocolCodec.Options)!;
            if (page.Offset != 0 || !arrived.TryGetValue(page.CommandId, out var signal)) return ValueTask.FromResult(true);
            if (signal.TrySetResult() || rejoined[page.CommandId].TrySetResult()) return ValueTask.FromResult(false);
            return ValueTask.FromResult(true);
        };
        using var caller = new CancellationTokenSource();
        var executions = fixture.Runtime.InteractionExecutions;
        List<Task> callers = [];
        for (var index = 0; index < 6; index++)
        {
            callers.Add(fixture.Remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = commands[index], ExpectedRevision = fixture.Runtime.Chat.InputQueues.Snapshot.Revision,
                Configuration = new()
                {
                    Name = $"Retained normal {index}", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1,
                },
            }, index == 0 ? caller.Token : TestContext.Current.CancellationToken));
            await arrived[commands[index]].Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        for (var index = 6; index < 8; index++)
        {
            callers.Add(fixture.Client.InterruptAsync(commands[index], TestContext.Current.CancellationToken));
            await arrived[commands[index]].Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        Assert.All(callers, pending => Assert.False(pending.IsCompleted));
        Assert.Equal(8, fixture.Client.OwnedInteractionCount);
        Assert.Equal(executions + 8, fixture.Runtime.InteractionExecutions);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callers[0]);
        Assert.Equal(8, fixture.Client.OwnedInteractionCount);
        await Assert.ThrowsAsync<TransportException>(() => fixture.Client.CreateQueueAsync(new()
        {
            CommandId = Guid.NewGuid(), ExpectedRevision = fixture.Runtime.Chat.InputQueues.Snapshot.Revision,
            Configuration = new() { Name = "Must not bypass normal capacity", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
        }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<TransportException>(() =>
            fixture.Client.InterruptAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Equal(executions + 8, fixture.Runtime.InteractionExecutions);
        await ReconnectAsync();
        await Task.WhenAll(rejoined.Values.Select(signal => signal.Task)).WaitAsync(TestContext.Current.CancellationToken);
        Assert.All(callers.Skip(1), pending => Assert.False(pending.IsCompleted));
        Assert.Equal(8, fixture.Client.OwnedInteractionCount);
        Assert.Equal(executions + 8, fixture.Runtime.InteractionExecutions);
        await ReconnectAsync();
        await Task.WhenAll(callers.Skip(1)).WaitAsync(TestContext.Current.CancellationToken);
        await fixture.Client.DrainInteractionOperationsAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, fixture.Client.OwnedInteractionCount);
        Assert.Equal(executions + 8, fixture.Runtime.InteractionExecutions);
        Assert.Equal(6, fixture.Runtime.Chat.InputQueues.Snapshot.Queues.Count(value => value.Name.StartsWith("Retained normal ", StringComparison.Ordinal)));
        Assert.Equal(fixture.Runtime.Chat.InputQueues.Snapshot.Revision, fixture.Remote.InputQueues.Snapshot.Revision);
        foreach (var commandId in commands)
        {
            var requests = wire.InteractionRequests.Where(value =>
                AgentSessionProtocolCodec.DeserializeCommand(value.Request.Command).CommandId == commandId).ToArray();
            var original = Assert.Single(requests, value => value.Operation == "execute-agent-interaction").Request;
            var recoveries = requests.Where(value => value.Operation == "reconcile-agent-interaction").ToArray();
            Assert.Equal(2, recoveries.Length);
            Assert.All(recoveries, value =>
            {
                Assert.Equal(original.Command.GetRawText(), value.Request.Command.GetRawText());
                Assert.Equal(AgentSessionProtocolCodec.SerializeOpen(original.Session).GetRawText(),
                    AgentSessionProtocolCodec.SerializeOpen(value.Request.Session).GetRawText());
            });
        }
        await fixture.Runtime.DrainPublicationsAsync();
        await fixture.Remote.DrainAdmittedFramesAsync();

        Task ReconnectAsync() => physicalParentLoss ? fixture.ReconnectAcrossParentLossAsync() :
            fixture.ReconnectWithChangesAsync(static () => { });
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    [InlineData(false, 5)]
    [InlineData(true, 5)]
    public async Task ProductionInteraction_LostResultPageOrApplicationReceiptRejoinsSameMutationAcrossParentLoss(
        bool reverse, int loss)
    {
        var reporter = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        IChannelRecoveryControlClient? carrier = null;
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session")
                carrier = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            return Task.FromResult(channel);
        };
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true,
            boundedHistory: false);
        var queues = fixture.Remote.InputQueues;
        var created = await queues.CreateQueueAsync(new()
        {
            CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
            Configuration = new() { Name = "Retained interaction", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
        }, TestContext.Current.CancellationToken);
        Assert.Equal(AgentInputQueueCommandStatus.Applied, created.Status);
        var queue = Assert.Single(queues.Snapshot.Queues, value => value.Name == "Retained interaction");
        for (var index = 0; index < 5; index++)
        {
            var enqueued = await queues.EnqueueAsync(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
                TargetQueueId = queue.QueueId, Messages = [new ChatMessage(ChatRole.User, $"{index} " + new string('p', 8192))],
            }, TestContext.Current.CancellationToken);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, enqueued.Status);
        }
        var originalRuntime = fixture.Runtime;
        var originalEpoch = fixture.Client.DisplayRuntimeEpoch;
        var executions = fixture.Runtime.InteractionExecutions;
        var originalGeneration = fixture.Client.CanonicalAttachmentGeneration;
        var commandId = Guid.NewGuid();
        var revision = queues.Snapshot.Revision;
        var dropped = new TaskCompletionSource<AgentSessionInteractionPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var droppedRequest = new TaskCompletionSource<AgentSessionInteractionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.DropClientFrame = frame =>
        {
            if (loss < 4 || frame.GetProperty("type").GetString() != "channel-recovery-control") return false;
            var control = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlRequest>()!;
            if (control.Request.GetProperty("type").GetString() !=
                (loss == 4 ? "execute-agent-interaction" : "ack-agent-interaction")) return false;
            var request = control.Request.GetProperty("request").Deserialize<AgentSessionInteractionRequest>(
                AgentSessionProtocolCodec.Options)!;
            return AgentSessionProtocolCodec.DeserializeCommand(request.Command).CommandId == commandId &&
                droppedRequest.TrySetResult(request);
        };
        wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
        {
            if (loss >= 4) return ValueTask.FromResult(true);
            if (frame.GetProperty("type").GetString() != "channel-recovery-result") return ValueTask.FromResult(true);
            var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
            if (reply.Result is not { } raw || !raw.TryGetProperty("command-id", out _))
                return ValueTask.FromResult(true);
            var page = raw.Deserialize<AgentSessionInteractionPage>(AgentSessionProtocolCodec.Options)!;
            if (page.CommandId != commandId || dropped.Task.IsCompleted) return ValueTask.FromResult(true);
            var target = loss switch
            {
                0 => !page.Acknowledged && page.Offset == 0,
                1 => !page.Acknowledged && page.Offset == AgentSessionInteractionControl.PageByteLimit,
                _ => page.Acknowledged,
            };
            if (!target) return ValueTask.FromResult(true);
            dropped.TrySetResult(page);
            return ValueTask.FromResult(false);
        };
        var pending = queues.ConfigureAsync(new()
        {
            CommandId = commandId, ExpectedRevision = revision, QueueId = queue.QueueId,
            Configuration = new() { Name = "Recovered interaction", Immediacy = AgentInputQueueImmediacy.Held, Priority = 2 },
        }, TestContext.Current.CancellationToken);
        var lost = loss < 4 ? await dropped.Task.WaitAsync(TestContext.Current.CancellationToken) : null;
        var unsent = loss >= 4 ? await droppedRequest.Task.WaitAsync(TestContext.Current.CancellationToken) : null;
        Assert.False(pending.IsCompleted);
        Assert.Equal(revision + (loss == 4 ? 0 : 1), fixture.Runtime.Chat.InputQueues.Snapshot.Revision);
        if (loss == 3)
        {
            var reused = await queues.CreateQueueAsync(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRevision = revision + 1,
                Configuration = new() { Name = "Actual reclaimed-slot occupant", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, TestContext.Current.CancellationToken);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, reused.Status);
            var originalRequest = Assert.Single(wire.InteractionRequests, value => value.Operation == "execute-agent-interaction" &&
                AgentSessionProtocolCodec.DeserializeCommand(value.Request.Command).CommandId == commandId).Request;
            var wrongOrigin = originalRequest with
            {
                Session = originalRequest.Session with { AttachmentGenerationId = Guid.NewGuid() },
                DeliverySession = originalRequest.Session, Nonce = lost!.Nonce,
            };
            await Assert.ThrowsAsync<TransportException>(() => carrier!.RecoverAsync(Guid.NewGuid(),
                JsonSerializer.SerializeToElement(new
                {
                    type = "reconcile-agent-interaction", interrupt = false, request = wrongOrigin,
                }, AgentSessionProtocolCodec.Options), TestContext.Current.CancellationToken));
        }
        await fixture.ReconnectAcrossParentLossAsync();
        var result = await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        Assert.Equal(commandId, result.CommandId);
        Assert.Equal(revision + 1, result.Revision);
        Assert.Equal(revision + (loss == 3 ? 2 : 1), fixture.Runtime.Chat.InputQueues.Snapshot.Revision);
        Assert.Equal(executions + (loss == 3 ? 2 : 1), fixture.Runtime.InteractionExecutions);
        Assert.Equal(fixture.Runtime.Chat.InputQueues.Snapshot.Revision, queues.Snapshot.Revision);
        Assert.Same(originalRuntime, fixture.CurrentRuntime());
        Assert.Equal(originalEpoch, fixture.Client.DisplayRuntimeEpoch);
        Assert.NotEqual(originalGeneration, fixture.Client.CanonicalAttachmentGeneration);
        var requests = wire.InteractionRequests.Where(value =>
            AgentSessionProtocolCodec.DeserializeCommand(value.Request.Command).CommandId == commandId).ToArray();
        var original = loss == 4 ? unsent! :
            Assert.Single(requests, value => value.Operation == "execute-agent-interaction").Request;
        var recovery = Assert.Single(requests, value => value.Operation == "reconcile-agent-interaction" &&
            value.Request.DeliverySession?.AttachmentGenerationId == fixture.Client.CanonicalAttachmentGeneration).Request;
        Assert.Equal(AgentSessionProtocolCodec.SerializeOpen(original.Session).GetRawText(),
            AgentSessionProtocolCodec.SerializeOpen(recovery.Session).GetRawText());
        Assert.Equal(original.Command.GetRawText(), recovery.Command.GetRawText());
        Assert.Equal(originalGeneration, recovery.Session.AttachmentGenerationId);
        Assert.Equal(fixture.Client.CanonicalAttachmentGeneration, recovery.DeliverySession?.AttachmentGenerationId);
        if (loss is 1 or 2 or 3) Assert.Equal(lost!.Nonce, recovery.Nonce);
        if (loss == 5) Assert.Equal(unsent!.Nonce, recovery.Nonce);
        Assert.Equal(5, Assert.Single(queues.Snapshot.Queues, value => value.QueueId == queue.QueueId).Items.Length);
        Assert.Equal("Recovered interaction", Assert.Single(queues.Snapshot.Queues, value => value.QueueId == queue.QueueId).Name);
        await fixture.Runtime.DrainPublicationsAsync();
        await fixture.Remote.DrainAdmittedFramesAsync();
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProductionInteraction_PagedQueueReceiptsApplyWhileMainPublicationIsHeld(bool reverse, bool boundedHistory)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(_ => { });
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, interactionControl: true,
            boundedHistory: boundedHistory);
        var queues = fixture.Remote.InputQueues;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var finalMain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalRevision = -1L;
        void ObserveMain(object? sender, AgentSessionServerFrame frame)
        {
            if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is QueueChangedEvent changed &&
                changed.Revision == Interlocked.Read(ref finalRevision)) finalMain.TrySetResult();
        }
        fixture.Client.FrameReceived += ObserveMain;
        fixture.Runtime.BeforePublicationSerialization = _ =>
        {
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        try
        {
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("held interaction MAIN")] });
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var created = await queues.CreateQueueAsync(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
                Configuration = new() { Name = "Independent held queue", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, TestContext.Current.CancellationToken);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, created.Status);
            var queue = Assert.Single(queues.Snapshot.Queues, value => value.Name == "Independent held queue");
            for (var index = 0; index < 5; index++)
            {
                var text = $"{index} " + new string('p', 8192);
                var result = await queues.EnqueueAsync(new()
                {
                    CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
                    TargetQueueId = queue.QueueId, Messages = [new ChatMessage(ChatRole.User, text)],
                }, TestContext.Current.CancellationToken);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                Assert.Equal(result.Revision, queues.Snapshot.Revision);
                Assert.Equal(fixture.Runtime.Chat.InputQueues.Snapshot.Revision, queues.Snapshot.Revision);
                Assert.False(release.IsSet);
            }
            Assert.Equal(5, Assert.Single(queues.Snapshot.Queues, value => value.QueueId == queue.QueueId).Items.Length);
            Interlocked.Exchange(ref finalRevision, queues.Snapshot.Revision);
        }
        finally
        {
            release.Set();
            fixture.Runtime.BeforePublicationSerialization = null;
        }
        await fixture.Runtime.DrainPublicationsAsync();
        await finalMain.Task.WaitAsync(TestContext.Current.CancellationToken);
        await fixture.Remote.DrainAdmittedFramesAsync();
        fixture.Client.FrameReceived -= ObserveMain;
        Assert.Equal(fixture.Runtime.Chat.InputQueues.Snapshot.Revision, queues.Snapshot.Revision);
    }
}
