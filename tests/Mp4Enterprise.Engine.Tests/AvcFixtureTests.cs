using System.Globalization;
using System.Text.RegularExpressions;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>The real x264 fixtures against the ffprobe oracles that sit next to them.</summary>
public sealed partial class AvcFixtureTests
{
    public static IEnumerable<object[]> Healthy() => AvcFixture.HealthyNames.Select(n => new object[] { n });

    public static IEnumerable<object[]> HealthyByMode() =>
        AvcFixture.HealthyNames.SelectMany(n => new[] { BitstreamMode.Full, BitstreamMode.Light }.Select(m => new object[] { n, m }));

    [GeneratedRegex(@"POC (-?\d+)")]
    private static partial Regex PocPattern();

    private static string Fact(AvcRun run, string group, string name) =>
        run.Analysis.Facts.FirstOrDefault(f => f.Group == group && f.Name == name)?.Value ?? "";

    private static long Poc(AvcRun run, int sample) =>
        long.Parse(PocPattern().Match(run.Analysis.Summary(sample)).Groups[1].Value, CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(HealthyByMode))]
    public void Healthy_fixtures_have_no_warnings_or_errors_and_complete_coverage(string name, BitstreamMode mode)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run(mode);

        Assert.True(run.Findings.CountAtLeast(Severity.Warning) == 0, run.Dump());
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        Assert.Equal(fixture.Packets.Count, run.Analysis.SamplesAnalyzed);
        Assert.Equal("avc", run.Analysis.Codec);
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Picture_kinds_match_ffprobe_pict_type(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run();
        var byPts = fixture.Frames.ToDictionary(f => f.Pts);
        Assert.Equal(fixture.Packets.Count, fixture.Frames.Count);

        for (var i = 0; i < fixture.Packets.Count; i++)
        {
            var frame = byPts[fixture.Packets[i].Pts];
            Assert.Equal(frame.Size, fixture.Packets[i].Size);
            var kind = run.Analysis.KindLabel(i);
            var expected = frame.PictureType switch { 'I' => new[] { "IDR", "I" }, 'P' => ["P"], 'B' => ["B"], _ => [] };
            Assert.True(expected.Contains(kind), $"{name} sample {i}: ffprobe says {frame.PictureType}, analysis says {kind}");
        }
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Key_packets_are_idr_pictures_or_recovery_point_i_pictures(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run();

        for (var i = 0; i < fixture.Packets.Count; i++)
        {
            var kind = run.Analysis.KindLabel(i);
            var recovery = kind == "I" && run.Analysis.Summary(i).Contains("recovery point", StringComparison.Ordinal);
            Assert.Equal(fixture.Packets[i].IsKey, kind == "IDR" || recovery);
        }
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Picture_order_counts_follow_presentation_order_inside_each_coded_video_sequence(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run();

        var start = 0;
        for (var i = 1; i <= fixture.Packets.Count; i++)
        {
            if (i < fixture.Packets.Count && run.Analysis.KindLabel(i) != "IDR") continue;
            var sequence = Enumerable.Range(start, i - start).ToArray();
            var byPoc = sequence.OrderBy(s => Poc(run, s)).Select(s => fixture.Packets[s].Pts).ToArray();
            var byPts = sequence.Select(s => fixture.Packets[s].Pts).Order().ToArray();
            Assert.Equal(byPts, byPoc);
            Assert.Equal(sequence.Length, sequence.Select(s => Poc(run, s)).Distinct().Count());
            start = i;
        }
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Sequence_parameter_set_agrees_with_the_ffprobe_stream(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var avcC = fixture.Track.Entries[0].Child("avcC");
        Assert.NotNull(avcC);
        var config = AvcDecoderConfig.Parse(avcC.Payload!, avcC.PayloadOffset);
        var sps = config.FirstSps;
        Assert.NotNull(sps);
        Assert.Empty(config.Issues);
        var video = fixture.Video;

        var profile = video.GetProperty("profile").GetString();
        var expectedProfile = profile switch
        {
            "Constrained Baseline" or "Baseline" => 66,
            "Main" => 77,
            "Extended" => 88,
            "High" => 100,
            "High 10" => 110,
            "High 4:2:2" => 122,
            "High 4:4:4 Predictive" => 244,
            _ => throw new InvalidOperationException("unexpected profile " + profile),
        };
        Assert.Equal(expectedProfile, sps.ProfileIdc);
        Assert.Equal(video.GetProperty("level").GetInt32(), sps.LevelIdc);
        Assert.Equal(video.GetProperty("width").GetInt32(), (int)sps.CroppedWidth);
        Assert.Equal(video.GetProperty("height").GetInt32(), (int)sps.CroppedHeight);
        Assert.Equal(video.GetProperty("coded_width").GetInt32(), (int)sps.Width);
        Assert.Equal(video.GetProperty("coded_height").GetInt32(), (int)sps.Height);

        var pixFmt = video.GetProperty("pix_fmt").GetString()!;
        Assert.StartsWith("yuv420p", pixFmt, StringComparison.Ordinal);
        Assert.Equal(1u, sps.ChromaFormatIdc);
        Assert.Equal(pixFmt.Contains("10", StringComparison.Ordinal) ? 10 : 8, sps.BitDepthLuma);
        if (video.TryGetProperty("bits_per_raw_sample", out var bits))
            Assert.Equal(sps.BitDepthLuma, int.Parse(bits.GetString()!, CultureInfo.InvariantCulture));

        Assert.True(sps.Vui?.BitstreamRestriction);
        Assert.Equal(video.GetProperty("has_b_frames").GetInt32(), (int)sps.Vui!.MaxNumReorderFrames);
        Assert.Equal("1:1", video.GetProperty("sample_aspect_ratio").GetString());
        Assert.Equal(1, sps.Vui.AspectRatioIdc);
        Assert.Equal(video.GetProperty("field_order").GetString() == "progressive", sps.FrameMbsOnly);
        Assert.Equal(int.Parse(video.GetProperty("nal_length_size").GetString()!, CultureInfo.InvariantCulture), config.LengthSize);
        Assert.Equal(25.0, sps.Vui.FramesPerSecond);
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Interlaced_flag_of_ffprobe_is_set_exactly_for_field_or_mbaff_pictures(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run();
        var byPts = fixture.Frames.ToDictionary(f => f.Pts);

        for (var i = 0; i < fixture.Packets.Count; i++)
        {
            var summary = run.Analysis.Summary(i);
            var codedInterlaced = summary.Contains("MBAFF", StringComparison.Ordinal) || summary.Contains("field", StringComparison.Ordinal);
            Assert.Equal(byPts[fixture.Packets[i].Pts].Interlaced, codedInterlaced);
        }
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Producer_is_x264_core_165(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run();

        Assert.Equal("x264 core 165", Fact(run, "producer", "producer"));
        Assert.StartsWith("r3223", Fact(run, "producer", "revision"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public void Light_mode_agrees_with_full_mode_on_what_it_can_see(string name)
    {
        using var fixture = AvcFixture.Load(name);
        var full = fixture.Run(BitstreamMode.Full);
        var light = fixture.Run(BitstreamMode.Light);

        for (var i = 0; i < fixture.Packets.Count; i++)
        {
            Assert.Equal(full.Analysis.KindLabel(i), light.Analysis.KindLabel(i));
            Assert.Equal(Poc(full, i), Poc(light, i));
        }
        Assert.Equal(Fact(full, "stream", "profile"), Fact(light, "stream", "profile"));
        Assert.Equal(Fact(full, "fingerprint", "structure"), Fact(light, "fingerprint", "structure"));
    }

    [Fact]
    public void Analysis_is_deterministic()
    {
        using var fixture = AvcFixture.Load("avc_pyramid_multislice.mp4");
        var first = fixture.Run();
        var second = fixture.Run();

        Assert.Equal(
            first.Analysis.Facts.Select(f => $"{f.Group}|{f.Name}|{f.Value}|{f.Meaning}"),
            second.Analysis.Facts.Select(f => $"{f.Group}|{f.Name}|{f.Value}|{f.Meaning}"));
        for (var i = 0; i < fixture.Packets.Count; i++)
            Assert.Equal(first.Analysis.Summary(i), second.Analysis.Summary(i));
    }

    [Fact]
    public void Baseline_fixture_uses_poc_type_2_without_reordering()
    {
        using var fixture = AvcFixture.Load("avc_baseline_poc2.mp4");
        var run = fixture.Run();

        Assert.Equal("Constrained Baseline", Fact(run, "stream", "profile"));
        Assert.Equal("2", Fact(run, "stream", "poc type"));
        Assert.Equal("CAVLC", Fact(run, "coding", "entropy coding"));
        Assert.DoesNotContain(Enumerable.Range(0, fixture.Packets.Count), i => run.Analysis.KindLabel(i) == "B");
        for (var i = 1; i < fixture.Packets.Count; i++)
            Assert.True(fixture.Packets[i].Pts > fixture.Packets[i - 1].Pts);
    }

    [Fact]
    public void Open_gop_fixture_has_recovery_point_pictures_marked_as_sync_samples()
    {
        using var fixture = AvcFixture.Load("avc_open_gop.mp4");
        var run = fixture.Run();

        var idr = Enumerable.Range(0, fixture.Packets.Count).Count(i => run.Analysis.KindLabel(i) == "IDR");
        var recovery = Enumerable.Range(0, fixture.Packets.Count).Count(i =>
            run.Analysis.KindLabel(i) == "I" && run.Analysis.Summary(i).Contains("recovery point", StringComparison.Ordinal));
        Assert.Equal(1, idr);
        Assert.True(recovery >= 1);
        Assert.Equal(idr + recovery, fixture.Packets.Count(p => p.IsKey));
        Assert.Equal(recovery.ToString(CultureInfo.InvariantCulture), Fact(run, "gop", "recovery points"));
        Assert.Equal(0, run.Findings.CountAtLeast(Severity.Info));
    }

    [Fact]
    public void Multislice_fixture_reports_three_slices_per_picture()
    {
        using var fixture = AvcFixture.Load("avc_pyramid_multislice.mp4");
        var run = fixture.Run();

        Assert.Equal("3", Fact(run, "coding", "slices per picture"));
        for (var i = 0; i < fixture.Packets.Count; i++)
            Assert.Contains("3 slices", run.Analysis.Summary(i), StringComparison.Ordinal);
    }

    [Fact]
    public void Mbaff_fixture_is_interlaced_capable_with_frame_pictures()
    {
        using var fixture = AvcFixture.Load("avc_interlaced_mbaff.mp4");
        var run = fixture.Run();

        Assert.Contains("MBAFF", Fact(run, "stream", "scan type"), StringComparison.Ordinal);
        Assert.Equal("0", Fact(run, "stream", "field pictures"));
        Assert.Equal("60", Fact(run, "stream", "mbaff pictures"));
        Assert.Equal(0, run.Findings.CountAtLeast(Severity.Info));
    }

    [Fact]
    public void Ten_bit_fixture_reports_hdr_colour_and_content_light_level()
    {
        using var fixture = AvcFixture.Load("avc_10bit_hdr10.mp4");
        var run = fixture.Run();

        Assert.Equal("10 bits", Fact(run, "stream", "bit depth"));
        Assert.Contains("SMPTE ST 2084", Fact(run, "vui", "colour description"), StringComparison.Ordinal);
        Assert.Contains("MaxCLL 1000", Fact(run, "hdr", "content light level"), StringComparison.Ordinal);
        Assert.Contains("content light level (144)", Fact(run, "container", "sei messages"), StringComparison.Ordinal);

        // The evidence says where each value applies: one colour run and one run per HDR message over the whole track (S10 task 02, case 21).
        var color = run.Analysis.Color;
        Assert.NotNull(color);
        var colour = Assert.Single(color.Colour);
        Assert.Equal((9, 16, 9), (colour.Vui.Primaries, colour.Vui.Transfer, colour.Vui.Matrix));
        Assert.Equal(10, colour.BitDepthLuma);
        Assert.Equal(1, colour.Entry);
        Assert.Equal(new SampleSpan(0, fixture.Track.Index.Count - 1, fixture.Track.Index.Count), colour.Span);
        Assert.Single(color.Mastering);
        var light = Assert.Single(color.ContentLight);
        Assert.Equal(1000, light.Value.MaxContentLightLevel);
        Assert.Equal(400, light.Value.MaxFrameAverageLightLevel);
        Assert.True(color.ScanComplete);
        Assert.False(color.RunsTruncated);
        Assert.Equal((0, 0), (color.UnresolvedSamples, color.SeiUnparsedSamples));
        Assert.Empty(color.HypothesisedEntries);
        Assert.Equal(CoverageState.Complete, Assert.Single(run.Outcome.Coverage).State);
        Assert.False(run.Has(AvcRules.SeiMalformed));
    }

    [Fact]
    public void Describing_samples_and_epochs_records_rows_for_every_fixture()
    {
        foreach (var name in AvcFixture.HealthyNames)
        {
            using var fixture = AvcFixture.Load(name);
            var run = fixture.Run();
            Assert.True(run.Analysis.EpochCount >= 1);

            var epoch = new FieldRecorder("epoch");
            run.Analysis.DescribeEpoch(0, epoch);
            Assert.Contains(epoch.Complete().Rows, r => r.Path == "avcC.sps.profile_idc");

            var recorder = new FieldRecorder("sample");
            run.Analysis.DescribeSample(0, fixture.Source, recorder);
            var rows = recorder.Complete().Rows.ToList();
            Assert.Contains(rows, r => r.Path == "nal.slice.frame_num");
            Assert.Contains(rows, r => r.Path == "nal.nal_unit_type");
        }
    }
}
