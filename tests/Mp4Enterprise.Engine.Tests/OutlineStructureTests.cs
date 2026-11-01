using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>The sparse order-statistic structure on its own, and the engine at the sizes the outline is built for (10^5 expanded nodes, 10^7 rows).</summary>
public sealed class OutlineStructureTests
{
    private static OutlineNode NewOwner(long childCount) => new(default, null, -1, -1, childCount);

    private static OutlineNode NewEntry(OutlineNode owner, long index, long extra) => new(EntityKey.Box(index), owner, index, owner.Depth + 1, extra);

    private static int CeilingLog2(int value) => 32 - int.LeadingZeroCount(value - 1);

    [Fact]
    public void TheSearchTreeAgreesWithASortedListUnderRandomInsertRemoveAndWeightChanges()
    {
        var entries = new List<OutlineNode>();
        for (var seed = 0; seed < 240; seed++)
        {
            var random = new Random(seed);
            var span = seed % 2 == 0 ? 400L : 1_000_000_000_000L;
            var owner = NewOwner(span);
            var model = new SortedDictionary<long, long>();
            var live = new List<OutlineNode>();
            var removed = new List<OutlineNode>();
            var path = new OutlineNode[1];

            for (var step = 0; step < 250; step++)
            {
                var action = random.Next(10);
                if (action < 5 || live.Count == 0)
                {
                    OutlineNode entry;
                    if (removed.Count > 0 && random.Next(3) == 0)
                    {
                        entry = removed[^1];
                        removed.RemoveAt(removed.Count - 1);
                    }
                    else entry = NewEntry(owner, random.NextInt64(span), random.NextInt64(1, 1_000));
                    if (model.ContainsKey(entry.Index)) continue;
                    OutlineTreap.Insert(owner, entry, ref path);
                    model[entry.Index] = entry.Extra;
                    live.Add(entry);
                }
                else if (action < 8)
                {
                    var at = random.Next(live.Count);
                    var entry = live[at];
                    live[at] = live[^1];
                    live.RemoveAt(live.Count - 1);
                    var weight = entry.Extra;
                    OutlineTreap.Remove(owner, entry, ref path);
                    Assert.Null(entry.Left);
                    Assert.Null(entry.Right);
                    Assert.Equal(weight, entry.Extra);
                    Assert.Equal(weight, entry.TreeSum);
                    model.Remove(entry.Index);
                    removed.Add(entry);
                }
                else
                {
                    var entry = live[random.Next(live.Count)];
                    var delta = random.NextInt64(1 - entry.Extra, 1_000);
                    OutlineTreap.AddDelta(owner, entry, delta);
                    model[entry.Index] += delta;
                }
                VerifyAgainstModel(owner, model, entries, random, span);
            }
        }
    }

    private static void VerifyAgainstModel(OutlineNode owner, SortedDictionary<long, long> model, List<OutlineNode> entries, Random random, long span)
    {
        Assert.Null(OutlineTreap.Check(owner, entries, out var height));
        Assert.InRange(height, 0, 64);
        var keys = model.Keys.ToArray();
        var weights = model.Values.ToArray();
        Assert.Equal(keys.Length, entries.Count);
        var before = new long[keys.Length + 1];
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.Equal(keys[i], entries[i].Index);
            Assert.Equal(weights[i], entries[i].Extra);
            before[i + 1] = before[i] + weights[i];
        }
        var total = before[keys.Length];
        Assert.Equal(total, OutlineTreap.Sum(owner.ChildRoot));

        var area = span + total;
        for (var i = 0; i < 6; i++) AssertLocate(owner, keys, weights, random.NextInt64(area));
        for (var pick = 0; pick < 4 && keys.Length > 0; pick++)
        {
            var at = random.Next(keys.Length);
            var start = keys[at] + before[at];
            foreach (var edge in new[] { start - 1, start, start + weights[at], start + weights[at] + 1 })
                if (edge >= 0 && edge < area) AssertLocate(owner, keys, weights, edge);
        }

