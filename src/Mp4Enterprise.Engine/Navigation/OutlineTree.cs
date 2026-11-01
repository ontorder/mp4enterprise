using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The visible rows of a tree that is never materialised, as a flat list with expand, collapse and reveal.
/// State is the set of expanded nodes only; every answer is computed from child COUNTS, so no operation enumerates the
/// children of a node (a node may have ten million of them) and memory is O(expanded nodes), never O(nodes).
/// <para>
/// Cost, with d = depth (at most 64), h = height of the largest per-node search tree on the path (about log2 of that node's
/// expanded children), e = expanded nodes below a collapsed node, k = hidden ancestors opened by a reveal, n = rows returned:
/// </para>
/// <list type="table">
/// <listheader><term>operation</term><description>time; source calls</description></listheader>
/// <item><term>RowCount, Version, ExpandedCount, IsExpanded</term><description>O(1); none</description></item>
/// <item><term>RowAt(row)</term><description>O(d·h); ChildAt + ChildCount (none for the row of an expanded node)</description></item>
/// <item><term>ReadRows(first, n)</term><description>O(d·h + n·h); at most ChildAt + ChildCount per collapsed row, none per expanded row</description></item>
/// <item><term>TryGetRow</term><description>O(d·h); none for an expanded node, else TryGetParent + ChildAt (a root: TryGetRootIndex + RootAt)</description></item>
/// <item><term>Expand</term><description>O(d·h); TryGetParent + ChildAt + ChildCount (a root: TryGetRootIndex + RootAt + ChildCount)</description></item>
/// <item><term>Collapse</term><description>O(d·h + e); none</description></item>
/// <item><term>Reveal</term><description>O(k + d·h); TryGetParent + ChildAt + ChildCount per hidden ancestor, plus a constant</description></item>
/// </list>
/// <para>Semantics:</para>
/// <list type="bullet">
/// <item>Expand, Collapse and Toggle act on visible nodes only. Expanding a node whose parent is not expanded does nothing
/// (<see cref="OutlineOutcome.NotVisible"/>); <see cref="Reveal"/> is the one operation that opens hidden ancestors. Hence every
/// expanded node is visible, the state is exactly the set of expanded nodes, collapsing a node discards the state of all its
/// descendants, and <see cref="TryGetRow"/>, <see cref="IsExpanded"/> and <see cref="Version"/> can never disagree.</item>
/// <item>Collapse and IsExpanded never consult the source. A node that is not expanded (collapsed, hidden or unknown) is not changed by Collapse.</item>
/// <item>Reveal is all-or-nothing: when the node is unknown, its chain is inconsistent or too deep, or opening every hidden
/// ancestor would exceed <see cref="OutlineOptions.MaxExpandedNodes"/>, nothing changes and the row is -1. The revealed node itself is not expanded.</item>
/// <item>Hitting a limit never throws and never changes the tree: the returned <see cref="OutlineChange"/> has Changed = false and says which limit.</item>
/// <item>Expansion state is captured per snapshot: <see cref="IOutlineSource"/> is immutable, so child counts are read once, at expansion.</item>
/// </list>
/// Single writer: every call, reads included, must come from one thread at a time; there is no locking, and the source must not
/// call back into the tree. Source calls of an operation all happen before its first mutation, so an exception thrown by the source
/// leaves the tree unchanged.
/// </summary>
internal sealed class OutlineTree
{
    /// <summary>Ceiling of the flattened view; larger child counts are clamped to it and expansions that would exceed it are refused.</summary>
    public const long RowLimit = 1L << 62;

    private const int DepthCeiling = 64;

    private struct Frame
    {
        public OutlineNode Owner;
        public long Index;
    }

    private struct Link
    {
        public EntityKey Key;
        public long Index;
        public long Count;
    }

    private readonly IOutlineSource source;
    private readonly OutlineNode top;
    private readonly Dictionary<EntityKey, OutlineNode> expanded = [];
    private readonly Frame[] frames;
    private readonly Link[] links;
    private readonly OutlineNode[] chain;
    private readonly List<OutlineNode> pending = [];
    private OutlineNode[] path = new OutlineNode[32];
    private long version;

