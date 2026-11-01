using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// A tree that is never materialised. <see cref="OutlineTree"/> asks it only about the nodes an operation really
/// involves, never for "all children of a node" (a node may have ten million of them).
/// Contract for implementers:
/// <list type="bullet">
/// <item>Immutable for the lifetime of the tree that uses it (a new snapshot means a new tree), cheap, free of side effects, and never calls back into the tree.</item>
/// <item>One key per node and one node per key. Counts are stable: the same node always reports the same <see cref="ChildCount"/>.</item>
/// <item>Keys the source does not know must be tolerated by <see cref="ChildCount"/> (return 0), <see cref="TryGetParent"/> and <see cref="TryGetRootIndex"/> (return false): callers pass in whatever key a client hands over.</item>
/// <item>Positions agree in both directions: <c>ChildAt(p, i) == c</c> exactly when <c>TryGetParent(c)</c> yields <c>(p, i)</c>, and <c>RootAt(i) == c</c> exactly when <c>TryGetRootIndex(c)</c> yields <c>i</c>. A node is either a root or has a parent, never both.</item>
/// </list>
/// The tree verifies every position it is told about with <c>ChildAt</c>/<c>RootAt</c> before it trusts it, so a source that
/// lies produces a refused operation (<see cref="OutlineOutcome.Unknown"/>), never a hang or a corrupt row list.
/// Exceptions thrown by a source propagate to the caller; the tree never mutates its state before its last source call of an operation.
/// </summary>
internal interface IOutlineSource
{
    /// <summary>Number of root nodes (usually 1: <see cref="EntityKey.File"/>). Read once, when the tree is created.</summary>
    long RootCount { get; }

    /// <summary>The root at <paramref name="index"/>, <c>0 &lt;= index &lt; RootCount</c>.</summary>
    EntityKey RootAt(long index);

    /// <summary>Number of children of <paramref name="node"/>; 0 for a leaf and for an unknown key.</summary>
    long ChildCount(EntityKey node);

    /// <summary>The child at <paramref name="index"/> of <paramref name="parent"/>, <c>0 &lt;= index &lt; ChildCount(parent)</c>.</summary>
    EntityKey ChildAt(EntityKey parent, long index);

    /// <summary>True for a known non-root node, with its parent and its position among the parent's children.</summary>
    bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent);

    /// <summary>
    /// True for a root, with its position among the roots. Roots have no parent, so <see cref="TryGetParent"/> cannot tell a
    /// root from an unknown key; this member can, and lets a flat list of 10^5 roots be addressed without scanning it.
    /// </summary>
    bool TryGetRootIndex(EntityKey node, out long index);
}
