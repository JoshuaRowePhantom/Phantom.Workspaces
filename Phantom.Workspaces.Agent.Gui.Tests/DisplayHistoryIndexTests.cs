using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class DisplayHistoryIndexTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(7, 3)]
    [InlineData(128, 1)]
    [InlineData(4097, 3)]
    public void PositionIndex_SortedBulkBuild_MatchesIncrementalRanksAndSubsequentMutations(int count, int step)
    {
        var expected = Enumerable.Range(0, count).Select(index => index * step).ToList();
        var bulk = new DisplayHistoryPositionIndex();
        bulk.Add(-100);
        bulk.ReplaceSorted(expected, TestContext.Current.CancellationToken);
        Assert.Equal((int)Math.Ceiling(Math.Log2(count + 1)), bulk.Height);
        var incremental = new DisplayHistoryPositionIndex();
        foreach (var value in expected.AsEnumerable().Reverse()) incremental.Add(value);
        Assert.Equal(incremental, bulk);
        Check();
        foreach (var value in new[] { int.MinValue, -1, count * step + 1, int.MaxValue })
        {
            bulk.Add(value);
            expected.Add(value);
        }
        expected.Sort();
        bulk.Add(expected[0]);
        bulk.Remove(int.MinValue);
        expected.Remove(int.MinValue);
        bulk.Remove(-2);
        Check();
        var first = expected.Count / 3;
        var length = expected.Count / 2;
        bulk.RemoveRange(first, length);
        expected.RemoveRange(first, length);
        Check();
        bulk.ReplaceSorted([], TestContext.Current.CancellationToken);
        Assert.Empty(bulk);
        Assert.Equal(0, bulk.Height);

        void Check()
        {
            Assert.Equal(expected, bulk);
            Assert.Equal(expected.Count, bulk.Count);
            for (var index = 0; index < expected.Count; index++)
            {
                Assert.Equal(expected[index], bulk[index]);
                Assert.Equal(index, bulk.BinarySearch(expected[index]));
            }
            for (var query = -2; query <= count * step + 2; query++)
                Assert.Equal(expected.BinarySearch(query), bulk.BinarySearch(query));
            Assert.Equal(expected.Where(value => value >= 1 && value < count * step),
                bulk.Between(1, count * step));
            Assert.True(bulk.Height <= 2 * Math.Ceiling(Math.Log2(bulk.Count + 1)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PositionIndex_SortedBulkBuild_RejectsInvalidOrderWithoutReplacingCurrentRanks(bool duplicate)
    {
        var index = new DisplayHistoryPositionIndex();
        index.ReplaceSorted([2, 5, 9], TestContext.Current.CancellationToken);
        Assert.Throws<ArgumentException>(() => index.ReplaceSorted(duplicate ? [0, 3, 3] : [0, 3, 1],
            TestContext.Current.CancellationToken));
        Assert.Equal(new[] { 2, 5, 9 }, index);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PositionIndex_SortedBulkBuild_CancelsActualConstructionWithoutReplacingCurrentRanks(bool alreadyCancelled)
    {
        var index = new DisplayHistoryPositionIndex();
        index.ReplaceSorted([2, 5, 9], TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        if (alreadyCancelled) cancellation.Cancel();
        var positions = new CancellingPositions(cancellation);
        Assert.ThrowsAny<OperationCanceledException>(() => index.ReplaceSorted(positions, cancellation.Token));
        Assert.Equal(new[] { 2, 5, 9 }, index);
        Assert.Equal(alreadyCancelled ? 0 : 18, positions.Reads);
    }

    private sealed class CancellingPositions(CancellationTokenSource cancellation) : IReadOnlyList<int>
    {
        public int Count => 128;
        internal int Reads { get; private set; }
        public int this[int index]
        {
            get
            {
                this.Reads++;
                if (index == 17) cancellation.Cancel();
                return index * 3;
            }
        }
        public IEnumerator<int> GetEnumerator() => Enumerable.Range(0, this.Count).Select(index => this[index]).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public void UnavailableTransientSlots_KeepExactMetadataAndSparseRanksWithoutBecomingLoadedRows(int count)
    {
        var index = new DisplayHistoryIndex<object>();
        index.EnableSourceOrder();
        index.ReservePrefix(count);
        var retained = new object();
        index.AdoptPrefix(count - 1, [retained]);
        var provenance = new object();
        var before = index.SourceOrderWork;
        index.InsertUnavailable(0, provenance);
        index.MoveRange(0, count, 1);
        Assert.InRange(index.SourceOrderWork - before, 1, 1000);
        Assert.Equal(count + 1, index.Count);
        Assert.Equal(1, index.LoadedCount);
        Assert.Equal(1, index.UnavailableCount);
        Assert.Equal(1, index.UnavailableBetween(count, 1));
        Assert.Equal(0, index.UnavailableBetween(0, count));
        Assert.Equal(count - 1, index.FirstLoadedIndex);
        Assert.Same(provenance, index.UnavailableAt(count));
        Assert.False(index.TryGet(count, out _));
        Assert.True(index.HasUnloadedBetween(count, count));
        Assert.Same(retained, Assert.Single(index));
        index.AdoptPrefix(0, Enumerable.Range(0, count - 1).Select(_ => new object()).ToArray());
        Assert.Equal(count, index.LoadedCount);
        Assert.Equal(1, index.UnavailableCount);
        var replacement = new object();
        index[count] = replacement;
        Assert.Equal(0, index.UnavailableCount);
        Assert.Equal(count + 1, index.LoadedCount);
        Assert.Same(replacement, index[count]);
        Assert.False(index.HasUnloadedBetween(0, count));
        index.InsertUnavailable(0, provenance);
        index.RemoveRange(0, 1);
        Assert.Equal(0, index.UnavailableCount);
        Assert.Same(retained, index[count - 1]);
        index.Clear();
        Assert.Equal(0, index.UnavailableCount);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public void SparseFragments_RetainCanonicalRanksWithoutScanningAllLoadedRowsPerRange(int count)
    {
        var index = new DisplayHistoryIndex<object>();
        index.EnableSourceOrder();
        index.ReservePrefix(count);
        var originals = Enumerable.Range(0, count).Select(_ => new object()).ToArray();
        index.AdoptPrefix(0, originals);
        var expected = originals.ToList();
        for (var position = count - 2; position >= 0; position -= 2)
        {
            var inserted = new object();
            index.InsertRange(position, [inserted]);
            expected.Insert(position, inserted);
        }
        var before = index.SourceOrderWork;
        Assert.Equal(expected, index);
        Assert.Equal(expected.Count, index.LoadedCount);
        Assert.False(index.HasUnloadedBetween(0, index.Count - 1));
        Assert.InRange(index.SourceOrderWork - before, 1, count * 5L);
        for (var original = 0; original < count; original++)
            Assert.Same(originals[original], index[index.OriginalIndex(original)]);
        before = index.SourceOrderWork;
        index.MoveRange(count / 2, count / 4, 3);
        var moved = expected.GetRange(count / 2, 3);
        expected.RemoveRange(count / 2, 3);
        expected.InsertRange(count / 4, moved);
        Assert.InRange(index.SourceOrderWork - before, 1, 2000);
        Assert.Equal(expected, index);
        index.RemoveRange(count / 3, 5);
        expected.RemoveRange(count / 3, 5);
        Assert.Equal(expected, index);
        Assert.Equal(expected.Count, index.LoadedCount);
        Assert.Equal(0, index.FirstLoadedIndex);
    }

    [Fact]
    public void SparseUnloadedRanges_KeepOverridesAndMovedOccurrencesThroughLateAdmission()
    {
        var index = new DisplayHistoryIndex<string>();
        index.EnableSourceOrder();
        index.ReservePrefix(8);
        index.AdoptPrefix(6, ["six", "seven"]);
        index[2] = "replacement";
        index.MoveRange(2, 7, 1);
        index.RemoveRange(1, 1);
        index.InsertRange(1, ["inserted"]);
        Assert.True(index.HasUnloadedBetween(0, 3));
        Assert.False(index.HasUnloadedBetween(5, 7));
        Assert.Equal(1, index.FirstLoadedIndex);
        index.AdoptPrefix(0, ["zero", "one", "two", "three", "four", "five"]);
        Assert.Equal(new[] { "zero", "inserted", "three", "four", "five", "six", "seven", "replacement" }, index);
        Assert.Equal(-1, index.OriginalIndex(1));
        Assert.Equal(7, index.OriginalIndex(2));
        Assert.False(index.HasUnloadedBetween(0, 7));
        index.Clear();
        Assert.Empty(index);
        Assert.Equal((0, 0), (index.LoadedCount, index.OriginalFrontier));
    }

    [Fact]
    public void ReservedPrefix_BackwardBatches_DoNotMoveRetainedEntries()
    {
        var index = new DisplayHistoryIndex<object>();
        index.ReservePrefix(1_000_000);
        var live = new object();
        index.Add(live);
        var newest = Enumerable.Range(0, 200).Select(_ => new object()).ToArray();
        index.AdoptPrefix(999_800, newest);
        var older = Enumerable.Range(0, 200).Select(_ => new object()).ToArray();
        index.AdoptPrefix(999_600, older);

        Assert.Equal(1_000_001, index.Count);
        Assert.Equal(999_600, index.FirstLoadedIndex);
        Assert.Equal(401, index.LoadedCount);
        Assert.Same(live, index[1_000_000]);
        for (var position = 0; position < newest.Length; position++)
            Assert.Same(newest[position], index[999_800 + position]);
        Assert.Equal(older.Concat(newest).Append(live), index);
        Assert.Equal(401, index.WriteCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => index[999_599]);
    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(101, 100)]
    [InlineData(-1, 201)]
    [InlineData(100, 101)]
    public void InvalidPrefix_IsRejectedWithoutChangingTheCatalog(int first, int length)
    {
        var index = new DisplayHistoryIndex<object>();
        index.ReservePrefix(200);
        index.AdoptPrefix(150, Enumerable.Range(0, 50).Select(_ => new object()).ToArray());
        var retained = index.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            index.AdoptPrefix(first, Enumerable.Range(0, length).Select(_ => new object()).ToArray()));

        Assert.Equal(150, index.FirstLoadedIndex);
        Assert.Equal(retained, index);
        Assert.Equal(50, index.WriteCount);
    }

    [Fact]
    public void LegacyRangeMutations_KeepListSemanticsAndReleaseRemovedEntries()
    {
        var index = new DisplayHistoryIndex<string>();
        index.Add("a");
        index.Add("d");
        index.InsertRange(1, ["b", "c"]);
        Assert.Equal(new[] { "a", "b", "c", "d" }, index);
        Assert.Equal(new[] { "b", "c" }, index.GetRange(1, 2));
        index.RemoveRange(1, 2);
        Assert.Equal(new[] { "a", "d" }, index);
        index[1] = "e";
        Assert.Equal(new[] { "a", "e" }, index);
        index.Clear();
        Assert.Empty(index);
        Assert.Equal((0, 0, 0), (index.Count, index.FirstLoadedIndex, index.LoadedCount));
        index.ReservePrefix(1);
        index.AdoptPrefix(0, ["again"]);
        Assert.Equal("again", index[0]);
    }

    [Fact]
    public void IncompletePrefix_CannotBeImplicitlyShiftedOrReplaced()
    {
        var index = new DisplayHistoryIndex<string>();
        index.ReservePrefix(100);
        index.AdoptPrefix(99, ["retained"]);
        Assert.Throws<InvalidOperationException>(() => index.InsertRange(99, ["shift"]));
        Assert.Throws<InvalidOperationException>(() => index.RemoveRange(99, 1));
        Assert.Throws<InvalidOperationException>(() => index.ReservePrefix(200));
        Assert.Equal("retained", index[99]);
    }

    [Fact]
    public void PositionIndex_BackwardAdmissionAndRemoval_PreserveRanks()
    {
        var index = new DisplayHistoryPositionIndex();
        for (var position = 9999; position >= 0; position--) index.Add(position * 2);
        Assert.Equal(10000, index.Count);
        for (var position = 0; position < index.Count; position++)
        {
            Assert.Equal(position * 2, index[position]);
            Assert.Equal(position, index.BinarySearch(position * 2));
            Assert.Equal(~(position + 1), index.BinarySearch(position * 2 + 1));
        }
        index.Add(100);
        Assert.Equal(10000, index.Count);
        index.RemoveRange(100, 9800);
        Assert.Equal(200, index.Count);
        Assert.Equal(198, index[99]);
        Assert.Equal(19800, index[100]);
        Assert.True(index.Height <= 2 * Math.Ceiling(Math.Log2(10001)));
        index.Clear();
        Assert.Empty(index);
        Assert.Equal(~0, index.BinarySearch(0));
    }
}
