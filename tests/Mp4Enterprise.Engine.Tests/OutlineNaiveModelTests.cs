using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The specification of <see cref="OutlineTree"/> written the obvious way. The expansion state is a plain set; subclasses only say how
/// rows are produced (<see cref="NaiveOutline"/> flattens the whole visible tree by recursion, <see cref="SparseOutline"/> scans the
/// expanded structure linearly so that it also works on trees with ten million children).
/// </summary>
internal abstract class OutlineOracle(IOutlineSource source, OutlineOptions options)
{
    protected readonly IOutlineSource Source = source;
    protected readonly OutlineOptions Options = options;
    protected readonly HashSet<EntityKey> Expanded = [];
    private long version;

    public long Version => version;
    public int ExpandedCount => Expanded.Count;
    public bool IsExpanded(EntityKey node) => Expanded.Contains(node);

    public abstract long RowCount { get; }
    public abstract OutlineRow RowAt(long row);
    public abstract bool TryGetRow(EntityKey node, out long row);

    protected abstract bool TryParentOf(EntityKey node, out bool isRoot, out EntityKey parent);
    protected abstract void Rebuild();
    protected virtual void Verify(long claimedFirstChangedRow) { }

    public EntityKey? RandomExpanded(Random random)
    {
        if (Expanded.Count == 0) return null;
        var ordered = Expanded.OrderBy(k => k.Kind).ThenBy(k => k.A).ThenBy(k => k.B).ToArray();
        return ordered[random.Next(ordered.Length)];
    }

    public OutlineChange Expand(EntityKey node)
    {
        if (Expanded.Contains(node)) return Refused(OutlineOutcome.NoChange);
        if (!TryParentOf(node, out _, out _)) return Refused(OutlineOutcome.Unknown);
        if (!TryGetRow(node, out var row)) return Refused(OutlineOutcome.NotVisible);
        if (Source.ChildCount(node) == 0) return Refused(OutlineOutcome.Leaf);
        if (DepthOf(node) >= Options.MaxDepth) return Refused(OutlineOutcome.TooDeep);
        if (Expanded.Count >= Options.MaxExpandedNodes) return Refused(OutlineOutcome.TooManyExpanded);
        Expanded.Add(node);
        return Applied(row);
    }

    public OutlineChange Collapse(EntityKey node)
    {
        if (!Expanded.Contains(node)) return Refused(OutlineOutcome.NoChange);
        if (!TryGetRow(node, out var row)) throw new InvalidOperationException("An expanded node must be visible.");
        foreach (var other in Expanded.ToArray())
            if (IsDescendant(other, node)) Expanded.Remove(other);
        Expanded.Remove(node);
        return Applied(row);
    }

    public OutlineChange Toggle(EntityKey node) => Expanded.Contains(node) ? Collapse(node) : Expand(node);

    public OutlineChange Reveal(EntityKey node, out long row)
    {
        row = -1;
        if (Expanded.Contains(node))
        {
            TryGetRow(node, out row);
            return Refused(OutlineOutcome.NoChange);
        }
        if (!TryParentOf(node, out var isRoot, out var parent)) return Refused(OutlineOutcome.Unknown);

        // Expanded nodes are always visible, so the expanded ancestors of a node are a prefix of its ancestors: collect the rest, nearest first.
        var hidden = new List<EntityKey>();
        var depth = 0;
        var stillHidden = true;
        while (!isRoot)
        {
            depth++;
            if (stillHidden)
            {
                if (Expanded.Contains(parent)) stillHidden = false;
                else hidden.Add(parent);
            }
            TryParentOf(parent, out isRoot, out parent);
        }
        if (depth > Options.MaxDepth) return Refused(OutlineOutcome.TooDeep);
        if (hidden.Count == 0)
        {
            if (!TryGetRow(node, out row)) throw new InvalidOperationException("A node under an expanded parent must be visible.");
            return Refused(OutlineOutcome.NoChange);
        }
        if (Expanded.Count + hidden.Count > Options.MaxExpandedNodes) return Refused(OutlineOutcome.TooManyExpanded);

        if (!TryGetRow(hidden[^1], out var firstChanged)) throw new InvalidOperationException("The topmost hidden ancestor must be visible.");
        foreach (var ancestor in hidden) Expanded.Add(ancestor);
        var change = Applied(firstChanged);
        TryGetRow(node, out row);
        return change;
    }

