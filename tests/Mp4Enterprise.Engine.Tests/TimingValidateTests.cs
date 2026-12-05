using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using static Mp4Enterprise.Engine.Tests.Mp4Bytes;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Sample durations, composition offsets, edit lists and the duration fields of mvhd, tkhd and mdhd, on hand-made movies with one defect each.</summary>
public sealed class TimingValidateTests
{
    private static Analyzed Run(params TrackSpec[] tracks) => TestPipeline.Run(MovieSpec.Of(tracks).Build());

    private static string[] Only(bool reported, string rule) => reported ? [rule] : [];

    private static long PayloadStart(Analyzed analyzed) => analyzed.Tree.Nodes.First(n => n.Type == "mdat").PayloadOffset;

    private static TrackSpec TextTrack() => TrackSpec.Video() with { Handler = "text", Entry = "tx3g" };

    // ---- sample durations -----------------------------------------------------------------------------------------

    [Fact]
    public void A_zero_duration_in_the_middle_of_a_track_is_reported_at_that_sample()
    {
        var analyzed = Run(TrackSpec.Video().Timed((4, 100), (1, 0), (5, 100)));

        ValidateAssert.Rules(analyzed, "time.zero-delta");
        var finding = ValidateAssert.One(analyzed, "time.zero-delta");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(EntityKey.Sample(1, 5), finding.Subject);
        Assert.Equal(PayloadStart(analyzed) + 400, finding.Offset);
        Assert.StartsWith("Sample 5 ", finding.Message);
    }

    [Fact]
    public void A_zero_duration_on_the_last_sample_is_a_common_muxer_habit_and_not_reported()
    {
        ValidateAssert.Rules(Run(TrackSpec.Video().Timed((9, 100), (1, 0))));
    }

    [Fact]
    public void A_constant_composition_offset_does_not_turn_a_zero_duration_into_a_second_finding()
    {
        var analyzed = Run(TrackSpec.Video().Timed((4, 100), (1, 0), (5, 100)).Table(Ctts(0, (10, 50))));

        ValidateAssert.Rules(analyzed, "time.zero-delta");
    }

    [Fact]
    public void A_duration_of_2_to_the_31_ticks_is_reported_once_for_the_table_as_a_corrupt_entry()
    {
        var analyzed = Run(TrackSpec.Video().Timed((1, 0x80000000u), (9, 100)));

        ValidateAssert.Rules(analyzed, "time.huge-delta");
        var finding = ValidateAssert.One(analyzed, "time.huge-delta");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal("2147483648", ValidateAssert.Evidence(finding, "max-delta"));
        Assert.Equal(EntityKey.Box(analyzed.Movie.Tracks[0].Tables.Stts!.BoxIndex), finding.Subject);
    }

    [Fact]
    public void Long_durations_and_zero_durations_are_normal_in_a_text_track()
    {
        // A subtitle may stay on screen for hours and many muxers leave empty cues with no duration.
        ValidateAssert.Rules(Run(TextTrack().Timed((1, 0x80000000u), (4, 100), (1, 0), (4, 100))));
    }

    // ---- composition offsets --------------------------------------------------------------------------------------

    [Fact]
    public void Version_0_composition_offsets_above_2_to_the_31_are_read_as_negative_and_the_table_is_reported_once()
    {
        var analyzed = Run(TrackSpec.Video().Table(Ctts(0, (1, 0xFFFFFF9Cu), (9, 0))));

        ValidateAssert.Rules(analyzed, "time.ctts-v0-signed");
        var finding = ValidateAssert.One(analyzed, "time.ctts-v0-signed");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal("1", ValidateAssert.Evidence(finding, "wrapped-samples"));
        Assert.Equal("-100", ValidateAssert.Evidence(finding, "smallest-offset"));
    }

    [Fact]
    public void Negative_composition_offsets_in_version_1_are_informational()
    {
        var analyzed = Run(TrackSpec.Video().Table(Ctts(1, (1, unchecked((uint)-100)), (9, 0))));

        ValidateAssert.Rules(analyzed, "time.negative-composition-offset");
        var finding = ValidateAssert.One(analyzed, "time.negative-composition-offset");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal("1", ValidateAssert.Evidence(finding, "negative-samples"));
        Assert.Equal("-100", ValidateAssert.Evidence(finding, "smallest-offset"));
    }