    public OutlineTree(IOutlineSource source, OutlineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        var requested = options ?? new OutlineOptions();
        Options = new OutlineOptions(Math.Max(0, requested.MaxExpandedNodes), Math.Max(1, requested.MaxPage), Math.Clamp(requested.MaxDepth, 1, DepthCeiling));
        frames = new Frame[Options.MaxDepth + 2];
        links = new Link[Options.MaxDepth + 1];
        chain = new OutlineNode[Options.MaxDepth + 1];
        top = new OutlineNode(default, null, -1, -1, ClampCount(source.RootCount));
    }

    /// <summary>The effective (clamped) options.</summary>
    public OutlineOptions Options { get; }

    /// <summary>Number of visible rows.</summary>
    public long RowCount => top.Extra;

    /// <summary>Starts at 0 and grows by one for every operation that changed the expansion state (and so moved rows).</summary>
    public long Version => version;

    /// <summary>Number of expanded nodes; never above <see cref="OutlineOptions.MaxExpandedNodes"/>.</summary>
    public int ExpandedCount => expanded.Count;

    /// <summary>True while the node is expanded (which implies it is visible).</summary>
    public bool IsExpanded(EntityKey node) => expanded.ContainsKey(node);

    /// <summary>The row at <paramref name="row"/>; throws <see cref="ArgumentOutOfRangeException"/> outside <c>0..RowCount-1</c> (use <see cref="TryRowAt"/> when the index may be stale).</summary>
    public OutlineRow RowAt(long row)
    {
        if (!TryRowAt(row, out var value)) throw new ArgumentOutOfRangeException(nameof(row), row, "Row is outside the visible rows.");
        return value;
    }

    public bool TryRowAt(long row, out OutlineRow value)
    {
        if (row < 0 || row >= top.Extra)
        {
            value = default;
            return false;
        }
        var count = Seek(row, out var entry);
        value = Materialise(count, entry, row);
        return true;
    }

    /// <summary>
    /// Writes up to <c>min(destination.Length, MaxPage, RowCount - first)</c> consecutive rows starting at <paramref name="first"/>
    /// and returns how many; 0 when <paramref name="first"/> is outside the visible rows. One descent finds the first row, the rest follow in order.
    /// </summary>
    public int ReadRows(long first, Span<OutlineRow> destination)
    {
        var total = top.Extra;
        if (first < 0 || first >= total || destination.IsEmpty) return 0;
        var want = (int)Math.Min(Math.Min(destination.Length, Options.MaxPage), total - first);
        var count = Seek(first, out var entry);
        for (var i = 0; i < want; i++)
        {
            destination[i] = Materialise(count, entry, first + i);
            if (i + 1 == want) break;
            if (entry is not null)
            {
                frames[count].Owner = entry;
                frames[count].Index = 0;
                count++;
            }
            else
            {
                while (true)
                {
                    ref var frame = ref frames[count - 1];
                    if (frame.Index + 1 < frame.Owner.Count)
                    {
                        frame.Index++;
                        break;
                    }
                    count--;
                }
            }
            entry = OutlineTreap.Find(frames[count - 1].Owner, frames[count - 1].Index);
        }
        return want;
    }

    /// <summary>Expands a visible node. Idempotent. See <see cref="OutlineOutcome"/> for why it may refuse.</summary>
    public OutlineChange Expand(EntityKey node)
    {
        if (expanded.ContainsKey(node)) return Refused(OutlineOutcome.NoChange);
        if (!TryLocate(node, out var owner, out var index, out var failure)) return Refused(failure);
        var count = ClampCount(source.ChildCount(node));
        if (count == 0) return Refused(OutlineOutcome.Leaf);
        var depth = owner.Depth + 1;
        if (depth >= Options.MaxDepth) return Refused(OutlineOutcome.TooDeep);
        if (expanded.Count >= Options.MaxExpandedNodes) return Refused(OutlineOutcome.TooManyExpanded);
        if (count > RowLimit - top.Extra) return Refused(OutlineOutcome.TooManyRows);

        var entry = new OutlineNode(node, owner, index, depth, count);
        OutlineTreap.Insert(owner, entry, ref path);
        expanded.Add(node, entry);
        Propagate(owner, count);
        version++;
        return new OutlineChange(true, version, top.Extra, RowOf(entry), OutlineOutcome.Changed);
    }

