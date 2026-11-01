using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

internal enum BoxDisposition : byte
{
    /// <summary>A leaf whose payload is not itself a sequence of boxes.</summary>
    Leaf,
    /// <summary>A box whose payload is (or begins with a fixed prefix followed by) child boxes.</summary>
    Container,
    /// <summary>A top-level box declaring more bytes than the file holds: the file was cut inside it.</summary>
    TruncatedExtent,
    /// <summary>A box smaller than its own header or larger than the box that contains it.</summary>
    InvalidExtent,
    /// <summary>The region ended before the box header was complete.</summary>
    TruncatedHeader
}

/// <summary>
/// One box found by the scanner. Nodes are appended in pre-order (a parent always precedes its children) so
/// the array index is a stable identity for the whole job. <see cref="AvailableSize"/> is what actually lies
/// within the enclosing region and may be smaller than <see cref="DeclaredSize"/> for damaged files.
/// </summary>
internal sealed record BoxNode(int Index, int ParentIndex, int Depth, string Type, uint TypeCode, long Offset,
    ulong DeclaredSize, long AvailableSize, int HeaderSize, bool ExtendsToEnd, BoxDisposition Disposition)
{
    /// <summary>The 16-byte extended type of a <c>uuid</c> box as hex, otherwise null.</summary>
    public string? UserType { get; init; }
    public long PayloadOffset => Offset + HeaderSize;
    public long PayloadSize => Math.Max(0, AvailableSize - HeaderSize);
    public long End => Offset + AvailableSize;
    /// <summary>The box was already reported as damaged at the layout level (cut by the end of the file or of its parent, or with an impossible size); parsers stay quiet about fields inside it.</summary>
    public bool IsCut => Disposition is not (BoxDisposition.Leaf or BoxDisposition.Container);
    /// <summary>Opaque address of this box: the node index in the pre-order box list.</summary>
    public EntityKey Key => EntityKey.Box(Index);
}

/// <summary>Immutable box skeleton of a file with cheap parent/children navigation.</summary>
internal sealed class BoxTree
{
    private readonly int[] firstChild;
    private readonly int[] nextSibling;
    private readonly int[] subtreeEnd;
    private readonly int[] topFirst;

    public BoxTree(IReadOnlyList<BoxNode> nodes)
    {
        Nodes = nodes;
        var count = nodes.Count;
        firstChild = new int[count];
        nextSibling = new int[count];
        subtreeEnd = new int[count];
        Array.Fill(firstChild, -1);
        Array.Fill(nextSibling, -1);
        var lastChild = new int[count];
        Array.Fill(lastChild, -1);
        var lastTop = -1;
        var first = -1;
        for (var i = 0; i < count; i++)
        {
            var parent = nodes[i].ParentIndex;
            if (parent < 0)
            {
                if (lastTop >= 0) nextSibling[lastTop] = i; else first = i;
                lastTop = i;
            }
            else
            {
                if (lastChild[parent] >= 0) nextSibling[lastChild[parent]] = i; else firstChild[parent] = i;
                lastChild[parent] = i;
            }
        }
        topFirst = [first];
        for (var i = count - 1; i >= 0; i--)
        {
            var end = i + 1;
            for (var child = firstChild[i]; child >= 0; child = nextSibling[child]) end = Math.Max(end, subtreeEnd[child]);
            subtreeEnd[i] = end;
        }
    }

    public IReadOnlyList<BoxNode> Nodes { get; }
    public int Count => Nodes.Count;
    public BoxNode this[int index] => Nodes[index];

    public IEnumerable<int> TopLevel()
    {
        for (var i = topFirst[0]; i >= 0; i = nextSibling[i]) yield return i;
    }

    public IEnumerable<int> Children(int index)
    {
        for (var child = firstChild[index]; child >= 0; child = nextSibling[child]) yield return child;
    }

    public int ChildCount(int index)
    {
        var total = 0;
        for (var child = firstChild[index]; child >= 0; child = nextSibling[child]) total++;
        return total;
    }

    /// <summary>First node of the given type among the children of <paramref name="parent"/> (-1 = top level), or -1.</summary>
    public int FindChild(int parent, string type)
    {
        for (var child = parent < 0 ? topFirst[0] : firstChild[parent]; child >= 0; child = nextSibling[child])
            if (Nodes[child].Type == type) return child;
        return -1;
    }

    public IEnumerable<int> FindChildren(int parent, string type)
    {
        for (var child = parent < 0 ? topFirst[0] : firstChild[parent]; child >= 0; child = nextSibling[child])
            if (Nodes[child].Type == type) yield return child;
    }

    /// <summary>One past the last node of the subtree rooted at <paramref name="index"/> (pre-order, so descendants are contiguous).</summary>
    public int SubtreeEnd(int index) => subtreeEnd[index];

    /// <summary>The parent of a node, or -1 for a top-level box (or a parent index that does not precede the child, which only a corrupt tree could hold).</summary>
    public int ParentOf(int index)
    {
        var parent = Nodes[index].ParentIndex;
        return parent >= 0 && parent < index ? parent : -1;
    }

    /// <summary>The offset of the first box that starts after <paramref name="offset"/> (at any depth), or -1 when none does.</summary>
    public long NextStartAfter(long offset)
    {
        int low = 0, high = Nodes.Count - 1, found = Nodes.Count;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (Nodes[mid].Offset > offset) { found = mid; high = mid - 1; }
            else low = mid + 1;
        }
        return found < Nodes.Count ? Nodes[found].Offset : -1;
    }

    /// <summary>
    /// The innermost box that holds a file offset. When no box does (a gap between boxes, or bytes after the last one) it
    /// is the top-level box that precedes the offset, with <c>Contains</c> false; -1 when the offset is before every box.
    /// </summary>
    public (int Box, bool Contains) BoxAt(long offset)
    {
        // Boxes are stored in file order, so the last one starting at or before the offset is the only candidate.
        int low = 0, high = Nodes.Count - 1, found = -1;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (Nodes[mid].Offset <= offset) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        if (found < 0) return (-1, false);

        var top = found;
        for (var box = found; box >= 0; box = ParentOf(box))
        {
            if (offset < Nodes[box].End) return (box, true);
            top = box;
        }
        return (top, false);
    }
}
