using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// One visible row of the flattened outline. <see cref="Index"/> is the row's position in the flattened view.
/// <see cref="Expandable"/> means "has children and the depth limit still lets the engine expand it" (so a GUI never
/// shows an expander that does nothing); the row of an expanded node is always expandable.
/// </summary>
internal readonly record struct OutlineRow(EntityKey Key, int Depth, bool Expandable, bool Expanded, long Index);

/// <summary>Why an operation did or did not change the tree. Only <see cref="Changed"/> bumps the version.</summary>
internal enum OutlineOutcome : byte
{
    /// <summary>The expansion state changed.</summary>
    Changed,
    /// <summary>Already in the requested state (expanding an expanded node, collapsing a node that is not expanded, revealing a node that is already visible).</summary>
    NoChange,
    /// <summary>The node has no children, so there is nothing to expand.</summary>
    Leaf,
    /// <summary>Expand addressed a node whose parent is not expanded. Only <see cref="OutlineTree.Reveal"/> may open hidden ancestors.</summary>
    NotVisible,
    /// <summary>The source does not know the node, or reported a position for it that does not check out.</summary>
    Unknown,
    /// <summary>The node would lie deeper than <see cref="OutlineOptions.MaxDepth"/> (this includes parent chains that never end).</summary>
    TooDeep,
    /// <summary><see cref="OutlineOptions.MaxExpandedNodes"/> would be exceeded; the GUI should say so.</summary>
    TooManyExpanded,
    /// <summary>The flattened view would exceed 2^62 rows (a source reported absurd child counts).</summary>
    TooManyRows
}

/// <summary>
/// Result of an expand, collapse, toggle or reveal. <see cref="FirstChangedRow"/> is the smallest row whose content changed
/// (the node's own row, because its Expanded flag flips; every row below it shifts), or -1 when nothing changed.
/// </summary>
internal readonly record struct OutlineChange(bool Changed, long Version, long RowCount, long FirstChangedRow, OutlineOutcome Outcome);

/// <summary>
/// Limits of one <see cref="OutlineTree"/>. Out-of-range values are clamped: <c>MaxExpandedNodes</c> to at least 0,
/// <c>MaxPage</c> to at least 1, <c>MaxDepth</c> to 1..64 (rows lie at depth 0..MaxDepth; roots are depth 0).
/// </summary>
internal sealed record OutlineOptions(int MaxExpandedNodes = 100_000, int MaxPage = 2048, int MaxDepth = 64);

/// <summary>Result of <see cref="OutlineTree.Inspect"/>: a self-check of the engine state, used by tests and diagnostics.</summary>
/// <param name="Problem">First violated invariant, or null when the state is consistent.</param>
/// <param name="ExpandedNodes">Number of expanded nodes found by walking the structure.</param>
/// <param name="MaxTreeHeight">Height of the tallest per-node search tree over expanded children (1 = a single entry).</param>
/// <param name="MaxExpandedChildren">Most expanded children of any one node.</param>
/// <param name="MaxDepth">Depth of the deepest expanded node (-1 when nothing is expanded).</param>
internal sealed record OutlineInspection(string? Problem, int ExpandedNodes, int MaxTreeHeight, int MaxExpandedChildren, int MaxDepth);