    protected int DepthOf(EntityKey node)
    {
        var depth = 0;
        var current = node;
        while (TryParentOf(current, out var isRoot, out var parent) && !isRoot)
        {
            depth++;
            current = parent;
        }
        return depth;
    }

    private bool IsDescendant(EntityKey node, EntityKey ancestor)
    {
        var current = node;
        while (TryParentOf(current, out var isRoot, out var parent) && !isRoot)
        {
            if (parent == ancestor) return true;
            current = parent;
        }
        return false;
    }

    private OutlineChange Applied(long firstChangedRow)
    {
        version++;
        Rebuild();
        Verify(firstChangedRow);
        return new OutlineChange(true, version, RowCount, firstChangedRow, OutlineOutcome.Changed);
    }

    private OutlineChange Refused(OutlineOutcome outcome) => new(false, version, RowCount, -1, outcome);
}

/// <summary>Flattens the visible tree by plain recursion over RootAt/ChildCount/ChildAt after every change; knows the whole tree from one full walk.</summary>
internal sealed class NaiveOutline : OutlineOracle
{
    private readonly Dictionary<EntityKey, (bool IsRoot, EntityKey Parent)> known = [];
    private readonly Dictionary<EntityKey, long> rowOf = [];
    private List<OutlineRow> rows = [];
    private List<OutlineRow> previous = [];

    public NaiveOutline(IOutlineSource source, OutlineOptions options) : base(source, options)
    {
        for (long i = 0; i < source.RootCount; i++) Learn(source.RootAt(i), default, true);
        Flatten();
    }

    public override long RowCount => rows.Count;

    public IReadOnlyList<OutlineRow> Rows => rows;

    public override OutlineRow RowAt(long row) => rows[(int)row];

    public override bool TryGetRow(EntityKey node, out long row)
    {
        if (rowOf.TryGetValue(node, out row)) return true;
        row = -1;
        return false;
    }

    protected override bool TryParentOf(EntityKey node, out bool isRoot, out EntityKey parent)
    {
        if (known.TryGetValue(node, out var found))
        {
            isRoot = found.IsRoot;
            parent = found.Parent;
            return true;
        }
        isRoot = false;
        parent = default;
        return false;
    }

    protected override void Rebuild()
    {
        previous = rows;
        Flatten();
    }

    // The definition of "first changed row": the first index at which the old and the new flattened lists differ.
    protected override void Verify(long claimedFirstChangedRow)
    {
        var shared = Math.Min(previous.Count, rows.Count);
        var first = 0;
        while (first < shared && previous[first] == rows[first]) first++;
        if (first != claimedFirstChangedRow) throw new InvalidOperationException($"First differing row is {first}, the specification says {claimedFirstChangedRow}.");
    }

    private void Learn(EntityKey key, EntityKey parent, bool isRoot)
    {
        if (known.ContainsKey(key)) throw new InvalidOperationException($"{key} occurs twice in the tree.");
        known[key] = (isRoot, parent);
        var count = Source.ChildCount(key);
        for (long i = 0; i < count; i++) Learn(Source.ChildAt(key, i), key, false);
    }

    private void Flatten()
    {
        rows = [];
        rowOf.Clear();
        for (long i = 0; i < Source.RootCount; i++) Visit(Source.RootAt(i), 0);
    }

    private void Visit(EntityKey key, int depth)
    {
        var count = Source.ChildCount(key);
        var open = Expanded.Contains(key);
        rowOf[key] = rows.Count;
        rows.Add(new OutlineRow(key, depth, depth < Options.MaxDepth && count > 0, open, rows.Count));
        if (!open) return;
        for (long i = 0; i < count; i++) Visit(Source.ChildAt(key, i), depth + 1);
    }
}

/// <summary>
/// Keeps the visible rows as a list of pieces (a single expanded row, or a run of collapsed siblings) and answers by scanning it,
/// so it handles ten million children per node but costs O(expanded nodes) per query. Uses TryGetParent where the naive model walks the tree.
/// </summary>
internal sealed class SparseOutline : OutlineOracle
{
    private readonly record struct Piece(EntityKey Owner, bool OwnerIsTop, long First, long Length, int Depth, EntityKey Single, bool IsSingle);

