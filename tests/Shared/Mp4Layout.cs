using System.Text;

namespace Mp4Enterprise.TestSupport;

/// <summary>
/// One box of a built or walked file. <see cref="Path"/> looks like <c>moov/trak[0]/mdia/minf/stbl/stts</c>; the
/// <c>[n]</c> suffix (0-based among siblings of the same type) is present only when that type repeats under the parent.
/// Lookups accept <c>trak</c> and <c>trak[0]</c> alike.
/// </summary>
internal sealed record BoxLayout(string Type, string Path, long Offset, long Size, int HeaderSize, int Depth, int Parent)
{
    public long End => Offset + Size;
    public long PayloadOffset => Offset + HeaderSize;
    public long PayloadSize => Size - HeaderSize;
}

/// <summary>One sample of the built file; <see cref="Chunk"/> is the 0-based chunk (or fragment) index within the track.</summary>
internal sealed record SampleLayout(int Track, int Index, long Offset, int Size, long Dts, long Cts, long Duration, bool IsSync, int Chunk, int EntryIndex)
{
    public long End => Offset + Size;
}

/// <summary>Mutable box record shared by the writer and the independent walker; converted to <see cref="BoxLayout"/> by <see cref="Mp4Layout.WithPaths"/>.</summary>
internal sealed class RawBox(string type, long offset, long size, int headerSize, int depth, int parent)
{
    public string Type { get; } = type;
    public long Offset { get; } = offset;
    public long Size { get; set; } = size;
    public int HeaderSize { get; } = headerSize;
    public int Depth { get; } = depth;
    public int Parent { get; } = parent;
}

/// <summary>Every box and every sample of a built file with its exact position; the oracle that mutation tests address by path.</summary>
internal sealed class Mp4Layout
{
    private readonly Dictionary<int, List<int>> _children = [];

    public Mp4Layout(long length, int trackCount, IReadOnlyList<BoxLayout> boxes, IReadOnlyList<SampleLayout> samples)
    {
        Length = length;
        TrackCount = trackCount;
        Boxes = boxes;
        Samples = samples;
        for (var i = 0; i < boxes.Count; i++)
        {
            if (!_children.TryGetValue(boxes[i].Parent, out var list)) _children[boxes[i].Parent] = list = [];
            list.Add(i);
        }
    }

    public long Length { get; }
    public int TrackCount { get; }
    public IReadOnlyList<BoxLayout> Boxes { get; }

    /// <summary>All samples ordered by (track, index).</summary>
    public IReadOnlyList<SampleLayout> Samples { get; }

    public IEnumerable<SampleLayout> TrackSamples(int track) => Samples.Where(s => s.Track == track);
    public SampleLayout Sample(int track, int index) => Samples.First(s => s.Track == track && s.Index == index);

    public int IndexOf(string path)
    {
        var parent = -1;
        foreach (var segment in path.Split('/'))
        {
            ParseSegment(segment, out var type, out var ordinal);
            var found = -1;
            var seen = 0;
            if (_children.TryGetValue(parent, out var list))
            {
                foreach (var i in list)
                {
                    if (Boxes[i].Type == type && seen++ == ordinal) { found = i; break; }
                }
            }

            if (found < 0) return -1;
            parent = found;
        }

        return parent;
    }

    public BoxLayout? Find(string path)
    {
        var i = IndexOf(path);
        return i < 0 ? null : Boxes[i];
    }

    public BoxLayout Box(string path) => Find(path) ?? throw new KeyNotFoundException($"No box at path '{path}'.");

    public IReadOnlyList<BoxLayout> Children(string path)
    {
        var i = IndexOf(path);
        if (i < 0) throw new KeyNotFoundException($"No box at path '{path}'.");
        return _children.TryGetValue(i, out var list) ? list.Select(c => Boxes[c]).ToArray() : [];
    }

    public IReadOnlyList<BoxLayout> TopLevel => _children.TryGetValue(-1, out var list) ? list.Select(c => Boxes[c]).ToArray() : [];

    /// <summary>Indexes of the ancestors of box <paramref name="index"/>, nearest first.</summary>
    public IEnumerable<int> AncestorIndexes(int index)
    {
        for (var p = Boxes[index].Parent; p >= 0; p = Boxes[p].Parent) yield return p;
    }

    /// <summary>Converts raw boxes (pre-order, parent index = position in the list, -1 for top level) into layout rows with canonical paths.</summary>
    public static IReadOnlyList<BoxLayout> WithPaths(IReadOnlyList<RawBox> raw)
    {
        var totals = new Dictionary<(int, string), int>();
        foreach (var b in raw) totals[(b.Parent, b.Type)] = totals.GetValueOrDefault((b.Parent, b.Type)) + 1;
        var seen = new Dictionary<(int, string), int>();
        var paths = new string[raw.Count];
        var result = new BoxLayout[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var b = raw[i];
            var key = (b.Parent, b.Type);
            var ordinal = seen.GetValueOrDefault(key);
            seen[key] = ordinal + 1;
            var name = totals[key] > 1 ? $"{b.Type}[{ordinal}]" : b.Type;
            paths[i] = b.Parent < 0 ? name : paths[b.Parent] + "/" + name;
            result[i] = new BoxLayout(b.Type, paths[i], b.Offset, b.Size, b.HeaderSize, b.Depth, b.Parent);
        }

        return result;
    }

    public static string FourCc(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    private static void ParseSegment(string segment, out string type, out int ordinal)
    {
        type = segment;
        ordinal = 0;
        if (!segment.EndsWith(']')) return;
        var open = segment.LastIndexOf('[');
        if (open < 0) return;
        type = segment[..open];
        ordinal = int.Parse(segment[(open + 1)..^1], System.Globalization.CultureInfo.InvariantCulture);
    }
}
