using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;
using static Mp4Enterprise.Engine.Tests.AacKit;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

public sealed class AacEsdsTests
{
    private const long Base = 5000;
    private static readonly byte[] FixtureAsc = [0x12, 0x08, 0x56, 0xE5, 0x00];

    private static byte[] FixtureEsds() => EsdsPayload(0x40, FixtureAsc, 0, 24000, 23793);

    private static (AacEsdsInfo Info, List<FieldRow> Rows) Read(byte[] payload)
    {
        var recorder = new FieldRecorder("esds");
        var info = AacEsds.Read(payload, Base, recorder);
        return (info, recorder.Complete().Rows.ToList());
    }

    [Fact]
    public void FixtureEsdsHasTheExpectedFields()
    {
        var fromFile = LoadAudio("aac_only.m4a").Info.Entries[0].Children.Single(c => c.Type == "esds");
        Assert.Equal(FixtureEsds(), fromFile.Payload);

        var (info, _) = Read(fromFile.Payload!);
        Assert.Equal(EsdsStatus.Ok, info.Status);
        Assert.Equal(0, info.Version);
        Assert.True(info.HasEsDescriptor);
        Assert.Equal(1, info.EsId);
        Assert.False(info.StreamDependence);
        Assert.False(info.UrlFlag);
        Assert.Equal(0x40, info.ObjectTypeIndication);
        Assert.Equal(5, info.StreamType);
        Assert.False(info.UpStream);
        Assert.Equal(0u, info.BufferSizeDb);
        Assert.Equal(24000u, info.MaxBitrate);
        Assert.Equal(23793u, info.AvgBitrate);
        Assert.True(info.HasDecoderSpecificInfo);
        Assert.Equal(FixtureAsc, info.DecoderSpecificInfo);
        Assert.Equal(Base + 35, info.DecoderSpecificInfoOffset);
        Assert.Equal(5, info.DecoderSpecificInfoLength);
        Assert.True(info.DecoderSpecificInfoComplete);
        Assert.True(info.HasSlConfig);
        Assert.Equal(2, info.SlPredefined);
        Assert.Equal(0, info.TrailingBytes);
        Assert.Empty(info.Problems);
        Assert.False(info.HasSevereProblem);
        Assert.True(info.IsAudioConfig);
        Assert.True(info.HasUsableConfig);
        Assert.Equal(2, info.Config!.BaseObjectType);
        Assert.Equal(44100, info.Config.SamplingFrequency);
    }

    [Fact]
    public void RowsHaveExactOffsetsAndLengths()
    {
        var (_, rows) = Read(FixtureEsds());
        FieldRow Row(string path) => rows.Single(r => r.Path == path);

        Assert.Equal(Base, Row("esds").Offset);
        Assert.True(Row("esds").IsGroup);
        Assert.Equal((Base, 1), (Row("esds.version").Offset, Row("esds.version").Length));
        var es = Row("esds.es_descriptor");
        Assert.Equal((Base + 4, 42), (es.Offset, es.Length));
        Assert.True(es.IsGroup);
        Assert.Equal((Base + 4, 1), (Row("esds.es_descriptor.tag").Offset, Row("esds.es_descriptor.tag").Length));
        var length = Row("esds.es_descriptor.length");
        Assert.Equal("37", length.Raw);
        Assert.Equal((Base + 5, 4), (length.Offset, length.Length));
        Assert.Contains("4 length bytes", length.Meaning);
        Assert.Equal("1", Row("esds.es_descriptor.es_id").Raw);
        var dc = "esds.es_descriptor.decoder_config.";
        Assert.Equal("64", Row(dc + "object_type_indication").Raw);
        Assert.Equal((Base + 17, 1), (Row(dc + "object_type_indication").Offset, Row(dc + "object_type_indication").Length));
        Assert.Equal("5", Row(dc + "stream_type").Raw);
        Assert.Equal((Base + 18, 0, 6), (Row(dc + "stream_type").Offset, Row(dc + "stream_type").BitStart, Row(dc + "stream_type").BitLength));
        Assert.Equal("24000", Row(dc + "max_bitrate").Raw);
        Assert.Equal("24 kbit/s", Row(dc + "max_bitrate").Meaning);
        Assert.Equal((Base + 26, 4), (Row(dc + "avg_bitrate").Offset, Row(dc + "avg_bitrate").Length));
        Assert.Equal("23793", Row(dc + "avg_bitrate").Raw);
        Assert.Equal("0 (not stated)", Row(dc + "buffer_size_db").Meaning);
        Assert.Equal("2", Row(dc + "decoder_specific_info.audio_object_type").Raw);
        Assert.Equal((Base + 35, 1), (Row(dc + "decoder_specific_info.audio_object_type").Offset, Row(dc + "decoder_specific_info.audio_object_type").Length));
        Assert.Equal("2", Row("esds.es_descriptor.sl_config.predefined").Raw);
        Assert.Equal(Base + 45, Row("esds.es_descriptor.sl_config.predefined").Offset);
        Assert.All(rows, r => Assert.InRange(r.Offset + r.Length, Base, Base + 46));
    }