    /// <summary>Collapses an expanded node and forgets the expansion state of all its descendants. Idempotent; never consults the source.</summary>
    public OutlineChange Collapse(EntityKey node)
    {
        if (!expanded.TryGetValue(node, out var entry)) return Refused(OutlineOutcome.NoChange);
        var row = RowOf(entry);
        var owner = entry.Parent!;
        var weight = entry.Extra;
        Forget(entry);
        OutlineTreap.Remove(owner, entry, ref path);
        Propagate(owner, -weight);
        version++;
        return new OutlineChange(true, version, top.Extra, row, OutlineOutcome.Changed);
    }

    public OutlineChange Toggle(EntityKey node) => expanded.ContainsKey(node) ? Collapse(node) : Expand(node);

    /// <summary>Row of a node that is currently visible (every ancestor expanded); false for hidden and unknown nodes.</summary>
    public bool TryGetRow(EntityKey node, out long row)
    {
        if (expanded.TryGetValue(node, out var entry))
        {
            row = RowOf(entry);
            return true;
        }
        if (TryLocate(node, out var owner, out var index, out _))
        {
            row = RowOfChild(owner, index);
            return true;
        }
        row = -1;
        return false;
    }

    /// <summary>
    /// Makes a node visible by expanding its hidden ancestors, root first, and returns the node's row (-1 when the node cannot be revealed).
    /// The parent chain is verified link by link against the source (<c>ChildAt(parent, index) == node</c>) and is limited to
    /// <see cref="OutlineOptions.MaxDepth"/> steps, so a cyclic or inconsistent source cannot hang it. All-or-nothing; Version bumps once, only when something was opened.
    /// <see cref="OutlineChange.FirstChangedRow"/> is the row of the topmost ancestor that was opened.
    /// </summary>
    public OutlineChange Reveal(EntityKey node, out long row)
    {
        row = -1;
        if (expanded.TryGetValue(node, out var self))
        {
            row = RowOf(self);
            return Refused(OutlineOutcome.NoChange);
        }

        // Climb until an expanded node (or the list of roots) is reached; links[0] is the target, links[n - 1] the topmost hidden node.
        var n = 0;
        var current = node;
        OutlineNode anchor;
        while (true)
        {
            if (n >= links.Length) return Refused(OutlineOutcome.TooDeep);
            if (source.TryGetParent(current, out var parentKey, out var index))
            {
                links[n++] = new Link { Key = current, Index = index };
                if (expanded.TryGetValue(parentKey, out var found))
                {
                    anchor = found;
                    break;
                }
                current = parentKey;
            }
            else if (source.TryGetRootIndex(current, out var rootIndex))
            {
                links[n++] = new Link { Key = current, Index = rootIndex };
                anchor = top;
                break;
            }
            else return Refused(OutlineOutcome.Unknown);
        }
        if (anchor.Depth + n > Options.MaxDepth) return Refused(OutlineOutcome.TooDeep);
        var hidden = n - 1;
        if (hidden > 0 && expanded.Count + hidden > Options.MaxExpandedNodes) return Refused(OutlineOutcome.TooManyExpanded);

        // Verify the chain from the anchor down and capture the child counts of the nodes about to be expanded.
        var ownerCount = anchor.Count;
        var ownerKey = anchor.Key;
        var anchorIsTop = anchor.IsTop;
        var total = 0L;
        var overflow = false;
        for (var i = n - 1; i >= 0; i--)
        {
            ref var link = ref links[i];
            if (link.Index < 0 || link.Index >= ownerCount) return Refused(OutlineOutcome.Unknown);
            var actual = i == n - 1 && anchorIsTop ? source.RootAt(link.Index) : source.ChildAt(ownerKey, link.Index);
            if (actual != link.Key) return Refused(OutlineOutcome.Unknown);
            if (i == 0) break;
            var count = ClampCount(source.ChildCount(link.Key));
            if (count == 0) return Refused(OutlineOutcome.Unknown);
            link.Count = count;
            if (count > RowLimit - total) overflow = true;
            else total += count;
            ownerCount = count;
            ownerKey = link.Key;
        }
        if (OutlineTreap.Find(anchor, links[n - 1].Index) is not null) return Refused(OutlineOutcome.Unknown);
        if (hidden == 0)
        {
            row = RowOfChild(anchor, links[0].Index);
            return Refused(OutlineOutcome.NoChange);
        }
        if (overflow || total > RowLimit - top.Extra) return Refused(OutlineOutcome.TooManyRows);

        // Build the new nodes top-down, then fix their extra rows bottom-up before anything is linked into the live structure.
        var parent = anchor;
        for (var i = n - 1; i >= 1; i--)
        {
            var created = new OutlineNode(links[i].Key, parent, links[i].Index, parent.Depth + 1, links[i].Count);
            chain[i] = created;
            parent = created;
        }
        for (var i = 1; i < n; i++)
        {
            var entry = chain[i];
            if (i > 1)
            {
                var child = chain[i - 1];
                entry.ChildRoot = child;
                entry.Extra += child.Extra;
            }
            entry.TreeSum = entry.Extra;
        }
        var topmost = chain[n - 1];
        OutlineTreap.Insert(anchor, topmost, ref path);
        for (var i = 1; i < n; i++) expanded.Add(chain[i].Key, chain[i]);
        Propagate(anchor, topmost.Extra);
        version++;
        row = RowOfChild(chain[1], links[0].Index);
        return new OutlineChange(true, version, top.Extra, RowOf(topmost), OutlineOutcome.Changed);
    }