        for (var i = 0; i < 6; i++)
        {
            var index = random.Next(3) == 0 && keys.Length > 0 ? keys[random.Next(keys.Length)] : random.NextInt64(span);
            var rank = Array.BinarySearch(keys, index);
            Assert.Equal(before[rank >= 0 ? rank : ~rank], OutlineTreap.ExtraBefore(owner, index));
            var found = OutlineTreap.Find(owner, index);
            Assert.Equal(rank >= 0, found is not null);
            if (found is not null) Assert.Equal(index, found.Index);
        }
    }

    // Child i starts at row i + (extra rows of the expanded children before it) and spans 1 + extra rows when it is expanded.
    private static void AssertLocate(OutlineNode owner, long[] keys, long[] weights, long k)
    {
        var extraBefore = 0L;
        long? expectedIndex = null;
        var expectedOffset = 0L;
        for (var i = 0; i < keys.Length; i++)
        {
            var start = keys[i] + extraBefore;
            if (k < start) break;
            if (k - start <= weights[i])
            {
                expectedIndex = keys[i];
                expectedOffset = k - start;
                break;
            }
            extraBefore += weights[i];
        }

        OutlineTreap.Locate(owner, k, out var foundIndex, out var foundEntry, out var foundOffset);
        Assert.Equal(expectedIndex ?? k - extraBefore, foundIndex);
        Assert.Equal(expectedIndex, foundEntry?.Index);
        Assert.Equal(expectedOffset, foundOffset);
    }

    [Fact]
    public void TheStructureCheckDetectsEveryKindOfCorruption()
    {
        static OutlineNode Build()
        {
            var owner = NewOwner(1_000);
            var path = new OutlineNode[4];
            for (var i = 0; i < 40; i++) OutlineTreap.Insert(owner, NewEntry(owner, i * 7 + 3, i % 5 + 1), ref path);
            return owner;
        }

        var entries = new List<OutlineNode>();
        Assert.Null(OutlineTreap.Check(Build(), entries, out _));
        Assert.Equal(40, entries.Count);

        var staleRootSum = Build();
        staleRootSum.ChildRoot!.TreeSum++;
        Assert.Contains("stale", OutlineTreap.Check(staleRootSum, entries, out _));

        var changedWeight = Build();
        var leaf = Descend(changedWeight);
        leaf.Extra += 1;
        Assert.Contains("stale", OutlineTreap.Check(changedWeight, entries, out _));

        var swapped = Build();
        (swapped.ChildRoot!.Left, swapped.ChildRoot.Right) = (swapped.ChildRoot.Right, swapped.ChildRoot.Left);
        Assert.Contains("out of order", OutlineTreap.Check(swapped, entries, out _));

        // a rotation that keeps the sums right but breaks the heap order of the priorities
        var rotated = Build();
        var root = rotated.ChildRoot!;
        var left = root.Left!;
        root.Left = left.Right;
        left.Right = root;
        rotated.ChildRoot = left;
        root.TreeSum = root.Extra + OutlineTreap.Sum(root.Left) + OutlineTreap.Sum(root.Right);
        left.TreeSum = left.Extra + OutlineTreap.Sum(left.Left) + OutlineTreap.Sum(left.Right);
        Assert.Contains("heap order", OutlineTreap.Check(rotated, entries, out _));
    }

    private static OutlineNode Descend(OutlineNode owner)
    {
        var node = owner.ChildRoot!;
        while (node.Left is not null || node.Right is not null) node = node.Left ?? node.Right!;
        return node;
    }

    [Theory]
    [InlineData("consecutive")]
    [InlineData("descending")]
    [InlineData("stride-1000")]
    [InlineData("stride-2^20")]
    [InlineData("clustered")]
    public void TheSearchTreeStaysBalancedForRegularKeyPatterns(string pattern)
    {
        const int count = 50_000;
        var owner = NewOwner(long.MaxValue / 4);
        var path = new OutlineNode[16];
        for (var i = 0; i < count; i++)
        {
            var index = pattern switch
            {
                "consecutive" => (long)i,
                "descending" => count - (long)i,
                "stride-1000" => i * 1_000L,
                "stride-2^20" => (long)i << 20,
                _ => i / 100 * 1_000_000L + i % 100
            };
            OutlineTreap.Insert(owner, NewEntry(owner, index, 1 + i % 7), ref path);
        }

        var entries = new List<OutlineNode>();
        Assert.Null(OutlineTreap.Check(owner, entries, out var height));
        Assert.Equal(count, entries.Count);
        // a perfectly balanced tree of 50,000 entries is 16 high; an unbalanced one (a chain) would be 50,000
        Assert.InRange(height, CeilingLog2(count), 4 * CeilingLog2(count));
    }

    [Fact]
    public void HundredThousandExpandedSecondsUnderOneTrackFillTheDefaultCapExactly()
    {
        const long seconds = 10_000_000;
        const int perSecond = 3;
        var counting = new CountingOutlineSource(new ProceduralOutlineSource(1, seconds, perSecond));
        var tree = new OutlineTree(counting);
        Assert.True(tree.Expand(EntityKey.File).Changed);
        Assert.True(tree.Expand(EntityKey.Track(1)).Changed);
        counting.Reset();

        // File and Track take two of the 100,000 slots; second i lands at row 2 + 4i because every earlier one added three sample rows
        var limit = tree.Options.MaxExpandedNodes - 2;
        for (var i = 0; i < limit; i++)
        {
            var change = tree.Expand(EntityKey.Second(1, i));
            if (!change.Changed || change.FirstChangedRow != 2 + 4L * i) Assert.Fail($"second {i}: {change}");
        }
        Assert.Equal(3L * limit, counting.Total);
        Assert.Equal(tree.Options.MaxExpandedNodes, tree.ExpandedCount);
        Assert.Equal(tree.Options.MaxExpandedNodes, tree.Version);
        Assert.Equal(2 + seconds + perSecond * limit, tree.RowCount);

        var refused = tree.Expand(EntityKey.Second(1, limit));
        Assert.Equal(new OutlineChange(false, tree.Version, tree.RowCount, -1, OutlineOutcome.TooManyExpanded), refused);

        var inspection = tree.Inspect();
        Assert.Null(inspection.Problem);
        Assert.Equal(limit, inspection.MaxExpandedChildren);
        Assert.InRange(inspection.MaxTreeHeight, CeilingLog2(limit), 4 * CeilingLog2(limit));

        OutlineRow Expected(long row)
        {
            if (row == 0) return new OutlineRow(EntityKey.File, 0, true, true, 0);
            if (row == 1) return new OutlineRow(EntityKey.Track(1), 1, true, true, 1);
            var offset = row - 2;
            if (offset >= 4L * limit) return new OutlineRow(EntityKey.Second(1, offset - 3L * limit), 2, true, false, row);
            var second = offset / 4;
            var inside = offset % 4;
            return inside == 0
                ? new OutlineRow(EntityKey.Second(1, second), 2, true, true, row)
                : new OutlineRow(EntityKey.Sample(1, second * perSecond + inside), 3, false, false, row);
        }

        var random = new Random(7);
        var rows = new List<long> { 0, 1, 2, 3, 4, 5, 4L * limit - 1, 4L * limit, 4L * limit + 1, 4L * limit + 2, tree.RowCount - 1 };
        for (var i = 0; i < 2_000; i++) rows.Add(random.NextInt64(tree.RowCount));
        counting.Reset();
        foreach (var row in rows)
        {
            Assert.Equal(Expected(row), tree.RowAt(row));
            Assert.True(counting.Total <= 2, $"RowAt({row}) used {counting.Total} source calls");
            counting.Reset();
        }

        // making room: one collapse frees a slot, one expansion fills it again, and the row accounts for the missing sample rows
        var version = tree.Version;
        Assert.Equal(new OutlineChange(true, version + 1, tree.RowCount - perSecond, 2, OutlineOutcome.Changed), tree.Collapse(EntityKey.Second(1, 0)));
        var late = tree.Expand(EntityKey.Second(1, limit));
        Assert.Equal(new OutlineChange(true, version + 2, tree.RowCount, 2 + limit + perSecond * (limit - 1L), OutlineOutcome.Changed), late);

        // collapsing the track discards ~100,000 expanded descendants without asking the source anything
        counting.Reset();
        var collapse = tree.Collapse(EntityKey.Track(1));
        Assert.Equal(new OutlineChange(true, version + 3, 2, 1, OutlineOutcome.Changed), collapse);
        Assert.Equal(0, counting.Total);
        Assert.Equal(1, tree.ExpandedCount);
        Assert.Null(tree.Inspect().Problem);
        Assert.True(tree.Expand(EntityKey.Track(1)).Changed);
        Assert.Equal(2 + seconds, tree.RowCount);
    }

    [Fact]
    public void HundredThousandExpansionsInRandomOrderKeepEveryRowExact()
    {
        const long seconds = 10_000_000;
        const int perSecond = 3;
        const int count = 100_000;
        var counting = new CountingOutlineSource(new ProceduralOutlineSource(1, seconds, perSecond));
        var tree = new OutlineTree(counting, new OutlineOptions(MaxExpandedNodes: count + 100));
        Assert.True(tree.Expand(EntityKey.File).Changed);
        Assert.True(tree.Expand(EntityKey.Track(1)).Changed);

        var random = new Random(20240607);
        var chosen = new HashSet<long>();
        while (chosen.Count < count) chosen.Add(random.NextInt64(seconds));
        var order = chosen.ToArray();
        random.Shuffle(order);
        var oracle = new RankOracle(order);

        // the row of a second is 2 + its index + three rows for every expanded second before it
        counting.Reset();
        foreach (var second in order)
        {
            var expectedRow = 2 + second + perSecond * (long)oracle.CountBelow(second);
            var change = tree.Expand(EntityKey.Second(1, second));
            if (!change.Changed || change.FirstChangedRow != expectedRow) Assert.Fail($"expand {second}: expected row {expectedRow}, got {change}");
            oracle.Mark(second, 1);
        }
        Assert.Equal(3L * count, counting.Total);
        Assert.Equal(2 + seconds + perSecond * (long)count, tree.RowCount);
        Assert.Equal(count + 2, tree.ExpandedCount);

        var inspection = tree.Inspect();
        Assert.Null(inspection.Problem);
        Assert.Equal(count + 2, inspection.ExpandedNodes);
        Assert.Equal(count, inspection.MaxExpandedChildren);
        Assert.InRange(inspection.MaxTreeHeight, CeilingLog2(count), 4 * CeilingLog2(count));

        var sorted = oracle.Sorted;
        OutlineRow Expected(long row)
        {
            if (row == 0) return new OutlineRow(EntityKey.File, 0, true, true, 0);
            if (row == 1) return new OutlineRow(EntityKey.Track(1), 1, true, true, 1);
            // the last expanded second whose own row is at or before this row
            int low = 0, high = sorted.Length - 1, found = -1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (sorted[middle] + 2 + perSecond * (long)middle <= row)
                {
                    found = middle;
                    low = middle + 1;
                }
                else high = middle - 1;
            }
            if (found >= 0)
            {
                var inside = row - (sorted[found] + 2 + perSecond * (long)found);
                if (inside == 0) return new OutlineRow(EntityKey.Second(1, sorted[found]), 2, true, true, row);
                if (inside <= perSecond) return new OutlineRow(EntityKey.Sample(1, sorted[found] * perSecond + inside), 3, false, false, row);
            }
            return new OutlineRow(EntityKey.Second(1, row - 2 - perSecond * (long)(found + 1)), 2, true, false, row);
        }

        var rows = new List<long> { 0, 1, 2, tree.RowCount - 1, tree.RowCount - 2 };
        for (var i = 0; i < 3_000; i++) rows.Add(random.NextInt64(tree.RowCount));
        for (var i = 0; i < 500; i++)
        {
            var anchor = sorted[random.Next(sorted.Length)];
            tree.TryGetRow(EntityKey.Second(1, anchor), out var own);
            rows.AddRange([own - 1, own, own + 1, own + perSecond, own + perSecond + 1]);
        }
        foreach (var row in rows.Where(row => row >= 0 && row < tree.RowCount))
            Assert.Equal(Expected(row), tree.RowAt(row));

        // a window that starts inside one expanded second and runs through several
        var window = new OutlineRow[2_000];
        var first = Math.Max(0, tree.TryGetRow(EntityKey.Second(1, sorted[count / 2]), out var middleRow) ? middleRow - 3 : 0);
        Assert.Equal(window.Length, tree.ReadRows(first, window));
        for (var i = 0; i < window.Length; i++) Assert.Equal(Expected(first + i), window[i]);

        for (var i = 0; i < 2_000; i++)
        {
            var second = i % 2 == 0 ? sorted[random.Next(sorted.Length)] : random.NextInt64(seconds);
            Assert.True(tree.TryGetRow(EntityKey.Second(1, second), out var row));
            Assert.Equal(2 + second + perSecond * (long)oracle.CountBelow(second), row);
        }

        // collapse in another random order: every collapse reports the row the oracle predicts and never touches the source
        var reverse = (long[])order.Clone();
        random.Shuffle(reverse);
        counting.Reset();
        foreach (var second in reverse)
        {
            var expectedRow = 2 + second + perSecond * (long)oracle.CountBelow(second);
            var change = tree.Collapse(EntityKey.Second(1, second));
            if (!change.Changed || change.FirstChangedRow != expectedRow) Assert.Fail($"collapse {second}: expected row {expectedRow}, got {change}");
            oracle.Mark(second, -1);
        }
        Assert.Equal(0, counting.Total);
        Assert.Equal(2, tree.ExpandedCount);
        Assert.Equal(2 + seconds, tree.RowCount);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void TenMillionSamplesFlattenIntoRowsWithoutMaterialisingAnything()
    {
        const int seconds = 10_000;
        const int perSecond = 1_000;
        const long samples = (long)seconds * perSecond;
        var counting = new CountingOutlineSource(new ProceduralOutlineSource(1, seconds, perSecond));
        var tree = new OutlineTree(counting);
        Assert.True(tree.Expand(EntityKey.File).Changed);
        Assert.True(tree.Expand(EntityKey.Track(1)).Changed);
        counting.Reset();

        for (var second = 0; second < seconds; second++)
        {
            var change = tree.Expand(EntityKey.Second(1, second));
            if (!change.Changed || change.FirstChangedRow != 2 + second * (perSecond + 1L)) Assert.Fail($"second {second}: {change}");
        }
        Assert.Equal(3L * seconds, counting.Total);
        Assert.Equal(2 + seconds + samples, tree.RowCount);
        Assert.Equal(seconds + 2, tree.ExpandedCount);

        OutlineRow Expected(long row)
        {
            if (row == 0) return new OutlineRow(EntityKey.File, 0, true, true, 0);
            if (row == 1) return new OutlineRow(EntityKey.Track(1), 1, true, true, 1);
            var second = (row - 2) / (perSecond + 1);
            var inside = (row - 2) % (perSecond + 1);
            return inside == 0
                ? new OutlineRow(EntityKey.Second(1, second), 2, true, true, row)
                : new OutlineRow(EntityKey.Sample(1, second * perSecond + inside), 3, false, false, row);
        }

        var random = new Random(11);
        var rows = new List<long> { 0, 1, 2, 3, 2 + perSecond, 3 + perSecond, 4 + perSecond, tree.RowCount - 1, tree.RowCount - 2 };
        for (var i = 0; i < 5_000; i++) rows.Add(random.NextInt64(tree.RowCount));
        counting.Reset();
        foreach (var row in rows)
        {
            Assert.Equal(Expected(row), tree.RowAt(row));
            Assert.True(counting.Total <= 2, $"RowAt({row}) used {counting.Total} source calls");
            counting.Reset();
        }

        var window = new OutlineRow[2_048];
        var first = 2 + 37 * (perSecond + 1L) - 3;
        Assert.Equal(window.Length, tree.ReadRows(first, window));
        for (var i = 0; i < window.Length; i++) Assert.Equal(Expected(first + i), window[i]);
        Assert.True(counting.Total <= 2 * window.Length, $"ReadRows used {counting.Total} source calls");

        counting.Reset();
        foreach (var number in new long[] { 1, 2, 1_000, 1_001, 5_000_000, samples })
        {
            Assert.True(tree.TryGetRow(EntityKey.Sample(1, number), out var row));
            var second = (number - 1) / perSecond;
            Assert.Equal(2 + second * (perSecond + 1L) + 1 + (number - 1) % perSecond, row);
        }
        Assert.Null(tree.Inspect().Problem);
    }

    // Counts, per member of a fixed set of keys, how many of the members that are currently marked lie below a given key.
    private sealed class RankOracle(long[] members)
    {
        private readonly long[] sorted = Sort(members);
        private readonly int[] fenwick = new int[members.Length + 1];

        public long[] Sorted => sorted;

        private static long[] Sort(long[] values)
        {
            var copy = (long[])values.Clone();
            Array.Sort(copy);
            return copy;
        }

        public int CountBelow(long key)
        {
            var rank = Array.BinarySearch(sorted, key);
            if (rank < 0) rank = ~rank;
            var sum = 0;
            for (var i = rank; i > 0; i -= i & -i) sum += fenwick[i];
            return sum;
        }

        public void Mark(long key, int delta)
        {
            for (var i = Array.BinarySearch(sorted, key) + 1; i < fenwick.Length; i += i & -i) fenwick[i] += delta;
        }
    }
}