    [Fact]
    public void OneByteLengthsAreAccepted()
    {
        var (info, rows) = Read(EsdsPayload(0x40, FixtureAsc, 0, 24000, 23793, padded: false));
        Assert.Empty(info.Problems);
        Assert.Equal(23793u, info.AvgBitrate);
        Assert.Equal(FixtureAsc, info.DecoderSpecificInfo);
        Assert.Null(rows.Single(r => r.Path == "esds.es_descriptor.length").Meaning);
    }

    [Fact]
    public void TwoByteLengthsAreAccepted()
    {
        var config = new byte[200];
        config[0] = 0x12;
        config[1] = 0x08;
        var (info, _) = Read(EsdsPayload(0x40, config, padded: false));
        Assert.Empty(info.Problems);
        Assert.Equal(200, info.DecoderSpecificInfoLength);
        Assert.Equal(200, info.DecoderSpecificInfo.Length);
        Assert.True(info.DecoderSpecificInfoComplete);
    }

    [Fact]
    public void ALargeDecoderSpecificInfoIsCopiedOnlyUpToTheCap()
    {
        var config = new byte[5000];
        config[0] = 0x12;
        config[1] = 0x08;
        var (info, _) = Read(EsdsPayload(0x40, config));
        Assert.Equal(5000, info.DecoderSpecificInfoLength);
        Assert.Equal(AacEsds.MaxConfigCopy, info.DecoderSpecificInfo.Length);
        Assert.True(info.DecoderSpecificInfoComplete);
        Assert.Equal(2, info.Config!.BaseObjectType);
    }

    [Fact]
    public void TrailingBytesAreIgnoredButCounted()
    {
        var payload = Cat(FixtureEsds(), Bytes(0xDE, 0xAD, 0xBE));
        var (info, rows) = Read(payload);
        Assert.Equal(EsdsStatus.Ok, info.Status);
        Assert.Equal(3, info.TrailingBytes);
        Assert.False(info.HasSevereProblem);
        Assert.Equal((Base + 46, 3), (rows.Single(r => r.Path == "esds.trailing_bytes").Offset, rows.Single(r => r.Path == "esds.trailing_bytes").Length));
        Assert.Equal(44100, info.Config!.SamplingFrequency);
    }

    [Fact]
    public void AMissingDecoderSpecificInfoIsNotACorruption()
    {
        var (info, _) = Read(EsdsPayload(0x40, asc: null));
        Assert.Equal(EsdsStatus.Ok, info.Status);
        Assert.True(info.HasDecoderConfig);
        Assert.False(info.HasDecoderSpecificInfo);
        Assert.False(info.HasUsableConfig);
        Assert.Null(info.Config);
        Assert.False(info.HasSevereProblem);
        Assert.Equal(0x40, info.ObjectTypeIndication);
    }

