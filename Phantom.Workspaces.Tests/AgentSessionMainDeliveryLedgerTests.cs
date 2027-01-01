using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed class AgentSessionMainDeliveryLedgerTests
{
    [Fact]
    public async Task InitialCutAndLiveCredit_RequireBothAdmissionAndActualWrite()
    {
        var generation = Guid.NewGuid();
        var ledger = new AgentSessionMainDeliveryLedger(generation);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = ledger.Issue(Frame(), written.Task);
        var initial = ledger.PrepareInitial([Frame(), Frame()]);
        var stamp = Assert.IsType<AgentSessionMainDeliveryStamp>(initial.Frames[0].MainDelivery);
        Assert.All(initial.Frames, frame =>
        {
            Assert.Equal(generation, frame.MainDelivery!.AttachmentGenerationId);
            Assert.Equal(stamp.Nonce, frame.MainDelivery.Nonce);
            Assert.Equal(1, frame.MainDelivery.Ordinal);
            Assert.Equal(2, frame.MainDelivery.Count);
        });
        Assert.Equal([0, 1], initial.Frames.Select(frame => frame.MainDelivery!.Index));
        Assert.Equal(2, live.Frame.MainDelivery!.Ordinal);
        Assert.False(initial.Admission.IsCompleted);
        Assert.False(live.Admission.IsCompleted);
        Assert.Equal(new(stamp.Nonce, 2), ledger.Acknowledge(stamp.Nonce, 2));
        Assert.False(initial.Admission.IsCompleted);
        Assert.False(live.Admission.IsCompleted);
        ledger.InitialWritesCompleted();
        await initial.Admission;
        written.SetResult();
        await live.Admission;
        Assert.Equal(new(stamp.Nonce, 2), ledger.Acknowledge(stamp.Nonce, 2));
        Assert.Equal(new(stamp.Nonce, 1), ledger.Acknowledge(stamp.Nonce, 1));
    }

    [Fact]
    public async Task CanceledWaitAndInvalidCredit_DoNotReleaseIssuedOwnership()
    {
        var ledger = new AgentSessionMainDeliveryLedger(Guid.NewGuid());
        var initial = ledger.PrepareInitial([Frame()]);
        var stamp = initial.Frames[0].MainDelivery!;
        ledger.InitialWritesCompleted();
        using var cancellation = new CancellationTokenSource();
        var waiting = initial.Admission.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Throws<RemoteAgentProtocolException>(() => ledger.Acknowledge(Guid.NewGuid(), 1));
        Assert.Throws<RemoteAgentProtocolException>(() => ledger.Acknowledge(stamp.Nonce, 0));
        Assert.Throws<RemoteAgentProtocolException>(() => ledger.Acknowledge(stamp.Nonce, 2));
        Assert.False(initial.Admission.IsCompleted);
        ledger.Acknowledge(stamp.Nonce, 1);
        await initial.Admission;
    }

    [Fact]
    public async Task Abort_PreservesWriteAndAdmissionFailures_AndFencesFutureCredit()
    {
        var ledger = new AgentSessionMainDeliveryLedger(Guid.NewGuid());
        var initial = ledger.PrepareInitial([Frame()]);
        ledger.InitialWritesCompleted();
        var writeFailure = new IOException("Synthetic actual write failure.");
        var cleanupFailure = new InvalidOperationException("Synthetic owner cleanup failure.");
        var live = ledger.Issue(Frame(), Task.FromException(writeFailure));
        ledger.Abort(cleanupFailure);
        Assert.Same(cleanupFailure, await Assert.ThrowsAsync<InvalidOperationException>(() => initial.Admission));
        await Assert.ThrowsAnyAsync<Exception>(() => live.Admission);
        var failures = live.Admission.Exception!.Flatten().InnerExceptions;
        Assert.Contains(writeFailure, failures);
        Assert.Contains(cleanupFailure, failures);
        Assert.Same(cleanupFailure, Assert.Throws<InvalidOperationException>(
            () => ledger.Acknowledge(initial.Frames[0].MainDelivery!.Nonce, 1)));
        Assert.Same(cleanupFailure, Assert.Throws<InvalidOperationException>(
            () => ledger.Issue(Frame(), Task.CompletedTask)));
    }

    [Fact]
    public async Task Capacity_IsBoundedAndOnlyExactCreditOrFailureSettlesEntries()
    {
        var ledger = new AgentSessionMainDeliveryLedger(Guid.NewGuid());
        var initial = ledger.PrepareInitial([Frame()]);
        ledger.InitialWritesCompleted();
        var pending = Enumerable.Range(0, 4097).Select(_ => ledger.Issue(Frame(), Task.CompletedTask)).ToArray();
        Assert.Throws<RemoteAgentProtocolException>(() => ledger.Issue(Frame(), Task.CompletedTask));
        Assert.All(pending, entry => Assert.False(entry.Admission.IsCompleted));
        var nonce = initial.Frames[0].MainDelivery!.Nonce;
        ledger.Acknowledge(nonce, 1);
        await initial.Admission;
        var replacement = ledger.Issue(Frame(), Task.CompletedTask);
        Assert.False(replacement.Admission.IsCompleted);
        ledger.Acknowledge(nonce, replacement.Frame.MainDelivery!.Ordinal);
        await Task.WhenAll(pending.Select(entry => entry.Admission).Append(replacement.Admission));
    }

    private static AgentSessionServerFrame Frame() => new()
    {
        ProtocolVersion = AgentSessionProtocol.Version,
        Type = "projection-checkpoint",
        CorrelationId = Guid.NewGuid(),
        RuntimeEpoch = new() { Value = Guid.NewGuid() },
        Sequence = 1,
        Payload = JsonSerializer.SerializeToElement(new { }),
    };
}
