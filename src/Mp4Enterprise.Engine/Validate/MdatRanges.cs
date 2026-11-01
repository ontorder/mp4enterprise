using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// The payload extents of the top-level mdat boxes, in file order, as they lie in the file (a box cut by the end of the
/// file contributes what is there). Answers whether a run of bytes sits inside one of them.
/// </summary>
internal sealed class MdatRanges
{
    private readonly long[] starts;
    private readonly long[] ends;
    private int last;

    private MdatRanges(long[] starts, long[] ends)
    {
        this.starts = starts;
        this.ends = ends;
        foreach (var (start, end) in starts.Zip(ends)) TotalBytes += end - start;
    }

    public int Count => starts.Length;
    public long TotalBytes { get; }
    public long Start(int range) => starts[range];
    public long End(int range) => ends[range];

    public static MdatRanges Of(BoxTree tree)
    {
        var starts = new List<long>();
        var ends = new List<long>();
        foreach (var index in tree.TopLevel())
        {
            var node = tree[index];
            if (node.TypeCode != Fcc.Mdat || node.PayloadSize <= 0) continue;
            starts.Add(node.PayloadOffset);
            ends.Add(node.End);
        }
        return new MdatRanges([.. starts], [.. ends]);
    }

    /// <summary>True when [offset, offset + size) lies inside a single mdat payload.</summary>
    public bool Contains(long offset, long size)
    {
        if (starts.Length == 0) return false;
        if (Fits(last, offset, size)) return true;
        int low = 0, high = starts.Length - 1, found = -1;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (starts[mid] <= offset) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        if (found < 0 || !Fits(found, offset, size)) return false;
        last = found;
        return true;
    }

    private bool Fits(int range, long offset, long size) => offset >= starts[range] && offset <= ends[range] - size;
}