    [Fact]
    public void AnEsdsThatStartsWithTheDecoderConfigIsToleratedAsAProblem()
    {
        var decoderConfig = Descriptor(4, Cat(Bytes(0x40, 0x15, 0, 0, 0), Be32(24000, 23793), Descriptor(5, FixtureAsc)));
        var (info, _) = Read(Cat(FullBox(), decoderConfig));
        Assert.False(info.HasSevereProblem);
        var problem = Assert.Single(info.Problems);
        Assert.Contains("0x04", problem.Message);
        Assert.False(problem.Severe);
        Assert.Equal(Base + 4, problem.Offset);
        Assert.Equal(FixtureAsc, info.DecoderSpecificInfo);
        Assert.Equal(23793u, info.AvgBitrate);
    }

    [Fact]
    public void AnUnknownFirstDescriptorIsSevere()
    {
        var (info, _) = Read(Cat(FullBox(), Descriptor(0x10, [1, 2, 3])));
        Assert.True(info.HasSevereProblem);
        Assert.Contains("0x10", Assert.Single(info.Problems).Message);
        Assert.False(info.HasDecoderConfig);
    }

    [Fact]
    public void ALengthOfMoreThanFourBytesIsSevere()
    {
        var (info, _) = Read(Cat(FullBox(), Bytes(3, 0x80, 0x80, 0x80, 0x80, 0x25, 0, 1, 0)));
        Assert.True(info.HasSevereProblem);
        Assert.Contains("more than four bytes", Assert.Single(info.Problems).Message);
    }

    [Fact]
    public void AnEsdsWithoutDescriptorsIsSevere()
    {
        var (empty, _) = Read(FullBox());
        Assert.True(empty.HasSevereProblem);
        var (cut, _) = Read(Cat(FullBox(), Bytes(3)));
        Assert.True(cut.HasSevereProblem);
    }

    [Fact]
    public void ADescriptorThatOutrunsTheBoxStillYieldsTheConfigThatIsThere()
    {
        var (info, _) = Read(FixtureEsds()[..38]);
        Assert.Equal(EsdsStatus.Ok, info.Status);
        Assert.False(info.DecoderSpecificInfoComplete);
        Assert.Equal(5, info.DecoderSpecificInfoLength);
        Assert.Equal(3, info.DecoderSpecificInfo.Length);
        Assert.True(info.HasUsableConfig);
        Assert.Contains(info.Problems, p => p.Message.Contains("only"));
        Assert.All(info.Problems, p => Assert.False(p.Severe));
    }

    [Fact]
    public void ADecoderConfigThatIsCutBeforeItsFixedFieldsIsSevere()
    {
        var (info, _) = Read(FixtureEsds()[..24]);
        Assert.True(info.HasSevereProblem);
        Assert.Contains(info.Problems, p => p.Message.Contains("cut short"));
        Assert.False(info.HasUsableConfig);
    }

    [Fact]
    public void NonAudioObjectTypesKeepTheirBytesWithoutParsingAConfig()
    {
        var (info, rows) = Read(EsdsPayload(0x6B, FixtureAsc));
        Assert.False(info.IsAudioConfig);
        Assert.Null(info.Config);
        Assert.True(info.HasUsableConfig);
        Assert.Contains("not an audio configuration", rows.Single(r => r.Path.EndsWith("decoder_specific_info.data")).Meaning);
    }

    [Theory]
    [InlineData(0x66)]
    [InlineData(0x67)]
    [InlineData(0x68)]
    public void Mpeg2AacObjectTypesParseTheConfigToo(int indication)
    {
        var (info, _) = Read(EsdsPayload(indication, FixtureAsc));
        Assert.True(info.IsAudioConfig);
        Assert.Equal(2, info.Config!.BaseObjectType);
    }

