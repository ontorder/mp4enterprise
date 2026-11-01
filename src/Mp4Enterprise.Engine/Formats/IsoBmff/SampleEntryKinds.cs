namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>How a stsd entry is laid out before its child boxes: visual entries carry 78 fixed bytes, audio entries 28 or more.</summary>
internal enum SampleEntryKind : byte { Unknown, Visual, Audio, Other }

/// <summary>Classifies sample-entry FourCCs. One table shared by the box scanner and the movie parser so they can never disagree.</summary>
internal static class SampleEntryKinds
{
    private static readonly HashSet<uint> Visual = new[]
    {
        "avc1", "avc2", "avc3", "avc4", "hvc1", "hev1", "hvc2", "hev2", "dvh1", "dvhe", "dva1", "dvav", "mp4v", "s263",
        "h263", "av01", "vp08", "vp09", "vvc1", "vvi1", "encv", "apch", "apcn", "apcs", "apco", "ap4h", "ap4x", "jpeg",
        "mjpa", "mjpb", "png ", "rle ", "rpza", "smc ", "cvid", "svq1", "svq3", "dvc ", "dvcp", "dvpp", "dv5n", "dv5p",
        "dvhp", "dvh5", "dvh6", "AVdn", "AVdh", "icod", "2vuy", "yuv2", "v210", "mjp2"
    }.Select(Fcc.Of).ToHashSet();

    private static readonly HashSet<uint> Audio = new[]
    {
        "mp4a", "ac-3", "ec-3", "ac-4", "alac", "enca", "samr", "sawb", "sawp", "Opus", "fLaC", "mhm1", "mhm2", "sowt",
        "twos", "in24", "in32", "fl32", "fl64", "lpcm", "ulaw", "alaw", ".mp3", "ima4", "ipcm", "fpcm", "dtsc", "dtse",
        "dtsh", "dtsl", "dtsx", "mlpa", "agsm"
    }.Select(Fcc.Of).ToHashSet();

    /// <summary>Kind implied by the entry type alone; <see cref="SampleEntryKind.Unknown"/> when the type is not recognised (the track's handler then decides).</summary>
    public static SampleEntryKind Of(uint type) =>
        Visual.Contains(type) ? SampleEntryKind.Visual : Audio.Contains(type) ? SampleEntryKind.Audio : SampleEntryKind.Unknown;

    /// <summary>Kind implied by a track handler type (<c>vide</c>, <c>soun</c>, anything else).</summary>
    public static SampleEntryKind OfHandler(uint handler) =>
        handler == Fcc.Vide ? SampleEntryKind.Visual : handler == Fcc.Soun ? SampleEntryKind.Audio : SampleEntryKind.Other;

    /// <summary>Fixed bytes that precede the child boxes of a visual sample entry (after the 8-byte entry header).</summary>
    public const int VisualPrefix = 78;

    /// <summary>
    /// Bytes that precede the child boxes of an audio sample entry (after the 8-byte entry header): 28 for ISO and
    /// QuickTime version 0, 44 for QuickTime version 1 (four extra 32-bit fields), 64 for QuickTime version 2.
    /// ISO entry version 1 also has version 1 in the same field but no extra fields, so a version-1 entry is told
    /// apart by whether a plausible box header sits right after the common 28 bytes.
    /// <paramref name="payloadHead"/> holds the first bytes of the entry payload (36 are enough).
    /// </summary>
    public static int AudioPrefix(ReadOnlySpan<byte> payloadHead, long payloadAvailable)
    {
        if (payloadAvailable < 28 || payloadHead.Length < 10) return 28;
        switch (System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payloadHead[8..]))
        {
            case 2:
                return 64;
            case 1:
                if (payloadAvailable < 44 || payloadHead.Length < 36) return 28;
                return LooksLikeBoxHeader(payloadHead.Slice(28, 8), payloadAvailable - 28) ? 28 : 44;
            default:
                return 28;
        }
    }

    /// <summary>True when 8 bytes read like a box header: a size of at least 8 that fits, and a printable type.</summary>
    public static bool LooksLikeBoxHeader(ReadOnlySpan<byte> head, long available)
    {
        if (head.Length < 8) return false;
        var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head);
        if (size < 8 || size > available) return false;
        foreach (var b in head.Slice(4, 4))
            if (b < 0x20 || b > 0x7E && b != 0xA9) return false;
        return true;
    }
}
