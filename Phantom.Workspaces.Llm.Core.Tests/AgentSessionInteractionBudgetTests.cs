using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentSessionInteractionBudgetTests
{
    [Fact]
    public async Task Budget_ReservesExactBytesAndRetainsThemAcrossCancelledWait()
    {
        var budget = new AgentSessionInteractionByteBudget();
        using var full = await budget.RentAsync((int)AgentSessionInteractionByteBudget.Limit, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var blocked = budget.RentAsync(1, cancellation.Token);
        Assert.False(blocked.IsCompleted);
        Assert.Equal(AgentSessionInteractionByteBudget.Limit, budget.PendingBytes);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        Assert.Equal(AgentSessionInteractionByteBudget.Limit, budget.PendingBytes);
        full.Dispose();
        full.Dispose();
        Assert.Equal(0, budget.PendingBytes);
        using var next = await budget.RentAsync(17, CancellationToken.None);
        Assert.Equal(17, budget.PendingBytes);
    }

    [Fact]
    public async Task Budget_OversizedIndivisibleOutcomeIsExclusiveAndEncodingWaitsForRoom()
    {
        var budget = new AgentSessionInteractionByteBudget();
        var length = checked((int)AgentSessionInteractionByteBudget.Limit + 97);
        using var oversized = await budget.RentAsync(length, CancellationToken.None);
        Assert.Equal(length, budget.PendingBytes);
        var encoding = budget.WaitForRoomAsync(CancellationToken.None);
        var next = budget.RentAsync(1, CancellationToken.None);
        Assert.False(encoding.IsCompleted);
        Assert.False(next.IsCompleted);
        oversized.Dispose();
        await encoding;
        using var admitted = await next;
        Assert.Equal(1, budget.PendingBytes);
    }
}
