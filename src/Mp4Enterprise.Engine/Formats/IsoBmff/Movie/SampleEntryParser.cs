using System.Buffers.Binary;
using System.Text;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

internal readonly record struct StsdResult(IReadOnlyList<SampleEntryInfo> Entries, int DeclaredCount, bool Capped);

/// <summary>
/// Reads the fixed part of each sample entry of an stsd and copies the small child boxes (avcC, esds, colr, pasp ...)
/// so the codec analyzers need no further I/O. Only direct children of stsd are entries: boxes nested deeper (the
/// <c>wave</c> container of QuickTime audio, or an <c>avcC</c> inside an entry) are children of an entry, never entries.
/// </summary>
internal static class SampleEntryParser
{
    public const int MaxEntries = 1024;
    public const int MaxChildCopy = 64 * 1024;

    private const int VisualFixed = SampleEntryKinds.VisualPrefix;
    private const int AudioFixed = 28;
    private const int EntryHead = 80;

    public static StsdResult Parse(PageReader pages, BoxTree tree, int stsdIndex, uint handlerCode, FindingSink? findings)
    {
        var stsd = tree[stsdIndex];
        var sink = stsd.IsCut ? null : findings;
        if (stsd.PayloadSize < 8)
        {
            sink?.Report(BoxRules.PayloadTooShort, stsd.Key,
                $"The stsd box holds {Fmt.Dec(stsd.PayloadSize)} payload byte(s), fewer than the 8 its header needs.", stsd.PayloadOffset);
            return new StsdResult([], 0, false);
        }

        Span<byte> head = stackalloc byte[8];
        pages.ReadExact(stsd.PayloadOffset, head);
        var declared = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
        var declaredCount = (int)Math.Min(declared, int.MaxValue);

        var handlerKind = SampleEntryKinds.OfHandler(handlerCode);
        var entries = new List<SampleEntryInfo>();
        var capped = false;
        foreach (var child in tree.Children(stsdIndex))
        {
            if (entries.Count >= MaxEntries)
            {
                capped = true;
                break;
            }
            entries.Add(ParseEntry(pages, tree, tree[child], entries.Count + 1, handlerKind, findings));
        }

        if (!stsd.IsCut && !capped && declared != (uint)entries.Count)
            sink?.Report(MovieRules.StsdCountMismatch, stsd.Key,
                $"stsd declares {Fmt.Dec(declared)} sample entries but {Fmt.Dec(entries.Count)} were found in the box.",
                stsd.PayloadOffset + 4, fieldPath: "stsd.entry_count");
        return new StsdResult(entries, declaredCount, capped);
    }

    private static SampleEntryInfo ParseEntry(PageReader pages, BoxTree tree, BoxNode node, int descriptionIndex,
        SampleEntryKind handlerKind, FindingSink? findings)
    {
        var sink = node.IsCut ? null : findings;
        var kind = SampleEntryKinds.Of(node.TypeCode);
        if (kind == SampleEntryKind.Unknown) kind = handlerKind;

        var payloadLength = node.PayloadSize;
        var fixedBytes = kind switch { SampleEntryKind.Visual => VisualFixed, SampleEntryKind.Audio => AudioFixed, _ => 8 };
        var incomplete = node.IsCut;
        if (payloadLength < fixedBytes)
        {
            incomplete = true;
            sink?.Report(MovieRules.EntryTooShort, node.Key,
                $"The {node.Type} sample entry holds {Fmt.Dec(payloadLength)} payload byte(s); a {KindName(kind)} sample entry needs at least {fixedBytes}.",
                node.PayloadOffset);
        }

        var read = (int)Math.Min(payloadLength, kind == SampleEntryKind.Audio ? 64 : fixedBytes);
        Span<byte> data = stackalloc byte[EntryHead];
        data = data[..read];
        if (read > 0) pages.ReadExact(node.PayloadOffset, data);

        var dataReference = read >= 8 ? BinaryPrimitives.ReadUInt16BigEndian(data[6..]) : 0;
        int width = 0, height = 0, channels = 0, sampleSize = 0, depth = 0, soundVersion = 0;
        uint sampleRate = 0;
        double? exactRate = null;
        string? compressor = null;

        if (kind == SampleEntryKind.Visual && read >= VisualFixed)
        {
            width = BinaryPrimitives.ReadUInt16BigEndian(data[24..]);
            height = BinaryPrimitives.ReadUInt16BigEndian(data[26..]);
            compressor = CompressorName(data.Slice(42, 32));
            depth = BinaryPrimitives.ReadUInt16BigEndian(data[74..]);
        }
        else if (kind == SampleEntryKind.Audio && read >= AudioFixed)
        {
            soundVersion = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
            channels = BinaryPrimitives.ReadUInt16BigEndian(data[16..]);
            sampleSize = BinaryPrimitives.ReadUInt16BigEndian(data[18..]);
            sampleRate = BinaryPrimitives.ReadUInt32BigEndian(data[24..]) >> 16;
            if (soundVersion == 2 && read >= 52)
            {
                // QuickTime sound description version 2 keeps the real values in a different layout.
                var rate = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data[32..]));
                if (double.IsFinite(rate) && rate >= 0)
                {
                    exactRate = rate;
                    sampleRate = rate >= uint.MaxValue ? uint.MaxValue : (uint)rate;
                }
                channels = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[40..]), int.MaxValue);
                sampleSize = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[48..]), int.MaxValue);
            }
        }

        var children = new List<ChildBoxInfo>();
        foreach (var child in tree.Children(node.Index))
        {
            var box = tree[child];
            byte[]? copy = null;
            if (box.PayloadSize <= MaxChildCopy)
            {
                copy = new byte[box.PayloadSize];
                if (copy.Length > 0) pages.ReadExact(box.PayloadOffset, copy);
            }
            children.Add(new ChildBoxInfo(box.Type, box.Offset, box.PayloadOffset, box.PayloadSize, copy, box.IsCut));
        }

        return new SampleEntryInfo(descriptionIndex, node.Type, node.Offset, node.AvailableSize, width, height, channels, sampleSize, sampleRate, children)
        {
            CompressorName = compressor,
            ColorDepth = depth,
            DataReferenceIndex = dataReference,
            SoundVersion = soundVersion,
            ExactSampleRate = exactRate,
            Incomplete = incomplete
        };
    }

    private static string KindName(SampleEntryKind kind) => kind switch
    {
        SampleEntryKind.Visual => "visual",
        SampleEntryKind.Audio => "audio",
        _ => "generic"
    };

    /// <summary>The 32-byte compressor name field: one length byte then up to 31 characters, zero padded. Null when empty.</summary>
    internal static string? CompressorName(ReadOnlySpan<byte> field)
    {
        if (field.Length == 0) return null;
        var length = Math.Min((int)field[0], field.Length - 1);
        var text = field.Slice(1, length);
        var end = text.IndexOf((byte)0);
        if (end >= 0) text = text[..end];
        if (text.Length == 0) return null;
        var value = Encoding.UTF8.GetString(text).Trim();
        return value.Length == 0 ? null : value;
    }
}
