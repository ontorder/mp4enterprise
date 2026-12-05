using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Outcome of one step of the length-prefixed NAL walk.</summary>
internal enum AvcNalStep
{
    /// <summary>All bytes of the sample were consumed.</summary>
    End,
    /// <summary>A NAL of at least one byte was found.</summary>
    Nal,
    /// <summary>The length prefix is zero: a NAL without even a header byte.</summary>
    ZeroLength,
    /// <summary>The length prefix claims more bytes than the sample has left.</summary>
    Overrun,
    /// <summary>Fewer bytes remain than a length prefix needs.</summary>
    Tail
}

/// <summary>NAL unit constants and byte-level helpers shared by the scanner and the parsers.</summary>
internal static class AvcNal
{
    public const int Slice = 1;
    public const int PartitionA = 2;
    public const int PartitionB = 3;
    public const int PartitionC = 4;
    public const int IdrSlice = 5;
    public const int Sei = 6;
    public const int Sps = 7;
    public const int Pps = 8;
    public const int AccessUnitDelimiter = 9;
    public const int EndOfSequence = 10;
    public const int EndOfStream = 11;
    public const int FillerData = 12;
    public const int SpsExtension = 13;
    public const int Prefix = 14;
    public const int SubsetSps = 15;
    public const int DepthParameterSet = 16;
    public const int AuxiliarySlice = 19;
    public const int SliceExtension = 20;
    public const int SliceExtensionDepth = 21;

    public static int TypeOf(byte header) => header & 0x1F;
    public static int RefIdcOf(byte header) => (header >> 5) & 3;
    public static bool ForbiddenBit(byte header) => (header & 0x80) != 0;

    /// <summary>VCL NAL unit types that can make up a primary coded picture (slices and data partitions).</summary>
    public static bool IsPictureData(int type) => type is >= 1 and <= 5;

    /// <summary>Slice NALs whose header this library parses (the rest of 1-5 is data partitioning, never produced for MP4).</summary>
    public static bool IsParsedSlice(int type) => type is Slice or IdrSlice;

    /// <summary>
    /// Types that carry no defined meaning for a plain AVC decoder: 0 and 24-31 (unspecified) and 17, 18, 22, 23 (reserved).
    /// The SVC/MVC/3D/auxiliary types 14, 15, 16, 19, 20, 21 are legal and deliberately not listed.
    /// </summary>
    public static bool IsReservedOrUnspecified(int type) => type is 0 or 17 or 18 or 22 or 23 or >= 24;

    public static string Name(int type) => type switch
    {
        0 => "unspecified",
        1 => "non-IDR slice",
        2 => "slice data partition A",
        3 => "slice data partition B",
        4 => "slice data partition C",
        5 => "IDR slice",
        6 => "SEI",
        7 => "SPS",
        8 => "PPS",
        9 => "access unit delimiter",
        10 => "end of sequence",
        11 => "end of stream",
        12 => "filler data",
        13 => "SPS extension",
        14 => "prefix NAL (SVC/MVC)",
        15 => "subset SPS",
        16 => "depth parameter set",
        19 => "auxiliary slice",
        20 => "slice extension (SVC/MVC)",
        21 => "slice extension (depth/3D)",
        17 or 18 or 22 or 23 => "reserved",
        _ => "unspecified"
    };

    /// <summary>Records the three fields of the one-byte NAL header that sits at file offset <paramref name="offset"/>.</summary>
    public static void RecordHeader(FieldRecorder? recorder, byte header, long offset)
    {
        if (recorder is null) return;
        recorder.Bits("forbidden_zero_bit", "forbidden_zero_bit", (ulong)(header >> 7), offset, 0, 1, ForbiddenBit(header) ? "must be 0" : null);
        recorder.Bits("nal_ref_idc", "nal_ref_idc", (ulong)RefIdcOf(header), offset, 1, 2, AvcNames.NalRefIdc(RefIdcOf(header)));
        recorder.Bits("nal_unit_type", "nal_unit_type", (ulong)TypeOf(header), offset, 3, 5, Name(TypeOf(header)));
    }

    /// <summary>
    /// Copies <paramref name="raw"/> to <paramref name="destination"/> without the emulation-prevention bytes (a 0x03 after two zero bytes).
    /// <paramref name="removals"/> receives, for each removed byte, the index of the RBSP byte that followed it, so a bit position in
    /// the RBSP can be mapped back to a raw file offset; only as many entries as fit are stored (<paramref name="recorded"/>).
    /// </summary>
    /// <returns>The RBSP length. <paramref name="destination"/> must be at least as long as <paramref name="raw"/>.</returns>
    public static int Unescape(ReadOnlySpan<byte> raw, Span<byte> destination, Span<int> removals, out int recorded)
    {
        var written = 0;
        var zeros = 0;
        recorded = 0;
        foreach (var value in raw)
        {
            if (zeros >= 2 && value == 3)
            {
                if (recorded < removals.Length) removals[recorded++] = written;
                zeros = 0;
                continue;
            }
            destination[written++] = value;
            zeros = value == 0 ? zeros + 1 : 0;
        }
        return written;
    }

    /// <summary>
    /// Finds the first 00 00 00 / 00 00 01 / 00 00 02 inside a NAL (these byte sequences must never appear: the encoder has to insert an
    /// emulation-prevention byte). Returns the offset of the first zero of the run, or -1.
    /// </summary>
    public static int FindUnescapedZeroRun(ReadOnlySpan<byte> nal)
    {
        var i = 0;
        while (i + 2 < nal.Length)
        {
            if (nal[i + 2] > 2)
            {
                i += 3;
                continue;
            }
            if (nal[i] == 0 && nal[i + 1] == 0) return i;
            i++;
        }
        return -1;
    }

    /// <summary>Number of trailing 0x00 bytes of a NAL (a NAL must not end with a zero byte).</summary>
    public static int TrailingZeroBytes(ReadOnlySpan<byte> nal)
    {
        var count = 0;
        while (count < nal.Length && nal[nal.Length - 1 - count] == 0) count++;
        return count;
    }

    /// <summary>True when the bytes start with a 3- or 4-byte Annex B start code.</summary>
    public static bool StartsWithStartCode(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] == 1 || (bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 1));

    /// <summary>Reads a big-endian length prefix of 1 to 4 bytes.</summary>
    public static uint ReadLength(ReadOnlySpan<byte> bytes, int lengthSize)
    {
        uint value = 0;
        for (var i = 0; i < lengthSize; i++) value = (value << 8) | bytes[i];
        return value;
    }

    /// <summary>
    /// One step of walking a length-prefixed sample held in memory. <paramref name="position"/> advances past the NAL;
    /// <paramref name="start"/>/<paramref name="length"/> locate it (header byte first).
    /// </summary>
    public static AvcNalStep Next(ReadOnlySpan<byte> sample, int lengthSize, ref int position, out int start, out int length)
    {
        start = position;
        length = 0;
        var remaining = sample.Length - position;
        if (remaining <= 0) return AvcNalStep.End;
        if (remaining < lengthSize) return AvcNalStep.Tail;
        var declared = ReadLength(sample[position..], lengthSize);
        if (declared == 0)
        {
            position += lengthSize;
            start = position;
            return AvcNalStep.ZeroLength;
        }
        if (declared > (uint)(remaining - lengthSize)) return AvcNalStep.Overrun;
        start = position + lengthSize;
        length = (int)declared;
        position = start + length;
        return AvcNalStep.Nal;
    }
}
