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
}