    /// <summary>Walks the whole engine state and reports the first violated invariant (null when sound) plus size statistics. O(expanded nodes); for tests and diagnostics.</summary>
    public OutlineInspection Inspect()
    {
        var entries = new List<OutlineNode>();
        var work = new Stack<OutlineNode>();
        work.Push(top);
        var visited = 0;
        var maxHeight = 0;
        var maxChildren = 0;
        var maxDepth = -1;
        string? problem = null;
        if (top.Extra != top.Count + OutlineTreap.Sum(top.ChildRoot)) problem = "top extra rows do not match its children";
        else if (top.Extra > RowLimit) problem = "row count exceeds the ceiling";

        while (problem is null && work.Count > 0)
        {
            var owner = work.Pop();
            problem = OutlineTreap.Check(owner, entries, out var height);
            maxHeight = Math.Max(maxHeight, height);
            maxChildren = Math.Max(maxChildren, entries.Count);
            foreach (var entry in entries)
            {
                visited++;
                maxDepth = Math.Max(maxDepth, entry.Depth);
                if (!ReferenceEquals(entry.Parent, owner)) problem ??= $"{entry.Key} has the wrong parent link";
                else if (entry.Depth != owner.Depth + 1 || entry.Depth >= Options.MaxDepth) problem ??= $"{entry.Key} has the wrong depth {entry.Depth}";
                else if (entry.Index < 0 || entry.Index >= owner.Count || entry.Count < 1) problem ??= $"{entry.Key} has an impossible position or count";
                else if (entry.Extra != entry.Count + OutlineTreap.Sum(entry.ChildRoot)) problem ??= $"{entry.Key} extra rows do not match its children";
                else if (!expanded.TryGetValue(entry.Key, out var registered) || !ReferenceEquals(registered, entry)) problem ??= $"{entry.Key} is not registered as expanded";
                work.Push(entry);
            }
        }
        if (problem is null && visited != expanded.Count) problem = $"{expanded.Count} registered expanded nodes but {visited} reachable";
        if (problem is null && expanded.Count > Options.MaxExpandedNodes) problem = "more expanded nodes than the limit";
        return new OutlineInspection(problem, visited, maxHeight, maxChildren, maxDepth);
    }

    /// <summary>
    /// Debug assertion mode: re-asks the source about every expanded node (count, position in both directions) and returns the first
    /// disagreement with what the tree captured, or null. O(expanded nodes) source calls; use it in the tests of a source.
    /// </summary>
    public string? VerifySource()
    {
        var entries = new List<OutlineNode>();
        var work = new Stack<OutlineNode>();
        work.Push(top);
        while (work.Count > 0)
        {
            var owner = work.Pop();
            if (OutlineTreap.Check(owner, entries, out _) is { } broken) return broken;
            foreach (var entry in entries)
            {
                if (ClampCount(source.ChildCount(entry.Key)) != entry.Count) return $"{entry.Key}: child count changed from {entry.Count}";
                if (owner.IsTop)
                {
                    if (!source.TryGetRootIndex(entry.Key, out var rootIndex) || rootIndex != entry.Index) return $"{entry.Key}: root index differs from {entry.Index}";
                    if (source.RootAt(entry.Index) != entry.Key) return $"{entry.Key}: RootAt({entry.Index}) returns another node";
                    if (source.TryGetParent(entry.Key, out _, out _)) return $"{entry.Key}: reported both as a root and as a child";
                }
                else
                {
                    if (!source.TryGetParent(entry.Key, out var parentKey, out var index) || parentKey != owner.Key || index != entry.Index) return $"{entry.Key}: parent differs from {owner.Key}[{entry.Index}]";
                    if (source.ChildAt(owner.Key, entry.Index) != entry.Key) return $"{entry.Key}: ChildAt({owner.Key}, {entry.Index}) returns another node";
                }
                work.Push(entry);
            }
        }
        return null;
    }

