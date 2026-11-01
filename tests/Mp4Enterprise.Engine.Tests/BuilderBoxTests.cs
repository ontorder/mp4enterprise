using System.Buffers.Binary;
using System.Text;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Byte-level checks of individual boxes written by the Mp4Builder.</summary>
public sealed class BuilderBoxTests
{
    private const string Stbl0 = "moov/trak[0]/mdia/minf/stbl";
    private const string Stbl1 = "moov/trak[1]/mdia/minf/stbl";

    private static byte[] Payload(BuiltMp4 built, string path)
    {
        var box = built.Layout.Box(path);
        return built.Bytes.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize).ToArray();
    }

    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
    private static int I32(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
    private static int U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
    private static string Text(byte[] bytes, int offset, int count) => Encoding.Latin1.GetString(bytes, offset, count);

    [Fact]
    public void Ftyp_DefaultsAndQuickTimeFlavour()
    {
        var iso = Payload(Mp4Builder.Build(Mp4Spec.Basic()), "ftyp");
        Assert.Equal("isom", Text(iso, 0, 4));
        Assert.Equal(512u, U32(iso, 4));
        Assert.Equal("isomiso2avc1mp41", Text(iso, 8, 16));

        var qt = Payload(Mp4Builder.Build(new Mp4Spec { QuickTime = true, Tracks = { Mp4TrackSpec.Video(2) } }), "ftyp");
        Assert.Equal("qt  ", Text(qt, 0, 4));
        Assert.Equal(0x200u, U32(qt, 4));
        Assert.Equal("qt  ", Text(qt, 8, 4));
        Assert.Equal(12, qt.Length);

        var custom = Payload(Mp4Builder.Build(new Mp4Spec { Brand = "iso5", MinorVersion = 1, CompatibleBrands = ["iso5", "cmfc", "av01"], Tracks = { Mp4TrackSpec.Video(2) } }), "ftyp");
        Assert.Equal("iso5", Text(custom, 0, 4));
        Assert.Equal(1u, U32(custom, 4));
        Assert.Equal("iso5cmfcav01", Text(custom, 8, 12));
    }

    [Fact]
    public void QuickTime_UsesComponentHandlersPascalNamesWideAndTerminator()
    {
        var spec = Mp4Spec.Basic();
        spec.QuickTime = true;
        spec.Wide = true;
        spec.Udta = [new Mp4Atom("\u00A9swr", [0, 1, 0, 0, (byte)'x'])];
        spec.UdtaTerminator = true;
        var built = Mp4Builder.Build(spec);

        var mdiaHandler = Payload(built, "moov/trak[0]/mdia/hdlr");
        Assert.Equal("mhlr", Text(mdiaHandler, 4, 4));
        Assert.Equal("vide", Text(mdiaHandler, 8, 4));
        Assert.Equal(12, mdiaHandler[24]);
        Assert.Equal("VideoHandler", Text(mdiaHandler, 25, 12));
        Assert.Equal(37, mdiaHandler.Length);
        var dataHandler = Payload(built, "moov/trak[0]/mdia/minf/hdlr");
        Assert.Equal("dhlr", Text(dataHandler, 4, 4));
        Assert.Equal("url ", Text(dataHandler, 8, 4));
        Assert.Equal(11, dataHandler[24]);

        var wide = built.Layout.Box("wide");
        Assert.Equal(8, wide.Size);
        Assert.Equal(wide.End, built.Layout.Box("mdat").Offset);
        var udta = built.Layout.Box("moov/udta");
        Assert.Equal(0u, U32(built.Bytes, (int)udta.End - 4));
        Assert.Equal(udta.PayloadOffset + 13, udta.End - 4);
    }

    [Fact]
    public void IsoHandlers_AreNulTerminatedStrings()
    {
        var built = Mp4Builder.Build(Mp4Spec.Basic());

        var handler = Payload(built, "moov/trak[1]/mdia/hdlr");
        Assert.Equal(0u, U32(handler, 4));
        Assert.Equal("soun", Text(handler, 8, 4));
        Assert.Equal("SoundHandler\0", Text(handler, 24, 13));
        Assert.Null(built.Layout.Find("moov/trak[1]/mdia/minf/hdlr"));
    }

    [Fact]
    public void HeaderBoxes_CarryDurationsTimescalesAndFixedPointSizes()
    {
        var built = Mp4Builder.Build(Mp4Spec.Basic());

        var mvhd = Payload(built, "moov/mvhd");
        Assert.Equal(1000u, U32(mvhd, 12));
        Assert.Equal(960u, U32(mvhd, 16));
        Assert.Equal(0x00010000u, U32(mvhd, 20));
        Assert.Equal(3u, U32(mvhd, mvhd.Length - 4));
        var videoTkhd = Payload(built, "moov/trak[0]/tkhd");
        Assert.Equal(3, videoTkhd[3]);
        Assert.Equal(1u, U32(videoTkhd, 12));
        Assert.Equal(960u, U32(videoTkhd, 20));
        Assert.Equal(96u << 16, U32(videoTkhd, videoTkhd.Length - 8));
        Assert.Equal(64u << 16, U32(videoTkhd, videoTkhd.Length - 4));
        var audioTkhd = Payload(built, "moov/trak[1]/tkhd");
        Assert.Equal(928u, U32(audioTkhd, 20));
        Assert.Equal(0x0100, U16(audioTkhd, 36));
        Assert.Equal(0u, U32(audioTkhd, audioTkhd.Length - 8));
        var audioMdhd = Payload(built, "moov/trak[1]/mdia/mdhd");
        Assert.Equal(44100u, U32(audioMdhd, 12));
        Assert.Equal(40960u, U32(audioMdhd, 16));
        Assert.Equal(0x55C4, U16(audioMdhd, 20));
    }

    [Fact]
    public void LargeDurations_SelectVersionOneHeaders()
    {
        var spec = Mp4Spec.Basic();
        spec.Movie.Duration = 5_000_000_000;
        spec.Tracks[0].TrackDuration = 5_000_000_000;
        spec.Tracks[0].MediaDuration = 6_000_000_000;
        var built = Mp4Builder.Build(spec);

        Assert.Equal(1, Payload(built, "moov/mvhd")[0]);
        Assert.Equal(1, Payload(built, "moov/trak[0]/tkhd")[0]);
        Assert.Equal(1, Payload(built, "moov/trak[0]/mdia/mdhd")[0]);
        Assert.Equal(0, Payload(built, "moov/trak[1]/mdia/mdhd")[0]);
        Assert.Equal(5_000_000_000UL, BinaryPrimitives.ReadUInt64BigEndian(Payload(built, "moov/mvhd").AsSpan(24)));
        Assert.Equal(6_000_000_000UL, BinaryPrimitives.ReadUInt64BigEndian(Payload(built, "moov/trak[0]/mdia/mdhd").AsSpan(24)));
    }

    [Fact]
    public void Stts_IsRunLengthEncodedAndOverridable()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0].Samples[5].Duration = 1024;
        var runs = Payload(Mp4Builder.Build(spec), Stbl0 + "/stts");
        Assert.Equal(3u, U32(runs, 4));
        Assert.Equal([5u, 512u, 1u, 1024u, 18u, 512u], Enumerable.Range(0, 6).Select(i => U32(runs, 8 + 4 * i)).ToArray());

        var overridden = Mp4Spec.Basic();
        overridden.Tracks[0].Stts = [new Mp4SttsEntry(3, 100), new Mp4SttsEntry(4, 7)];
        var custom = Payload(Mp4Builder.Build(overridden), Stbl0 + "/stts");
        Assert.Equal([2u, 3u, 100u, 4u, 7u], Enumerable.Range(0, 5).Select(i => U32(custom, 4 + 4 * i)).ToArray());
    }

    [Fact]
    public void Stsc_RunsCompressEqualChunksAndTrackTheEntryIndex()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0].ChunkSizes = [4, 4, 4, 4, 2, 6];
        var stsc = Payload(Mp4Builder.Build(spec), Stbl0 + "/stsc");
        Assert.Equal(3u, U32(stsc, 4));
        Assert.Equal([1u, 4u, 1u, 5u, 2u, 1u, 6u, 6u, 1u], Enumerable.Range(0, 9).Select(i => U32(stsc, 8 + 4 * i)).ToArray());
    }

    [Fact]
    public void Stsz_ConstantTableAndCompactForms()
    {
        var constant = Mp4Builder.Build(Mp4Spec.Basic());
        var audio = Payload(constant, Stbl1 + "/stsz");
        Assert.Equal(12, audio.Length);
        Assert.Equal(180u, U32(audio, 4));
        Assert.Equal(40u, U32(audio, 8));
        Assert.Equal(8 + 4 + 24 * 4, Payload(constant, Stbl0 + "/stsz").Length);

        var table = Mp4Spec.Basic();
        table.Tracks[1].StszMode = Mp4StszMode.Table;
        var tableBox = Payload(Mp4Builder.Build(table), Stbl1 + "/stsz");
        Assert.Equal(0u, U32(tableBox, 4));
        Assert.Equal(12 + 40 * 4, tableBox.Length);

        var compact = Mp4Spec.Basic();
        compact.Tracks[1].Samples.RemoveAt(39);
        for (var i = 0; i < 39; i++) compact.Tracks[1].Samples[i].Size = 1 + i % 15;
        compact.Tracks[1].StszMode = Mp4StszMode.Stz2Bits4;
        var stz2 = Payload(Mp4Builder.Build(compact), Stbl1 + "/stz2");
        Assert.Equal(4, stz2[7]);
        Assert.Equal(39u, U32(stz2, 8));
        Assert.Equal(12 + 20, stz2.Length);
        Assert.Equal(0x12, stz2[12]);
        Assert.Equal(9, stz2[^1] >> 4);
        Assert.Equal(0, stz2[^1] & 0x0F);
    }

    [Fact]
    public void Stsz_TypedOverridesAreWrittenVerbatim()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[1].StszSampleSize = 7;
        spec.Tracks[1].StszSampleCount = 999;
        var stsz = Payload(Mp4Builder.Build(spec), Stbl1 + "/stsz");
        Assert.Equal(7u, U32(stsz, 4));
        Assert.Equal(999u, U32(stsz, 8));
        Assert.Equal(12, stsz.Length);
    }

    [Fact]
    public void Stss_ListsSyncSamplesAndHonoursTableModes()
    {
        var auto = Mp4Builder.Build(Mp4Spec.Basic());
        var stss = Payload(auto, Stbl0 + "/stss");
        Assert.Equal([2u, 1u, 13u], Enumerable.Range(0, 3).Select(i => U32(stss, 4 + 4 * i)).ToArray());
        Assert.Null(auto.Layout.Find(Stbl1 + "/stss"));

        var forced = Mp4Spec.Basic();
        forced.Tracks[1].StssMode = Mp4TableMode.Force;
        Assert.Equal(40u, U32(Payload(Mp4Builder.Build(forced), Stbl1 + "/stss"), 4));

        var omitted = Mp4Spec.Basic();
        omitted.Tracks[0].StssMode = Mp4TableMode.Omit;
        Assert.Null(Mp4Builder.Build(omitted).Layout.Find(Stbl0 + "/stss"));
    }

    [Fact]
    public void Ctts_VersionFollowsTheSignOfTheOffsets()
    {
        var positive = Mp4Spec.Basic();
        positive.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
        var v0 = Mp4Builder.Build(positive);
        Assert.Equal(0, Payload(v0, Stbl0 + "/ctts")[0]);
        Assert.Null(v0.Layout.Find(Stbl1 + "/ctts"));

        var negative = Mp4Spec.Basic();
        negative.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
        negative.Tracks[0].Samples.ForEach(s => s.CompositionOffset -= 2048);
        var v1 = Payload(Mp4Builder.Build(negative), Stbl0 + "/ctts");
        Assert.Equal(1, v1[0]);
        var runs = (int)U32(v1, 4);
        Assert.Contains(Enumerable.Range(0, runs).Select(i => I32(v1, 12 + 8 * i)), offset => offset < 0);
        Assert.Equal(24, Enumerable.Range(0, runs).Sum(i => (int)U32(v1, 8 + 8 * i)));

        var forced = Mp4Spec.Basic();
        forced.Tracks[1].CttsMode = Mp4TableMode.Force;
        forced.Tracks[1].CttsVersion = 1;
        var all = Payload(Mp4Builder.Build(forced), Stbl1 + "/ctts");
        Assert.Equal(1, all[0]);
        Assert.Equal([1u, 40u, 0u], Enumerable.Range(0, 3).Select(i => U32(all, 4 + 4 * i)).ToArray());
    }

    [Fact]
    public void Cslg_DerivesTheCompositionBoundsFromTheSamples()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
        spec.Tracks[0].Samples.ForEach(s => s.CompositionOffset -= 1024);
        spec.Tracks[0].WriteCslg = true;
        var built = Mp4Builder.Build(spec);

        var cslg = Payload(built, Stbl0 + "/cslg");
        var samples = built.Layout.TrackSamples(0).ToArray();
        Assert.Equal(0, cslg[0]);
        Assert.Equal(Math.Max(0, -samples.Min(s => s.Cts - s.Dts)), I32(cslg, 4));
        Assert.Equal(samples.Min(s => s.Cts - s.Dts), I32(cslg, 8));
        Assert.Equal(samples.Max(s => s.Cts - s.Dts), I32(cslg, 12));
        Assert.Equal(samples.Min(s => s.Cts), I32(cslg, 16));
        Assert.Equal(samples.Max(s => s.Cts + s.Duration), I32(cslg, 20));
        Assert.Equal(4 + 5 * 4, cslg.Length);
    }

    [Fact]
    public void Sdtp_MarksSyncAndDependentSamples()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0].WriteSdtp = true;
        var sdtp = Payload(Mp4Builder.Build(spec), Stbl0 + "/sdtp");

        Assert.Equal(4 + 24, sdtp.Length);
        Assert.Equal(0x20, sdtp[4]);
        Assert.Equal(0x10, sdtp[5]);
        Assert.Equal(0x20, sdtp[4 + 12]);
    }

    [Fact]
    public void EditList_EncodesVersionZeroAndOneIncludingEmptyEditsAndRates()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0].Edits = [new Mp4EditEntry(500, -1), new Mp4EditEntry(1500, 1024, 1, 0)];
        spec.Tracks[1].Edits = [new Mp4EditEntry(1000, -1, 0, 0), new Mp4EditEntry(2000, 4096, 2, 0x4000)];
        spec.Tracks[1].ElstVersion = 1;
        var built = Mp4Builder.Build(spec);

        var v0 = Payload(built, "moov/trak[0]/edts/elst");
        Assert.Equal(0, v0[0]);
        Assert.Equal(2u, U32(v0, 4));
        Assert.Equal((500u, -1, 1, 0), (U32(v0, 8), I32(v0, 12), U16(v0, 16), U16(v0, 18)));
        Assert.Equal((1500u, 1024, 1, 0), (U32(v0, 20), I32(v0, 24), U16(v0, 28), U16(v0, 30)));
        var v1 = Payload(built, "moov/trak[1]/edts/elst");
        Assert.Equal(1, v1[0]);
        Assert.Equal(8 + 2 * 20, v1.Length);
        Assert.Equal(1000UL, BinaryPrimitives.ReadUInt64BigEndian(v1.AsSpan(8)));
        Assert.Equal(-1L, BinaryPrimitives.ReadInt64BigEndian(v1.AsSpan(16)));
        Assert.Equal((0, 0), (U16(v1, 24), U16(v1, 26)));
        Assert.Equal((2, 0x4000), (U16(v1, 44), U16(v1, 46)));
        Assert.Equal(2000u, U32(Payload(built, "moov/trak[0]/tkhd"), 20));
    }

    [Fact]
    public void Dref_SelfContainedAndExternalEntries()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[1].Dref.Clear();
        spec.Tracks[1].Dref.Add(new Mp4DrefEntry("url ", 0, "http://example.com/a.mp4"));
        spec.Tracks[1].Dref.Add(new Mp4DrefEntry("urn ", 0, "name"));
        var built = Mp4Builder.Build(spec);

        var self = built.Layout.Box("moov/trak[0]/mdia/minf/dinf/dref/url ");
        Assert.Equal(12, self.Size);
        Assert.Equal(1, built.Bytes[self.PayloadOffset + 3]);
        var external = built.Layout.Children("moov/trak[1]/mdia/minf/dinf/dref");
        Assert.Equal(["url ", "urn "], external.Select(b => b.Type).ToArray());
        Assert.Equal(12 + 24 + 1, external[0].Size);
        Assert.Equal(0, built.Bytes[external[0].End - 1]);
        Assert.Equal(0, built.Bytes[external[0].PayloadOffset + 3]);
    }

    [Fact]
    public void ChunkOffsets_SwitchToCo64WhenNeededOrRequested()
    {
        var forced = Mp4Spec.Basic();
        forced.Tracks[0].OffsetBox = Mp4ChunkOffsetMode.Co64;
        var built = Mp4Builder.Build(forced);
        var co64 = Payload(built, Stbl0 + "/co64");
        Assert.Equal(6u, U32(co64, 4));
        Assert.Equal(8 + 6 * 8, co64.Length);
        Assert.Equal((ulong)built.Layout.Sample(0, 0).Offset, BinaryPrimitives.ReadUInt64BigEndian(co64.AsSpan(8)));
        Assert.Null(built.Layout.Find(Stbl0 + "/stco"));
        Assert.NotNull(built.Layout.Find(Stbl1 + "/stco"));

        var large = Mp4Spec.Basic();
        large.Tracks[0].ChunkOffsets = [4_294_967_296UL, 5];
        var auto = Payload(Mp4Builder.Build(large), Stbl0 + "/co64");
        Assert.Equal(4_294_967_296UL, BinaryPrimitives.ReadUInt64BigEndian(auto.AsSpan(8)));
    }

    [Fact]
    public void ChunkOffsets_UseTheFinalMoovSizeWhenMoovComesFirst()
    {
        var spec = Mp4Spec.Basic();
        spec.MoovFirst = true;
        spec.Tracks[0].Edits = [new Mp4EditEntry(960, 0)];
        var built = Mp4Builder.Build(spec);

        var firstChunk = U32(Payload(built, Stbl0 + "/stco"), 8);
        Assert.True(firstChunk > built.Layout.Box("moov").End);
        Assert.Equal((uint)built.Layout.Sample(0, 0).Offset, firstChunk);
    }

    [Fact]
    public void AvcEntry_WritesAvcCFromTheParameterSets()
    {
        var built = Mp4Builder.Build(Mp4Spec.Basic());

        var avcc = Payload(built, Stbl0 + "/stsd/avc1/avcC");
        Assert.Equal([1, 0x42, 0xC0, 0x0A, 0xFF, 0xE1], avcc[..6]);
        Assert.Equal(23, U16(avcc, 6));
        Assert.Equal(Mp4Presets.Sps96x64Baseline(), avcc[8..31]);
        Assert.Equal(1, avcc[31]);
        Assert.Equal(5, U16(avcc, 32));
        Assert.Equal(Mp4Presets.Pps96x64Baseline(), avcc[34..]);
        var entry = Payload(built, Stbl0 + "/stsd/avc1");
        Assert.Equal(1, U16(entry, 6));
        Assert.Equal((96, 64), (U16(entry, 24), U16(entry, 26)));
        Assert.Equal(0x0018, U16(entry, 74));
        Assert.Equal(0xFFFF, U16(entry, 76));
    }

    [Fact]
    public void AvcEntry_HighProfileAddsTheChromaAndBitDepthExtension()
    {
        var spec = Mp4Spec.Basic();
        var high = Mp4AvcEntry.High1080p("avc3");
        high.OmitParameterSets = true;
        high.BitDepthLuma = 10;
        high.BitDepthChroma = 10;
        spec.Tracks[0].Entries[0] = high;
        var built = Mp4Builder.Build(spec);

        var avcc = Payload(built, Stbl0 + "/stsd/avc3/avcC");
        Assert.Equal([1, 0x64, 0x00, 0x28, 0xFF, 0xE0, 0x00, 0xFD, 0xFA, 0xFA, 0x00], avcc);
    }

    [Fact]
    public void AvcEntry_WritesColourAndHdrBoxesWithTheBriefValues()
    {
        var spec = Mp4Spec.Basic();
        spec.Tracks[0].Entries[0] = new Mp4AvcEntry
        {
            Pasp = (1, 1),
            Colr = Mp4Colr.Hdr10,
            Mdcv = Mp4Mdcv.Hdr10Test,
            Clli = new Mp4Clli(1000, 400),
            Btrt = new Mp4Btrt(1, 2, 3),
        };
        var built = Mp4Builder.Build(spec);

        var colr = Payload(built, Stbl0 + "/stsd/avc1/colr");
        Assert.Equal("nclx", Text(colr, 0, 4));
        Assert.Equal((9, 16, 9, 0), (U16(colr, 4), U16(colr, 6), U16(colr, 8), (int)colr[10]));
        var mdcv = Payload(built, Stbl0 + "/stsd/avc1/mdcv");
        Assert.Equal([13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450], Enumerable.Range(0, 8).Select(i => U16(mdcv, 2 * i)).ToArray());
        Assert.Equal((10_000_000u, 1u), (U32(mdcv, 16), U32(mdcv, 20)));
        var clli = Payload(built, Stbl0 + "/stsd/avc1/clli");
        Assert.Equal((1000, 400), (U16(clli, 0), U16(clli, 2)));
        var pasp = Payload(built, Stbl0 + "/stsd/avc1/pasp");
        Assert.Equal((1u, 1u), (U32(pasp, 0), U32(pasp, 4)));
        Assert.Equal(12, Payload(built, Stbl0 + "/stsd/avc1/btrt").Length);
    }

    [Fact]
    public void AacEntry_IsoFlavourWritesEsdsWithFfmpegStyleDescriptorLengths()
    {
        var built = Mp4Builder.Build(Mp4Spec.Basic());

        var entry = Payload(built, Stbl1 + "/stsd/mp4a");
        Assert.Equal((1, 16, 44100u << 16), (U16(entry, 16), U16(entry, 18), U32(entry, 24)));
        var esds = Payload(built, Stbl1 + "/stsd/mp4a/esds");
        Assert.Equal(0u, U32(esds, 0));
        Assert.Equal([0x03, 0x80, 0x80, 0x80], esds[4..8]);
        Assert.Equal(esds.Length - 9, esds[8]);
        Assert.Equal([0x04, 0x80, 0x80, 0x80], esds[12..16]);
        Assert.Equal([0x40, 0x15], esds[17..19]);
        Assert.Equal([0x05, 0x80, 0x80, 0x80, 0x02, 0x12, 0x08, 0x06, 0x80, 0x80, 0x80, 0x01, 0x02], esds[^13..]);
    }

    [Fact]
    public void AacEntry_ShortFormLengthsAndHeAacConfig()
    {
        var spec = Mp4Spec.Basic();
        var entry = (Mp4AacEntry)spec.Tracks[1].Entries[0];
        entry.LongFormLengths = false;
        entry.Asc = Mp4Presets.AscExplicitSbr(7, 1, 4);
        var built = Mp4Builder.Build(spec);

        var esds = Payload(built, Stbl1 + "/stsd/mp4a/esds");
        Assert.Equal(0x03, esds[4]);
        Assert.Equal(esds.Length - 6, esds[5]);
        Assert.Equal([0x05, 0x04, 0x2B, 0x8A, 0x08, 0x00, 0x06, 0x01, 0x02], esds[^9..]);
    }

    [Fact]
    public void AacEntry_QuickTimeVersionsCarryWaveFrmaEsdsAndTerminator()
    {
        var spec = Mp4Spec.Basic();
        spec.QuickTime = true;
        spec.Tracks[1].Entries[0] = Mp4AacEntry.QuickTime(1);
        var v1 = Mp4Builder.Build(spec);

        var v1Entry = Payload(v1, Stbl1 + "/stsd/mp4a");
        Assert.Equal((1, 0xFFFE), (U16(v1Entry, 8), U16(v1Entry, 20)));
        Assert.Equal(1024u, U32(v1Entry, 28));
        Assert.Equal(["wave", "chan"], v1.Layout.Children(Stbl1 + "/stsd/mp4a").Select(b => b.Type).ToArray());
        Assert.Equal(["frma", "mp4a", "esds", "\0\0\0\0"], v1.Layout.Children(Stbl1 + "/stsd/mp4a/wave").Select(b => b.Type).ToArray());
        Assert.Equal("mp4a", Text(Payload(v1, Stbl1 + "/stsd/mp4a/wave/frma"), 0, 4));
        Assert.Equal(8, v1.Layout.Children(Stbl1 + "/stsd/mp4a/wave")[^1].Size);

        spec.Tracks[1].Entries[0] = Mp4AacEntry.QuickTime(2);
        var v2 = Mp4Builder.Build(spec);
        var v2Entry = Payload(v2, Stbl1 + "/stsd/mp4a");
        Assert.Equal(2, U16(v2Entry, 8));
        Assert.Equal(44100.0, BitConverter.UInt64BitsToDouble(BinaryPrimitives.ReadUInt64BigEndian(v2Entry.AsSpan(32))));
        Assert.Equal(0x7F000000u, U32(v2Entry, 44));
        Assert.Equal(["wave", "chan"], v2.Layout.Children(Stbl1 + "/stsd/mp4a").Select(b => b.Type).ToArray());
    }

    [Fact]
    public void TextTimecodeAndGenericEntries_HaveTheDocumentedShape()
    {
        var spec = Mp4Spec.Basic();
        var text = new Mp4TrackSpec { Handler = "sbtl", Payload = Mp4PayloadKind.Text };
        text.Entries.Add(new Mp4Tx3gEntry());
        text.AddSamples(2, 0, 1000);
        var timecode = new Mp4TrackSpec { Handler = "tmcd", Timescale = 25 };
        timecode.Entries.Add(new Mp4TmcdEntry());
        timecode.Samples.Add(new Mp4SampleSpec { Duration = 50, Data = [0, 0, 0, 0] });
        var unknown = new Mp4TrackSpec { Handler = "meta" };
        unknown.Entries.Add(new Mp4GenericEntry("xxxx", [1, 2, 3]));
        unknown.AddSamples(1, 3, 10);
        spec.Tracks.AddRange([text, timecode, unknown]);
        var built = Mp4Builder.Build(spec);

        Assert.Equal(["ftab"], built.Layout.Children("moov/trak[2]/mdia/minf/stbl/stsd/tx3g").Select(b => b.Type).ToArray());
        var caption = built.Bytes.AsSpan((int)built.Layout.Sample(2, 0).Offset, built.Layout.Sample(2, 0).Size).ToArray();
        Assert.Equal([0, 9, .. "Caption 1"u8.ToArray()], caption);
        Assert.Equal("gmhd", built.Layout.Children("moov/trak[3]/mdia/minf")[0].Type);
        Assert.Equal(["gmin", "text", "tmcd"], built.Layout.Children("moov/trak[3]/mdia/minf/gmhd").Select(b => b.Type).ToArray());
        Assert.Equal(8 + 6 + 2 + 4 * 4 + 1 + 3, built.Layout.Box("moov/trak[3]/mdia/minf/stbl/stsd/tmcd").Size);
        Assert.Equal(8 + 8 + 3, built.Layout.Box("moov/trak[4]/mdia/minf/stbl/stsd/xxxx").Size);
        Assert.Equal("nmhd", built.Layout.Children("moov/trak[4]/mdia/minf")[0].Type);
    }

    [Fact]
    public void RawOverrides_ReplaceOrOmitBoxesByTypeOrRelativePath()
    {
        var spec = Mp4Spec.Basic();
        spec.Raw["mvhd"] = [1, 2, 3];
        spec.Tracks[0].Raw["stts"] = [0, 0, 0, 0, 0, 0, 0, 0];
        spec.Tracks[0].Raw["mdia/minf/stbl/stss"] = null;
        spec.Tracks[1].Raw["tkhd"] = null;
        spec.Tracks[1].Raw["mdia/minf/stbl/stco"] = [0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF];
        var built = Mp4Builder.Build(spec);

        Assert.Equal([1, 2, 3], Payload(built, "moov/mvhd"));
        Assert.Equal(8, Payload(built, Stbl0 + "/stts").Length);
        Assert.Null(built.Layout.Find(Stbl0 + "/stss"));
        Assert.Null(built.Layout.Find("moov/trak[1]/tkhd"));
        Assert.Equal(0xFFFFFFFFu, U32(Payload(built, Stbl1 + "/stco"), 4));
    }

    [Fact]
    public void Fragments_WriteMfhdTfhdTfdtAndTrunWithMoofRelativeOffsets()
    {
        var spec = Mp4Spec.Basic();
        spec.Fragments = new Mp4FragmentSpec { SamplesPerFragment = 10 };
        spec.Tracks[0].Entries.Add(Mp4AvcEntry.High128x96());
        for (var i = 10; i < 20; i++) spec.Tracks[0].Samples[i].EntryIndex = 2;
        var built = Mp4Builder.Build(spec);

        Assert.Equal(["ftyp", "moov", "moof", "mdat", "moof", "mdat", "moof", "mdat", "moof", "mdat"], built.Layout.TopLevel.Select(b => b.Type).ToArray());
        Assert.Equal(["mvhd", "trak", "trak", "mvex"], built.Layout.Children("moov").Select(b => b.Path.Split('/')[^1].Split('[')[0]).ToArray());
        Assert.Equal(2, built.Layout.Children("moov/mvex").Count);
        Assert.Equal(2u, U32(Payload(built, "moov/mvex/trex[1]"), 4));
        Assert.Equal(2u, U32(Payload(built, "moof[1]/mfhd"), 4));
        var tfhd = Payload(built, "moof[1]/traf[0]/tfhd");
        Assert.Equal(0x020002, (tfhd[1] << 16) | (tfhd[2] << 8) | tfhd[3]);
        Assert.Equal((1u, 2u), (U32(tfhd, 4), U32(tfhd, 8)));
        Assert.Equal(10u * 512, U32(Payload(built, "moof[1]/traf[0]/tfdt"), 4));
        var trun = Payload(built, "moof[1]/traf[0]/trun");
        Assert.Equal(10u, U32(trun, 4));
        var moof = built.Layout.Box("moof[1]");
        Assert.Equal(built.Layout.Sample(0, 10).Offset, moof.Offset + I32(trun, 8));
        Assert.Equal(0x01010000u, U32(trun, 12 + 8));
        Assert.Equal(0x02000000u, U32(trun, 12 + 2 * 12 + 8));
    }

    [Fact]
    public void CmafSegments_StartWithStypAndUseVersionOneTfdtOnRequest()
    {
        var spec = Mp4Spec.Basic();
        spec.Fragments = new Mp4FragmentSpec { SamplesPerFragment = 12, Cmaf = true, TfdtVersion1 = true, StypBrand = "cmfs" };
        var segment = Mp4Builder.BuildSegment(spec, 0);

        var styp = Payload(segment, "styp");
        Assert.Equal("cmfs", Text(styp, 0, 4));
        Assert.Equal("msdhmsix", Text(styp, 8, 8));
        var tfdt = Payload(segment, "moof/traf[0]/tfdt");
        Assert.Equal(1, tfdt[0]);
        Assert.Equal(12, tfdt.Length);
        Assert.Null(segment.Layout.Find("moov"));
    }

    [Fact]
    public void Presets_ProduceTheDocumentedAudioSpecificConfigs()
    {
        Assert.Equal([0x12, 0x08], Mp4Presets.AscAacLc(4, 1));
        Assert.Equal([0x12, 0x10], Mp4Presets.AscAacLc(4, 2));
        Assert.Equal([0x2B, 0x8A, 0x08, 0x00], Mp4Presets.AscExplicitSbr(7, 1, 4));
    }
}
