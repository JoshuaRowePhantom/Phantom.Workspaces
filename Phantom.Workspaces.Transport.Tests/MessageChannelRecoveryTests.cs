using System.Text.Json;
using System.Text.Json.Serialization;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class MessageChannelRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GracefulScopeRetirementRequiresRequestedReadRetirementAndActualQueryOwnerDrain(bool physicalReadFirst)
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var read = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        var query = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid(), MessageChannelRecoveryBank.Query);
        var calls = 0;
        scope.Admit(read, () => { calls++; return Task.CompletedTask; });
        if (physicalReadFirst) scope.RecordRetirement(read, null);
        var retiring = scope.DisposeAfterRequestedRetirementsAsync([read]);
        Assert.False(retiring.IsCompleted);
        Assert.Equal(0, calls);
        Assert.Same(scope, registry.GetScope(scope.Id));
        scope.Admit(query, () => throw new InvalidOperationException("Graceful close must not force a query owner."));
        var readReceipt = await scope.RetireAsync(read, CancellationToken.None);
        Assert.Equal(read, readReceipt.Ticket);
        Assert.False(readReceipt.ScopeRetired);
        Assert.Equal(physicalReadFirst ? 0 : 1, calls);
        Assert.False(retiring.IsCompleted);
        scope.RecordRetirement(query, null);
        await retiring;
        Assert.Equal(0, registry.ActiveScopeCount);
        Assert.Throws<TransportException>(() => scope.Admit(query with { Generation = 2 }, () => Task.CompletedTask));
    }

    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read)]
    [InlineData(MessageChannelRecoveryBank.Query)]
    public async Task GracefulScopeRetirementSurfacesActualCleanupFailureWithoutCertifyingScopeDrain(MessageChannelRecoveryBank bank)
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid(), bank);
        var failure = new InvalidDataException("Synthetic actual owner retirement failure.");
        scope.Admit(ticket, () => Task.FromException(failure));
        var retiring = scope.DisposeAfterRequestedRetirementsAsync(bank == MessageChannelRecoveryBank.Read ? [ticket] : []);
        Assert.False(retiring.IsCompleted);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => scope.RetireAsync(ticket, CancellationToken.None)));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => retiring));
        Assert.Same(scope, registry.GetScope(scope.Id));
        Assert.Equal(1, registry.ActiveScopeCount);
    }

    [Fact]
    public async Task GracefulScopeRetirementValidatesReadNamespaceAndDoesNotMutateOtherScopes()
    {
        var registry = new MessageChannelRecoveryRegistry();
        await using var scope = registry.CreateScope();
        var read = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        await Assert.ThrowsAsync<TransportException>(() =>
            scope.DisposeAfterRequestedRetirementsAsync([read with { ScopeId = Guid.NewGuid() }]));
        await Assert.ThrowsAsync<TransportException>(() =>
            scope.DisposeAfterRequestedRetirementsAsync([read with { Bank = MessageChannelRecoveryBank.Query }]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            scope.DisposeAfterRequestedRetirementsAsync(Enumerable.Repeat(read, 9).ToArray()));
        Assert.Equal(1, registry.ActiveScopeCount);
        await scope.DisposeAfterRequestedRetirementsAsync([]);
        Assert.Equal(0, registry.ActiveScopeCount);
    }

    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read)]
    [InlineData(MessageChannelRecoveryBank.Query)]
    public void RecoveryBankWireContract_IsIndependentOfApplicationEnumOptions(MessageChannelRecoveryBank bank)
    {
        var application = new JsonSerializerOptions();
        application.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        var ticket = new MessageChannelRecoveryTicket(Guid.NewGuid(), 0, 1, Guid.NewGuid(), bank);
        var request = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            [MessageChannelRecoveryTicket.RequestProperty] = ticket,
        }, application);
        Assert.Equal(ticket, MessageChannelRecoveryTicket.Read(request));
        var wireTicket = request.GetProperty(MessageChannelRecoveryTicket.RequestProperty);
        if (bank == MessageChannelRecoveryBank.Read) Assert.False(wireTicket.TryGetProperty("bank", out _));
        else Assert.Equal("query", wireTicket.GetProperty("bank").GetString());
        var receipt = new MessageChannelRecoveryReceipt(ticket, ticket.Generation);
        Assert.Equal(receipt, JsonSerializer.SerializeToElement(receipt)
            .Deserialize<MessageChannelRecoveryReceipt>(application));
    }

    [Fact]
    public async Task ReadAndQueryBanksFenceIndependentlyAndBothOwnScopeDrain()
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var read = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        var query = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid(), MessageChannelRecoveryBank.Query);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Admit(read, () => Task.CompletedTask);
        scope.Admit(query, async () => { entered.TrySetResult(); await release.Task; });
        Assert.Equal(read, (await scope.RetireAsync(read, CancellationToken.None)).Ticket);
        var retirement = scope.DisposeAsync().AsTask();
        await entered.Task;
        Assert.False(retirement.IsCompleted);
        Assert.False((await scope.RetireAsync(read, CancellationToken.None)).ScopeRetired);
        Assert.Same(retirement, scope.DisposeAsync().AsTask());
        Assert.Throws<TransportException>(() => scope.Admit(query, () => Task.CompletedTask));
        release.TrySetResult();
        await retirement;
        Assert.Throws<TransportException>(() => registry.GetScope(scope.Id));
        var complete = await scope.RetireAsync(read, CancellationToken.None);
        Assert.True(complete.ScopeRetired);
        Assert.Equal(complete, JsonSerializer.SerializeToElement(complete)
            .Deserialize<MessageChannelRecoveryReceipt>());
    }
    [Fact]
    public async Task IssuedRetirementAuthoritySurvivesActualScopeDrainWithoutRetainingCompletedScopes()
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var authority = scope.CreateRetirementAuthority("synthetic original session/owner/root");
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        scope.Admit(ticket, async () =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
        });
        var disposal = scope.DisposeAsync().AsTask();
        await entered.Task;
        Assert.Same(disposal, scope.DisposeAsync().AsTask());
        using var cancelled = new CancellationTokenSource();
        var query = registry.RetireAsync(authority, "synthetic original session/owner/root", ticket, cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        var repeated = registry.RetireAsync(authority, "synthetic original session/owner/root", ticket, CancellationToken.None);
        Assert.False(repeated.IsCompleted);
        Assert.False(disposal.IsCompleted);
        Assert.Equal(1, registry.ActiveScopeCount);
        release.TrySetResult();
        Assert.Equal(ticket, (await repeated).Ticket);
        await disposal;
        Assert.Equal(0, registry.ActiveScopeCount);
        Assert.Throws<TransportException>(() => registry.GetScope(scope.Id));
        // The first reply can be lost after the entire scope has actually drained.
        var complete = await registry.RetireAsync(authority,
            "synthetic original session/owner/root", ticket, CancellationToken.None);
        Assert.Equal(ticket, complete.Ticket);
        Assert.True(complete.ScopeRetired);
        Assert.Equal(1, calls);
        Assert.Equal(0, registry.ActiveScopeCount);
        for (var index = 0; index < 256; index++)
        {
            var later = registry.CreateScope();
            _ = later.CreateRetirementAuthority($"synthetic later root {index}");
            await later.DisposeAsync();
        }
        Assert.Equal(0, registry.ActiveScopeCount);
        Assert.Equal(ticket, (await registry.RetireAsync(authority,
            "synthetic original session/owner/root", ticket, CancellationToken.None)).Ticket);
    }

    [Fact]
    public async Task MissingScopeNeverGrantsRetirementWithoutExactIssuedAuthorityAndBinding()
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var authority = scope.CreateRetirementAuthority("original");
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        await scope.DisposeAsync();
        await Assert.ThrowsAsync<MessageChannelRecoveryAuthorityException>(() =>
            registry.RetireAsync(authority, "substituted", ticket, CancellationToken.None));
        await Assert.ThrowsAsync<MessageChannelRecoveryAuthorityException>(() =>
            registry.RetireAsync(authority with { Sequence = authority.Sequence + 1 },
                "original", ticket, CancellationToken.None));
        await Assert.ThrowsAsync<MessageChannelRecoveryAuthorityException>(() =>
            registry.RetireAsync(authority with { Proof = new string('0', 64) },
                "original", ticket, CancellationToken.None));
        await Assert.ThrowsAsync<MessageChannelRecoveryAuthorityException>(() =>
            registry.RetireAsync(authority, "original", ticket with { ScopeId = Guid.NewGuid() }, CancellationToken.None));
        await Assert.ThrowsAsync<MessageChannelRecoveryAuthorityException>(() =>
            new MessageChannelRecoveryRegistry().RetireAsync(authority, "original", ticket, CancellationToken.None));
        await Assert.ThrowsAsync<TransportException>(() =>
            registry.RetireAsync(authority, "original", ticket with { Slot = 8 }, CancellationToken.None));
        await Assert.ThrowsAsync<TransportException>(() =>
            registry.RetireAsync(authority, "original", ticket with { Generation = 0 }, CancellationToken.None));
        await Assert.ThrowsAsync<TransportException>(() =>
            registry.RetireAsync(authority, "original", ticket with { AllocationId = Guid.Empty }, CancellationToken.None));
    }

    [Fact]
    public async Task FailedScopeCannotBeCertifiedAsRetiredByAnOtherwiseValidOldAuthority()
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var authority = scope.CreateRetirementAuthority("original");
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        var failure = new InvalidDataException("synthetic owned cleanup failure");
        scope.Admit(ticket, () => Task.FromException(failure));
        var disposal = scope.DisposeAsync().AsTask();
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => disposal));
        Assert.Same(disposal, scope.DisposeAsync().AsTask());
        for (var index = 0; index < 2; index++)
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() =>
                registry.RetireAsync(authority, "original", ticket, CancellationToken.None)));
        Assert.Equal(1, registry.ActiveScopeCount);
        Assert.Same(scope, registry.GetScope(scope.Id));
    }

    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read)]
    [InlineData(MessageChannelRecoveryBank.Query)]
    public async Task RetirementFencesUnknownOpenAndLatePredecessorWithoutDroppingCurrentOwner(MessageChannelRecoveryBank bank)
    {
        var registry = new MessageChannelRecoveryRegistry();
        await using var scope = registry.CreateScope();
        var missing = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid(), bank);
        var receipt = await scope.RetireAsync(missing, CancellationToken.None);
        Assert.Equal(missing, receipt.Ticket);
        Assert.Throws<TransportException>(() => scope.Admit(missing, () => Task.CompletedTask));
        var current = missing with { Generation = 2, AllocationId = Guid.NewGuid() };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        scope.Admit(current, async () =>
        {
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            await release.Task;
        });
        var retiring = scope.RetireAsync(current, CancellationToken.None);
        await entered.Task;
        var repeated = scope.RetireAsync(current, CancellationToken.None);
        Assert.False(retiring.IsCompleted);
        Assert.False(repeated.IsCompleted);
        Assert.Throws<TransportException>(() => scope.Admit(
            current with { Generation = 3 }, () => Task.CompletedTask));
        Assert.Equal(missing, (await scope.RetireAsync(missing, CancellationToken.None)).Ticket);
        Assert.False(retiring.IsCompleted);
        release.TrySetResult();
        Assert.Equal(current, (await retiring).Ticket);
        Assert.Equal(current, (await repeated).Ticket);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read)]
    [InlineData(MessageChannelRecoveryBank.Query)]
    public async Task LostReceiptCanBeQueriedWithoutReleasingAnotherSlotOrRepeatingRetirement(MessageChannelRecoveryBank bank)
    {
        var registry = new MessageChannelRecoveryRegistry();
        await using var scope = registry.CreateScope();
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 7, 1, Guid.NewGuid(), bank);
        var count = 0;
        scope.Admit(ticket, () => { count++; return Task.CompletedTask; });
        _ = await scope.RetireAsync(ticket, CancellationToken.None);
        Assert.Equal(ticket, (await scope.RetireAsync(ticket, CancellationToken.None)).Ticket);
        Assert.Equal(1, count);
        Assert.Throws<TransportException>(() => scope.Admit(ticket, () => Task.CompletedTask));
        Assert.Throws<TransportException>(() => scope.Admit(
            ticket with { Slot = 8 }, () => Task.CompletedTask));
        Assert.Throws<TransportException>(() => scope.Admit(
            ticket with { Slot = -1 }, () => Task.CompletedTask));
    }

    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read)]
    [InlineData(MessageChannelRecoveryBank.Query)]
    public async Task FailedRetirementStaysOwnedAndConcurrentScopeDisposalSharesFailure(MessageChannelRecoveryBank bank)
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var failure = new InvalidDataException("synthetic retirement integrity failure");
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid(), bank);
        scope.Admit(ticket, () => Task.FromException(failure));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(
            () => scope.RetireAsync(ticket, CancellationToken.None)));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(
            () => scope.RetireAsync(ticket, CancellationToken.None)));
        var first = scope.DisposeAsync().AsTask();
        Assert.Same(first, scope.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => first);
        Assert.Same(scope, registry.GetScope(scope.Id));
    }

    [Fact]
    public async Task QueryCancellationDoesNotCancelOwnedRetirementOrPermitScopeExpiry()
    {
        var registry = new MessageChannelRecoveryRegistry();
        var scope = registry.CreateScope();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticket = new MessageChannelRecoveryTicket(scope.Id, 0, 1, Guid.NewGuid());
        scope.Admit(ticket, async () => { entered.TrySetResult(); await release.Task; });
        using var cancellation = new CancellationTokenSource();
        var query = scope.RetireAsync(ticket, cancellation.Token);
        await entered.Task;
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        var retirement = scope.DisposeAsync().AsTask();
        Assert.False(retirement.IsCompleted);
        Assert.Same(scope, registry.GetScope(scope.Id));
        release.TrySetResult();
        await retirement;
        Assert.Throws<TransportException>(() => registry.GetScope(scope.Id));
    }
}
