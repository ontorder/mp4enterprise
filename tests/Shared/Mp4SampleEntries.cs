using System.Text;

namespace Mp4Enterprise.TestSupport;

/// <summary>A generic leaf box (type + raw payload) used for extra children and udta items.</summary>
internal sealed record Mp4Atom(string Type, byte[] Payload);

internal sealed record Mp4Colr(string Type, int Primaries, int Transfer, int Matrix, bool FullRange)
{
    /// <summary>BT.2020 / PQ / BT.2020 non-constant, limited range: the HDR10 signalling used by the fixtures.</summary>
    public static Mp4Colr Hdr10 { get; } = new("nclx", 9, 16, 9, false);

    public static Mp4Colr Bt709 { get; } = new("nclx", 1, 1, 1, false);
}

/// <summary>SMPTE ST 2086 mastering display: chromaticities in 0.00002 units, luminance in 0.0001 cd/m^2; order green, blue, red.</summary>
internal sealed record Mp4Mdcv(int GreenX, int GreenY, int BlueX, int BlueY, int RedX, int RedY, int WhiteX, int WhiteY, uint MaxLuminance, uint MinLuminance)
{
    /// <summary>The synthetic HDR10 test values documented in fixtures-provenance.txt (1000 cd/m2 peak, 0.0001 cd/m2 black).</summary>
    public static Mp4Mdcv Hdr10Test { get; } = new(13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450, 10_000_000, 1);
}

internal sealed record Mp4Clli(int MaxContentLightLevel, int MaxFrameAverageLightLevel);

internal sealed record Mp4Btrt(uint BufferSize, uint MaxBitrate, uint AvgBitrate);

internal enum Mp4AudioFlavor
{
    /// <summary>ISO/IEC 14496-12 AudioSampleEntry (version 0, 28-byte prefix) followed by esds.</summary>
    Iso,

    /// <summary>QuickTime sound description version 1 (44-byte prefix) with wave/frma/mp4a/esds and the 8-byte null terminator.</summary>
    QuickTimeV1,

    /// <summary>QuickTime sound description version 2 (64-byte prefix, 64-bit float sample rate) with the same wave child.</summary>
    QuickTimeV2,
}

/// <summary>Base of the sample entries a track can carry in its stsd. Writes the 8-byte SampleEntry prefix and then the type specific body.</summary>
internal abstract class Mp4SampleEntrySpec
{
    public string Type { get; set; } = "unkn";
    public int DataReferenceIndex { get; set; } = 1;

    /// <summary>Pixel size used for the default tkhd width/height (0 for non-visual entries).</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>Additional raw child boxes appended after the typed children.</summary>
    public List<Mp4Atom> ExtraChildren { get; } = [];

    internal void Write(BoxWriter w)
    {
        w.Begin(Type);
        w.Zeros(6);
        w.U16(DataReferenceIndex);
        WriteBody(w);
        foreach (var atom in ExtraChildren) w.Leaf(atom.Type, atom.Payload);
        w.End();
    }

    protected abstract void WriteBody(BoxWriter w);
}

/// <summary>avc1 / avc3 visual entry with avcC and the optional pasp/colr/mdcv/clli/btrt children.</summary>
internal sealed class Mp4AvcEntry : Mp4SampleEntrySpec
{
    public Mp4AvcEntry(string type = "avc1", int width = 96, int height = 64)
    {
        Type = type;
        Width = width;
        Height = height;
        Sps = Mp4Presets.Sps96x64Baseline();
        Pps = Mp4Presets.Pps96x64Baseline();
    }

    public byte[] Sps { get; set; }
    public byte[] Pps { get; set; }
    public List<byte[]> ExtraSps { get; } = [];
    public List<byte[]> ExtraPps { get; } = [];

    /// <summary>avc3 style: the avcC carries no parameter sets (they travel in-band).</summary>
    public bool OmitParameterSets { get; set; }

