namespace Phantom.Workspaces.Llm.Tests;

public sealed class ProjectionOwnershipAccountingTests
{
    [Fact]
    public void RetirementAndReuse_PreservePeakAndBalanceWithoutDoubleRelease()
    {
        var accounting = new ProjectionOwnershipAccounting();
        var first = accounting.Rent(1, 512);
        using (accounting.Rent(2, 1024))
        {
            first.Dispose();
            first.Dispose();
            Assert.Equal(2, accounting.Snapshot.Records);
            Assert.Equal(1024, accounting.Snapshot.Bytes);
        }
        using (accounting.Rent(1, 64)) { }
        var final = accounting.Snapshot;
        Assert.Equal(3, final.PeakRecords);
        Assert.Equal(1536, final.PeakBytes);
        Assert.Equal(0, final.Records);
        Assert.Equal(0, final.Bytes);
        Assert.Equal(final.AdmittedRecords, final.RetiredRecords);
        Assert.Equal(final.AdmittedBytes, final.RetiredBytes);
    }

    [Fact]
    public void AtomicReplacement_AccountsLogicalGrowthAndRejectsNegativeOwnership()
    {
        var accounting = new ProjectionOwnershipAccounting();
        accounting.Observe(2, 100);
        accounting.Observe(2, 150);
        accounting.Observe(1, 50);
        accounting.Observe(0, 0);
        Assert.Equal(150, accounting.Snapshot.PeakBytes);
        Assert.Equal(accounting.Snapshot.AdmittedBytes, accounting.Snapshot.RetiredBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => accounting.Observe(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => accounting.Observe(0, -1));
    }
}