    private readonly List<Piece> pieces = [];
    private readonly List<long> starts = [];
    private readonly Dictionary<EntityKey, long> singleRow = [];
    private long total;

    public SparseOutline(IOutlineSource source, OutlineOptions options) : base(source, options) => Rebuild();

    public override long RowCount => total;

    public override OutlineRow RowAt(long row)
    {
        var index = starts.BinarySearch(row);
        if (index < 0) index = ~index - 1;
        var piece = pieces[index];
        if (piece.IsSingle) return new OutlineRow(piece.Single, piece.Depth, true, true, row);
        var child = piece.First + (row - starts[index]);
        var key = piece.OwnerIsTop ? Source.RootAt(child) : Source.ChildAt(piece.Owner, child);
        return new OutlineRow(key, piece.Depth, piece.Depth < Options.MaxDepth && Source.ChildCount(key) > 0, false, row);
    }

    public override bool TryGetRow(EntityKey node, out long row)
    {
        if (singleRow.TryGetValue(node, out row)) return true;
        row = -1;
        EntityKey owner;
        bool ownerIsTop;
        long index;
        if (Source.TryGetParent(node, out owner, out index)) ownerIsTop = false;
        else if (Source.TryGetRootIndex(node, out index)) ownerIsTop = true;
        else return false;
        if (!ownerIsTop && !Expanded.Contains(owner)) return false;
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            if (piece.IsSingle || piece.OwnerIsTop != ownerIsTop || (!ownerIsTop && piece.Owner != owner)) continue;
            if (index < piece.First || index >= piece.First + piece.Length) continue;
            row = starts[i] + (index - piece.First);
            return true;
        }
        return false;
    }

    protected override bool TryParentOf(EntityKey node, out bool isRoot, out EntityKey parent)
    {
        if (Source.TryGetParent(node, out parent, out _))
        {
            isRoot = false;
            return true;
        }
        isRoot = true;
        parent = default;
        return Source.TryGetRootIndex(node, out _);
    }

    protected override void Rebuild()
    {
        pieces.Clear();
        starts.Clear();
        singleRow.Clear();
        total = 0;
        var byOwner = new Dictionary<EntityKey, List<(long Index, EntityKey Key)>>();
        var roots = new List<(long Index, EntityKey Key)>();
        foreach (var node in Expanded)
        {
            if (Source.TryGetParent(node, out var parent, out var index))
            {
                if (!byOwner.TryGetValue(parent, out var list)) byOwner[parent] = list = [];
                list.Add((index, node));
            }
            else
            {
                Source.TryGetRootIndex(node, out index);
                roots.Add((index, node));
            }
        }
        Emit(byOwner, roots, default, true, Source.RootCount, 0);
    }

    private void Emit(Dictionary<EntityKey, List<(long Index, EntityKey Key)>> byOwner, List<(long Index, EntityKey Key)>? mine, EntityKey owner, bool ownerIsTop, long count, int depth)
    {
        var next = 0L;
        if (mine is not null)
        {
            mine.Sort((a, b) => a.Index.CompareTo(b.Index));
            foreach (var (index, key) in mine)
            {
                if (index > next) Add(new Piece(owner, ownerIsTop, next, index - next, depth, default, false));
                singleRow[key] = total;
                Add(new Piece(default, false, 0, 1, depth, key, true));
                Emit(byOwner, byOwner.GetValueOrDefault(key), key, false, Source.ChildCount(key), depth + 1);
                next = index + 1;
            }
        }
        if (next < count) Add(new Piece(owner, ownerIsTop, next, count - next, depth, default, false));
    }

    private void Add(Piece piece)
    {
        pieces.Add(piece);
        starts.Add(total);
        total += piece.Length;
    }
}

/// <summary>The oracles are hand-checked here, so that the differential tests do not rest on the engine's own idea of the specification.</summary>
public sealed class OutlineOracleTests
{
    private static string Flat(OutlineOracle oracle, ExplicitOutlineSource source)
    {
        var parts = new List<string>();
        for (long i = 0; i < oracle.RowCount; i++)
        {
            var row = oracle.RowAt(i);
            parts.Add(new string('.', row.Depth) + source.Name(row.Key) + (row.Expanded ? "-" : row.Expandable ? "+" : ""));
        }
        return string.Join(' ', parts);
    }