    public int LengthSize { get; set; } = 4;
    public int ChromaFormat { get; set; } = 1;
    public int BitDepthLuma { get; set; } = 8;
    public int BitDepthChroma { get; set; } = 8;
    public string CompressorName { get; set; } = "";
    public (uint Horizontal, uint Vertical)? Pasp { get; set; }
    public Mp4Colr? Colr { get; set; }
    public Mp4Mdcv? Mdcv { get; set; }
    public Mp4Clli? Clli { get; set; }
    public Mp4Btrt? Btrt { get; set; }

    /// <summary>Replaces the whole avcC payload when set (for hostile avcC variants).</summary>
    public byte[]? RawAvcC { get; set; }

    public static Mp4AvcEntry Baseline96x64(string type = "avc1") => new(type);

    public static Mp4AvcEntry Main96x64(string type = "avc1") =>
        new(type) { Sps = Mp4Presets.Sps96x64Main(), Pps = Mp4Presets.Pps96x64Main() };

    public static Mp4AvcEntry High1080p(string type = "avc1") =>
        new(type, 1920, 1080) { Sps = Mp4Presets.Sps1080pHigh40(), Pps = Mp4Presets.Pps1080pHigh40() };

    public static Mp4AvcEntry High128x96(string type = "avc1") =>
        new(type, 128, 96) { Sps = Mp4Presets.Sps128x96High(), Pps = Mp4Presets.Pps128x96High() };

    protected override void WriteBody(BoxWriter w)
    {
        w.Zeros(16); // pre_defined, reserved, pre_defined[3]
        w.U16(Width);
        w.U16(Height);
        w.U32(0x00480000);
        w.U32(0x00480000);
        w.U32(0);
        w.U16(1); // frame_count
        var name = Encoding.Latin1.GetBytes(CompressorName);
        if (name.Length > 31) throw new ArgumentException("compressor name longer than 31 bytes");
        w.U8(name.Length);
        w.Bytes(name);
        w.Zeros(31 - name.Length);
        w.U16(0x0018);
        w.I16(-1);

        w.Begin("avcC");
        w.Bytes(RawAvcC ?? BuildAvcC());
        w.End();
        if (Btrt is { } b)
        {
            w.Begin("btrt");
            w.U32(b.BufferSize);
            w.U32(b.MaxBitrate);
            w.U32(b.AvgBitrate);
            w.End();
        }

        if (Colr is { } c)
        {
            w.Begin("colr");
            w.FourCc(c.Type);
            w.U16(c.Primaries);
            w.U16(c.Transfer);
            w.U16(c.Matrix);
            if (c.Type == "nclx") w.U8(c.FullRange ? 0x80 : 0);
            w.End();
        }

        if (Mdcv is { } m)
        {
            w.Begin("mdcv");
            w.U16(m.GreenX);
            w.U16(m.GreenY);
            w.U16(m.BlueX);
            w.U16(m.BlueY);
            w.U16(m.RedX);
            w.U16(m.RedY);
            w.U16(m.WhiteX);
            w.U16(m.WhiteY);
            w.U32(m.MaxLuminance);
            w.U32(m.MinLuminance);
            w.End();
        }

        if (Clli is { } l)
        {
            w.Begin("clli");
            w.U16(l.MaxContentLightLevel);
            w.U16(l.MaxFrameAverageLightLevel);
            w.End();
        }

        if (Pasp is { } p)
        {
            w.Begin("pasp");
            w.U32(p.Horizontal);
            w.U32(p.Vertical);
            w.End();
        }
    }

    private byte[] BuildAvcC()
    {
        if (LengthSize is < 1 or > 4) throw new ArgumentException("LengthSize must be 1..4");
        var sps = OmitParameterSets ? [] : new List<byte[]> { Sps }.Concat(ExtraSps).ToList();
        var pps = OmitParameterSets ? [] : new List<byte[]> { Pps }.Concat(ExtraPps).ToList();
        var w = new BoxWriter();
        w.U8(1);
        w.U8(Sps.Length > 3 ? Sps[1] : 0);
        w.U8(Sps.Length > 3 ? Sps[2] : 0);
        w.U8(Sps.Length > 3 ? Sps[3] : 0);
        w.U8(0xFC | (LengthSize - 1));
        w.U8(0xE0 | sps.Count);
        foreach (var s in sps) { w.U16(s.Length); w.Bytes(s); }
        w.U8(pps.Count);
        foreach (var p in pps) { w.U16(p.Length); w.Bytes(p); }
        var profile = Sps.Length > 1 ? Sps[1] : 0;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            w.U8(0xFC | ChromaFormat);
            w.U8(0xF8 | (BitDepthLuma - 8));
            w.U8(0xF8 | (BitDepthChroma - 8));
            w.U8(0);
        }

