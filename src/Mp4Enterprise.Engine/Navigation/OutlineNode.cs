using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// State of one expanded node, and at the same time one entry of the order-statistic treap that its parent keeps over its
/// expanded children (keyed by <see cref="Index"/>, so the links below are intrusive and cost no extra objects).
/// The virtual top node (<c>Parent == null</c>, <c>Depth == -1</c>) stands for the list of roots and is never in the expanded set.
/// </summary>
internal sealed class OutlineNode
{
    public readonly EntityKey Key;
    public readonly OutlineNode? Parent;
    /// <summary>Position among the parent's children (among the roots for a root); the treap key.</summary>
    public readonly long Index;
    public readonly int Depth;
    /// <summary>Child count captured when the node was expanded; the source is immutable, so it stays true.</summary>
    public readonly long Count;
    public readonly uint Priority;

    /// <summary>Rows below this node while it is expanded: <c>Count</c> plus the extra rows of its expanded children.</summary>
    public long Extra;
    /// <summary>Root of the treap over this node's expanded children.</summary>
    public OutlineNode? ChildRoot;
    /// <summary>Links of the treap this node is an entry of (the one rooted at <c>Parent.ChildRoot</c>).</summary>
    public OutlineNode? Left, Right;
    /// <summary><c>Extra</c> summed over the treap subtree rooted at this entry.</summary>
    public long TreeSum;

    public OutlineNode(EntityKey key, OutlineNode? parent, long index, int depth, long count)
    {
        Key = key;
        Parent = parent;
        Index = index;
        Depth = depth;
        Count = count;
        Priority = OutlineTreap.PriorityOf(index);
        Extra = count;
        TreeSum = count;
    }

    public bool IsTop => Parent is null;
}

/// <summary>
/// The sparse order-statistic structure: per expanded node a treap over its expanded children, keyed by child index and
/// weighted by each child's extra rows, so that "which child holds row k" and "how many rows precede child i" are both
/// O(height) = O(log m) for m expanded children, no matter how many children the node has. Priorities are a hash of the key,
/// so the shape depends only on the set of keys: deterministic and balanced in expectation. Everything is iterative.
/// </summary>
internal static class OutlineTreap
{
    public static uint PriorityOf(long index)
    {
        unchecked
        {
            var z = (ulong)index + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return (uint)((z ^ (z >> 31)) >> 32);
        }
    }

    public static long Sum(OutlineNode? node) => node?.TreeSum ?? 0;

    private static void Pull(OutlineNode node) => node.TreeSum = node.Extra + Sum(node.Left) + Sum(node.Right);

    private static void ReplaceLink(OutlineNode owner, OutlineNode? parent, OutlineNode from, OutlineNode? to)
    {
        if (parent is null) owner.ChildRoot = to;
        else if (ReferenceEquals(parent.Left, from)) parent.Left = to;
        else parent.Right = to;
    }

    private static void SetPath(ref OutlineNode[] path, int depth, OutlineNode node)
    {
        if (depth >= path.Length) Array.Resize(ref path, Math.Max(16, depth * 2));
        path[depth] = node;
    }

    /// <summary>Adds a fresh entry (no links, <c>TreeSum == Extra</c>, index not yet present) to the treap of <paramref name="owner"/>. <paramref name="path"/> is caller-owned scratch.</summary>
    public static void Insert(OutlineNode owner, OutlineNode entry, ref OutlineNode[] path)
    {
        var depth = 0;
        for (var cur = owner.ChildRoot; cur is not null; cur = entry.Index < cur.Index ? cur.Left : cur.Right)
        {
            SetPath(ref path, depth, cur);
            depth++;
            cur.TreeSum += entry.Extra;
        }
        if (depth == 0)
        {
            owner.ChildRoot = entry;
            return;
        }
        var last = path[depth - 1];
        if (entry.Index < last.Index) last.Left = entry;
        else last.Right = entry;

        for (var i = depth - 1; i >= 0 && entry.Priority > path[i].Priority; i--)
        {
            var p = path[i];
            if (ReferenceEquals(p.Left, entry))
            {
                p.Left = entry.Right;
                entry.Right = p;
            }
            else
            {
                p.Right = entry.Left;
                entry.Left = p;
            }
            Pull(p);
            ReplaceLink(owner, i == 0 ? null : path[i - 1], p, entry);
        }
        Pull(entry);
    }