    private static OutlineOracle[] Both(ExplicitOutlineSource source, OutlineOptions? options = null)
    {
        options ??= new OutlineOptions();
        return [new NaiveOutline(source, options), new SparseOutline(source, options)];
    }

    [Fact]
    public void ExpandCollapseAndRevealFollowTheSpecification()
    {
        var source = ExplicitOutlineSource.Parse("a(b c(d e) f) g(h)");
        foreach (var oracle in Both(source))
        {
            Assert.Equal("a+ g+", Flat(oracle, source));

            var change = oracle.Expand(source.Key("c"));
            Assert.Equal(new OutlineChange(false, 0, 2, -1, OutlineOutcome.NotVisible), change);

            change = oracle.Expand(source.Key("a"));
            Assert.Equal(new OutlineChange(true, 1, 5, 0, OutlineOutcome.Changed), change);
            Assert.Equal("a- .b .c+ .f g+", Flat(oracle, source));

            change = oracle.Reveal(source.Key("e"), out var row);
            Assert.Equal(new OutlineChange(true, 2, 7, 2, OutlineOutcome.Changed), change);
            Assert.Equal(4, row);
            Assert.Equal("a- .b .c- ..d ..e .f g+", Flat(oracle, source));

            change = oracle.Expand(source.Key("g"));
            Assert.Equal(new OutlineChange(true, 3, 8, 6, OutlineOutcome.Changed), change);
            Assert.Equal("a- .b .c- ..d ..e .f g- .h", Flat(oracle, source));

            change = oracle.Collapse(source.Key("a"));
            Assert.Equal(new OutlineChange(true, 4, 3, 0, OutlineOutcome.Changed), change);
            Assert.Equal("a+ g- .h", Flat(oracle, source));
            Assert.False(oracle.IsExpanded(source.Key("c")));

            Assert.Equal(OutlineOutcome.Leaf, oracle.Expand(source.Key("h")).Outcome);
            Assert.Equal(OutlineOutcome.Unknown, oracle.Expand(EntityKey.Gap(1)).Outcome);
            Assert.Equal(OutlineOutcome.NoChange, oracle.Collapse(source.Key("a")).Outcome);
        }
    }

    [Fact]
    public void LimitsAreAppliedInTheDocumentedOrder()
    {
        var source = ExplicitOutlineSource.Parse("a(b(c(d(e))))");
        foreach (var oracle in Both(source, new OutlineOptions(MaxExpandedNodes: 2, MaxDepth: 3)))
        {
            Assert.Equal(OutlineOutcome.TooDeep, oracle.Reveal(source.Key("e"), out var row).Outcome);
            Assert.Equal(-1, row);
            Assert.Equal(OutlineOutcome.TooManyExpanded, oracle.Reveal(source.Key("d"), out _).Outcome);
            Assert.Equal(OutlineOutcome.Changed, oracle.Reveal(source.Key("c"), out row).Outcome);
            Assert.Equal(2, row);
            Assert.Equal(OutlineOutcome.TooManyExpanded, oracle.Expand(source.Key("c")).Outcome);
            Assert.Equal(OutlineOutcome.NoChange, oracle.Expand(source.Key("a")).Outcome);
        }
    }

    [Fact]
    public void SparseModelHandlesTenMillionChildren()
    {
        var source = new ProceduralOutlineSource(1, 10_000_000, 3);
        var oracle = new SparseOutline(source, new OutlineOptions());
        Assert.Equal(1, oracle.RowCount);
        Assert.True(oracle.Expand(EntityKey.File).Changed);
        Assert.True(oracle.Expand(EntityKey.Track(1)).Changed);
        Assert.True(oracle.Expand(EntityKey.Second(1, 5_000_000)).Changed);
        Assert.Equal(2 + 10_000_000 + 3, oracle.RowCount);
        Assert.True(oracle.TryGetRow(EntityKey.Second(1, 5_000_001), out var row));
        Assert.Equal(2 + 5_000_001 + 3, row);
        Assert.Equal(EntityKey.Sample(1, 5_000_000L * 3 + 2), oracle.RowAt(2 + 5_000_000 + 2).Key);
    }
}