        return w.ToArray();
    }
}

/// <summary>mp4a audio entry in ISO or QuickTime (v1/v2) flavour with an esds carrying the given AudioSpecificConfig.</summary>
internal sealed class Mp4AacEntry : Mp4SampleEntrySpec
{
    public Mp4AacEntry()
    {
        Type = "mp4a";
        Asc = Mp4Presets.AscAacLc(4, 1);
    }

    public Mp4AudioFlavor Flavor { get; set; }
    public int ChannelCount { get; set; } = 1;
    public int SampleSize { get; set; } = 16;
    public uint SampleRate { get; set; } = 44100;
    public byte[] Asc { get; set; }
    public int EsId { get; set; } = 1;
    public uint BufferSize { get; set; }
    public uint MaxBitrate { get; set; } = 24000;
    public uint AvgBitrate { get; set; } = 24000;

    /// <summary>Use the 4-byte padded length form (80 80 80 nn) that FFmpeg writes for descriptor sizes.</summary>
    public bool LongFormLengths { get; set; } = true;

    /// <summary>QuickTime only: write the channel layout atom after wave, as FFmpeg's mov muxer does.</summary>
    public bool WriteChan { get; set; }

    /// <summary>Replaces the esds payload (version/flags and descriptors) when set.</summary>
    public byte[]? RawEsds { get; set; }

    public static Mp4AacEntry QuickTime(int version = 1) => new()
    {
        Flavor = version == 2 ? Mp4AudioFlavor.QuickTimeV2 : Mp4AudioFlavor.QuickTimeV1,
        WriteChan = true,
    };

    protected override void WriteBody(BoxWriter w)
    {
        var qt = Flavor != Mp4AudioFlavor.Iso;
        switch (Flavor)
        {
            case Mp4AudioFlavor.Iso:
                w.Zeros(8);
                w.U16(ChannelCount);
                w.U16(SampleSize);
                w.U16(0);
                w.U16(0);
                w.U32(SampleRate << 16);
                break;
            case Mp4AudioFlavor.QuickTimeV1:
                w.U16(1);
                w.U16(0);
                w.U32(0);
                w.U16(ChannelCount);
                w.U16(SampleSize);
                w.U16(0xFFFE);
                w.U16(0);
                w.U32(SampleRate << 16);
                w.U32(1024); // samples per packet
                w.U32(0);    // bytes per packet
                w.U32(0);    // bytes per frame
                w.U32(2);    // bytes per sample
                break;
            default:
                w.U16(2);
                w.U16(0);
                w.U32(0);
                w.U16(3);
                w.U16(16);
                w.I16(-2);
                w.U16(0);
                w.U32(0x00010000);
                w.U32(72);
                w.U64(BitConverter.DoubleToUInt64Bits(SampleRate));
                w.U32(ChannelCount);
                w.U32(0x7F000000);
                w.U32(0);
                w.U32(0);
                w.U32(0);
                w.U32(0);
                break;
        }

        if (!qt)
        {
            WriteEsds(w);
            return;
        }

        w.Begin("wave");
        w.Leaf("frma", "mp4a"u8);
        w.Leaf("mp4a", [0, 0, 0, 0]);
        WriteEsds(w);
        w.Leaf("\0\0\0\0", []); // QuickTime null-atom terminator
        w.End();
        if (WriteChan)
        {
            w.Begin("chan");
            w.U32(0);
            w.U32(ChannelCount == 2 ? 0x00650002 : 0x00640001); // CoreAudio stereo / mono layout tag
            w.U32(0);
            w.U32(0);
            w.End();
        }
    }

