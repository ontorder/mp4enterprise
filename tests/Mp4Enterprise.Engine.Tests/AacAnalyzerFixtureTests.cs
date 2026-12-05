using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>The AAC analyzer on the real audio of the fixture files, checked against the ffprobe oracles stored beside them.</summary>
public sealed class AacAnalyzerFixtureTests
{
    public static TheoryData<string> AudioFixtures { get; } = new()
    {
        "aac_only.m4a", "avc_aac_bframes.mp4", "avc_aac_faststart.mp4", "avc_aac_quicktime.mov", "avc_fragmented.mp4"
    };

    private const string DecoderSpecificInfo = "esds.es_descriptor.decoder_config.decoder_specific_info";
    private const string DecoderConfig = "esds.es_descriptor.decoder_config";

    private readonly record struct Packet(long Pts, long Dts, long Duration, long Size, long Pos);

    private static (KitTrack Track, byte[] File) Load(string fixture)
    {
        var file = TestFiles.FixtureBytes(fixture);
        return (AacKit.LoadTracks(file).First(t => t.Info.HandlerType == "soun"), file);
    }

    private static string Stem(string fixture) => Path.GetFileNameWithoutExtension(fixture);

    private static JsonElement AudioOracle(string fixture)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TestFiles.Fixture(Stem(fixture) + ".streams.json")));
        return document.RootElement.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "audio").Clone();
    }

    private static List<Packet> AudioPackets(string fixture)
    {
        var stream = AudioOracle(fixture).GetProperty("index").GetInt32().ToString(CultureInfo.InvariantCulture);
        return File.ReadLines(TestFiles.Fixture(Stem(fixture) + ".packets.csv"))
            .Select(line => line.Split(','))
            .Where(f => f.Length >= 6 && f[0] == stream)
            .Select(f => new Packet(Number(f[1]), Number(f[2]), Number(f[3]), Number(f[4]), Number(f[5])))
            .ToList();
    }

    private static long Number(string text) => long.Parse(text, CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void HealthyFixturesHaveNoWarningsOrErrors(string fixture)
    {
        var (track, file) = Load(fixture);
        foreach (var mode in new[] { BitstreamMode.Off, BitstreamMode.Light, BitstreamMode.Full })
        {
            var run = AacKit.Analyze(track, file, mode);
            Assert.Equal(0, run.Worst);
            Assert.All(run.Findings.Items, f => Assert.Equal(AacRules.FrameDurationUnexpected.Id, f.RuleId));
            Assert.All(run.Findings.Items, f => Assert.Equal(Severity.Info, f.Severity));
        }
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void UnusualFrameDurationsAreExactlyTheOnesFfprobeSees(string fixture)
    {
        var (track, file) = Load(fixture);
        var packets = AudioPackets(fixture);
        var expected = packets.SkipLast(1).Count(p => Math.Abs(p.Duration - 1024) > 1);
        var run = AacKit.Analyze(track, file);
        Assert.Equal(expected, run.Count(AacRules.FrameDurationUnexpected));
        Assert.Equal(fixture == "avc_fragmented.mp4" ? 1 : 0, expected);
    }

    [Fact]
    public void TheFragmentedFileShowsItsLongFirstAudioFrameAsInformation()
    {
        var (track, file) = Load("avc_fragmented.mp4");
        var run = AacKit.Analyze(track, file);
        var finding = Assert.Single(run.Findings.Items);
        Assert.Equal(AacRules.FrameDurationUnexpected.Id, finding.RuleId);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(EntityKey.Sample(track.Info.Ordinal, 1), finding.Subject);
        Assert.Contains("3528", finding.Message);
        Assert.Equal(track.Info.Index.Offset(0), finding.Offset);
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void TheSampleTableOfTheKitMatchesTheFfprobePackets(string fixture)
    {
        var (track, _) = Load(fixture);
        var packets = AudioPackets(fixture);
        var index = track.Info.Index;
        Assert.Equal(packets.Count, index.Count);
        for (var i = 0; i < packets.Count; i++)
        {
            Assert.Equal(packets[i].Size, (long)index.Size(i));
            Assert.Equal(packets[i].Pos, index.Offset(i));
            if (i < packets.Count - 1) Assert.Equal(packets[i].Duration, (long)index.Duration(i));
        }
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void ConfigurationEqualsTheOracle(string fixture)
    {
        var (track, file) = Load(fixture);
        var oracle = AudioOracle(fixture);
        var run = AacKit.Analyze(track, file);
        var epoch = Assert.Single(run.Aac.Epochs);
        var config = epoch.Config!;

        Assert.Equal("aac", oracle.GetProperty("codec_name").GetString());
        Assert.Equal("LC", oracle.GetProperty("profile").GetString());
        Assert.Equal(AscStatus.Ok, config.Status);
        Assert.Equal(2, config.BaseObjectType);
        Assert.Equal("mp4a.40." + config.AudioObjectType, oracle.GetProperty("mime_codec_string").GetString());
        Assert.Equal(int.Parse(oracle.GetProperty("sample_rate").GetString()!, CultureInfo.InvariantCulture), config.OutputSamplingFrequency);
        Assert.Equal(oracle.GetProperty("channels").GetInt32(), config.OutputChannelCount);
        Assert.Equal("mono", oracle.GetProperty("channel_layout").GetString());
        Assert.Equal(oracle.GetProperty("extradata_size").GetInt32(), (int)epoch.Esds!.DecoderSpecificInfoLength);
        Assert.Equal("1/" + track.Info.TimeScale, oracle.GetProperty("time_base").GetString());

        Assert.Equal("AAC-LC", run.Fact("Profile").Split(' ')[0]);
        Assert.Equal("44.1 kHz", run.Fact("Sampling rate"));
        Assert.Equal("mono", run.Fact("Channels"));
        Assert.Equal("1024 samples", run.Fact("Frame length"));
        Assert.Equal("44100", run.Fact("Media timescale"));
        Assert.Equal("0x40", run.Fact("Object type indication"));
        Assert.Equal(AacTables.BitRateText(epoch.Esds.AvgBitrate), run.Fact("Bit rate (esds)"));
        Assert.Equal(fixture == "avc_aac_quicktime.mov" ? "wave/esds" : "esds", run.Fact("Decoder configuration"));
        Assert.Equal("12 08 56 E5 00", run.Fact("AudioSpecificConfig"));
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void MeasuredBitRateAndEncoderDelayEqualTheOracle(string fixture)
    {
        var (track, file) = Load(fixture);
        var oracle = AudioOracle(fixture);
        var run = AacKit.Analyze(track, file);

        var bitRate = int.Parse(oracle.GetProperty("bit_rate").GetString()!, CultureInfo.InvariantCulture);
        Assert.Equal(AacTables.BitRateText(bitRate), run.Fact("Bit rate (measured)"));

        var padding = oracle.GetProperty("initial_padding").GetInt32();
        var delay = run.FactOrNull("Encoder delay");
        if (padding > 0)
        {
            Assert.NotNull(delay);
            Assert.StartsWith(padding.ToString(CultureInfo.InvariantCulture) + " samples", delay.Value);
        }
        else Assert.Null(delay);
        Assert.Null(AacKit.Analyze(track, file, withEdit: false).FactOrNull("Encoder delay"));
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void EsdsBitRatesMatchTheMeasurementOnTheEncoderFiles(string fixture)
    {
        var (track, file) = Load(fixture);
        var run = AacKit.Analyze(track, file);
        var esds = run.Aac.Epochs[0].Esds!;
        Assert.Equal(0u, esds.BufferSizeDb);
        Assert.Equal(24000u, esds.MaxBitrate);
        Assert.Equal(fixture == "avc_fragmented.mp4" ? 24000u : 23793u, esds.AvgBitrate);
        Assert.False(run.Reported(AacRules.BitrateMismatch));
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void CoverageIsCompleteWhenFramesAreScanned(string fixture)
    {
        var (track, file) = Load(fixture);
        foreach (var mode in new[] { BitstreamMode.Light, BitstreamMode.Full })
        {
            var run = AacKit.Analyze(track, file, mode);
            var entry = Assert.Single(run.Coverage);
            Assert.Equal((AacAnalyzer.Stage, AacAnalyzer.Scope, CoverageState.Complete, track.Info.Ordinal), (entry.Stage, entry.Scope, entry.State, entry.Track));
            Assert.Equal(track.Info.Index.Count, run.Analysis!.SamplesAnalyzed);
            Assert.Equal(1, run.Analysis.EpochCount);
        }
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void WithPayloadScanOffOnlyTheScanIsSkipped(string fixture)
    {
        var (track, file) = Load(fixture);
        var off = AacKit.Analyze(track, file, BitstreamMode.Off);
        var entry = Assert.Single(off.Coverage);
        Assert.Equal(("payload-scan-off", CoverageState.Skipped, false), (entry.Reason, entry.State, entry.Degrades));
        Assert.Equal(0, off.Analysis!.SamplesAnalyzed);
        Assert.Equal("?", off.Analysis.KindLabel(0));
        Assert.Equal("", off.Analysis.Summary(0));
        Assert.Equal(AacKit.Analyze(track, file).Analysis!.Facts, off.Analysis.Facts);
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void EveryFrameIsExaminedAndSummarised(string fixture)
    {
        var (track, file) = Load(fixture);
        var run = AacKit.Analyze(track, file);
        var analysis = run.Analysis!;
        var index = track.Info.Index;
        for (var i = 0; i < index.Count; i++)
        {
            var head = analysis.HeadAt(i);
            Assert.Equal(SampleKind.Audio, head.Kind);
            Assert.True(head.Examined);
            Assert.Equal(0, head.Epoch);
            Assert.Equal("AAC", analysis.KindLabel(i));
            Assert.StartsWith("AAC-LC 44.1 kHz mono, ", analysis.Summary(i));
        }
        Assert.Equal("AAC-LC 44.1 kHz mono, " + Mp4Enterprise.Engine.Fields.Fmt.Size(index.Size(0)), analysis.Summary(0));
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void DescribeSampleReadsTheFirstFrameElement(string fixture)
    {
        var (track, file) = Load(fixture);
        var run = AacKit.Analyze(track, file);
        var index = track.Info.Index;
        using var source = new MemoryMediaSource(file);
        for (var i = 0; i < index.Count; i++)
        {
            var recorder = new FieldRecorder("sample");
            run.Analysis!.DescribeSample(i, source, recorder);
            var rows = recorder.Complete().Rows;

            var size = rows.Single(r => r.Path == "aac_sample.size");
            Assert.Equal(index.Size(i).ToString(CultureInfo.InvariantCulture), size.Raw);
            Assert.Equal(index.Offset(i), size.Offset);
            var element = rows.Single(r => r.Path == "aac_sample.first_element");
            Assert.Equal((file[index.Offset(i)] >> 5).ToString(CultureInfo.InvariantCulture), element.Raw);
            Assert.Equal((index.Offset(i), 0, 3), (element.Offset, element.BitStart, element.BitLength));
            Assert.Contains(element.Raw, new[] { "0", "6" });
        }
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void TheFirstFrameCarriesTheEncoderNameInAFillElement(string fixture)
    {
        var (track, file) = Load(fixture);
        var run = AacKit.Analyze(track, file);
        using var source = new MemoryMediaSource(file);
        var recorder = new FieldRecorder("sample");
        run.Analysis!.DescribeSample(0, source, recorder);
        var rows = recorder.Complete().Rows;
        Assert.Equal("6", rows.Single(r => r.Path == "aac_sample.first_element").Raw);
        Assert.Equal("14", rows.Single(r => r.Path == "aac_sample.fill_count").Raw);

        recorder = new FieldRecorder("sample");
        run.Analysis.DescribeSample(1, source, recorder);
        rows = recorder.Complete().Rows;
        Assert.Equal("0", rows.Single(r => r.Path == "aac_sample.first_element").Raw);
        Assert.Equal("0", rows.Single(r => r.Path == "aac_sample.element_instance_tag").Raw);
    }

    [Theory]
    [MemberData(nameof(AudioFixtures))]
    public void EpochRowsPointAtTheEsdsBytesOfTheFile(string fixture)
    {
        var (track, file) = Load(fixture);
        var run = AacKit.Analyze(track, file);
        var esds = run.Aac.Epochs[0].Esds!;
        var recorder = new FieldRecorder("epoch");
        run.Analysis!.DescribeEpoch(0, recorder);
        var rows = recorder.Complete().Rows;

        byte At(string path) => file[(int)rows.Single(r => r.Path == path).Offset];
        Assert.Equal(3, At("esds.es_descriptor.tag"));
        Assert.Equal(4, At(DecoderConfig + ".tag"));
        Assert.Equal(0x40, At(DecoderConfig + ".object_type_indication"));
        Assert.Equal(5, At(DecoderSpecificInfo + ".tag"));
        Assert.Equal(0x12, At(DecoderSpecificInfo + ".audio_object_type"));
        var average = rows.Single(r => r.Path == DecoderConfig + ".avg_bitrate");
        Assert.Equal(esds.AvgBitrate, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)average.Offset, 4)));
        Assert.Equal(esds.DecoderSpecificInfoOffset, rows.Single(r => r.Path == DecoderSpecificInfo + ".audio_object_type").Offset);
        Assert.All(rows.Where(r => r.Path.Length > 0 && r.Offset >= 0), r => Assert.InRange(r.Offset + r.Length, 0, file.Length));
    }

    [Fact]
    public void FlippingAnyEsdsBitNeverBreaksTheAnalysis()
    {
        var original = TestFiles.FixtureBytes("aac_only.m4a");
        var esds = AacKit.LoadTracks(original)[0].Info.Entries[0].Children.Single(c => c.Type == "esds");
        var known = AacRules.All.Select(r => r.Id).ToHashSet();
        for (var at = esds.PayloadOffset; at < esds.PayloadOffset + esds.PayloadLength; at++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var file = (byte[])original.Clone();
                file[at] ^= (byte)(1 << bit);
                var run = AacKit.Analyze(AacKit.LoadTracks(file)[0], file);

                Assert.NotEmpty(run.Coverage);
                Assert.NotNull(run.Analysis);
                Assert.All(run.Findings.Items, f =>
                {
                    Assert.Contains(f.RuleId, known);
                    Assert.False(string.IsNullOrWhiteSpace(f.Message));
                    Assert.True(f.Offset is null or >= 0);
                });
                var recorder = new FieldRecorder("epoch");
                run.Analysis!.DescribeEpoch(0, recorder);
                Assert.All(recorder.Complete().Rows, r => Assert.True(r.Offset <= file.Length));
            }
        }
    }
}
