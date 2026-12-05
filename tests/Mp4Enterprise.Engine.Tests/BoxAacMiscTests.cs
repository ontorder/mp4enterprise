using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

public sealed class BoxAacMiscTests
{
    [Fact]
    public void PaspRecordsSpacingAndFlagsZero()
    {
        PaspInfo? info = null;
        var result = Run(ctx => info = PaspBox.Parse(Be32(4, 3), ctx));
        Assert.Equal((4u, 3u), (info!.HSpacing, info.VSpacing));
        Assert.Empty(result.Findings.Items);
        Assert.Equal((Offset + 4, 4), (result.Row("pasp.vSpacing").Offset, result.Row("pasp.vSpacing").Length));
        Assert.Equal("1.333333:1", result.Raw("pasp.ratio"));

        result = Run(ctx => PaspBox.Parse(Be32(1, 1), ctx));
        Assert.Contains("square", result.Raw("pasp.ratio"));

        result = Run(ctx => PaspBox.Parse(Be32(0, 1), ctx));
        Assert.Equal(Severity.Warning, result.Finding(BoxDescriberRules.PaspInvalid).Severity);
        result = Run(ctx => PaspBox.Parse(Be32(1, 0), ctx));
        Assert.Equal("pasp.vSpacing", result.Finding(BoxDescriberRules.PaspInvalid).FieldPath);
    }

    [Fact]
    public void ClapChecksDenominatorsAndApertureAgainstTheEntry()
    {
        ClapInfo? info = null;
        var valid = Be32(1920, 1, 1080, 1, 0, 1, 0, 1);
        var result = Run(ctx => info = ClapBox.Parse(valid, ctx, 1920, 1088));
        Assert.Equal((1920.0, 1080.0), (info!.Width, info.Height));
        Assert.Empty(result.Findings.Items);
        Assert.Contains("1920 x 1080", result.Raw("clap.aperture"));

        result = Run(ctx => ClapBox.Parse(valid, ctx, 1280, 720));
        Assert.Equal(2, result.Findings.Items.Count(f => f.RuleId == BoxDescriberRules.ClapInvalid.Id));

        result = Run(ctx => ClapBox.Parse(Be32(1920, 0, 1080, 1, 0, 1, 0, 1), ctx));
        Assert.Contains("denominator", result.Finding(BoxDescriberRules.ClapInvalid).Message);
        Assert.Equal(Offset + 4, result.Finding(BoxDescriberRules.ClapInvalid).Offset);

        // an aperture of 1919.5 pixels expressed as 3839/2 is legal
        result = Run(ctx => ClapBox.Parse(Be32(3839, 2, 1080, 1, -1, 2, 0, 1), ctx, 1920, 1080));
        Assert.Empty(result.Findings.Items);
        Assert.Equal("-1", result.Raw("clap.horizOffN"));
    }