    private void WriteEsds(BoxWriter w)
    {
        w.Begin("esds");
        if (RawEsds is { } raw)
        {
            w.Bytes(raw);
        }
        else
        {
            w.U32(0); // version and flags
            var decoderSpecific = Descriptor(0x05, Asc);
            var decoderConfig = Descriptor(0x04, Concat(
                [0x40, 0x15],
                BigEndian24(BufferSize),
                BigEndian32(MaxBitrate),
                BigEndian32(AvgBitrate),
                decoderSpecific));
            var slConfig = Descriptor(0x06, [0x02]);
            w.Bytes(Descriptor(0x03, Concat(BigEndian16(EsId), [0], decoderConfig, slConfig)));
        }

        w.End();
    }

    private byte[] Descriptor(byte tag, byte[] body)
    {
        var length = body.Length;
        List<byte> header = [tag];
        if (LongFormLengths)
        {
            header.AddRange([0x80, 0x80, 0x80, (byte)length]);
        }
        else if (length < 0x80)
        {
            header.Add((byte)length);
        }
        else
        {
            header.AddRange([(byte)(0x80 | (length >> 7)), (byte)(length & 0x7F)]);
        }

        return Concat(header.ToArray(), body);
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] BigEndian16(int v) => [(byte)(v >> 8), (byte)v];
    private static byte[] BigEndian24(uint v) => [(byte)(v >> 16), (byte)(v >> 8), (byte)v];
    private static byte[] BigEndian32(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
}

/// <summary>3GPP timed text (tx3g) entry as written for mov_text tracks.</summary>
internal sealed class Mp4Tx3gEntry : Mp4SampleEntrySpec
{
    public Mp4Tx3gEntry() => Type = "tx3g";

    public string FontName { get; set; } = "Arial";

    protected override void WriteBody(BoxWriter w)
    {
        w.U32(0);            // displayFlags
        w.I8(1);             // horizontal justification
        w.I8(-1);            // vertical justification
        w.Bytes([0, 0, 0, 0xFF]); // background colour (opaque black), as FFmpeg's mov muxer writes it
        w.Zeros(8);          // default text box
        w.U16(0);            // style: startChar
        w.U16(0);            // endChar
        w.U16(1);            // font id
        w.U8(0);             // face style flags
        w.U8(16);            // font size
        w.Bytes([0xFF, 0xFF, 0xFF, 0xFF]);
        w.Begin("ftab");
        w.U16(1);
        w.U16(1);
        var font = Encoding.Latin1.GetBytes(FontName);
        w.U8(font.Length);
        w.Bytes(font);
        w.End();
    }
}

/// <summary>QuickTime timecode (tmcd) entry; 36 bytes like FFmpeg's mov muxer writes it (the QuickTime documentation has one reserved byte, FFmpeg three).</summary>
internal sealed class Mp4TmcdEntry : Mp4SampleEntrySpec
{
    public Mp4TmcdEntry() => Type = "tmcd";

    public uint Flags { get; set; }
    public uint TimeScale { get; set; } = 25;
    public uint FrameDuration { get; set; } = 1;
    public int NumberOfFrames { get; set; } = 25;

    protected override void WriteBody(BoxWriter w)
    {
        w.U32(0);
        w.U32(Flags);
        w.U32(TimeScale);
        w.U32(FrameDuration);
        w.U8(NumberOfFrames);
        w.Zeros(3);
    }
}

/// <summary>An entry of an unknown codec: the SampleEntry prefix followed by <see cref="Tail"/> verbatim.</summary>
internal sealed class Mp4GenericEntry : Mp4SampleEntrySpec
{
    public Mp4GenericEntry(string type = "xxxx", byte[]? tail = null)
    {
        Type = type;
        Tail = tail ?? [];
    }

    public byte[] Tail { get; set; }

