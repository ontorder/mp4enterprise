using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

namespace Mp4Enterprise.Engine.Codecs.Aac;

internal enum EsdsStatus : byte
{
    Ok = 0,
    TooShort,
    UnsupportedVersion
}

/// <summary>One defect of the descriptor chain. <see cref="Severe"/> means the chain cannot be decoded; otherwise a reader can still use the configuration.</summary>
internal readonly record struct EsdsProblem(bool Severe, string Message, long Offset, string FieldPath);

/// <summary>What the <c>esds</c> descriptor chain says (ES_Descriptor, DecoderConfigDescriptor, DecoderSpecificInfo, SLConfigDescriptor). Immutable; copies are capped.</summary>
internal sealed record AacEsdsInfo
{
    public EsdsStatus Status { get; init; }
    public byte Version { get; init; }
    public bool HasEsDescriptor { get; init; }
    public int EsId { get; init; } = -1;
    public bool StreamDependence { get; init; }
    public bool UrlFlag { get; init; }
    public bool HasDecoderConfig { get; init; }
    public int ObjectTypeIndication { get; init; } = -1;
    public int StreamType { get; init; } = -1;
    public bool UpStream { get; init; }
    public uint BufferSizeDb { get; init; }
    public uint MaxBitrate { get; init; }
    public uint AvgBitrate { get; init; }
    public bool HasDecoderSpecificInfo { get; init; }
    /// <summary>Absolute file offset of the first byte of the DecoderSpecificInfo payload.</summary>
    public long DecoderSpecificInfoOffset { get; init; }
    /// <summary>The length the descriptor declares, which can exceed the bytes that are present.</summary>
    public long DecoderSpecificInfoLength { get; init; }
    /// <summary>True when every declared byte of the DecoderSpecificInfo lies inside the box.</summary>
    public bool DecoderSpecificInfoComplete { get; init; }
    /// <summary>The first <see cref="AacEsds.MaxConfigCopy"/> bytes of the DecoderSpecificInfo that are present.</summary>
    public byte[] DecoderSpecificInfo { get; init; } = [];
    /// <summary>The AudioSpecificConfig, parsed when the object type indication is one of the MPEG-4/MPEG-2 AAC audio types.</summary>
    public AudioSpecificConfig? Config { get; init; }
    public bool HasSlConfig { get; init; }
    public int SlPredefined { get; init; } = -1;
    public int TrailingBytes { get; init; }
    public bool HasSevereProblem { get; init; }
    public IReadOnlyList<EsdsProblem> Problems { get; init; } = [];

    public bool IsAudioConfig => ObjectTypeIndication is 0x40 or 0x66 or 0x67 or 0x68;
    public bool HasUsableConfig => HasDecoderSpecificInfo && DecoderSpecificInfo.Length > 0;
}

/// <summary>
/// Parser for the <c>esds</c> box (ISO/IEC 14496-14: a FullBox that holds an ES_Descriptor). The descriptor chain is read
/// sequentially in the way FFmpeg reads it, so the declared lengths only group the rows and raise tolerant findings.
/// One parser serves the describer (with a recorder), the analyzer and the locator (without one).
/// </summary>
internal static class AacEsds
{
    public const int EsDescriptorTag = 0x03;
    public const int DecoderConfigTag = 0x04;
    public const int DecoderSpecificInfoTag = 0x05;
    public const int SlConfigTag = 0x06;
    public const int MaxConfigCopy = 1024;
    public const int MinimumPayload = 4;

    private const int DecoderConfigFixedSize = 13;
    private const int MaxChildren = 16;
    private const int MaxProblems = 8;
    private const string EsPath = "esds.es_descriptor";
    private const string DecoderConfigPath = EsPath + ".decoder_config";
    private const string DecoderSpecificInfoPath = DecoderConfigPath + ".decoder_specific_info";