    /// <summary>
    /// Unlinks <paramref name="entry"/> from the treap of <paramref name="owner"/> and removes its weight from every sum above it.
    /// The entry keeps its own <c>Extra</c> (callers need it for the ancestors' update) and has no links afterwards.
    /// </summary>
    public static void Remove(OutlineNode owner, OutlineNode entry, ref OutlineNode[] path)
    {
        var weight = entry.Extra;
        var depth = 0;
        var cur = owner.ChildRoot;
        while (cur is not null && !ReferenceEquals(cur, entry))
        {
            SetPath(ref path, depth, cur);
            depth++;
            cur.TreeSum -= weight;
            cur = entry.Index < cur.Index ? cur.Left : cur.Right;
        }
        if (cur is null) throw new InvalidOperationException("Outline entry is not linked to its parent.");

        // Make the entry weightless, then rotate it down until it has at most one child; rotations never change a sum.
        entry.Extra = 0;
        entry.TreeSum = Sum(entry.Left) + Sum(entry.Right);
        while (entry.Left is not null && entry.Right is not null)
        {
            var up = entry.Left.Priority > entry.Right.Priority ? entry.Left : entry.Right;
            if (ReferenceEquals(up, entry.Left))
            {
                entry.Left = up.Right;
                up.Right = entry;
            }
            else
            {
                entry.Right = up.Left;
                up.Left = entry;
            }
            Pull(entry);
            Pull(up);
            ReplaceLink(owner, depth == 0 ? null : path[depth - 1], entry, up);
            SetPath(ref path, depth, up);
            depth++;
        }
        ReplaceLink(owner, depth == 0 ? null : path[depth - 1], entry, entry.Left ?? entry.Right);
        entry.Left = null;
        entry.Right = null;
        entry.Extra = weight;
        entry.TreeSum = weight;
    }

    /// <summary>Adds <paramref name="delta"/> to the weight of <paramref name="entry"/> and to every sum on the way down to it.</summary>
    public static void AddDelta(OutlineNode owner, OutlineNode entry, long delta)
    {
        var cur = owner.ChildRoot;
        while (cur is not null)
        {
            cur.TreeSum += delta;
            if (ReferenceEquals(cur, entry))
            {
                entry.Extra += delta;
                return;
            }
            cur = entry.Index < cur.Index ? cur.Left : cur.Right;
        }
        throw new InvalidOperationException("Outline entry is not linked to its parent.");
    }

    public static OutlineNode? Find(OutlineNode owner, long index)
    {
        var cur = owner.ChildRoot;
        while (cur is not null)
        {
            if (index == cur.Index) return cur;
            cur = index < cur.Index ? cur.Left : cur.Right;
        }
        return null;
    }

    /// <summary>Extra rows of all expanded children of <paramref name="owner"/> that precede child <paramref name="index"/>.</summary>
    public static long ExtraBefore(OutlineNode owner, long index)
    {
        var before = 0L;
        var cur = owner.ChildRoot;
        while (cur is not null)
        {
            if (cur.Index < index)
            {
                before += Sum(cur.Left) + cur.Extra;
                cur = cur.Right;
            }
            else cur = cur.Left;
        }
        return before;
    }

    /// <summary>
    /// Finds the child of <paramref name="owner"/> whose rows contain offset <paramref name="k"/> of the owner's children area
    /// (<c>0 &lt;= k &lt; owner.Extra</c>). The child at index i starts at row <c>i + ExtraBefore(i)</c> and spans <c>1 + Extra</c> rows
    /// when expanded, 1 when collapsed. Returns the child index, the expanded entry (null for a collapsed child) and the offset inside
    /// that child's span (0 = the child's own row).
    /// </summary>
    public static void Locate(OutlineNode owner, long k, out long index, out OutlineNode? entry, out long offset)
    {
        var before = 0L;
        var cur = owner.ChildRoot;
        while (cur is not null)
        {
            var leftSum = Sum(cur.Left);
            var start = cur.Index + before + leftSum;
            if (k < start) cur = cur.Left;
            else if (k - start <= cur.Extra)
            {
                index = cur.Index;
                entry = cur;
                offset = k - start;
                return;
            }
            else
            {
                before += leftSum + cur.Extra;
                cur = cur.Right;
            }
        }
        // Between two expanded children: every earlier expanded child contributed its extra rows, the rest are single collapsed rows.
        index = k - before;
        entry = null;
        offset = 0;
    }

    /// <summary>Verifies order, heap property and sums of the treap of <paramref name="owner"/>; fills <paramref name="entries"/> in index order.</summary>
    public static string? Check(OutlineNode owner, List<OutlineNode> entries, out int height)
    {
        entries.Clear();
        height = 0;
        var stack = new Stack<OutlineNode>();
        var heights = new Stack<(OutlineNode Node, int Height)>();
        if (owner.ChildRoot is not null) heights.Push((owner.ChildRoot, 1));
        while (heights.Count > 0)
        {
            var (node, h) = heights.Pop();
            height = Math.Max(height, h);
            if (node.Left is { } l) heights.Push((l, h + 1));
            if (node.Right is { } r) heights.Push((r, h + 1));
        }

        var current = owner.ChildRoot;
        var previous = long.MinValue;
        while (current is not null || stack.Count > 0)
        {
            while (current is not null)
            {
                stack.Push(current);
                current = current.Left;
            }
            var node = stack.Pop();
            if (entries.Count > 0 && node.Index <= previous) return $"children of {owner.Key} are out of order at index {node.Index}";
            previous = node.Index;
            entries.Add(node);
            if (node.Left is { } left && left.Priority > node.Priority) return $"heap order broken below index {node.Index}";
            if (node.Right is { } right && right.Priority > node.Priority) return $"heap order broken below index {node.Index}";
            if (node.TreeSum != node.Extra + Sum(node.Left) + Sum(node.Right)) return $"subtree sum of index {node.Index} under {owner.Key} is stale";
            current = node.Right;
        }
        return null;
    }
}
