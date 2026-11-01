using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Hand-checked behaviour of <see cref="OutlineTree"/>: edge cases, the documented semantics, hostile sources and the call-count contract.</summary>
public sealed class OutlineTreeTests
{
    // Roots a and g; a has b, c and f; c has d and e; d has x and y; g has h. Everything else is a leaf.
    private const string Deep = "a(b c(d(x y) e) f) g(h)";

    // One row per node: dots for the depth, then the name, then '-' when expanded or '+' when it could be expanded.
    private static string Flat(OutlineTree tree, ExplicitOutlineSource source)
    {
        var rows = new OutlineRow[checked((int)tree.RowCount)];
        Assert.Equal(rows.Length, tree.ReadRows(0, rows));
        return string.Join(' ', rows.Select(row => new string('.', row.Depth) + source.Name(row.Key) + (row.Expanded ? "-" : row.Expandable ? "+" : "")));
    }

    [Fact]
    public void AnEmptySourceGivesAnEmptyOutline()
    {
        var source = ExplicitOutlineSource.Parse("");
        var tree = new OutlineTree(source);

        Assert.Equal(0, tree.RowCount);
        Assert.Equal(0, tree.Version);
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.RowAt(0));
        Assert.False(tree.TryRowAt(0, out _));
        Assert.Equal(0, tree.ReadRows(0, new OutlineRow[4]));
        Assert.False(tree.TryGetRow(EntityKey.File, out _));
        Assert.Equal(new OutlineChange(false, 0, 0, -1, OutlineOutcome.Unknown), tree.Expand(EntityKey.File));
        Assert.Equal(new OutlineChange(false, 0, 0, -1, OutlineOutcome.NoChange), tree.Collapse(EntityKey.File));
        Assert.Equal(new OutlineChange(false, 0, 0, -1, OutlineOutcome.Unknown), tree.Reveal(EntityKey.File, out var row));
        Assert.Equal(-1, row);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void RootsOnlyAreOneFlatListOfLeaves()
    {
        var source = ExplicitOutlineSource.Parse("a b c");
        var tree = new OutlineTree(source);

        Assert.Equal(3, tree.RowCount);
        Assert.Equal("a b c", Flat(tree, source));
        Assert.Equal(new OutlineRow(source.Key("b"), 0, false, false, 1), tree.RowAt(1));
        Assert.Equal(new OutlineChange(false, 0, 3, -1, OutlineOutcome.Leaf), tree.Expand(source.Key("a")));
        Assert.Equal(new OutlineChange(false, 0, 3, -1, OutlineOutcome.Leaf), tree.Toggle(source.Key("c")));
    }

    [Fact]
    public void ExpandAndCollapseMoveTheRowsBelowTheNode()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        Assert.Equal("a+ g+", Flat(tree, source));

        Assert.Equal(new OutlineChange(true, 1, 5, 0, OutlineOutcome.Changed), tree.Expand(source.Key("a")));
        Assert.Equal("a- .b .c+ .f g+", Flat(tree, source));

        Assert.Equal(new OutlineChange(true, 2, 7, 2, OutlineOutcome.Changed), tree.Expand(source.Key("c")));
        Assert.Equal("a- .b .c- ..d+ ..e .f g+", Flat(tree, source));

        Assert.Equal(new OutlineChange(true, 3, 9, 3, OutlineOutcome.Changed), tree.Expand(source.Key("d")));
        Assert.Equal("a- .b .c- ..d- ...x ...y ..e .f g+", Flat(tree, source));

        Assert.Equal(new OutlineChange(true, 4, 5, 2, OutlineOutcome.Changed), tree.Collapse(source.Key("c")));
        Assert.Equal("a- .b .c+ .f g+", Flat(tree, source));
        Assert.False(tree.IsExpanded(source.Key("d")));
        Assert.Equal(1, tree.ExpandedCount);

