using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The boxes of the file in the order they lie in it: the file, its top-level boxes, and so on down. The child lists are
/// built once from the pre-order box array, so a box with a hundred thousand children (a damaged file full of tiny boxes)
/// is addressed by position like any other.
/// </summary>
internal sealed class BoxOutlineSource : IOutlineSource
{
    private readonly int[] childStart;
    private readonly int[] children;
    private readonly int[] parentOf;
    private readonly int[] positionOf;

    public BoxOutlineSource(BoxTree tree)
    {
        var count = tree.Count;
        childStart = new int[count + 2];
        parentOf = new int[count];
        positionOf = new int[count];

        // Slot 0 holds the file's children (the top-level boxes); box i uses slot i + 1.
        var perSlot = new int[count + 1];
        for (var i = 0; i < count; i++)
        {
            var parent = tree[i].ParentIndex;
            parentOf[i] = parent < 0 || parent >= i ? -1 : parent;
            perSlot[parentOf[i] + 1]++;
        }
        for (var slot = 0; slot <= count; slot++) childStart[slot + 1] = childStart[slot] + perSlot[slot];

        children = new int[count];
        var cursor = new int[count + 1];
        for (var i = 0; i < count; i++)
        {
            var slot = parentOf[i] + 1;
            positionOf[i] = cursor[slot];
            children[childStart[slot] + cursor[slot]++] = i;
        }
    }

    public long RootCount => 1;

    public EntityKey RootAt(long index) => index == 0 ? EntityKey.File : throw new ArgumentOutOfRangeException(nameof(index));

    public long ChildCount(EntityKey node)
    {
        if (!TrySlot(node, out var slot)) return 0;
        return childStart[slot + 1] - childStart[slot];
    }

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        if (!TrySlot(parent, out var slot)) throw new ArgumentException("Not a node of this view.", nameof(parent));
        if (index < 0 || index >= childStart[slot + 1] - childStart[slot]) throw new ArgumentOutOfRangeException(nameof(index));
        return EntityKey.Box(children[childStart[slot] + (int)index]);
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        parent = default;
        indexInParent = 0;
        if (node.Kind != EntityKind.Box || node.A < 0 || node.A >= parentOf.Length) return false;
        var box = (int)node.A;
        parent = parentOf[box] < 0 ? EntityKey.File : EntityKey.Box(parentOf[box]);
        indexInParent = positionOf[box];
        return true;
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        index = 0;
        return node.Kind == EntityKind.File;
    }

    private bool TrySlot(EntityKey node, out int slot)
    {
        slot = 0;
        if (node.Kind == EntityKind.File) return true;
        if (node.Kind != EntityKind.Box || node.A < 0 || node.A >= parentOf.Length) return false;
        slot = (int)node.A + 1;
        return true;
    }
}
