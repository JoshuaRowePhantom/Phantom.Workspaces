namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentChatProjectionBatchTests
{
    [Fact]
    public void Capture_ExplicitSnapshotTransactionIsNotSplitByUnrelatedOwnedValueBudget()
    {
        var observer = new object();
        var committed = new List<int[]>();
        using (AgentChatProjectionBatch.Begin())
            for (var index = 0; index < 4097; index++)
                AgentChatProjectionBatch.TryCapture(observer, index, values => committed.Add(values.ToArray()),
                    maximumBufferedValues: 3, countsTowardValueLimit: value => value < 0);
        Assert.Equal(Enumerable.Range(0, 4097), Assert.Single(committed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_DeferredTerminalFencesStayWithPayloadButCannotGrowUnbounded(bool limit)
    {
        var observer = new object();
        var committed = new List<int[]>();
        using (AgentChatProjectionBatch.Begin())
        {
            Capture(100);
            Capture(-1);
            Capture(-2);
            if (limit) Capture(-3);
        }
        Assert.Equal(limit ? 2 : 1, committed.Count);
        Assert.Equal(new[] { 100, -1, -2 }, committed[0]);
        if (limit) Assert.Equal(new[] { -3 }, committed[1]);
        void Capture(int value) => Assert.True(AgentChatProjectionBatch.TryCapture(observer, value,
            values => committed.Add(values.ToArray()), measure: value => Math.Abs((long)value), maximumBufferedCost: 10,
            deferCostFlush: value => value < 0, maximumBufferedValues: 3));
    }

    [Fact]
    public void Capture_CoalescesBeforeBufferingAndFlushesBoundedPrefixesWithoutLosingFences()
    {
        var observer = new object();
        var committed = new List<int[]>();
        using (AgentChatProjectionBatch.Begin())
        {
            for (var index = 1; index <= 10000; index++)
                Capture(index);
            Capture(-1);
            Capture(-2);
            Capture(10001);
        }
        Assert.Equal(2, committed.Count);
        Assert.Equal(new[] { 10000, -1 }, committed[0]);
        Assert.Equal(new[] { -2, 10001 }, committed[1]);
        void Capture(int value) => Assert.True(AgentChatProjectionBatch.TryCapture(observer, value,
            values => committed.Add(values.ToArray()),
            coalesce: (previous, next) => previous > 0 && next > 0 ? (true, next) : (false, next),
            measure: _ => 1, maximumBufferedCost: 2));
    }

    [Fact]
    public void Capture_OutsideScope_LeavesImmediatePublicationToCaller()
        => Assert.False(AgentChatProjectionBatch.TryCapture(new object(), 1, _ => Assert.Fail()));

    [Fact]
    public void Capture_NestedScopes_CommitsEachObserverOnceInOrder()
    {
        var observer = new object();
        var calls = 0;
        IReadOnlyList<int>? values = null;
        var batch = AgentChatProjectionBatch.Begin();
        Assert.True(AgentChatProjectionBatch.TryCapture(observer, 1, Commit));
        using (AgentChatProjectionBatch.Begin())
            Assert.True(AgentChatProjectionBatch.TryCapture(observer, 2, Commit));
        Assert.Equal(0, calls);
        batch.Dispose();
        batch.Dispose();
        Assert.Equal(1, calls);
        Assert.Equal([1, 2], values);
        void Commit(IReadOnlyList<int> captured) { calls++; values = captured.ToArray(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_CommitFailure_PreservesErrorsCommitsOtherObserversAndReleasesScope(bool multiple)
    {
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");
        var batch = AgentChatProjectionBatch.Begin();
        var committed = false;
        AgentChatProjectionBatch.TryCapture(new object(), 1, _ => throw first);
        AgentChatProjectionBatch.TryCapture(new object(), 2, _ =>
        {
            committed = true;
            if (multiple) throw second;
        });
        if (multiple)
            Assert.Equal(new[] { first, second }, Assert.Throws<AggregateException>(batch.Dispose).InnerExceptions);
        else Assert.Same(first, Assert.Throws<InvalidOperationException>(batch.Dispose));
        Assert.True(committed);
        Assert.False(AgentChatProjectionBatch.TryCapture(new object(), 3, _ => Assert.Fail()));
    }
}