    [Fact]
    public void A_composition_offset_of_more_than_ten_seconds_is_reported_for_each_sample_that_has_it()
    {
        var analyzed = Run(TrackSpec.Video().Table(Ctts(0, (2, 20_000), (8, 0))));

        ValidateAssert.Rules(analyzed, "time.ctts-large");
        var hits = Assert.Single(analyzed.Validation.Findings.Hits, h => h.Rule.Id == "time.ctts-large");
        Assert.Equal(2, hits.Total);
        Assert.Equal(1, hits.FirstSample);
        Assert.Equal(2, hits.LastSample);
    }

    [Fact]
    public void Two_samples_decoded_apart_and_presented_together_name_the_earlier_one()
    {
        // Sample 1 is pushed to 100, where sample 2 already is.
        var analyzed = Run(TrackSpec.Video().Table(Ctts(0, (1, 100), (9, 0))));

        ValidateAssert.Rules(analyzed, "time.duplicate-pts");
        var finding = ValidateAssert.One(analyzed, "time.duplicate-pts");
        Assert.Equal(EntityKey.Sample(1, 2), finding.Subject);
        Assert.Contains("the same time as sample 1", finding.Message);
    }

    // ---- edit lists -----------------------------------------------------------------------------------------------

    private static TrackSpec WithEdits(byte version, params Edit[] edits) => TrackSpec.Video() with { Edits = Edts(version, edits) };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_negative_media_time_other_than_minus_one_points_at_the_field(int version)
    {
        var data = MovieSpec.Of(WithEdits((byte)version, new Edit(1000, -5))).Build();
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "time.edit-media-time-negative");
        var finding = ValidateAssert.One(analyzed, "time.edit-media-time-negative");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal("elst.entries.media_time", finding.FieldPath);
        var at = (int)finding.Offset!.Value;
        Assert.Equal(-5L, version == 1 ? BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at)) : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at)));
    }

    [Theory]
    [InlineData(0, 999, 0, false)]
    [InlineData(0, 1000, 0, true)]
    [InlineData(1, 1000, 0, true)]
    [InlineData(0, 1000, 200, false)]
    [InlineData(0, 1199, 200, false)]
    [InlineData(0, 1200, 200, true)]
    public void An_edit_that_starts_at_or_after_the_composition_end_of_the_track_presents_nothing(int version, long mediaTime, uint offset, bool reported)
    {
        // With every sample pushed back by 200 ticks the composition end is 1200, not 1000.
        var track = WithEdits((byte)version, new Edit(1000, mediaTime));
        if (offset > 0) track = track.Table(Ctts(0, (10, offset)));
        var analyzed = Run(track);

        ValidateAssert.Rules(analyzed, Only(reported, "time.edit-media-beyond-end"));
        if (reported) Assert.Equal("elst.entries.media_time", ValidateAssert.One(analyzed, "time.edit-media-beyond-end").FieldPath);
    }

    [Theory]
    [InlineData(2, 0, "rate of 2 ")]
    [InlineData(0, 0, "media rate of 0")]
    [InlineData(1, 16384, "rate of 1.25 ")]
    public void An_edit_that_is_not_played_at_normal_speed_is_informational(short rate, short fraction, string text)
    {
        var analyzed = Run(WithEdits(0, new Edit(1000, 0, rate, fraction)));

        ValidateAssert.Rules(analyzed, "time.edit-nonunit-rate");
        var finding = ValidateAssert.One(analyzed, "time.edit-nonunit-rate");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal("elst.entries.media_rate", finding.FieldPath);
        Assert.Contains(text, finding.Message);
    }

    [Fact]
    public void An_empty_edit_has_no_media_to_compare_with_the_end_of_the_track()
    {
        ValidateAssert.Rules(Run(TrackSpec.Video() with { Edits = Edts(0, new Edit(500, -1), new Edit(1000, 0)), TkhdDuration = 1500 }));
    }

    // ---- duration fields ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1100UL, false)]
    [InlineData(1101UL, true)]
    public void The_media_duration_may_differ_from_the_sample_durations_by_one_average_sample(ulong mdhd, bool reported)
    {
        var analyzed = Run(TrackSpec.Video() with { MdhdDuration = mdhd });

        ValidateAssert.Rules(analyzed, Only(reported, "time.duration-mdhd-vs-stts"));
        if (!reported) return;
        var finding = ValidateAssert.One(analyzed, "time.duration-mdhd-vs-stts");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal("mdhd.duration", finding.FieldPath);
        Assert.Equal("1101", ValidateAssert.Evidence(finding, "mdhd-duration"));
        Assert.Equal("1000", ValidateAssert.Evidence(finding, "stts-duration"));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(0xFFFFFFFFUL)]
    public void An_unknown_media_duration_is_informational_because_players_use_the_samples(ulong mdhd)
    {
        var analyzed = Run(TrackSpec.Video() with { MdhdDuration = mdhd });

        ValidateAssert.Rules(analyzed, "time.duration-mdhd-vs-stts");
        Assert.Equal(Severity.Info, ValidateAssert.One(analyzed, "time.duration-mdhd-vs-stts").Severity);
    }

    [Theory]
    [InlineData(1101UL, false)]
    [InlineData(1102UL, true)]
    public void Without_edits_the_track_duration_may_differ_from_the_samples_by_one_average_sample(ulong tkhd, bool reported)
    {
        var analyzed = Run(TrackSpec.Video() with { TkhdDuration = tkhd });

        ValidateAssert.Rules(analyzed, Only(reported, "time.duration-tkhd-vs-edits"));
        if (reported) Assert.Equal("tkhd.duration", ValidateAssert.One(analyzed, "time.duration-tkhd-vs-edits").FieldPath);
    }

    [Theory]
    [InlineData(902UL, false)]
    [InlineData(903UL, true)]
    public void With_edits_the_track_duration_has_to_match_their_sum_within_two_ticks(ulong tkhd, bool reported)
    {
        var analyzed = Run(TrackSpec.Video() with { Edits = Edts(0, new Edit(900, 0)), TkhdDuration = tkhd });

        ValidateAssert.Rules(analyzed, Only(reported, "time.duration-tkhd-vs-edits"));
    }

    [Theory]
    [InlineData(1000UL, Severity.Info)]
    [InlineData(1001UL, Severity.Warning)]
    [InlineData(800UL, Severity.Info)]
    [InlineData(799UL, Severity.Warning)]
    public void A_track_duration_off_by_a_tenth_of_a_second_or_less_is_only_informational(ulong tkhd, Severity expected)
    {
        var analyzed = Run(TrackSpec.Video() with { Edits = Edts(0, new Edit(900, 0)), TkhdDuration = tkhd });

        Assert.Equal(expected, ValidateAssert.One(analyzed, "time.duration-tkhd-vs-edits").Severity);
    }

    [Fact]
    public void An_unknown_track_duration_is_informational()
    {
        var spec = new MovieSpec { Tracks = [TrackSpec.Video() with { TkhdDuration = 0 }], MvhdDuration = 1000 };
        var analyzed = TestPipeline.Run(spec.Build());

        ValidateAssert.Rules(analyzed, "time.duration-tkhd-vs-edits");
        Assert.Equal(Severity.Info, ValidateAssert.One(analyzed, "time.duration-tkhd-vs-edits").Severity);
    }

    [Theory]
    [InlineData(1002UL, false)]
    [InlineData(1003UL, true)]
    [InlineData(0UL, true)]
    public void The_movie_duration_has_to_match_the_longest_track_within_two_ticks(ulong mvhd, bool reported)
    {
        var analyzed = TestPipeline.Run(new MovieSpec { MvhdDuration = mvhd }.Build());

        ValidateAssert.Rules(analyzed, Only(reported, "time.duration-mvhd-vs-tracks"));
        if (reported) Assert.Equal(Severity.Info, ValidateAssert.One(analyzed, "time.duration-mvhd-vs-tracks").Severity);
    }

    [Fact]
    public void An_unknown_64_bit_movie_duration_points_at_the_wide_field()
    {
        var data = new MovieSpec { MvhdVersion = 1, MvhdDuration = ulong.MaxValue }.Build();
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "time.duration-mvhd-vs-tracks");
        var finding = ValidateAssert.One(analyzed, "time.duration-mvhd-vs-tracks");
        Assert.Contains("all ones", finding.Message);
        Assert.Equal(ulong.MaxValue, BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)finding.Offset!.Value)));
    }

    [Fact]
    public void A_64_bit_duration_cut_to_32_bits_is_reported_with_the_likely_cause()
    {
        // The samples last 2^32 + 700 ticks; a version 0 header can only keep the low 32 bits, 700.
        var track = TrackSpec.Video().Timed((1, 0x7FFFFFFFu), (1, 0x7FFFFFFFu), (1, 2), (7, 100));
        var analyzed = Run(track);

        ValidateAssert.Rules(analyzed, "time.duration-mdhd-vs-stts", "time.duration-tkhd-vs-edits");
        Assert.Contains("multiple of 2^32", ValidateAssert.One(analyzed, "time.duration-mdhd-vs-stts").Message);
        Assert.Contains("multiple of 2^32", ValidateAssert.One(analyzed, "time.duration-tkhd-vs-edits").Message);
    }

    [Fact]
    public void The_same_long_durations_in_64_bit_headers_are_fine()
    {
        var track = TrackSpec.Video().Timed((1, 0x7FFFFFFFu), (1, 0x7FFFFFFFu), (1, 2), (7, 100));
        var spec = new MovieSpec { Tracks = [track with { HeaderVersion = 1 }], MvhdVersion = 1 };

        ValidateAssert.Rules(TestPipeline.Run(spec.Build()));
    }

    // ---- audio against video --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(50UL, false, Severity.Info)]
    [InlineData(150UL, true, Severity.Info)]
    [InlineData(999UL, true, Severity.Info)]
    [InlineData(1000UL, true, Severity.Warning)]
    public void Audio_and_video_that_start_apart_once_edits_are_applied_are_reported_by_how_far(ulong lead, bool reported, Severity severity)
    {
        var video = TrackSpec.Video() with { Edits = Edts(0, new Edit(lead, -1), new Edit(1000, 0)), TkhdDuration = 1000 + lead };
        var analyzed = Run(video, TrackSpec.Audio(1));

        ValidateAssert.Rules(analyzed, Only(reported, "time.av-start-offset"));
        if (!reported) return;
        var finding = ValidateAssert.One(analyzed, "time.av-start-offset");
        Assert.Equal(severity, finding.Severity);
        Assert.Equal(EntityKey.File, finding.Subject);
        Assert.Contains("before the first video frame", finding.Message);
    }

    [Fact]
    public void A_disabled_track_does_not_take_part_in_the_start_comparison()
    {
        var video = TrackSpec.Video() with { Edits = Edts(0, new Edit(1500, -1), new Edit(1000, 0)), TkhdDuration = 2500, TkhdFlags = 2 };
        var analyzed = Run(video, TrackSpec.Audio(1));

        Assert.DoesNotContain("time.av-start-offset", analyzed.ValidationRules);
    }

    // ---- fragmented movies, missing fields ------------------------------------------------------------------------

    [Fact]
    public void The_duration_fields_of_a_fragmented_movie_legitimately_hold_zero_and_are_not_compared()
    {
        var unset = TrackSpec.Video() with { MdhdDuration = 0, TkhdDuration = 0 };
        var fragmented = TestPipeline.Run(new MovieSpec { Tracks = [unset], MvhdDuration = 0, Fragmented = true }.Build());
        var progressive = TestPipeline.Run(new MovieSpec { Tracks = [unset], MvhdDuration = 0 }.Build());

        ValidateAssert.Rules(fragmented);
        ValidateAssert.Coverage(fragmented, "timing", 0, CoverageState.Skipped, "fragmented");
        ValidateAssert.Rules(progressive, "time.duration-mdhd-vs-stts", "time.duration-tkhd-vs-edits");
    }

    [Fact]
    public void Without_a_movie_header_the_track_durations_have_no_movie_time_to_be_converted_to()
    {
        var data = Renamed(MovieSpec.Of(TrackSpec.Video()).Build(), "mvhd", "free");

        ValidateAssert.Rules(TestPipeline.Run(data), "movie.no-mvhd");
    }

    [Fact]
    public void A_zero_media_timescale_leaves_no_duration_to_compare()
    {
        ValidateAssert.Rules(Run(TrackSpec.Video() with { TimeScale = 0 }), "movie.zero-media-timescale");
    }

    [Fact]
    public void A_different_media_timescale_is_converted_before_the_track_duration_is_compared()
    {
        // 90 kHz media in a 1 kHz movie: ten samples of 9000 ticks last 1 s, which is 1000 movie ticks.
        var track = TrackSpec.Video().Timed((10, 9000)) with { TimeScale = 90_000, TkhdDuration = 1000 };

        ValidateAssert.Rules(Run(track));
    }
}
