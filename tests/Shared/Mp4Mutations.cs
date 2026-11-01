using System.Buffers.Binary;
using System.Numerics;

namespace Mp4Enterprise.TestSupport;

/// <summary>
/// Byte-level mutations of an MP4 addressed by box path (see <see cref="Mp4Layout"/>). Every method returns a NEW array and
/// never modifies its input; <paramref name="layout"/> always describes <paramref name="file"/> as passed in. Field offsets
/// are relative to the first byte after the box header (the full-box version/flags are therefore at offset 0..3).
/// Resizing operations keep the enclosing boxes consistent when <c>fixAncestors</c> is true (the default); they never touch
/// chunk offsets - use <see cref="ShiftChunkOffsets"/> or <see cref="SplitMdat"/> for that.
/// </summary>
internal static class Mp4Mutations
{
    /// <summary>A box with a 32-bit size, or with the 16-byte <c>size == 1</c> + 64-bit largesize header when <paramref name="largeHeader"/> is set.</summary>
    public static byte[] MakeBox(string type, ReadOnlySpan<byte> payload, bool largeHeader = false)
    {
        if (type.Length != 4) throw new ArgumentException("A box type is four characters.", nameof(type));
        var header = largeHeader ? 16 : 8;
        var box = new byte[header + payload.Length];
        if (largeHeader)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box, 1);
            BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(8), (ulong)box.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        }

        for (var i = 0; i < 4; i++) box[4 + i] = (byte)type[i];
        payload.CopyTo(box.AsSpan(header));
        return box;
    }

    /// <summary>Layout of a mutated file: boxes only (no samples), from the independent walker. Throws <see cref="InvalidDataException"/> when the file no longer tiles.</summary>
    public static Mp4Layout Relayout(byte[] file) => new(file.Length, 0, Mp4BoxWalker.Walk(file), []);

    public static byte[] ReplaceBox(byte[] file, Mp4Layout layout, string path, byte[] replacement, bool fixAncestors = true)
    {
        var (index, box) = Locate(layout, path);
        var result = Splice(file, box.Offset, box.Size, replacement);
        return fixAncestors ? AdjustAncestors(result, layout, index, replacement.Length - box.Size) : result;
    }

    public static byte[] RemoveBox(byte[] file, Mp4Layout layout, string path, bool fixAncestors = true) =>
        ReplaceBox(file, layout, path, [], fixAncestors);

    /// <summary>Inserts a byte-for-byte copy of the box right after the original.</summary>
    public static byte[] DuplicateBox(byte[] file, Mp4Layout layout, string path, bool fixAncestors = true)
    {
        var (_, box) = Locate(layout, path);
        return InsertAfter(file, layout, path, file.AsSpan((int)box.Offset, (int)box.Size).ToArray(), fixAncestors);
    }

    /// <summary>Inserts <paramref name="box"/> (any bytes, normally built with <see cref="MakeBox"/>) as the next sibling of the box at <paramref name="path"/>.</summary>
    public static byte[] InsertAfter(byte[] file, Mp4Layout layout, string path, byte[] box, bool fixAncestors = true)
    {
        var (index, anchor) = Locate(layout, path);
        var result = Splice(file, anchor.End, 0, box);
        return fixAncestors ? AdjustAncestors(result, layout, index, box.Length) : result;
    }

    /// <summary>Inserts <paramref name="box"/> as the previous sibling of the box at <paramref name="path"/>.</summary>
    public static byte[] InsertBefore(byte[] file, Mp4Layout layout, string path, byte[] box, bool fixAncestors = true)
    {
        var (index, anchor) = Locate(layout, path);
        var result = Splice(file, anchor.Offset, 0, box);
        return fixAncestors ? AdjustAncestors(result, layout, index, box.Length) : result;
    }

    public static byte[] PatchU8(byte[] file, Mp4Layout layout, string path, int fieldOffset, byte value)
    {
        var copy = (byte[])file.Clone();
        copy[FieldPosition(file, layout, path, fieldOffset, 1)] = value;
        return copy;
    }

    public static byte[] PatchU16(byte[] file, Mp4Layout layout, string path, int fieldOffset, ushort value)
    {
        var copy = (byte[])file.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(FieldPosition(file, layout, path, fieldOffset, 2)), value);
        return copy;
    }

    public static byte[] PatchU32(byte[] file, Mp4Layout layout, string path, int fieldOffset, uint value)
    {
        var copy = (byte[])file.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(FieldPosition(file, layout, path, fieldOffset, 4)), value);
        return copy;
    }

    public static byte[] PatchU64(byte[] file, Mp4Layout layout, string path, int fieldOffset, ulong value)
    {
        var copy = (byte[])file.Clone();
        BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan(FieldPosition(file, layout, path, fieldOffset, 8)), value);
        return copy;
    }

    /// <summary>Rewrites the size declared in the box header only (the 32-bit field, or the 64-bit largesize of a <c>size == 1</c> header); 0 means "to end of file".</summary>
    public static byte[] PatchSize(byte[] file, Mp4Layout layout, string path, long newSize)
    {
        var (_, box) = Locate(layout, path);
        var copy = (byte[])file.Clone();
        if (box.HeaderSize == 16)
        {
            BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan((int)box.Offset + 8), checked((ulong)newSize));
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan((int)box.Offset), checked((uint)newSize));
        }

        return copy;
    }

    public static byte[] TruncateAt(byte[] file, long offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, file.Length);
        return file.AsSpan(0, (int)offset).ToArray();
    }

    /// <summary>Cuts the file so that only the first <paramref name="bytes"/> bytes of the box (counted from its first header byte) remain.</summary>
    public static byte[] Truncate(byte[] file, Mp4Layout layout, string path, long bytes)
    {
        var (_, box) = Locate(layout, path);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes, box.Size);
        return TruncateAt(file, box.Offset + bytes);
    }

    public static byte[] ZeroRange(byte[] file, long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset + length > file.Length) throw new ArgumentOutOfRangeException(nameof(length), "The range runs past the end of the file.");
        var copy = (byte[])file.Clone();
        Array.Clear(copy, (int)offset, length);
        return copy;
    }

    public static byte[] FlipBit(byte[] file, long byteOffset, int bit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteOffset);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(byteOffset, file.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(bit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bit, 7);
        var copy = (byte[])file.Clone();
        copy[byteOffset] ^= (byte)(1 << bit);
        return copy;
    }

    public static byte[] Append(byte[] file, params byte[][] extra)
    {
        var result = new byte[file.Length + extra.Sum(e => e.Length)];
        file.CopyTo(result, 0);
        var at = file.Length;
        foreach (var e in extra)
        {
            e.CopyTo(result, at);
            at += e.Length;
        }

        return result;
    }

    /// <summary>Adds <paramref name="delta"/> to every <c>stco</c>/<c>co64</c> entry (all tracks) that is at least <paramref name="fromOffset"/>.</summary>
    public static byte[] ShiftChunkOffsets(byte[] file, Mp4Layout layout, long fromOffset, long delta)
    {
        var copy = (byte[])file.Clone();
        foreach (var box in layout.Boxes.Where(b => b.Type is "stco" or "co64"))
        {
            var width = box.Type == "stco" ? 4 : 8;
            var count = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan((int)box.PayloadOffset + 4));
            for (long i = 0; i < count; i++)
            {
                var position = box.PayloadOffset + 8 + i * width;
                if (position + width > box.End) break;
                var span = copy.AsSpan((int)position);
                var value = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(span) : (long)BinaryPrimitives.ReadUInt64BigEndian(span);
                if (value < fromOffset) continue;
                var shifted = value + delta;
                if (width == 4) BinaryPrimitives.WriteUInt32BigEndian(span, checked((uint)shifted));
                else BinaryPrimitives.WriteUInt64BigEndian(span, checked((ulong)shifted));
            }
        }

        return copy;
    }

    /// <summary>
    /// Splits the (32-bit header) <c>mdat</c> at <paramref name="path"/> into two <c>mdat</c> boxes at the absolute file offset
    /// <paramref name="splitOffset"/>, puts <paramref name="between"/> (for example a <c>free</c> box) in the gap, and shifts the chunk offsets
    /// at or after the split so that every sample keeps its bytes. Enclosing boxes do not exist (mdat is top level).
    /// </summary>
    public static byte[] SplitMdat(byte[] file, Mp4Layout layout, string path, long splitOffset, byte[]? between = null)
    {
        var (_, mdat) = Locate(layout, path);
        if (mdat.Type != "mdat" || mdat.HeaderSize != 8) throw new ArgumentException("SplitMdat needs an mdat box with a 32-bit header.", nameof(path));
        if (splitOffset <= mdat.PayloadOffset || splitOffset >= mdat.End) throw new ArgumentOutOfRangeException(nameof(splitOffset), "The split must fall strictly inside the mdat payload.");

        between ??= [];
        var tail = MakeBox("mdat", file.AsSpan((int)splitOffset, (int)(mdat.End - splitOffset)));
        var shifted = ShiftChunkOffsets(file, layout, splitOffset, between.Length + 8);
        BinaryPrimitives.WriteUInt32BigEndian(shifted.AsSpan((int)mdat.Offset), (uint)(splitOffset - mdat.Offset));

        var result = new byte[shifted.Length + between.Length + 8];
        shifted.AsSpan(0, (int)splitOffset).CopyTo(result);
        between.CopyTo(result, (int)splitOffset);
        tail.CopyTo(result, (int)splitOffset + between.Length);
        shifted.AsSpan((int)mdat.End).CopyTo(result.AsSpan((int)splitOffset + between.Length + tail.Length));
        return result;
    }

    /// <summary>
    /// Lazily yields one file per hostile value of the entry/sample count of the table or run at <paramref name="path"/>
    /// (stts, ctts, stsc, stco, co64, stss, elst, dref, stsd: <c>entry_count</c>; stsz, stz2: <c>sample_count</c>; trun: <c>sample_count</c>).
    /// Values: 0, 1, actual + 1, the number of entries that physically fit in the box + 1, 2^31 and 2^32 - 1; values equal to the
    /// current count or to an earlier value are skipped. Order and names are deterministic.
    /// </summary>
    public static IEnumerable<(string Name, byte[] Bytes)> CountMutations(byte[] file, Mp4Layout layout, string path)
    {
        var (_, box) = Locate(layout, path);
        var (field, offset, fit) = DescribeCount(file, box);
        var actual = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)box.PayloadOffset + offset));
        return Enumerate(file, box, path, field, offset, actual, fit);
    }

    private static IEnumerable<(string Name, byte[] Bytes)> Enumerate(byte[] file, BoxLayout box, string path, string field, int offset, uint actual, long fit)
    {
        var seen = new HashSet<long> { actual };
        foreach (var (label, value) in new (string, long)[] { ("0", 0), ("1", 1), ("actual+1", actual + 1L), ("fit+1", fit + 1), ("2^31", 1L << 31), ("2^32-1", uint.MaxValue) })
        {
            if (value < 0 || value > uint.MaxValue || !seen.Add(value)) continue;
            var copy = (byte[])file.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan((int)box.PayloadOffset + offset), (uint)value);
            yield return ($"{path}: {field}={label}", copy);
        }
    }

    // Where the count lives (relative to the payload) and how many entries the payload can physically hold.
    private static (string Field, int Offset, long Fit) DescribeCount(byte[] file, BoxLayout box)
    {
        var payload = file.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize);
        long length = payload.Length;
        switch (box.Type)
        {
            case "stts" or "ctts":
                return ("entry_count", 4, (length - 8) / 8);
            case "stsc":
                return ("entry_count", 4, (length - 8) / 12);
            case "stco" or "stss":
                return ("entry_count", 4, (length - 8) / 4);
            case "co64":
                return ("entry_count", 4, (length - 8) / 8);
            case "elst":
                return ("entry_count", 4, (length - 8) / (payload[0] == 1 ? 20 : 12));
            case "dref" or "stsd":
                return ("entry_count", 4, (length - 8) / 8);
            case "stsz":
                {
                    var constantSize = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
                    var count = BinaryPrimitives.ReadUInt32BigEndian(payload[8..]);
                    return ("sample_count", 8, constantSize == 0 ? (length - 12) / 4 : count);
                }
            case "stz2":
                return ("sample_count", 8, (length - 12) * 8 / Math.Max(1, (int)payload[7]));
            case "trun":
                {
                    var flags = (payload[1] << 16) | (payload[2] << 8) | payload[3];
                    var perSample = 4 * BitOperations.PopCount((uint)(flags & 0xF00));
                    var header = 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 4 : 0);
                    var count = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
                    return ("sample_count", 4, perSample == 0 ? count : (length - header) / perSample);
                }
            default:
                throw new ArgumentException($"'{box.Type}' has no supported entry count.", nameof(box));
        }
    }

    private static (int Index, BoxLayout Box) Locate(Mp4Layout layout, string path)
    {
        var index = layout.IndexOf(path);
        if (index < 0) throw new KeyNotFoundException($"No box at path '{path}'.");
        return (index, layout.Boxes[index]);
    }

    private static int FieldPosition(byte[] file, Mp4Layout layout, string path, int fieldOffset, int width)
    {
        var (_, box) = Locate(layout, path);
        var position = box.PayloadOffset + fieldOffset;
        if (position < 0 || position + width > file.Length) throw new ArgumentOutOfRangeException(nameof(fieldOffset), $"Field at {position} (+{width}) is outside the file.");
        return (int)position;
    }

    private static byte[] Splice(byte[] file, long offset, long removeLength, ReadOnlySpan<byte> insert)
    {
        var result = new byte[file.Length - removeLength + insert.Length];
        file.AsSpan(0, (int)offset).CopyTo(result);
        insert.CopyTo(result.AsSpan((int)offset));
        file.AsSpan((int)(offset + removeLength)).CopyTo(result.AsSpan((int)offset + insert.Length));
        return result;
    }

    private static byte[] AdjustAncestors(byte[] result, Mp4Layout layout, int index, long delta)
    {
        if (delta == 0) return result;
        foreach (var ancestor in layout.AncestorIndexes(index).Select(i => layout.Boxes[i]))
        {
            var header = result.AsSpan((int)ancestor.Offset);
            var size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size32 == 0) continue;
            if (size32 == 1)
            {
                BinaryPrimitives.WriteUInt64BigEndian(header[8..], checked((ulong)((long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]) + delta)));
                continue;
            }

            var updated = size32 + delta;
            if (updated < ancestor.HeaderSize || updated > uint.MaxValue) throw new InvalidOperationException($"'{ancestor.Path}' cannot be resized to {updated} bytes.");
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)updated);
        }

        return result;
    }
}
