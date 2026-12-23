using System.Text.Json;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed class AgentSessionInteractionStoreTests
{
    [Fact]
    public async Task Store_ReconciliationPreservesOriginalOwnerAndUsesOnlyCurrentDeliveryGeneration()
    {
        var store = new AgentSessionInteractionStore();
        var command = Command(false);
        var request = Request(Session(), command);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var executions = 0;
        var original = store.RequestAsync("execute-agent-interaction", request, command, async () =>
        {
            executions++;
            await release.Task;
            return Outcome(command);
        }, CancellationToken.None, cancellation.Token);
        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
            var replacement = request with
            {
                DeliverySession = request.Session with { AttachmentGenerationId = Guid.NewGuid() },
            };
            var rejoin = store.RequestAsync("reconcile-agent-interaction", replacement, command,
                () => throw new InvalidOperationException("The original execution was replaced."),
                CancellationToken.None, CancellationToken.None);
            Assert.False(rejoin.IsCompleted);
            release.TrySetResult();
            var page = await rejoin;
            Assert.Equal(1, executions);
            Assert.Equal(replacement.DeliverySession.AttachmentGenerationId, page.AttachmentGeneration);
            var receipt = await store.RequestAsync("ack-agent-interaction",
                replacement with { Nonce = page.Nonce, Offset = page.Length }, command,
                () => throw new InvalidOperationException("Acknowledgement executed a command."),
                CancellationToken.None, CancellationToken.None);
            Assert.True(receipt.Acknowledged);
            var reconciled = await store.RequestAsync("reconcile-agent-interaction", replacement, command,
                () => throw new InvalidOperationException("Acknowledged reconciliation executed a command."),
                CancellationToken.None, CancellationToken.None);
            Assert.True(reconciled.Acknowledged);
            Assert.Equal(receipt.Nonce, reconciled.Nonce);
        }
        finally { release.TrySetResult(); await store.DisposeAsync(); }
    }

    [Fact]
    public async Task Store_ReclaimedAcknowledgementRequiresJournalRecoveryAndNeverRetiresNewOccupant()
    {
        var store = new AgentSessionInteractionStore();
        var command = Command(false);
        var request = Request(Session(), command);
        Task<AgentSessionInteractionPage> Exchange(string operation, AgentSessionInteractionRequest value,
            Func<Task<AgentSessionInteractionOutcome>> execute)
            => store.RequestAsync(operation, value, command, execute, CancellationToken.None, CancellationToken.None);
        try
        {
            var first = await Exchange("execute-agent-interaction", request, () => Task.FromResult(Outcome(command)));
            var acknowledgement = request with { Nonce = first.Nonce, Offset = first.Length };
            _ = await Exchange("ack-agent-interaction", acknowledgement,
                () => throw new InvalidOperationException("Acknowledgement executed."));
            var next = Command(false);
            var nextRequest = Request(request.Session, next);
            var nextPage = await store.RequestAsync("execute-agent-interaction", nextRequest, next,
                () => Task.FromResult(Outcome(next)), CancellationToken.None, CancellationToken.None);
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Exchange("ack-agent-interaction",
                acknowledgement, () => throw new InvalidOperationException("Stale acknowledgement executed.")));
            var journalRecoveries = 0;
            var recovered = await Exchange("reconcile-agent-interaction",
                request with { Nonce = first.Nonce }, () =>
                {
                    journalRecoveries++;
                    return Task.FromResult(Outcome(command));
                });
            Assert.Equal(1, journalRecoveries);
            Assert.NotEqual(first.Nonce, recovered.Nonce);
            Assert.Equal(first.Data, recovered.Data);
            Assert.False(recovered.Acknowledged);
            var stillOwned = await store.RequestAsync("read-agent-interaction",
                nextRequest with { Nonce = nextPage.Nonce }, next,
                () => throw new InvalidOperationException("New occupant executed twice."),
                CancellationToken.None, CancellationToken.None);
            Assert.Equal(nextPage.Nonce, stillOwned.Nonce);
            Assert.False(stillOwned.Acknowledged);
        }
        finally { await store.DisposeAsync(); }
    }

    [Fact]
    public async Task Store_ExecutionStartsOutsideStoreLockWithImmutableOwnerAlreadyPublished()
    {
        var store = new AgentSessionInteractionStore();
        var command = Command(false);
        var request = Request(Session(), command);
        var gate = typeof(AgentSessionInteractionStore).GetField("gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store)!;
        try
        {
            _ = await store.RequestAsync("execute-agent-interaction", request, command, async () =>
            {
                Assert.False(Monitor.IsEntered(gate));
                await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => store.RequestAsync(
                    "execute-agent-interaction", request with
                    {
                        Session = request.Session with { AttachmentGenerationId = Guid.NewGuid() },
                    }, command, () => throw new InvalidOperationException("Reentrant immutable mismatch executed."),
                    CancellationToken.None, CancellationToken.None));
                return Outcome(command);
            }, CancellationToken.None, CancellationToken.None);
        }
        finally { await store.DisposeAsync(); }
    }

    [Fact]
    public async Task Store_CancelledWaitKeepsSixNormalAndTwoInterruptOwnersUntilActualExecutionAndCachedDrain()
    {
        var store = new AgentSessionInteractionStore();
        var session = Session();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var commands = Enumerable.Range(0, 8).Select(index => Command(index >= 6)).ToArray();
        var requests = commands.Select(command => Request(session, command)).ToArray();
        var executions = 0;
        var pending = commands.Select((command, index) => store.RequestAsync("execute-agent-interaction",
            requests[index], command, async () =>
            {
                Interlocked.Increment(ref executions);
                await release.Task;
                return Outcome(command);
            }, CancellationToken.None, index == 0 ? cancellation.Token : CancellationToken.None)).ToArray();
        try
        {
            Assert.Equal(8, executions);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending[0]);
            foreach (var urgent in new[] { false, true })
            {
                var overflow = Command(urgent);
                await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => store.RequestAsync("execute-agent-interaction",
                    Request(session, overflow), overflow, () => throw new InvalidOperationException("Capacity bypassed."),
                    CancellationToken.None, CancellationToken.None));
            }
            var rejoin = store.RequestAsync("execute-agent-interaction", requests[0], commands[0],
                () => throw new InvalidOperationException("Immutable rejoin executed twice."),
                CancellationToken.None, CancellationToken.None);
            var drain = store.DisposeAsync();
            Assert.Same(drain, store.DisposeAsync());
            Assert.False(drain.IsCompleted);
            Assert.False(rejoin.IsCompleted);
            release.TrySetResult();
            var pages = await Task.WhenAll(pending.Skip(1).Append(rejoin));
            Assert.All(pages, page => Assert.NotEmpty(page.Data));
            await drain;
            Assert.Equal(8, executions);
        }
        finally { release.TrySetResult(); await store.DisposeAsync(); }
    }

    [Fact]
    public async Task Store_ExactNonceBindingAndCompleteFrontierOwnPagingAcknowledgementAndSlotReuse()
    {
        var store = new AgentSessionInteractionStore();
        var command = Command(false);
        var request = Request(Session(), command);
        var executed = 0;
        Task<AgentSessionInteractionOutcome> Execute()
        {
            executed++;
            return Task.FromResult(Outcome(command, new string('b', 70000)));
        }
        Task<AgentSessionInteractionPage> Exchange(string operation, AgentSessionInteractionRequest value)
            => store.RequestAsync(operation, value, command, Execute, CancellationToken.None, CancellationToken.None);
        try
        {
            var first = await Exchange("execute-agent-interaction", request);
            Assert.Equal(AgentSessionInteractionControl.PageByteLimit, first.Data.Length);
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Exchange("read-agent-interaction",
                request with { Nonce = Guid.NewGuid() }));
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Exchange("read-agent-interaction",
                request with { Nonce = first.Nonce, Session = request.Session with { AttachmentGenerationId = Guid.NewGuid() } }));
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Exchange("ack-agent-interaction",
                request with { Nonce = first.Nonce, Offset = first.Length - 1 }));
            using var body = new MemoryStream();
            var page = first;
            while (true)
            {
                body.Write(page.Data);
                if (body.Length == first.Length) break;
                page = await Exchange("read-agent-interaction", request with { Nonce = first.Nonce, Offset = checked((int)body.Length) });
                Assert.InRange(page.Data.Length, 1, AgentSessionInteractionControl.PageByteLimit);
            }
            var outcome = JsonSerializer.Deserialize<AgentSessionInteractionOutcome>(body.ToArray(), AgentSessionProtocolCodec.Options)!;
            Assert.Equal(new string('b', 70000), outcome.Completion!.Result!.Value.GetString());
            var ack = request with { Nonce = first.Nonce, Offset = first.Length };
            Assert.True((await Exchange("ack-agent-interaction", ack)).Acknowledged);
            Assert.True((await Exchange("ack-agent-interaction", ack)).Acknowledged);
            var next = Command(false);
            _ = await store.RequestAsync("execute-agent-interaction", Request(request.Session, next), next,
                () => Task.FromResult(Outcome(next)), CancellationToken.None, CancellationToken.None);
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Exchange("ack-agent-interaction", ack));
            Assert.Equal(1, executed);
        }
        finally { await store.DisposeAsync(); }
    }

    private static AgentSessionInteractionOutcome Outcome(AgentSessionCommand command, string text = "complete")
        => new(Completion: new() { CommandId = command.CommandId, Result = JsonSerializer.SerializeToElement(text) });

    private static AgentSessionInteractionRequest Request(AgentSessionOpenRequest session, AgentSessionCommand command)
        => new(session, AgentSessionProtocolCodec.SerializeCommand(command));

    private static AgentSessionCommand Command(bool urgent)
    {
        var id = Guid.NewGuid();
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        if (urgent) return new InterruptCommand { CommandId = id, CorrelationId = Guid.NewGuid(), RuntimeEpoch = epoch };
        return new CreateQueueCommand
        {
            CommandId = id, CorrelationId = Guid.NewGuid(), RuntimeEpoch = epoch,
            ExpectedRevision = 0,
            Configuration = new() { Name = "Held", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
        };
    }

    private static AgentSessionOpenRequest Session() => new()
    {
        ProtocolVersion = AgentSessionProtocol.Version, AgentSessionId = "synthetic-interaction",
        ExpectedOwningProfileEntityId = Guid.NewGuid().ToString(), ExpectedOwnershipGeneration = 1,
        AttachmentGenerationId = Guid.NewGuid(), AttachmentToken = Guid.NewGuid().ToString("N"),
        OpenIntent = AgentSessionOpenIntent.Attach, Capabilities = [AgentSessionInteractionControl.Capability],
    };
}