        // d was forgotten with c: it comes back collapsed
        Assert.True(tree.Expand(source.Key("c")).Changed);
        Assert.Equal("a- .b .c- ..d+ ..e .f g+", Flat(tree, source));
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void CollapsingTheTopNodeDiscardsTheStateOfEveryDescendant()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));
        tree.Expand(source.Key("c"));
        tree.Expand(source.Key("d"));
        Assert.Equal(3, tree.ExpandedCount);

        Assert.Equal(new OutlineChange(true, 4, 2, 0, OutlineOutcome.Changed), tree.Collapse(source.Key("a")));

        Assert.Equal(0, tree.ExpandedCount);
        Assert.False(tree.IsExpanded(source.Key("c")));
        Assert.False(tree.IsExpanded(source.Key("d")));
        Assert.Equal("a+ g+", Flat(tree, source));
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void RepeatedOperationsAreIdempotentAndDoNotBumpTheVersion()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        var a = source.Key("a");
        tree.Expand(a);

        Assert.Equal(new OutlineChange(false, 1, 5, -1, OutlineOutcome.NoChange), tree.Expand(a));
        Assert.Equal(new OutlineChange(false, 1, 5, -1, OutlineOutcome.NoChange), tree.Collapse(source.Key("c")));

        tree.Collapse(a);
        Assert.Equal(new OutlineChange(false, 2, 2, -1, OutlineOutcome.NoChange), tree.Collapse(a));
        Assert.Equal(2, tree.Version);
    }

    [Fact]
    public void ToggleFlipsTheStateAndReportsTheReasonWhenItCannot()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        var a = source.Key("a");

        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NotVisible), tree.Toggle(source.Key("c")));
        Assert.Equal(new OutlineChange(true, 1, 5, 0, OutlineOutcome.Changed), tree.Toggle(a));
        Assert.Equal(new OutlineChange(false, 1, 5, -1, OutlineOutcome.Leaf), tree.Toggle(source.Key("b")));
        Assert.Equal(new OutlineChange(true, 2, 2, 0, OutlineOutcome.Changed), tree.Toggle(a));
    }

    [Fact]
    public void ExpandOfAnInvisibleNodeIsRefusedAndOnlyRevealOpensHiddenAncestors()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        var (a, c, d) = (source.Key("a"), source.Key("c"), source.Key("d"));

        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NotVisible), tree.Expand(c));
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NoChange), tree.Collapse(c));
        Assert.False(tree.IsExpanded(c));
        Assert.False(tree.TryGetRow(c, out var row));
        Assert.Equal(-1, row);

        tree.Expand(a);
        Assert.Equal(OutlineOutcome.NotVisible, tree.Expand(d).Outcome);

        Assert.Equal(OutlineOutcome.Changed, tree.Reveal(d, out row).Outcome);
        Assert.Equal(3, row);
        Assert.False(tree.IsExpanded(d));
        Assert.Equal(OutlineOutcome.Changed, tree.Expand(d).Outcome);

        // what was opened below a node is gone with it, so the grandchild is hidden again
        tree.Collapse(a);
        Assert.Equal(OutlineOutcome.NotVisible, tree.Expand(d).Outcome);
        Assert.False(tree.IsExpanded(d));
    }

    [Fact]
    public void TryGetRowAnswersOnlyForVisibleNodes()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));
        tree.Expand(source.Key("c"));

        var visible = new (string Name, long Row)[] { ("a", 0), ("b", 1), ("c", 2), ("d", 3), ("e", 4), ("f", 5), ("g", 6) };
        foreach (var (name, expected) in visible)
        {
            Assert.True(tree.TryGetRow(source.Key(name), out var row), name);
            Assert.Equal(expected, row);
        }
        foreach (var hidden in new[] { "x", "y", "h" })
        {
            Assert.False(tree.TryGetRow(source.Key(hidden), out var row), hidden);
            Assert.Equal(-1, row);
        }
        Assert.False(tree.TryGetRow(EntityKey.Box(999), out _));
    }

    [Theory]
    [InlineData("b", "a- .b .c+ .f g+", 1, 0)]
    [InlineData("c", "a- .b .c+ .f g+", 2, 0)]
    [InlineData("e", "a- .b .c- ..d+ ..e .f g+", 4, 0)]
    [InlineData("x", "a- .b .c- ..d- ...x ...y ..e .f g+", 4, 0)]
    [InlineData("y", "a- .b .c- ..d- ...x ...y ..e .f g+", 5, 0)]
    [InlineData("h", "a+ g- .h", 2, 1)]
    public void RevealOpensOnlyTheHiddenAncestorsInOneVersionStep(string node, string expectedRows, int expectedRow, int expectedFirstChangedRow)
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);

        var change = tree.Reveal(source.Key(node), out var row);

        Assert.Equal(new OutlineChange(true, 1, expectedRows.Split(' ').Length, expectedFirstChangedRow, OutlineOutcome.Changed), change);
        Assert.Equal(expectedRow, row);
        Assert.Equal(expectedRows, Flat(tree, source));
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void RevealReportsTheTopmostNewlyOpenedAncestorAsFirstChangedRow()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));

        // a is already open: c (row 2) is the topmost ancestor that opens
        Assert.Equal(new OutlineChange(true, 2, 9, 2, OutlineOutcome.Changed), tree.Reveal(source.Key("x"), out var row));
        Assert.Equal(4, row);

        // g sits below the open subtree of a, so its row is 8 and h lands right under it
        Assert.Equal(new OutlineChange(true, 3, 10, 8, OutlineOutcome.Changed), tree.Reveal(source.Key("h"), out row));
        Assert.Equal(9, row);
        Assert.Equal("a- .b .c- ..d- ...x ...y ..e .f g- .h", Flat(tree, source));
    }

    [Fact]
    public void RevealOfAVisibleExpandedOrUnknownNodeChangesNothing()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NoChange), tree.Reveal(source.Key("g"), out var row));
        Assert.Equal(1, row);

        tree.Expand(source.Key("a"));
        var noChange = new OutlineChange(false, 1, 5, -1, OutlineOutcome.NoChange);
        Assert.Equal(noChange, tree.Reveal(source.Key("a"), out row));
        Assert.Equal(0, row);
        Assert.Equal(noChange, tree.Reveal(source.Key("c"), out row));
        Assert.Equal(2, row);
        Assert.Equal(noChange, tree.Reveal(source.Key("g"), out row));
        Assert.Equal(4, row);

        var unknown = new OutlineChange(false, 1, 5, -1, OutlineOutcome.Unknown);
        foreach (var stranger in new[] { EntityKey.Box(999), EntityKey.Track(1), EntityKey.Sample(1, 1), EntityKey.Gap(0), EntityKey.FindingRow(0) })
        {
            Assert.Equal(unknown, tree.Reveal(stranger, out row));
            Assert.Equal(-1, row);
        }
        Assert.Equal("a- .b .c+ .f g+", Flat(tree, source));
    }

    [Fact]
    public void KeysTheSourceDoesNotKnowAreRefusedByEveryOperation()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));
        var stranger = EntityKey.Box(999);

        Assert.Equal(new OutlineChange(false, 1, 5, -1, OutlineOutcome.Unknown), tree.Expand(stranger));
        Assert.Equal(OutlineOutcome.Unknown, tree.Toggle(stranger).Outcome);
        Assert.Equal(new OutlineChange(false, 1, 5, -1, OutlineOutcome.NoChange), tree.Collapse(stranger));
        Assert.False(tree.IsExpanded(stranger));
        Assert.False(tree.TryGetRow(stranger, out var row));
        Assert.Equal(-1, row);
        Assert.Equal(1, tree.Version);
    }

    [Fact]
    public void TheExpandedNodeCapRefusesWithoutChangingAnything()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source, new OutlineOptions(MaxExpandedNodes: 2));
        var (a, c, d) = (source.Key("a"), source.Key("c"), source.Key("d"));
        tree.Expand(a);
        tree.Expand(c);

        Assert.Equal(new OutlineChange(false, 2, 7, -1, OutlineOutcome.TooManyExpanded), tree.Expand(d));
        Assert.Equal(OutlineOutcome.TooManyExpanded, tree.Toggle(d).Outcome);
        Assert.Equal(new OutlineChange(false, 2, 7, -1, OutlineOutcome.Leaf), tree.Expand(source.Key("b")));
        Assert.Equal(2, tree.ExpandedCount);
        Assert.Equal("a- .b .c- ..d+ ..e .f g+", Flat(tree, source));

        // collapsing frees the slots of the node and of everything below it
        Assert.True(tree.Collapse(a).Changed);
        Assert.Equal(0, tree.ExpandedCount);
        Assert.True(tree.Expand(a).Changed);
        Assert.True(tree.Expand(c).Changed);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void ACapOfZeroAllowsNoExpansionButRootsStayVisible()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source, new OutlineOptions(MaxExpandedNodes: 0));

        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.TooManyExpanded), tree.Expand(source.Key("a")));
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NoChange), tree.Reveal(source.Key("g"), out var row));
        Assert.Equal(1, row);
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.TooManyExpanded), tree.Reveal(source.Key("b"), out row));
        Assert.Equal(-1, row);
    }

    [Fact]
    public void ARevealThatWouldExceedTheCapOpensNothing()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source, new OutlineOptions(MaxExpandedNodes: 2));

        // y needs a, c and d
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.TooManyExpanded), tree.Reveal(source.Key("y"), out var row));
        Assert.Equal(-1, row);
        Assert.Equal(0, tree.ExpandedCount);

        // e needs a and c: exactly the cap
        Assert.Equal(OutlineOutcome.Changed, tree.Reveal(source.Key("e"), out row).Outcome);
        Assert.Equal(2, tree.ExpandedCount);

        // now d would be the third
        Assert.Equal(new OutlineChange(false, 1, 7, -1, OutlineOutcome.TooManyExpanded), tree.Reveal(source.Key("y"), out row));
        Assert.Equal(2, tree.ExpandedCount);
        Assert.Equal("a- .b .c- ..d+ ..e .f g+", Flat(tree, source));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(64)]
    public void TheDepthLimitStopsExpansionExactlyAtMaxDepth(int maxDepth)
    {
        var source = new ExplicitOutlineSource();
        var node = source.Add("n0", null);
        for (var i = 1; i < 70; i++) node = source.Add("n" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), node);
        var tree = new OutlineTree(source, new OutlineOptions(MaxDepth: maxDepth));

        for (var i = 0; i < maxDepth; i++) Assert.Equal(OutlineOutcome.Changed, tree.Expand(source.Nodes[i]).Outcome);

        Assert.Equal(maxDepth + 1, tree.RowCount);
        // the last row has a child, but the depth limit makes it a non-expandable row
        Assert.Equal(new OutlineRow(source.Nodes[maxDepth], maxDepth, false, false, maxDepth), tree.RowAt(maxDepth));
        Assert.Equal(new OutlineChange(false, maxDepth, maxDepth + 1, -1, OutlineOutcome.TooDeep), tree.Expand(source.Nodes[maxDepth]));
        Assert.Equal(OutlineOutcome.TooDeep, tree.Reveal(source.Nodes[maxDepth + 1], out var row).Outcome);
        Assert.Equal(-1, row);
        Assert.Equal(OutlineOutcome.TooDeep, tree.Reveal(source.Nodes[69], out row).Outcome);
        Assert.Equal(maxDepth, tree.ExpandedCount);
        Assert.Null(tree.Inspect().Problem);

        // Reveal reaches the limit from scratch, and not one level further
        var fresh = new OutlineTree(source, new OutlineOptions(MaxDepth: maxDepth));
        Assert.Equal(OutlineOutcome.Changed, fresh.Reveal(source.Nodes[maxDepth], out row).Outcome);
        Assert.Equal(maxDepth, row);
        Assert.Equal(maxDepth, fresh.ExpandedCount);
    }

    [Fact]
    public void OptionsAreClampedInsteadOfRejected()
    {
        var source = ExplicitOutlineSource.Parse(Deep);

        Assert.Equal(new OutlineOptions(100_000, 2048, 64), new OutlineTree(source).Options);
        Assert.Equal(new OutlineOptions(0, 1, 64), new OutlineTree(source, new OutlineOptions(-5, 0, 1000)).Options);
        Assert.Equal(1, new OutlineTree(source, new OutlineOptions(MaxDepth: 0)).Options.MaxDepth);
        Assert.Equal(1, new OutlineTree(source, new OutlineOptions(MaxDepth: -9)).Options.MaxDepth);
        Assert.Throws<ArgumentNullException>(() => new OutlineTree(null!));
    }

    [Fact]
    public void RowAtThrowsOutsideTheRowsAndTryRowAtReportsIt()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));

        Assert.Equal(source.Key("g"), tree.RowAt(4).Key);
        foreach (var bad in new long[] { -1, 5, 6, long.MaxValue, long.MinValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => tree.RowAt(bad));
            Assert.False(tree.TryRowAt(bad, out var value));
            Assert.Equal(default(OutlineRow), value);
        }
        Assert.True(tree.TryRowAt(4, out var last));
        Assert.Equal(new OutlineRow(source.Key("g"), 0, true, false, 4), last);
    }

    [Fact]
    public void ReadRowsHonoursTheContractAtTheEdges()
    {
        var source = ExplicitOutlineSource.Parse(Deep);
        var tree = new OutlineTree(source);
        tree.Expand(source.Key("a"));
        var buffer = new OutlineRow[10];

        foreach (var first in new long[] { -1, 5, 6, long.MaxValue, long.MinValue }) Assert.Equal(0, tree.ReadRows(first, buffer));
        Assert.Equal(0, tree.ReadRows(0, Span<OutlineRow>.Empty));

        Assert.Equal(2, tree.ReadRows(3, buffer));
        Assert.Equal(new OutlineRow(source.Key("f"), 1, false, false, 3), buffer[0]);
        Assert.Equal(new OutlineRow(source.Key("g"), 0, true, false, 4), buffer[1]);
        Assert.Equal(1, tree.ReadRows(4, buffer));
        Assert.Equal(3, tree.ReadRows(0, buffer.AsSpan(0, 3)));
        Assert.Equal(5, tree.ReadRows(0, buffer));
    }

    [Fact]
    public void ReadRowsReturnsAtMostOnePageAndThePagesAddUpToRowAt()
    {
        var tree = new OutlineTree(new ProceduralOutlineSource(5000, 1, 1));
        tree.Expand(EntityKey.File);
        Assert.Equal(5001, tree.RowCount);
        var buffer = new OutlineRow[6000];

        Assert.Equal(2048, tree.ReadRows(0, buffer));
        Assert.Equal(2048, tree.ReadRows(2048, buffer));
        Assert.Equal(905, tree.ReadRows(4096, buffer));

        var paged = new List<OutlineRow>();
        for (long first = 0; first < tree.RowCount;)
        {
            var written = tree.ReadRows(first, buffer);
            Assert.True(written > 0);
            for (var i = 0; i < written; i++) paged.Add(buffer[i]);
            first += written;
        }
        Assert.Equal(5001, paged.Count);
        for (var i = 0; i < paged.Count; i++)
        {
            Assert.Equal(i, paged[i].Index);
            Assert.Equal(tree.RowAt(i), paged[i]);
        }

        var small = new OutlineTree(new ProceduralOutlineSource(5000, 1, 1), new OutlineOptions(MaxPage: 7));
        small.Expand(EntityKey.File);
        Assert.Equal(7, small.ReadRows(100, buffer));
        Assert.Equal(EntityKey.Track(100), buffer[0].Key);
    }

    [Fact]
    public void RowsOfLaterSiblingsShiftWithEveryExpansionAndCollapse()
    {
        var tree = new OutlineTree(new ProceduralOutlineSource(2, 10, 3));
        long row;
        Assert.Equal(new OutlineChange(true, 1, 3, 0, OutlineOutcome.Changed), tree.Expand(EntityKey.File));
        Assert.Equal(new OutlineChange(true, 2, 13, 1, OutlineOutcome.Changed), tree.Expand(EntityKey.Track(1)));
        Assert.Equal(new OutlineChange(true, 3, 16, 7, OutlineOutcome.Changed), tree.Expand(EntityKey.Second(1, 5)));
        Assert.Equal(new OutlineRow(EntityKey.Sample(1, 16), 3, false, false, 8), tree.RowAt(8));
        Assert.Equal(new OutlineRow(EntityKey.Second(1, 6), 2, true, false, 11), tree.RowAt(11));
        Assert.True(tree.TryGetRow(EntityKey.Track(2), out row));
        Assert.Equal(15, row);

        Assert.Equal(new OutlineChange(true, 4, 19, 4, OutlineOutcome.Changed), tree.Expand(EntityKey.Second(1, 2)));
        Assert.True(tree.TryGetRow(EntityKey.Second(1, 5), out row));
        Assert.Equal(10, row);
        Assert.True(tree.TryGetRow(EntityKey.Track(2), out row));
        Assert.Equal(18, row);

        Assert.Equal(new OutlineChange(true, 5, 16, 4, OutlineOutcome.Changed), tree.Collapse(EntityKey.Second(1, 2)));
        Assert.True(tree.TryGetRow(EntityKey.Second(1, 5), out row));
        Assert.Equal(7, row);

        Assert.Equal(new OutlineChange(true, 6, 26, 15, OutlineOutcome.Changed), tree.Expand(EntityKey.Track(2)));
        Assert.Equal(new OutlineRow(EntityKey.Second(2, 0), 2, true, false, 16), tree.RowAt(16));
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void ACyclicParentChainIsRefusedAfterAtMostMaxDepthPlusOneSourceCalls()
    {
        var p = EntityKey.Box(9001);
        var q = EntityKey.Box(9002);
        var loner = EntityKey.Box(9003);
        var tampered = new TamperedOutlineSource(ExplicitOutlineSource.Parse("a(b)"))
        {
            Parent = node =>
            {
                if (node == p) return (true, q, 0L);
                if (node == q) return (true, p, 0L);
                if (node == loner) return (true, loner, 0L);
                return null;
            }
        };
        var counting = new CountingOutlineSource(tampered);
        var tree = new OutlineTree(counting, new OutlineOptions(MaxDepth: 8));
        counting.Reset();

        Assert.Equal(new OutlineChange(false, 0, 1, -1, OutlineOutcome.TooDeep), tree.Reveal(p, out var row));
        Assert.Equal(-1, row);
        Assert.Equal(9, counting.TryGetParentCalls);
        Assert.Equal(counting.TryGetParentCalls, counting.Total);

        counting.Reset();
        Assert.Equal(OutlineOutcome.TooDeep, tree.Reveal(loner, out _).Outcome);
        Assert.Equal(9, counting.Total);

        Assert.Equal(1, tree.RowCount);
        Assert.Equal(0, tree.ExpandedCount);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void PositionsThatDoNotCheckOutAreRefusedWithoutAskingTheSourceForThem()
    {
        // the explicit source is strict: ChildAt/RootAt with an index it never announced throws
        var inner = ExplicitOutlineSource.Parse(Deep);
        var (a, c, e, g) = (inner.Key("a"), inner.Key("c"), inner.Key("e"), inner.Key("g"));
        var claimed = 1L;
        var tampered = new TamperedOutlineSource(inner)
        {
            Parent = node => node == e ? (true, c, claimed) : null,
            RootIndex = node => node == g ? (true, claimed) : null
        };
        var tree = new OutlineTree(tampered);
        tree.Expand(a);
        tree.Expand(c);
        var version = tree.Version;

        foreach (var wrong in new long[] { 0, 2, 99, -1, long.MaxValue, long.MinValue })
        {
            claimed = wrong;
            Assert.Equal(OutlineOutcome.Unknown, tree.Expand(e).Outcome);
            Assert.Equal(OutlineOutcome.Unknown, tree.Reveal(e, out var row).Outcome);
            Assert.Equal(-1, row);
            Assert.False(tree.TryGetRow(e, out _));
            Assert.Equal(OutlineOutcome.Unknown, tree.Expand(g).Outcome);
            Assert.Equal(OutlineOutcome.Unknown, tree.Reveal(g, out row).Outcome);
        }
        Assert.Equal(version, tree.Version);
        Assert.Equal(2, tree.ExpandedCount);

        // told the truth, the same node is simply a leaf, and g opens
        claimed = 1;
        Assert.Equal(OutlineOutcome.Leaf, tree.Expand(e).Outcome);
        Assert.Equal(OutlineOutcome.Changed, tree.Expand(g).Outcome);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void ChainsThroughAChildlessNodeOrOutsideTheKnownTreeAreUnknown()
    {
        var inner = ExplicitOutlineSource.Parse(Deep);
        var (c, d) = (inner.Key("c"), inner.Key("d"));
        var tampered = new TamperedOutlineSource(inner);
        var tree = new OutlineTree(tampered);

        // c claims to have no children although d says it is c's child
        tampered.Count = node => node == c ? 0L : null;
        Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.Unknown), tree.Reveal(d, out var row));
        Assert.Equal(-1, row);

        // the chain above c leaves the tree the source describes
        tampered.Count = null;
        tampered.Parent = node => node == c ? (true, EntityKey.Box(777), 0L) : null;
        Assert.Equal(OutlineOutcome.Unknown, tree.Reveal(d, out row).Outcome);

        Assert.Equal(0, tree.ExpandedCount);
        Assert.Equal(0, tree.Version);
    }

    [Fact]
    public void ASourceThatThrowsHalfWayLeavesTheTreeUntouched()
    {
        var inner = ExplicitOutlineSource.Parse(Deep);
        var source = new TamperedOutlineSource(inner);
        var tree = new OutlineTree(source);
        tree.Expand(inner.Key("a"));
        var before = (tree.Version, tree.RowCount, tree.ExpandedCount);

        // Reveal(y) asks for the child counts of c and d; fail on the second one, after the source was consulted but before anything is linked
        var seen = 0;
        source.Spy = name =>
        {
            if (name == nameof(IOutlineSource.ChildCount) && ++seen == 2) throw new InvalidOperationException("boom");
        };
        Assert.Throws<InvalidOperationException>(() => tree.Reveal(inner.Key("y"), out _));
        Assert.Equal(before, (tree.Version, tree.RowCount, tree.ExpandedCount));
        Assert.Null(tree.Inspect().Problem);

        source.Spy = name =>
        {
            if (name == nameof(IOutlineSource.ChildCount)) throw new InvalidOperationException("boom");
        };
        Assert.Throws<InvalidOperationException>(() => tree.Expand(inner.Key("c")));
        Assert.Equal(before, (tree.Version, tree.RowCount, tree.ExpandedCount));

        source.Spy = null;
        Assert.Equal(OutlineOutcome.Changed, tree.Reveal(inner.Key("y"), out var row).Outcome);
        Assert.Equal(5, row);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void AbsurdChildCountsAreClampedAndNeverOverflowTheRowCount()
    {
        var trackOne = EntityKey.Track(1);
        var trackTwo = EntityKey.Track(2);
        var trackOneCount = long.MaxValue;
        var source = new TamperedOutlineSource(new ProceduralOutlineSource(2, 10, 5))
        {
            Count = node => node == trackOne ? trackOneCount : null,
            Child = (parent, index) => parent == trackOne ? EntityKey.Second(1, index) : null
        };
        var tree = new OutlineTree(source);
        Assert.Equal(OutlineOutcome.Changed, tree.Expand(EntityKey.File).Outcome);
        Assert.Equal(3, tree.RowCount);

        Assert.Equal(new OutlineChange(false, 1, 3, -1, OutlineOutcome.TooManyRows), tree.Expand(trackOne));

        // exactly enough room for the ceiling
        trackOneCount = OutlineTree.RowLimit - 3;
        Assert.Equal(new OutlineChange(true, 2, OutlineTree.RowLimit, 1, OutlineOutcome.Changed), tree.Expand(trackOne));
        Assert.Equal(EntityKey.Second(1, OutlineTree.RowLimit - 4), tree.RowAt(OutlineTree.RowLimit - 2).Key);
        Assert.Equal(trackTwo, tree.RowAt(OutlineTree.RowLimit - 1).Key);
        Assert.True(tree.TryGetRow(trackTwo, out var row));
        Assert.Equal(OutlineTree.RowLimit - 1, row);
        Assert.Equal(OutlineOutcome.TooManyRows, tree.Expand(trackTwo).Outcome);
        Assert.Null(tree.Inspect().Problem);
    }

    [Fact]
    public void NegativeCountsBehaveLikeLeavesAndAnEnormousRootCountIsClamped()
    {
        var inner = new ProceduralOutlineSource(2, 10, 5);
        var negative = new OutlineTree(new TamperedOutlineSource(inner) { Count = node => node == EntityKey.Track(1) ? -7L : null });
        negative.Expand(EntityKey.File);
        Assert.Equal(OutlineOutcome.Leaf, negative.Expand(EntityKey.Track(1)).Outcome);
        Assert.False(negative.RowAt(1).Expandable);

        Assert.Equal(0, new OutlineTree(new TamperedOutlineSource(inner) { Roots = -3 }).RowCount);

        var huge = new OutlineTree(new TamperedOutlineSource(inner) { Roots = long.MaxValue, Root = index => EntityKey.Box(index) });
        Assert.Equal(OutlineTree.RowLimit, huge.RowCount);
        Assert.Equal(new OutlineRow(EntityKey.Box(OutlineTree.RowLimit - 1), 0, false, false, OutlineTree.RowLimit - 1), huge.RowAt(huge.RowCount - 1));
        Assert.Null(huge.Inspect().Problem);
    }

    [Fact]
    public void VerifySourceFindsASourceThatChangedItsMind()
    {
        var inner = ExplicitOutlineSource.Parse(Deep);
        var (a, c) = (inner.Key("a"), inner.Key("c"));
        long? countOfC = null;
        var tampered = new TamperedOutlineSource(inner) { Count = node => node == c ? countOfC : null };
        var tree = new OutlineTree(tampered);
        tree.Expand(a);
        tree.Expand(c);
        Assert.Null(tree.VerifySource());

        countOfC = 5;
        Assert.Contains("child count changed", tree.VerifySource());
        countOfC = null;
        Assert.Null(tree.VerifySource());

        tampered.Parent = node => node == c ? (true, a, 2L) : null;
        Assert.Contains("parent differs", tree.VerifySource());
        tampered.Parent = null;

        tampered.Child = (parent, index) => parent == a && index == 1 ? EntityKey.Box(4242) : null;
        Assert.Contains("returns another node", tree.VerifySource());
        tampered.Child = null;

        tampered.RootIndex = node => node == a ? (true, 1L) : null;
        Assert.Contains("root index differs", tree.VerifySource());
        tampered.RootIndex = null;
        Assert.Null(tree.VerifySource());
    }

    [Fact]
    public void NoOperationEnumeratesTheChildrenOfAMillionChildNode()
    {
        var counting = new CountingOutlineSource(new ProceduralOutlineSource(1, 1_000_000, 10));
        var tree = new OutlineTree(counting);
        Assert.Equal(1, counting.RootCountReads);
        counting.Reset();

        void Spent(long atMost)
        {
            Assert.True(counting.Total <= atMost, $"{counting.Total} source calls, expected at most {atMost}");
            counting.Reset();
        }

        Assert.True(tree.Expand(EntityKey.File).Changed);
        Spent(4);
        Assert.True(tree.Expand(EntityKey.Track(1)).Changed);
        Spent(3);
        foreach (var second in new long[] { 0, 499_999, 999_999 })
        {
            Assert.True(tree.Expand(EntityKey.Second(1, second)).Changed);
            Spent(3);
        }
        Assert.Equal(1_000_032, tree.RowCount);

        Assert.Equal(EntityKey.Second(1, 499_999), tree.RowAt(500_011).Key);
        Spent(0);
        Assert.Equal(EntityKey.Sample(1, 1), tree.RowAt(3).Key);
        Spent(2);
        Assert.Equal(EntityKey.Second(1, 600_000), tree.RowAt(600_022).Key);
        Spent(2);
        Assert.Equal(EntityKey.Sample(1, 10_000_000), tree.RowAt(tree.RowCount - 1).Key);
        Spent(2);

        Assert.Equal(100, tree.ReadRows(499_990, new OutlineRow[100]));
        Spent(200);

        Assert.True(tree.TryGetRow(EntityKey.Sample(1, 4_999_995), out var row));
        Assert.Equal(500_016, row);
        Spent(2);
        Assert.True(tree.TryGetRow(EntityKey.Track(1), out _));
        Spent(0);

        // the sample lies in the hidden second 700,000: one hidden ancestor, so a handful of calls
        var change = tree.Reveal(EntityKey.Sample(1, 7_000_003), out row);
        Assert.Equal(new OutlineChange(true, 6, 1_000_042, 700_022, OutlineOutcome.Changed), change);
        Assert.Equal(700_025, row);
        Spent(9);

        Assert.Equal(1_000_042, tree.RowCount);
        Assert.Equal(6, tree.Version);
        Assert.Equal(6, tree.ExpandedCount);
        Assert.False(tree.IsExpanded(EntityKey.Second(1, 123)));
        Spent(0);

        Assert.True(tree.Collapse(EntityKey.Track(1)).Changed);
        Spent(0);
        Assert.Equal(1, tree.ExpandedCount);
        Assert.Equal(2, tree.RowCount);
    }

    [Fact]
    public void TheNumberOfSourceCallsDoesNotDependOnTheWidthOfTheTree()
    {
        var narrow = CallProfile(1_000);
        var wide = CallProfile(10_000_000);

        Assert.Equal(narrow, wide);
        Assert.All(narrow, calls => Assert.InRange(calls, 0, 9));
    }

    // Source calls per step of a fixed script: expansions at three places, reads, a lookup, a reveal and a collapse.
    private static List<long> CallProfile(long seconds)
    {
        var counting = new CountingOutlineSource(new ProceduralOutlineSource(1, seconds, 10));
        var tree = new OutlineTree(counting);
        var profile = new List<long>();

        void Step(Action action)
        {
            counting.Reset();
            action();
            profile.Add(counting.Total);
        }

        Step(() => tree.Expand(EntityKey.File));
        Step(() => tree.Expand(EntityKey.Track(1)));
        var middle = EntityKey.Second(1, seconds / 2);
        foreach (var second in new[] { 0, seconds / 2, seconds - 1 }) Step(() => tree.Expand(EntityKey.Second(1, second)));
        Assert.True(tree.TryGetRow(middle, out var middleRow));
        Step(() => tree.RowAt(3));
        Step(() => tree.RowAt(middleRow));
        Step(() => tree.RowAt(middleRow + 2));
        Step(() => tree.RowAt(tree.RowCount - 1));
        Step(() => tree.ReadRows(middleRow - 1, new OutlineRow[4]));
        Step(() => tree.TryGetRow(EntityKey.Sample(1, (seconds / 2) * 10 + 4), out _));
        Step(() => tree.Reveal(EntityKey.Sample(1, (seconds / 4) * 10 + 4), out _));
        Step(() => tree.Collapse(EntityKey.Track(1)));
        return profile;
    }
}