    [Fact]
    public void BtrtShowsRatesAndNeverComplains()
    {
        BtrtInfo? info = null;
        var result = Run(ctx => info = BtrtBox.Parse(Be32(0, 24000, 23793), ctx));
        Assert.Equal((0u, 24000u, 23793u), (info!.BufferSizeDb, info.MaxBitrate, info.AvgBitrate));
        Assert.Contains("not stated", result.Row("btrt.bufferSizeDB").Meaning);
        Assert.Equal("23.793 kbit/s", result.Row("btrt.avgBitrate").Meaning);
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void MediaHeadersAreDecoded()
    {
        SmhdInfo? smhd = null;
        var result = Run(ctx => smhd = SmhdBox.Parse(Cat(FullBox(), Be16(-256, 0)), ctx));
        Assert.Equal(-1.0, smhd!.Balance);
        Assert.Contains("left", result.Row("smhd.balance").Meaning);

        VmhdInfo? vmhd = null;
        result = Run(ctx => vmhd = VmhdBox.Parse(Cat(FullBox(0, 1), Be16(0x40, 1, 2, 3)), ctx));
        Assert.Equal((0x40, 1, 2, 3), (vmhd!.GraphicsMode, vmhd.OpColorRed, vmhd.OpColorGreen, vmhd.OpColorBlue));
        Assert.Equal("3", result.Raw("vmhd.opcolor.blue"));
        Assert.Equal(Offset + 8, result.Row("vmhd.opcolor.green").Offset);

        NmhdInfo? nmhd = null;
        Run(ctx => nmhd = NmhdBox.Parse(FullBox(), ctx));
        Assert.NotNull(nmhd);

        HmhdInfo? hmhd = null;
        result = Run(ctx => hmhd = HmhdBox.Parse(Cat(FullBox(), Be16(1500, 1000), Be32(64000, 32000, 0)), ctx));
        Assert.Equal((1500, 1000, 64000u, 32000u), (hmhd!.MaxPduSize, hmhd.AvgPduSize, hmhd.MaxBitrate, hmhd.AvgBitrate));
        Assert.Equal("64 kbit/s", result.Row("hmhd.maxbitrate").Meaning);
    }

    [Fact]
    public void UnknownVersionsAreALimitationNotAnError()
    {
        foreach (var payload in new[] { Cat(FullBox(9), Be16(0, 0)), Cat(FullBox(9), new byte[8]) })
        {
            SmhdInfo? info = null;
            var result = Run(ctx => info = SmhdBox.Parse(payload, ctx));
            Assert.Null(info);
            Assert.Equal(Severity.Info, result.Finding(BoxRules.VersionUnsupported).Severity);
            Assert.Equal("9", result.Raw("smhd.version"));
            Assert.Equal(0, result.Worst);
        }
    }

    [Fact]
    public void DrefCountsEntriesAndFlagsExternalOnes()
    {
        var self = Box("url ", FullBox(0, 1));
        var external = Box("url ", FullBox(0, 0), Ascii("http://example.com/a.mp4\0"));
        DrefInfo? info = null;
        var result = Run(ctx => info = DrefBox.Parse(Cat(FullBox(), Be32(2), self, external), ctx));
        Assert.Equal((2u, 2, 1), (info!.EntryCount, info.EntriesFound, info.ExternalCount));
        Assert.Equal(["yes", "no"], result.Rows.Where(r => r.Path == "dref.entry.self_contained").Select(r => r.Raw));
        Assert.Equal(Offset + 8, result.Rows.First(r => r.Path == "dref.entry").Offset);

        DataEntryInfo? entry = null;
        result = Run(ctx => entry = DataEntryBox.ParseUrl(external[8..], ctx));
        Assert.False(entry!.SelfContained);
        Assert.Equal("http://example.com/a.mp4", entry.Location);
        Assert.Equal(Severity.Warning, result.Finding(BoxDescriberRules.DrefExternal).Severity);

        result = Run(ctx => DataEntryBox.ParseUrl(self[8..], ctx));
        Assert.Empty(result.Findings.Items);

        result = Run(ctx => entry = DataEntryBox.ParseUrn(Cat(FullBox(), Ascii("urn:example\0http://example.com/\0")), ctx));
        Assert.Equal(("urn:example", "http://example.com/"), (entry!.Name, entry.Location));
        Assert.True(result.Reported(BoxDescriberRules.DrefExternal));
    }

    [Fact]
    public void ExternalReferenceTextIsCappedAgainstHostileLengths()
    {
        var payload = Cat(FullBox(), new byte[200_000].Select(_ => (byte)'a').ToArray());
        DataEntryInfo? entry = null;
        var result = Run(ctx => entry = DataEntryBox.ParseUrl(payload, ctx));
        Assert.True(entry!.Location.Length <= 512);
        Assert.True(result.Row("url.location").Raw.Length <= 600);
    }

    [Fact]
    public void PaddingBoxesRecordTheirLengthAndRarelyWarn()
    {
        PaddingInfo? info = null;
        var result = Run(ctx => info = PaddingBox.Parse(new byte[40], ctx, Fcc.Free, null, true));
        Assert.Equal((40L, true), (info!.PayloadLength, info.AllZero));
        Assert.Equal("40 B", result.Raw("free.padding_length"));
        Assert.Empty(result.Findings.Items);

        result = Run(ctx => info = PaddingBox.Parse(new byte[16], ctx, Fcc.Skip, 4L << 20, true));
        Assert.Equal(4L << 20, info!.PayloadLength);
        Assert.Equal(Severity.Info, result.Finding(BoxDescriberRules.FreeLarge).Severity);

        result = Run(ctx => PaddingBox.Parse(new byte[16], ctx, Fcc.Free, 4L << 20, false));
        Assert.Empty(result.Findings.Items);

        result = Run(ctx => PaddingBox.Parse([], ctx, Fcc.Wide));
        Assert.Contains("empty", result.Row("wide.padding_length").Meaning);
    }

    [Fact]
    public void MdatDescribesItsHeaderFromTheHintsWithoutTouchingThePayload()
    {
        MdatInfo? info = null;
        var result = Run(ctx => info = MdatBox.Parse([], ctx, new BoxHints { HeaderSize = 16, DeclaredSize = 5_000_000_000, PayloadLength = 4_999_999_984 }), 1016);
        Assert.True(info!.UsesLargeSize);
        Assert.Equal("1", result.Raw("mdat.size"));
        Assert.Equal("5000000000", result.Raw("mdat.largesize"));
        Assert.Equal((1000, 4), (result.Row("mdat.size").Offset, result.Row("mdat.size").Length));
        Assert.Equal((1008, 8), (result.Row("mdat.largesize").Offset, result.Row("mdat.largesize").Length));

        result = Run(ctx => info = MdatBox.Parse([], ctx, new BoxHints { HeaderSize = 8, DeclaredSize = 0, PayloadLength = 100 }), 1008);
        Assert.True(info!.ExtendsToEndOfFile);
        Assert.Contains("end of the file", result.Row("mdat.size").Meaning);

        result = Run(ctx => info = MdatBox.Parse([], ctx));
        Assert.Equal(0, info!.HeaderSize);
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void MovieExtendsBoxesAreDecoded()
    {
        MehdInfo? mehd = null;
        var result = Run(ctx => mehd = MehdBox.Parse(Cat(FullBox(1), Be64(90_000)), ctx, 1000));
        Assert.Equal(90_000UL, mehd!.FragmentDuration);
        Assert.Contains("90 s", result.Raw("mehd.duration"));

        TrexInfo? trex = null;
        result = Run(ctx => trex = TrexBox.Parse(Cat(FullBox(), Be32(2, 1, 1024, 0, 0x02000000)), ctx));
        Assert.Equal((2u, 1u, 1024u, 0u, 0x02000000u), (trex!.TrackId, trex.DefaultSampleDescriptionIndex, trex.DefaultSampleDuration, trex.DefaultSampleSize, trex.DefaultSampleFlags));
        Assert.Equal("0x02000000", result.Raw("trex.default_sample_flags"));
        Assert.Contains("depends on no other sample", result.Row("trex.default_sample_flags").Meaning);
        Assert.Equal(Offset + 20, result.Row("trex.default_sample_flags").Offset);
    }

    [Fact]
    public void TrexCoverageReportsEachMissingTrackOnce()
    {
        var sink = new Mp4Enterprise.Engine.Assessment.FindingSink();
        var ctx = new BoxContext(Offset, EntityKey.File, sink, null);
        Assert.Equal(0, MvexBox.CheckTrexCoverage([1, 2], new HashSet<uint> { 1, 2 }, ctx));
        Assert.Empty(sink.Freeze().Items);

        sink = new Mp4Enterprise.Engine.Assessment.FindingSink();
        ctx = new BoxContext(Offset, EntityKey.File, sink, null);
        Assert.Equal(2, MvexBox.CheckTrexCoverage([1, 2, 3], new HashSet<uint> { 1 }, ctx));
        var finding = Assert.Single(sink.Freeze().Items);
        Assert.Equal(BoxDescriberRules.TrexMissing.Id, finding.RuleId);
        Assert.Contains("2, 3", finding.Message);
    }

    [Fact]
    public void TrackReferencesCheckTheIdsAgainstTheMovie()
    {
        var hints = new BoxHints { TrackIds = new HashSet<uint> { 1, 2 } };
        TrefInfo? info = null;
        var result = Run(ctx => info = TrefBox.Parse(Be32(2), ctx, Fcc.Of("chap"), hints));
        Assert.Equal(new uint[] { 2 }, info!.TrackIds);
        Assert.Empty(result.Findings.Items);
        Assert.Equal("chap", result.Raw("tref.reference_type"));

        result = Run(ctx => info = TrefBox.Parse(Be32(2, 7, 9), ctx, Fcc.Of("tmcd"), hints));
        Assert.Equal(2, info!.UnknownTrackCount);
        Assert.Single(result.Findings.Items);
        Assert.Contains("7", result.Finding(BoxDescriberRules.TrefBadTrack).Message);

        result = Run(ctx => TrefBox.Parse(Be32(0), ctx, Fcc.Of("cdsc"), hints));
        Assert.Contains("track id 0", result.Finding(BoxDescriberRules.TrefBadTrack).Message);

        result = Run(ctx => TrefBox.Parse(Be32(5), ctx, Fcc.Of("hint")));
        Assert.Empty(result.Findings.Items);

        result = Run(ctx => TrefBox.Parse(Cat(Be32(1), Bytes(1, 2)), ctx, Fcc.Of("hint")));
        Assert.Equal(1, result.Document.Rows.Count(r => r.Path == "tref.track_ID"));
    }

    [Fact]
    public void SampleGroupBoxesAreDecoded()
    {
        SgpdInfo? sgpd = null;
        var rollV1 = Cat(FullBox(1), Ascii("roll"), Be32(2, 2), Be16(-1, -2));
        var result = Run(ctx => sgpd = SgpdBox.Parse(rollV1, ctx));
        Assert.Equal((2u, false), (sgpd!.EntryCount, sgpd.Truncated));
        Assert.Equal(["-1", "-2"], result.Rows.Where(r => r.Path == "sgpd.entry.roll_distance").Select(r => r.Raw));
        Assert.Empty(result.Findings.Items);
        Assert.Equal(1, result.Document.Sections.Count(s => s.Title == "Entries"));

        var rapV0 = Cat(FullBox(), Ascii("rap "), Be32(1), Bytes(0x85));
        result = Run(ctx => sgpd = SgpdBox.Parse(rapV0, ctx));
        Assert.Equal("5", result.Raw("sgpd.entry.num_leading_samples"));

        var unknown = Cat(FullBox(1), Ascii("zzzz"), Be32(0, 1), Be32(3), Bytes(1, 2, 3));
        result = Run(ctx => sgpd = SgpdBox.Parse(unknown, ctx));
        Assert.Equal(Severity.Info, result.Finding(BoxDescriberRules.SgpdUnknownType).Severity);
        Assert.Equal(0, result.Worst);

        var unknownV0 = Cat(FullBox(), Ascii("zzzz"), Be32(2), Bytes(1, 2, 3, 4, 5));
        result = Run(ctx => sgpd = SgpdBox.Parse(unknownV0, ctx));
        Assert.False(result.Complaint);
        Assert.Equal(0, result.Worst);

        var seig = Cat(FullBox(1), Ascii("seig"), Be32(20, 1), Bytes(0, 0x19, 1, 8), new byte[16]);
        result = Run(ctx => sgpd = SgpdBox.Parse(seig, ctx));
        Assert.Equal("1", result.Raw("sgpd.entry.crypt_byte_block"));
        Assert.Equal("9", result.Raw("sgpd.entry.skip_byte_block"));
        Assert.Empty(result.Findings.Items);

        SbgpInfo? sbgp = null;
        var runs = Cat(FullBox(), Ascii("roll"), Be32(2), Be32(100, 1, 5, 0));
        result = Run(ctx => sbgp = SbgpBox.Parse(runs, ctx, new BoxHints { SampleCount = 105 }));
        Assert.Equal(105, sbgp!.TotalSamples);
        Assert.Empty(result.Findings.Items);
        Assert.Equal("0", result.Rows.Last(r => r.Path == "sbgp.entry.group_description_index").Raw);

        result = Run(ctx => SbgpBox.Parse(runs, ctx, new BoxHints { SampleCount = 50 }));
        Assert.Equal(Severity.Warning, result.Finding(BoxDescriberRules.SbgpCountMismatch).Severity);
        result = Run(ctx => SbgpBox.Parse(runs, ctx, new BoxHints { SampleCount = 500 }));
        Assert.Empty(result.Findings.Items);
        result = Run(ctx => SbgpBox.Parse(Cat(FullBox(1), Ascii("seig"), Be32(7, 0)), ctx));
        Assert.Equal("7", result.Raw("sbgp.grouping_type_parameter"));
    }

    [Fact]
    public void LongTablesAreWindowedAndNoted()
    {
        var entries = Enumerable.Range(0, 1000).SelectMany(i => Be32(i + 1)).ToArray();
        var stps = Cat(FullBox(), Be32(1000), entries);
        var result = Run(ctx => StpsBox.Parse(stps, ctx));
        Assert.Equal(200, result.Rows.Count(r => r.Path == "stps.sample_number"));
        var section = result.Document.Sections.Single(s => s.TotalRows >= 0);
        Assert.Equal((1000L, 0L), (section.TotalRows, section.FirstRow));
        Assert.Contains(result.Rows, r => r.Name.Contains("800 more entries"));

        result = Run(ctx => StpsBox.Parse(stps, ctx, new BoxHints { FirstEntry = 900, MaxEntries = 50 }));
        Assert.Equal("901", result.Rows.First(r => r.Path == "stps.sample_number").Raw);
        Assert.Equal(Offset + 8 + 900 * 4, result.Rows.First(r => r.Path == "stps.sample_number").Offset);
        Assert.Equal(50, result.Rows.Count(r => r.Path == "stps.sample_number"));
    }

    [Fact]
    public void SampleTableLeavesAreDecoded()
    {
        SdtpInfo? sdtp = null;
        var result = Run(ctx => sdtp = SdtpBox.Parse(Cat(FullBox(), Bytes(0x20, 0x10, 0x08, 0x24)), ctx));
        Assert.Equal((4, 2, 1, 1), (sdtp!.SampleCount, sdtp.IndependentSamples, sdtp.DependentSamples, sdtp.DisposableSamples));
        var third = result.Rows.Where(r => r.Path == "sdtp.entry.sample_is_depended_on").ElementAt(2);
        Assert.Equal(("2", Offset + 6, 4, 2), (third.Raw, third.Offset, third.BitStart, third.BitLength));
        Assert.Contains("disposable", third.Meaning);

        PadbInfo? padb = null;
        result = Run(ctx => padb = PadbBox.Parse(Cat(FullBox(), Be32(3), Bytes(0x12, 0x30)), ctx));
        Assert.Equal((3u, 3), (padb!.SampleCount, padb.PaddedSamples));
        Assert.Equal(["1", "2", "3"], result.Rows.Where(r => r.Path == "padb.padding_bits").Select(r => r.Raw));

        CslgInfo? cslg = null;
        Run(ctx => cslg = CslgBox.Parse(Cat(FullBox(), Be32(1024, -1024, 2048, 0, 105_000)), ctx));
        Assert.Equal((1024, -1024, 2048, 0, 105_000), (cslg!.CompositionToDecodeShift, cslg.LeastDecodeToDisplayDelta, cslg.GreatestDecodeToDisplayDelta, cslg.CompositionStartTime, cslg.CompositionEndTime));
        Run(ctx => cslg = CslgBox.Parse(Cat(FullBox(1), Be64(1, -2, 3, -4, 1L << 40)), ctx));
        Assert.Equal((1, -2, 3, -4, 1L << 40), (cslg!.CompositionToDecodeShift, cslg.LeastDecodeToDisplayDelta, cslg.GreatestDecodeToDisplayDelta, cslg.CompositionStartTime, cslg.CompositionEndTime));
    }

    [Fact]
    public void DolbyVisionRecordFollowsTheFfmpegLayout()
    {
        var record = new byte[24];
        record[0] = 1;
        record[1] = 0;
        record[2] = 0x10;
        record[3] = 0x4D;
        record[4] = 0x10;
        DolbyVisionInfo? info = null;
        var result = Run(ctx => info = DolbyVisionBox.Parse(record, ctx, "dvvC"));
        Assert.Equal((8, 9, true, false, true, 1, 0), (info!.Profile, info.Level, info.RpuPresent, info.ElPresent, info.BlPresent, info.BlSignalCompatibilityId, info.MetadataCompression));
        Assert.Equal("8", result.Raw("dvvC.dv_profile"));
        Assert.Contains("HDR10", result.Row("dvvC.dv_bl_signal_compatibility_id").Meaning);
        Assert.Equal((Offset + 2, 0, 7), (result.Row("dvvC.dv_profile").Offset, result.Row("dvvC.dv_profile").BitStart, result.Row("dvvC.dv_profile").BitLength));
    }

    [Fact]
    public void ProtectionBoxesAreDecoded()
    {
        FrmaInfo? frma = null;
        Run(ctx => frma = FrmaBox.Parse(Ascii("mp4a"), ctx));
        Assert.Equal(Fcc.Of("mp4a"), frma!.DataFormat);

        SchmInfo? schm = null;
        var result = Run(ctx => schm = SchmBox.Parse(Cat(FullBox(0, 1), Ascii("cbcs"), Be32(0x00010000), Ascii("urn:x\0")), ctx));
        Assert.Equal(("urn:x", 0x10000u), (schm!.SchemeUri, schm.SchemeVersion));
        Assert.Contains("pattern", result.Row("schm.scheme_type").Meaning);
        Assert.Equal("1.0", result.Row("schm.scheme_version").Meaning);
    }

    [Fact]
    public void FragmentBoxesAreDecoded()
    {
        TfhdInfo? tfhd = null;
        var result = Run(ctx => tfhd = TfhdBox.Parse(Cat(FullBox(0, 0x020038), Be32(1, 512, 1487, 0x01010000)), ctx));
        Assert.Equal((1u, 512u, 1487u, 0x01010000u), (tfhd!.TrackId, tfhd.DefaultSampleDuration!.Value, tfhd.DefaultSampleSize!.Value, tfhd.DefaultSampleFlags!.Value));
        Assert.True(tfhd.DefaultBaseIsMoof);
        Assert.Equal("0x020038", result.Raw("tfhd.flags"));
        Assert.Contains("default base is moof", result.Row("tfhd.flags").Meaning);
        Assert.Equal("0x01010000", result.Raw("tfhd.default_sample_flags"));

        TfdtInfo? tfdt = null;
        Run(ctx => tfdt = TfdtBox.Parse(Cat(FullBox(1), Be64(1L << 33)), ctx));
        Assert.Equal(1UL << 33, tfdt!.BaseMediaDecodeTime);

        TrunInfo? trun = null;
        result = Run(ctx => trun = TrunBox.Parse(Cat(FullBox(0, 0x305), Be32(2, 716, 0x02000000, 512, 1487, 512, 100)), ctx));
        Assert.Equal((2u, 716, 1587L, 1024L), (trun!.SampleCount, trun.DataOffset, trun.TotalSampleSize, trun.TotalDuration));
        Assert.False(trun.Truncated);
        Assert.Equal(2, result.Rows.Count(r => r.Path == "trun.sample"));
        Assert.Equal(["512", "512"], result.Rows.Where(r => r.Path == "trun.sample.sample_duration").Select(r => r.Raw));

        result = Run(ctx => trun = TrunBox.Parse(Cat(FullBox(0, 0x305), Be32(5, 716, 0x02000000, 512, 1487)), ctx));
        Assert.True(trun!.Truncated);
        Assert.True(result.Reported(BoxRules.PayloadTooShort));

        SidxInfo? sidx = null;
        var refs = Cat(Be32(0x80000000L | 1000, 90_000, 0x90000000L), Be32(2000, 45_000, 0));
        result = Run(ctx => sidx = SidxBox.Parse(Cat(FullBox(), Be32(1, 90_000, 0, 0), Be16(0, 2), refs), ctx));
        Assert.Equal((2u, 3000L, 135_000L), (sidx!.ReferenceCount, sidx.TotalReferencedSize, sidx.TotalSubsegmentDuration));
        Assert.Equal(["1", "0"], result.Rows.Where(r => r.Path == "sidx.reference.reference_type").Select(r => r.Raw));
        Assert.Equal("1000", result.Rows.First(r => r.Path == "sidx.reference.referenced_size").Raw);

        PsshInfo? pssh = null;
        var widevine = new byte[] { 0xed, 0xef, 0x8b, 0xa9, 0x79, 0xd6, 0x4a, 0xce, 0xa3, 0xc8, 0x27, 0xdc, 0xd5, 0x1d, 0x21, 0xed };
        result = Run(ctx => pssh = PsshBox.Parse(Cat(FullBox(1), widevine, Be32(1), new byte[16], Be32(3), Bytes(1, 2, 3)), ctx));
        Assert.Equal((1, 3u), (pssh!.KeyIdCount, pssh.DataSize));
        Assert.Equal("Widevine", result.Row("pssh.system_id").Meaning);
    }

    [Fact]
    public void EveryLeafParserSurvivesHostileBytes()
    {
        var widevine = new byte[16];
        var checks = new (string Name, byte[] Valid, Func<byte[], BoxContext, bool> Parse)[]
        {
            ("pasp", Be32(4, 3), (p, c) => PaspBox.Parse(p, c) is not null),
            ("clap", Be32(1920, 1, 1080, 1, 0, 1, 0, 1), (p, c) => ClapBox.Parse(p, c, 1280, 720) is not null),
            ("btrt", Be32(0, 24000, 23793), (p, c) => BtrtBox.Parse(p, c) is not null),
            ("smhd", Cat(FullBox(), Be16(0, 0)), (p, c) => SmhdBox.Parse(p, c) is not null),
            ("vmhd", Cat(FullBox(0, 1), Be16(0, 0, 0, 0)), (p, c) => VmhdBox.Parse(p, c) is not null),
            ("nmhd", FullBox(), (p, c) => NmhdBox.Parse(p, c) is not null),
            ("hmhd", Cat(FullBox(), Be16(1, 2), Be32(3, 4, 0)), (p, c) => HmhdBox.Parse(p, c) is not null),
            ("dref", Cat(FullBox(), Be32(2), Box("url ", FullBox(0, 1)), Box("url ", FullBox(), Ascii("x\0"))), (p, c) => DrefBox.Parse(p, c) is not null),
            ("url", Cat(FullBox(), Ascii("http://x\0")), (p, c) => DataEntryBox.ParseUrl(p, c) is not null),
            ("urn", Cat(FullBox(), Ascii("urn:a\0http://x\0")), (p, c) => DataEntryBox.ParseUrn(p, c) is not null),
            ("mehd", Cat(FullBox(1), Be64(5)), (p, c) => MehdBox.Parse(p, c, 1000) is not null),
            ("trex", Cat(FullBox(), Be32(1, 1, 0, 0, 0)), (p, c) => TrexBox.Parse(p, c) is not null),
            ("tfhd", Cat(FullBox(0, 0x03003B), Be64(1), Be32(2, 3, 4, 5, 6)[..0]), (p, c) => TfhdBox.Parse(p, c) is not null),
            ("tfdt", Cat(FullBox(1), Be64(5)), (p, c) => TfdtBox.Parse(p, c) is not null),
            ("trun", Cat(FullBox(1), Be32(2), Be32(1000, 5), Be32(1000, 6)), (p, c) => TrunBox.Parse(p, c) is not null),
            ("sidx", Cat(FullBox(1), Be32(1, 1000), Be64(0, 0), Be16(0, 1), Be32(5, 6, 7)), (p, c) => SidxBox.Parse(p, c) is not null),
            ("pssh", Cat(FullBox(1), widevine, Be32(1), widevine, Be32(2), Bytes(1, 2)), (p, c) => PsshBox.Parse(p, c) is not null),
            ("tref", Be32(1, 2, 3), (p, c) => TrefBox.Parse(p, c, Fcc.Of("chap"), new BoxHints { TrackIds = new HashSet<uint> { 1 } }) is not null),
            ("sgpd1", Cat(FullBox(1), Ascii("roll"), Be32(2, 2), Be16(-1, -2)), (p, c) => SgpdBox.Parse(p, c) is not null),
            ("sgpd2", Cat(FullBox(2), Ascii("seig"), Be32(0, 1, 1), Be32(20), Bytes(0, 0x11, 1, 0), new byte[16], Bytes(4, 1, 2, 3, 4)), (p, c) => SgpdBox.Parse(p, c) is not null),
            ("sbgp", Cat(FullBox(1), Ascii("roll"), Be32(0, 1), Be32(5, 1)), (p, c) => SbgpBox.Parse(p, c, new BoxHints { SampleCount = 3 }) is not null),
            ("sdtp", Cat(FullBox(), Bytes(0x20, 0x10)), (p, c) => SdtpBox.Parse(p, c) is not null),
            ("stps", Cat(FullBox(), Be32(2), Be32(1, 5)), (p, c) => StpsBox.Parse(p, c) is not null),
            ("padb", Cat(FullBox(), Be32(3), Bytes(0x12, 0x30)), (p, c) => PadbBox.Parse(p, c) is not null),
            ("cslg0", Cat(FullBox(), Be32(1, 2, 3, 4, 5)), (p, c) => CslgBox.Parse(p, c) is not null),
            ("cslg1", Cat(FullBox(1), Be64(1, 2, 3, 4, 5)), (p, c) => CslgBox.Parse(p, c) is not null),
            ("dvcC", new byte[24].Select((_, i) => (byte)(i == 0 ? 1 : i == 3 ? 0x4D : 0)).ToArray(), (p, c) => DolbyVisionBox.Parse(p, c) is not null),
            ("frma", Ascii("mp4a"), (p, c) => FrmaBox.Parse(p, c) is not null),
            ("schm", Cat(FullBox(0, 1), Ascii("cenc"), Be32(0x10000), Ascii("u\0")), (p, c) => SchmBox.Parse(p, c) is not null),
        };
        foreach (var (name, valid, parse) in checks)
        {
            try
            {
                Robust(valid, parse);
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
            {
                throw new InvalidOperationException($"{name} threw on hostile bytes: {ex}");
            }
            catch (Xunit.Sdk.XunitException ex)
            {
                throw new InvalidOperationException($"{name}: {ex.Message}");
            }
        }
    }
}