    [Fact]
    public void AHugeDeclaredLengthDoesNotAllocateOrOverrun()
    {
        var payload = Cat(FullBox(), Bytes(3, 0xFF, 0xFF, 0xFF, 0x7F, 0, 1, 0, 4, 0xFF, 0xFF, 0xFF, 0x7F, 0x40, 0x15, 0, 0, 0, 0, 0, 0x5D, 0xC0, 0, 0, 0x5C, 0xF1, 5, 0xFF, 0xFF, 0xFF, 0x7F, 0x12, 0x08));
        var (info, rows) = Read(payload);
        Assert.Equal(268_435_455, info.DecoderSpecificInfoLength);
        Assert.Equal(2, info.DecoderSpecificInfo.Length);
        Assert.False(info.DecoderSpecificInfoComplete);
        Assert.All(rows, r => Assert.InRange(r.Offset + r.Length, Base, Base + payload.Length));
    }

    [Fact]
    public void DescriberEntryPointReportsOnlyTooShortAndVersion()
    {
        var ok = Run(ctx => Assert.NotNull(AacEsds.Parse(FixtureEsds(), ctx)));
        Assert.Empty(ok.Findings.Items);
        Assert.Equal("esds.es_descriptor.decoder_config.avg_bitrate", ok.Rows.Single(r => r.Path.EndsWith("avg_bitrate")).Path);

        var tooShort = Run(ctx => Assert.Null(AacEsds.Parse(Bytes(0, 0, 0), ctx)));
        Assert.True(tooShort.Reported(BoxRules.PayloadTooShort));

        var version = Run(ctx => Assert.Null(AacEsds.Parse(Cat(FullBox(1), FixtureEsds()[4..]), ctx)));
        Assert.True(version.Reported(BoxRules.VersionUnsupported));

        var broken = Run(ctx => Assert.NotNull(AacEsds.Parse(Cat(FullBox(), Descriptor(0x10, [1])), ctx)));
        Assert.Empty(broken.Findings.Items);
    }

