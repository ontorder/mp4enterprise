using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>A flat list: every finding of the snapshot is a root, in the snapshot's listing order (worst first).</summary>
internal sealed class FindingOutlineSource(int count) : IOutlineSource
{
    public long RootCount => count;

    public EntityKey RootAt(long index) =>
        index >= 0 && index < count ? EntityKey.FindingRow(index) : throw new ArgumentOutOfRangeException(nameof(index));

    public long ChildCount(EntityKey node) => 0;

    public EntityKey ChildAt(EntityKey parent, long index) => throw new ArgumentOutOfRangeException(nameof(index));

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        parent = default;
        indexInParent = 0;
        return false;
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        index = node.A;
        return node.Kind == EntityKind.Finding && node.A >= 0 && node.A < count;
    }
}
