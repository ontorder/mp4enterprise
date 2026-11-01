using System.Buffers.Binary;
using System.Text;

namespace Mp4Enterprise.TestSupport;

/// <summary>
/// A deliberately tiny, independent box walker used to cross-check <see cref="Mp4Builder"/> layouts. It shares no parsing code with the
/// builder or the engine; it only knows which boxes are containers and how long the fixed fields of the sample entries are.
/// Throws <see cref="InvalidDataException"/> on anything it cannot tile exactly.
/// </summary>
internal static class Mp4BoxWalker
{
    private static readonly HashSet<string> Containers =
        ["moov", "trak", "mdia", "minf", "stbl", "edts", "dinf", "mvex", "moof", "traf", "udta", "gmhd", "tmcd", "wave", "tref"];

    public static IReadOnlyList<BoxLayout> Walk(byte[] data)
    {
        var boxes = new List<RawBox>();
        WalkRange(data, 0, data.Length, 0, -1, boxes, "");
        return Mp4Layout.WithPaths(boxes);
    }

    private static void WalkRange(byte[] d, long start, long end, int depth, int parent, List<RawBox> boxes, string parentType)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)pos));
            var type = Encoding.Latin1.GetString(d, (int)pos + 4, 4);
            var header = 8;
            if (size == 1)
            {
                size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan((int)pos + 8)));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (size < header || pos + size > end) throw new InvalidDataException($"box '{type}' at {pos} has size {size}, range ends at {end}");
            var index = boxes.Count;
            boxes.Add(new RawBox(type, pos, size, header, depth, parent));
            var payload = pos + header;
            var next = pos + size;
            if (type is "stsd" or "dref") WalkEntries(d, payload + 8, next, depth + 1, index, boxes);
            // The children of tref are reference boxes whose payload is a list of track ids, even when they are named like a container (tmcd).
            else if (Containers.Contains(type) && parentType != "tref") WalkRange(d, payload, next, depth + 1, index, boxes, type);
            pos = next;
        }

        // The 32-bit zero terminator some QuickTime writers append to udta is not a box.
        var terminator = parentType == "udta" && end - pos == 4 && BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)pos)) == 0;
        if (pos != end && !terminator) throw new InvalidDataException($"{end - pos} stray byte(s) at {pos}");
    }

    private static void WalkEntries(byte[] d, long start, long end, int depth, int parent, List<RawBox> boxes)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)pos));
            var type = Encoding.Latin1.GetString(d, (int)pos + 4, 4);
            if (size < 8 || pos + size > end) throw new InvalidDataException($"entry '{type}' at {pos} has size {size}");
            var index = boxes.Count;
            boxes.Add(new RawBox(type, pos, size, 8, depth, parent));
            var payload = pos + 8;
            var prefix = type switch
            {
                "avc1" or "avc3" or "hev1" or "hvc1" or "mp4v" or "encv" => 78,
                "mp4a" or "enca" => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan((int)payload + 8)) switch { 1 => 44, 2 => 64, _ => 28 },
                "tx3g" => 38,
                "tmcd" => 28,
                _ => (int)size,
            };
            if (payload + prefix < pos + size) WalkRange(d, payload + prefix, pos + size, depth + 1, index, boxes, "");
            pos += size;
        }

        if (pos != end) throw new InvalidDataException($"{end - pos} stray byte(s) in sample entries at {pos}");
    }
}