    [Fact]
    public void EveryPrefixAndEveryBitFlipIsHandled()
    {
        var valid = FixtureEsds();
        for (var length = 0; length <= valid.Length; length++) CheckConsistent(valid[..length]);
        for (var i = 0; i < valid.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var variant = (byte[])valid.Clone();
                variant[i] ^= (byte)(1 << bit);
                CheckConsistent(variant);
            }
            var saturated = (byte[])valid.Clone();
            saturated[i] = 0xFF;
            CheckConsistent(saturated);
        }
        CheckConsistent(new byte[valid.Length]);
    }

    [Fact]
    public void RandomBytesNeverThrow()
    {
        var random = new Random(11);
        var tags = new byte[] { 3, 4, 5, 6, 0, 0x10 };
        for (var n = 0; n < 4000; n++)
        {
            var data = new byte[random.Next(0, 160)];
            random.NextBytes(data);
            if (data.Length > 6 && n % 2 == 0)
            {
                data[0] = data[1] = data[2] = data[3] = 0;
                data[4] = tags[random.Next(tags.Length)];
                if (n % 4 == 0) { data[5] = 0x80; data[6] = 0x80; }
            }
            CheckConsistent(data);
        }
    }

    private static void CheckConsistent(byte[] payload)
    {
        var (info, rows) = Read(payload);
        var quiet = AacEsds.Read(payload, Base, null);
        Assert.Equal(info.Status, quiet.Status);
        Assert.Equal(info.HasSevereProblem, quiet.HasSevereProblem);
        Assert.Equal(info.Problems.Count, quiet.Problems.Count);
        Assert.Equal(info.HasSevereProblem, info.Problems.Any(p => p.Severe));
        Assert.True(info.Problems.Count <= 8);
        Assert.True(info.DecoderSpecificInfo.Length <= AacEsds.MaxConfigCopy);
        Assert.All(info.Problems, p => Assert.InRange(p.Offset, Base, Base + payload.Length));
        foreach (var row in rows.Where(r => r.Offset >= 0))
        {
            Assert.InRange(row.Offset, Base, Base + payload.Length);
            Assert.InRange(row.Offset + row.Length, Base, Base + payload.Length);
        }
        if (info.HasDecoderSpecificInfo && info.DecoderSpecificInfoComplete)
            Assert.InRange(info.DecoderSpecificInfoOffset + info.DecoderSpecificInfoLength, Base, Base + payload.Length);
    }

    // ----- locating the esds inside a sample entry -----

    [Fact]
    public void LocatorFindsADirectEsds()
    {
        var entry = Entry(FixtureEsds(), offset: 700);
        var found = AacConfigLocator.Find(entry)!;
        Assert.Equal(AacConfigLocator.DirectLocation, found.Location);
        Assert.Equal(entry.Children[0].PayloadOffset, found.PayloadOffset);
        Assert.True(found.Complete);
        Assert.Equal(44100, found.Info.Config!.SamplingFrequency);
    }

    [Fact]
    public void LocatorFindsTheEsdsInsideTheQuickTimeWaveAtom()
    {
        var entry = Entry(FixtureEsds(), inWave: true, offset: 700);
        var found = AacConfigLocator.Find(entry)!;
        Assert.Equal(AacConfigLocator.WaveLocation, found.Location);
        // frma (12 bytes) + pseudo mp4a (12 bytes) + the esds box header (8 bytes)
        Assert.Equal(entry.Children[0].PayloadOffset + 32, found.PayloadOffset);
        Assert.Equal(FixtureEsds(), found.Payload);
        Assert.Equal(23793u, found.Info.AvgBitrate);
        Assert.Equal(found.PayloadOffset + 35, found.Info.DecoderSpecificInfoOffset);
    }

    [Fact]
    public void LocatorPrefersTheEsdsThatCarriesAConfig()
    {
        var bare = Child("esds", EsdsPayload(0x40, asc: null), 800);
        var wave = Entry(FixtureEsds(), inWave: true, offset: 700).Children[0];
        var entry = Entry(null, offset: 700) with { Children = [bare, wave] };
        Assert.Equal(AacConfigLocator.WaveLocation, AacConfigLocator.Find(entry)!.Location);

        var onlyBare = Entry(null, offset: 700) with { Children = [bare] };
        var found = AacConfigLocator.Find(onlyBare)!;
        Assert.Equal(AacConfigLocator.DirectLocation, found.Location);
        Assert.False(found.Info.HasUsableConfig);
    }

    [Fact]
    public void LocatorReturnsNullWithoutAnEsds()
    {
        Assert.Null(AacConfigLocator.Find(Entry(null)));
        var other = Entry(null) with { Children = [Child("chan", [0, 0, 0, 0], 100), Child("wave", Box("frma", Ascii("mp4a")), 200)] };
        Assert.Null(AacConfigLocator.Find(other));
    }

    [Fact]
    public void LocatorReadsAMissingPayloadFromTheSource()
    {
        var esds = FixtureEsds();
        var file = new byte[300];
        esds.CopyTo(file, 120);
        var entry = Entry(null) with { Children = [new ChildBoxInfo("esds", 112, 120, esds.Length, null)] };
        using var source = new MemoryMediaSource(file);
        var found = AacConfigLocator.Find(entry, source)!;
        Assert.Equal(esds, found.Payload);
        Assert.True(found.Info.HasUsableConfig);

        var without = AacConfigLocator.Find(entry)!;
        Assert.Empty(without.Payload);
        Assert.False(without.Complete);
    }

    [Fact]
    public void LocatorNeverReadsMoreThanItsCaps()
    {
        var entry = Entry(null) with { Children = [new ChildBoxInfo("esds", 8, 16, 4_000_000_000L, null), new ChildBoxInfo("wave", 8, 16, long.MaxValue, null)] };
        using var source = new ZeroSource(1L << 33);
        var found = AacConfigLocator.Find(entry, source)!;
        Assert.True(found.Payload.Length <= 16 * 1024);
        Assert.False(found.Complete);
    }
}