    /// <summary>Describer entry point: records rows and reports only that the box is too short or of an unknown version. Returns null in those cases.</summary>
    public static AacEsdsInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var info = Read(payload, ctx.PayloadOffset, ctx.Fields);
        switch (info.Status)
        {
            case EsdsStatus.TooShort:
                BoxParse.TooShort(ctx, "esds", payload.Length, MinimumPayload);
                return null;
            case EsdsStatus.UnsupportedVersion:
                BoxParse.VersionOk(ctx, "esds", info.Version, 0);
                return null;
            default:
                return info;
        }
    }

    public static AacEsdsInfo Read(ReadOnlySpan<byte> payload, long baseOffset, FieldRecorder? recorder)
    {
        var b = new Builder(baseOffset);
        var r = new FieldReader(payload, baseOffset, recorder);
        r.Enter("esds", "Elementary stream descriptor");
        r.FullBox(out var version, out _);
        if (r.Failed)
        {
            r.Leave();
            return b.ToInfo(EsdsStatus.TooShort);
        }
        b.Version = version;
        if (version != 0)
        {
            r.Leave();
            return b.ToInfo(EsdsStatus.UnsupportedVersion);
        }

        ReadChain(ref r, payload, b);
        if (!r.Failed && r.Remaining > 0)
        {
            b.Trailing = r.Remaining;
            if (r.Recording) r.Bytes(r.Remaining, "trailing_bytes", "Bytes after the descriptors", "ignored by readers");
        }
        r.Leave();
        return b.ToInfo(EsdsStatus.Ok);
    }

    private static void ReadChain(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b)
    {
        if (!TryPeek(payload, r.Position, out var d))
        {
            b.Problem(true, r.Remaining == 0 ? "the esds box holds no descriptors" : "the first descriptor is cut short", r.Offset, "esds");
            return;
        }
        if (d.Malformed)
        {
            b.Problem(true, "the length of the first descriptor uses more than four bytes", b.Abs(d.Start), EsPath + ".length");
            return;
        }

        long esEnd = payload.Length;
        var inEs = d.Tag == EsDescriptorTag;
        if (inEs)
        {
            if (!ReadEsHeader(ref r, payload, b, d)) return;
            esEnd = d.End;
        }
        else if (d.Tag == DecoderConfigTag)
            b.Problem(false, "the esds starts with a DecoderConfigDescriptor (tag 0x04) instead of an ES_Descriptor (tag 0x03)", b.Abs(d.Start), "esds");
        else
        {
            b.Problem(true, $"the esds starts with a descriptor of tag 0x{d.Tag:X2} instead of the ES_Descriptor (tag 0x03)", b.Abs(d.Start), "esds");
            return;
        }

        if (ReadDecoderConfig(ref r, payload, b, esEnd)) ReadEsChildren(ref r, payload, b, esEnd);
        if (inEs)
        {
            if (!r.Failed && r.Position < esEnd && esEnd <= payload.Length) r.Jump((int)esEnd);
            r.Leave();
        }
    }

    /// <summary>Reads the ES_Descriptor header and its fixed and optional fields, leaving the reader inside the es_descriptor group.</summary>
    private static bool ReadEsHeader(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, in Descriptor d)
    {
        EnterDescriptor(ref r, payload, "es_descriptor", "ES descriptor", d);
        b.HasEsDescriptor = true;
        var esId = r.U16("es_id", "Elementary stream ID");
        var flagsAt = r.Offset;
        var flags = BoxParse.QuietByte(ref r);
        if (r.Failed)
        {
            b.Problem(true, "the ES descriptor ends before its flags", b.Abs(payload.Length), EsPath);
            r.Leave();
            return false;
        }

        var dependence = (flags & 0x80) != 0;
        var url = (flags & 0x40) != 0;
        var ocr = (flags & 0x20) != 0;
        if (r.Recording)
        {
            Bit(r, "stream_dependence_flag", "Stream dependence flag", flags >> 7, flagsAt, 0, 1, dependence ? "depends on another stream (an ID follows)" : "no");
            Bit(r, "url_flag", "URL flag", (flags >> 6) & 1, flagsAt, 1, 1, url ? "the stream is at a URL (a URL follows)" : "no, the stream is inside the file");
            Bit(r, "ocr_stream_flag", "OCR stream flag", (flags >> 5) & 1, flagsAt, 2, 1, ocr ? "an ID of a clock reference stream follows" : "no");
            Bit(r, "stream_priority", "Stream priority", flags & 0x1F, flagsAt, 3, 5);
        }
        if (dependence) r.U16("depends_on_es_id", "Depends on elementary stream ID");
        if (url)
        {
            var length = r.U8("url_length", "URL length");
            r.Text(length, "url", "URL");
        }
        if (ocr) r.U16("ocr_es_id", "OCR elementary stream ID");
        if (r.Failed)
        {
            b.Problem(true, "the ES descriptor is cut short in its optional fields", b.Abs(payload.Length), EsPath);
            r.Leave();
            return false;
        }

        b.EsId = esId;
        b.StreamDependence = dependence;
        b.UrlFlag = url;
        if (d.End > payload.Length)
            b.Problem(false, $"the ES descriptor declares {d.Length} bytes but only {Math.Max(0, payload.Length - d.BodyStart)} remain in the box", b.Abs(d.Start), EsPath + ".length");
        return true;
    }

    /// <summary>Reads the DecoderConfigDescriptor and its children. Returns false when the chain cannot be followed any further.</summary>
    private static bool ReadDecoderConfig(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, long parentEnd)
    {
        if (!TryPeek(payload, r.Position, out var d))
        {
            b.Problem(true, r.Remaining == 0 ? "the ES descriptor has no DecoderConfigDescriptor" : "the DecoderConfigDescriptor header is cut short", r.Offset, EsPath);
            return false;
        }
        if (d.Malformed)
        {
            b.Problem(true, "the length of the DecoderConfigDescriptor uses more than four bytes", b.Abs(d.Start), DecoderConfigPath + ".length");
            return false;
        }
        if (d.Tag != DecoderConfigTag)
        {
            b.Problem(true, $"the ES descriptor holds a descriptor of tag 0x{d.Tag:X2} where the DecoderConfigDescriptor (tag 0x04) is expected", b.Abs(d.Start), EsPath);
            return false;
        }
        var present = Math.Max(0, payload.Length - d.BodyStart);
        if (present < DecoderConfigFixedSize)
        {
            b.Problem(true, $"the DecoderConfigDescriptor is cut short: {DecoderConfigFixedSize} bytes are needed after its header, {present} are present", b.Abs(d.Start), DecoderConfigPath);
            return false;
        }

        EnterDescriptor(ref r, payload, "decoder_config", "Decoder configuration", d);
        if (d.Length < DecoderConfigFixedSize)
            b.Problem(false, $"the DecoderConfigDescriptor declares {d.Length} bytes, fewer than its {DecoderConfigFixedSize} fixed bytes", b.Abs(d.Start), DecoderConfigPath + ".length");
        else if (d.End > parentEnd)
            b.Problem(false, "the DecoderConfigDescriptor extends beyond the ES descriptor that holds it", b.Abs(d.Start), DecoderConfigPath + ".length");

        var indication = BoxParse.U8(ref r, "object_type_indication", "Object type indication", static v => $"{AacTables.ObjectTypeIndicationName(v)} (0x{v:X2})");
        var typeAt = r.Offset;
        var typeByte = BoxParse.QuietByte(ref r);
        if (r.Recording)
        {
            Bit(r, "stream_type", "Stream type", typeByte >> 2, typeAt, 0, 6, $"{AacTables.StreamTypeName(typeByte >> 2)} (0x{typeByte >> 2:X2})");
            Bit(r, "up_stream", "Up stream", (typeByte >> 1) & 1, typeAt, 6, 1, (typeByte & 2) != 0 ? "upstream (towards the sender)" : "downstream, the normal direction");
            Bit(r, "reserved", "Reserved", typeByte & 1, typeAt, 7, 1, (typeByte & 1) != 0 ? null : "should be 1");
        }
        string? bufferMeaning = null;
        if (r.Recording && r.Remaining >= 3)
        {
            var rest = r.Rest;
            var size = (uint)(rest[0] << 16 | rest[1] << 8 | rest[2]);
            bufferMeaning = size == 0 ? "0 (not stated)" : Fmt.Size(size);
        }
        var buffer = r.U24("buffer_size_db", "Decoding buffer size", bufferMeaning);
        var max = BoxParse.U32(ref r, "max_bitrate", "Maximum bit rate", static v => BtrtBox.Rate(v));
        var avg = BoxParse.U32(ref r, "avg_bitrate", "Average bit rate", static v => BtrtBox.Rate(v));

        b.HasDecoderConfig = true;
        b.ObjectTypeIndication = indication;
        b.StreamType = typeByte >> 2;
        b.UpStream = (typeByte & 2) != 0;
        b.BufferSizeDb = buffer;
        b.MaxBitrate = max;
        b.AvgBitrate = avg;

        var isAudio = indication is 0x40 or 0x66 or 0x67 or 0x68;
        var end = Math.Max(d.End, r.Position);
        var limit = Math.Min(end, payload.Length);
        for (var i = 0; i < MaxChildren && r.Position + 2 <= limit; i++)
        {
            if (!TryPeek(payload, r.Position, out var child)) break;
            if (child.Malformed)
            {
                b.Problem(!b.HasDsi, "the length of a descriptor inside the DecoderConfigDescriptor uses more than four bytes", b.Abs(child.Start), DecoderConfigPath);
                break;
            }
            if (child.Tag == DecoderSpecificInfoTag && !b.HasDsi) ReadDecoderSpecificInfo(ref r, payload, b, child, isAudio, end);
            else SkipDescriptor(ref r, payload, b, child, "descriptor", DecoderConfigPath + ".descriptor", end);
        }
        if (!b.HasDsi && !r.Failed && TryPeek(payload, r.Position, out var late) && !late.Malformed && late.Tag == DecoderSpecificInfoTag)
            ReadDecoderSpecificInfo(ref r, payload, b, late, isAudio, end);
        if (!r.Failed && r.Position < end && end <= payload.Length) r.Jump((int)end);
        r.Leave();
        return true;
    }

    private static void ReadDecoderSpecificInfo(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, in Descriptor d, bool isAudio, long parentEnd)
    {
        EnterDescriptor(ref r, payload, "decoder_specific_info", "Decoder specific info", d);
        var available = Math.Max(0, payload.Length - d.BodyStart);
        var take = (int)Math.Min(d.Length, available);
        var copy = Math.Min(take, MaxConfigCopy);
        b.HasDsi = true;
        b.DsiOffset = b.Abs(d.BodyStart);
        b.DsiLength = d.Length;
        b.DsiComplete = d.Length <= available;
        b.DsiBytes = payload.Slice(d.BodyStart, copy).ToArray();
        if (d.Length > available)
            b.Problem(false, $"the DecoderSpecificInfo declares {d.Length} bytes but only {available} remain in the box", b.Abs(d.Start), DecoderSpecificInfoPath + ".length");
        else if (d.End > parentEnd)
            b.Problem(false, "the DecoderSpecificInfo extends beyond the DecoderConfigDescriptor that holds it", b.Abs(d.Start), DecoderSpecificInfoPath + ".length");

        if (isAudio && copy > 0) b.Config = AudioSpecificConfig.Parse(payload.Slice(d.BodyStart, copy), b.Abs(d.BodyStart), r.Recorder);
        else if (r.Recording && take > 0) r.Recorder!.Field("data", "Data", Fmt.Bytes(payload.Slice(d.BodyStart, copy)), isAudio ? null : "not an audio configuration, shown as bytes", b.Abs(d.BodyStart), take);
        r.Skip(take);
        r.Leave();
    }

    private static void ReadEsChildren(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, long esEnd)
    {
        var limit = Math.Min(esEnd, payload.Length);
        for (var i = 0; i < MaxChildren && r.Position + 2 <= limit; i++)
        {
            if (!TryPeek(payload, r.Position, out var child)) break;
            if (child.Malformed)
            {
                b.Problem(false, "the length of a descriptor inside the ES descriptor uses more than four bytes", b.Abs(child.Start), EsPath);
                break;
            }
            if (child.Tag == SlConfigTag && !b.HasSl) ReadSlConfig(ref r, payload, b, child);
            else SkipDescriptor(ref r, payload, b, child, "descriptor", EsPath + ".descriptor", esEnd);
        }
    }

    private static void ReadSlConfig(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, in Descriptor d)
    {
        EnterDescriptor(ref r, payload, "sl_config", "Sync layer configuration", d);
        b.HasSl = true;
        var available = Math.Max(0, payload.Length - d.BodyStart);
        var take = (int)Math.Min(d.Length, available);
        if (take > 0)
        {
            b.SlPredefined = BoxParse.U8(ref r, "predefined", "Predefined configuration", static v => v switch
            {
                0 => "0 (custom, the fields follow)",
                1 => "1 (null SL packet header)",
                2 => "2 (the configuration for MP4 files)",
                _ => null
            });
            if (take > 1) r.Skip(take - 1, "data", "Remaining configuration");
        }
        if (d.Length > available)
            b.Problem(false, $"the SLConfigDescriptor declares {d.Length} bytes but only {available} remain in the box", b.Abs(d.Start), EsPath + ".sl_config.length");
        r.Leave();
    }

    private static void SkipDescriptor(ref FieldReader r, ReadOnlySpan<byte> payload, Builder b, in Descriptor d, string groupId, string path, long parentEnd)
    {
        EnterDescriptor(ref r, payload, groupId, "Other descriptor", d);
        var available = Math.Max(0, payload.Length - d.BodyStart);
        var take = (int)Math.Min(d.Length, available);
        if (take > 0)
        {
            if (r.Recording) r.Bytes(take, "data", "Data");
            else r.Skip(take);
        }
        if (d.End > Math.Min(parentEnd, payload.Length))
            b.Problem(false, $"a descriptor of tag 0x{d.Tag:X2} extends beyond the descriptor that holds it", b.Abs(d.Start), path + ".length");
        r.Leave();
    }

    /// <summary>Enters the group of a descriptor (its row spans the whole descriptor) and records and consumes its tag and expandable length.</summary>
    private static void EnterDescriptor(ref FieldReader r, ReadOnlySpan<byte> payload, string id, string name, in Descriptor d)
    {
        var recorder = r.Recorder;
        if (recorder is null)
        {
            r.Skip(d.HeaderLength);
            return;
        }
        var present = (int)Math.Min(d.Length, Math.Max(0, payload.Length - d.BodyStart));
        recorder.Enter(id, name, r.Offset, d.HeaderLength + present, "", null);
        r.U8("tag", "Tag", TagMeaning(d.Tag));
        var lengthBytes = d.HeaderLength - 1;
        var minimal = d.Length < 0x80 ? 1 : d.Length < 0x4000 ? 2 : d.Length < 0x200000 ? 3 : 4;
        var meaning = d.End > payload.Length ? "extends past the end of the box"
            : lengthBytes > minimal ? $"written with {lengthBytes} length bytes, which is allowed" : null;
        recorder.Field("length", "Length", Fmt.Dec(d.Length), meaning, r.Offset, lengthBytes);
        r.Skip(lengthBytes);
    }

    private static string TagMeaning(int tag) => tag switch
    {
        EsDescriptorTag => "ES_Descriptor (0x03)",
        DecoderConfigTag => "DecoderConfigDescriptor (0x04)",
        DecoderSpecificInfoTag => "DecoderSpecificInfo (0x05)",
        SlConfigTag => "SLConfigDescriptor (0x06)",
        _ => $"descriptor 0x{tag:X2}"
    };

    private static void Bit(in FieldReader r, string id, string name, int value, long offset, int bitStart, int bitLength, string? meaning = null) =>
        r.Recorder?.Bits(id, name, (ulong)value, offset, bitStart, bitLength, meaning);

    private readonly record struct Descriptor(int Tag, long Length, int HeaderLength, int Start, bool Malformed)
    {
        public int BodyStart => Start + HeaderLength;
        public long End => BodyStart + Length;
    }

    /// <summary>Reads a descriptor header: one tag byte and a length of one to four bytes, each with a continuation bit (0x80) and seven value bits.</summary>
    private static bool TryPeek(ReadOnlySpan<byte> payload, int at, out Descriptor d)
    {
        d = default;
        if (at < 0 || payload.Length - at < 2) return false;
        var tag = payload[at];
        long length = 0;
        var i = at + 1;
        for (var count = 0; count < 4; count++)
        {
            if (i >= payload.Length) return false;
            var next = payload[i++];
            length = (length << 7) | (uint)(next & 0x7F);
            if ((next & 0x80) == 0)
            {
                d = new Descriptor(tag, length, i - at, at, false);
                return true;
            }
        }
        d = new Descriptor(tag, 0, i - at, at, true);
        return true;
    }

    private sealed class Builder(long baseOffset)
    {
        private readonly List<EsdsProblem> problems = [];

        public byte Version;
        public bool HasEsDescriptor;
        public int EsId = -1;
        public bool StreamDependence;
        public bool UrlFlag;
        public bool HasDecoderConfig;
        public int ObjectTypeIndication = -1;
        public int StreamType = -1;
        public bool UpStream;
        public uint BufferSizeDb;
        public uint MaxBitrate;
        public uint AvgBitrate;
        public bool HasDsi;
        public long DsiOffset;
        public long DsiLength;
        public bool DsiComplete;
        public byte[] DsiBytes = [];
        public AudioSpecificConfig? Config;
        public bool HasSl;
        public int SlPredefined = -1;
        public int Trailing;
        public bool Severe;

        public long Abs(int position) => baseOffset + position;

        public void Problem(bool severe, string message, long offset, string path)
        {
            Severe |= severe;
            if (problems.Count < MaxProblems) problems.Add(new EsdsProblem(severe, message, offset, path));
        }

        public AacEsdsInfo ToInfo(EsdsStatus status) => new()
        {
            Status = status,
            Version = Version,
            HasEsDescriptor = HasEsDescriptor,
            EsId = EsId,
            StreamDependence = StreamDependence,
            UrlFlag = UrlFlag,
            HasDecoderConfig = HasDecoderConfig,
            ObjectTypeIndication = ObjectTypeIndication,
            StreamType = StreamType,
            UpStream = UpStream,
            BufferSizeDb = BufferSizeDb,
            MaxBitrate = MaxBitrate,
            AvgBitrate = AvgBitrate,
            HasDecoderSpecificInfo = HasDsi,
            DecoderSpecificInfoOffset = DsiOffset,
            DecoderSpecificInfoLength = DsiLength,
            DecoderSpecificInfoComplete = DsiComplete,
            DecoderSpecificInfo = DsiBytes,
            Config = Config,
            HasSlConfig = HasSl,
            SlPredefined = SlPredefined,
            TrailingBytes = Trailing,
            HasSevereProblem = Severe,
            Problems = problems.ToArray()
        };
    }
}