    private static long ClampCount(long value) => Math.Clamp(value, 0, RowLimit);

    private OutlineChange Refused(OutlineOutcome outcome) => new(false, version, top.Extra, -1, outcome);

    private int Seek(long row, out OutlineNode? entry)
    {
        var owner = top;
        var offset = row;
        var count = 0;
        while (true)
        {
            OutlineTreap.Locate(owner, offset, out var index, out var child, out var inside);
            frames[count].Owner = owner;
            frames[count].Index = index;
            count++;
            if (inside == 0)
            {
                entry = child;
                return count;
            }
            owner = child!;
            offset = inside - 1;
        }
    }

    private OutlineRow Materialise(int frameCount, OutlineNode? entry, long row)
    {
        var depth = frameCount - 1;
        if (entry is not null) return new OutlineRow(entry.Key, depth, true, true, row);
        ref var frame = ref frames[depth];
        var key = frame.Owner.IsTop ? source.RootAt(frame.Index) : source.ChildAt(frame.Owner.Key, frame.Index);
        return new OutlineRow(key, depth, depth < Options.MaxDepth && source.ChildCount(key) > 0, false, row);
    }

    // Position of a node that is not expanded but may be visible: the expanded node (or the top) that holds it, and its index there.
    private bool TryLocate(EntityKey node, out OutlineNode owner, out long index, out OutlineOutcome failure)
    {
        owner = top;
        index = 0;
        failure = OutlineOutcome.Unknown;
        if (source.TryGetParent(node, out var parentKey, out var parentIndex))
        {
            if (!expanded.TryGetValue(parentKey, out var holder))
            {
                failure = OutlineOutcome.NotVisible;
                return false;
            }
            if (parentIndex < 0 || parentIndex >= holder.Count || source.ChildAt(parentKey, parentIndex) != node) return false;
            owner = holder;
            index = parentIndex;
        }
        else if (source.TryGetRootIndex(node, out var rootIndex))
        {
            if (rootIndex < 0 || rootIndex >= top.Count || source.RootAt(rootIndex) != node) return false;
            index = rootIndex;
        }
        else return false;
        return OutlineTreap.Find(owner, index) is null;
    }

    private static long RowOfChild(OutlineNode owner, long index)
    {
        var row = 0L;
        while (true)
        {
            row += index + OutlineTreap.ExtraBefore(owner, index);
            if (owner.Parent is null) return row;
            row++;
            index = owner.Index;
            owner = owner.Parent;
        }
    }

    private static long RowOf(OutlineNode entry) => RowOfChild(entry.Parent!, entry.Index);

    // The children area of `owner` grew or shrank by `delta` rows: update the owner and every ancestor.
    private static void Propagate(OutlineNode owner, long delta)
    {
        var node = owner;
        while (node.Parent is { } parent)
        {
            OutlineTreap.AddDelta(parent, node, delta);
            node = parent;
        }
        node.Extra += delta;
    }

    // Drops the node and every expanded descendant from the registry, visiting only expanded nodes.
    private void Forget(OutlineNode entry)
    {
        expanded.Remove(entry.Key);
        var removed = 1;
        pending.Clear();
        if (entry.ChildRoot is not null) pending.Add(entry.ChildRoot);
        while (pending.Count > 0)
        {
            var node = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            expanded.Remove(node.Key);
            removed++;
            if (node.Left is not null) pending.Add(node.Left);
            if (node.Right is not null) pending.Add(node.Right);
            if (node.ChildRoot is not null) pending.Add(node.ChildRoot);
        }
        if (removed >= 4096)
        {
            expanded.TrimExcess();
            pending.Capacity = 16;
        }
    }
}