    protected override void WriteBody(BoxWriter w) => w.Bytes(Tail);
}

/// <summary>Real parameter sets taken from the committed x264 fixtures plus the 1080p High@4.0 reference vector, and AudioSpecificConfig helpers. Each call returns a fresh array.</summary>
internal static class Mp4Presets
{
    public static byte[] Sps96x64Baseline() => [0x67, 0x42, 0xC0, 0x0A, 0xD9, 0x06, 0x26, 0xC0, 0x44, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0xC8, 0x3C, 0x48, 0x99, 0x20];
    public static byte[] Pps96x64Baseline() => [0x68, 0xCB, 0x80, 0x84, 0xB2];
    public static byte[] Sps96x64Main() => [0x67, 0x4D, 0x40, 0x0A, 0xEC, 0xA3, 0x13, 0x60, 0x22, 0x00, 0x00, 0x03, 0x00, 0x02, 0x00, 0x00, 0x03, 0x00, 0x64, 0x1E, 0x24, 0x4B, 0x2C];
    public static byte[] Pps96x64Main() => [0x68, 0xCB, 0xE0, 0x84, 0xB2];
    public static byte[] Sps96x64High() => [0x67, 0x64, 0x00, 0x0A, 0xAC, 0xD9, 0x46, 0x26, 0xC0, 0x44, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0xC8, 0x3C, 0x48, 0x96, 0x58];
    public static byte[] Pps96x64High() => [0x68, 0xEB, 0xE0, 0x84, 0xB2, 0x2C];
    public static byte[] Sps1080pHigh40() => [0x67, 0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0xC0, 0x44, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0xF0, 0x3C, 0x60, 0xC6, 0x58];
    public static byte[] Pps1080pHigh40() => [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];

    // From a real x264 encode (testsrc2 128x96, High, no B-frames).
    public static byte[] Sps128x96High() => [0x67, 0x64, 0x00, 0x0A, 0xAC, 0xB2, 0x04, 0x1B, 0x60, 0x22, 0x00, 0x00, 0x03, 0x00, 0x02, 0x00, 0x00, 0x03, 0x00, 0x64, 0x1E, 0x24, 0x4C, 0x90];
    public static byte[] Pps128x96High() => [0x68, 0xEB, 0xC0, 0x84, 0xB2, 0x2C];

    /// <summary>AudioSpecificConfig for AAC-LC: object type 2, sampling frequency index, channel configuration, GASpecificConfig zeros.</summary>
    public static byte[] AscAacLc(int samplingFrequencyIndex, int channelConfiguration)
    {
        var bits = new AscBits();
        bits.Write(2, 5);
        bits.Write(samplingFrequencyIndex, 4);
        bits.Write(channelConfiguration, 4);
        bits.Write(0, 3);
        return bits.ToArray();
    }

    /// <summary>
    /// HE-AAC (SBR) AudioSpecificConfig with explicit hierarchical signalling: object type 5, core sampling frequency index,
    /// channel configuration, extension sampling frequency index (the SBR output rate), then the core object type 2 and its GASpecificConfig.
    /// </summary>
    public static byte[] AscExplicitSbr(int coreSamplingFrequencyIndex, int channelConfiguration, int extensionSamplingFrequencyIndex)
    {
        var bits = new AscBits();
        bits.Write(5, 5);
        bits.Write(coreSamplingFrequencyIndex, 4);
        bits.Write(channelConfiguration, 4);
        bits.Write(extensionSamplingFrequencyIndex, 4);
        bits.Write(2, 5);
        bits.Write(0, 3);
        return bits.ToArray();
    }

    private sealed class AscBits
    {
        private readonly List<byte> _bytes = [];
        private int _bitCount;

        public void Write(int value, int width)
        {
            for (var i = width - 1; i >= 0; i--)
            {
                if (_bitCount % 8 == 0) _bytes.Add(0);
                if (((value >> i) & 1) != 0) _bytes[^1] |= (byte)(0x80 >> (_bitCount % 8));
                _bitCount++;
            }
        }

        public byte[] ToArray() => _bytes.ToArray();
    }
}
