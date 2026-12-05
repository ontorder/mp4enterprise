using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>What the file layout and movie structure validators say about hand-made movies that have one thing wrong each.</summary>
public sealed class StructureValidateTests
{
    private static Analyzed Run(MovieSpec spec) => TestPipeline.Run(spec.Build());

    private static uint U32At(byte[] data, Finding finding) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(checked((int)finding.Offset!.Value), 4));

    [Fact]
    public void The_baseline_movie_is_clean_and_every_check_ran_to_completion()
    {
        var analyzed = Run(new MovieSpec());

        Assert.Empty(analyzed.Everything);
        Assert.Equal(["box-fields/0", "chunk-layout/0", "layout/0", "movie-structure/0", "sample-positions/1", "timing/0", "timing/1"],
            analyzed.Validation.Coverage.Select(c => $"{c.Scope}/{c.Track}").Order(StringComparer.Ordinal));
        Assert.All(analyzed.Validation.Coverage, c => Assert.Equal(CoverageState.Complete, c.State));
    }

    [Fact]
    public void The_baseline_movie_with_video_and_audio_is_clean()
    {
        var analyzed = Run(MovieSpec.Of(TrackSpec.Video(0), TrackSpec.Audio(1)));

        Assert.Empty(analyzed.Everything);
        Assert.All(analyzed.Validation.Coverage, c => Assert.Equal(CoverageState.Complete, c.State));
    }

    [Fact]
    public void A_file_without_a_movie_box_is_an_error_that_counts_the_media_data_and_marks_the_dependent_checks_skipped()
    {
        var analyzed = TestPipeline.Run(TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", new byte[2000])));

        ValidateAssert.Rules(analyzed, "layout.no-moov");
        var finding = ValidateAssert.One(analyzed, "layout.no-moov");
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(EntityKey.File, finding.Subject);
        Assert.Equal("1", ValidateAssert.Evidence(finding, "mdat-boxes"));
        Assert.Equal("2000", ValidateAssert.Evidence(finding, "mdat-bytes"));
        ValidateAssert.Coverage(analyzed, "layout", 0, CoverageState.Complete);
        ValidateAssert.Coverage(analyzed, "movie-structure", 0, CoverageState.Skipped, "no-moov");
        ValidateAssert.Coverage(analyzed, "samples", 0, CoverageState.Skipped, "no-moov");
    }

    [Fact]
    public void A_media_segment_with_fragments_but_no_movie_box_is_only_informational()
    {
        var moof = TestFiles.Box("moof", Mp4Bytes.Full("mfhd", 0, Mp4Bytes.U32(1)));
        var analyzed = TestPipeline.Run(TestFiles.Join(TestFiles.Ftyp(), moof, TestFiles.Box("mdat", new byte[500])));

        ValidateAssert.Rules(analyzed, "layout.no-moov");
        Assert.Equal(Severity.Info, ValidateAssert.One(analyzed, "layout.no-moov").Severity);
    }

    [Fact]
    public void A_second_movie_box_is_reported_at_that_box()
    {
        var data = TestFiles.Join(new MovieSpec().Build(), TestFiles.Box("moov", Mp4Bytes.Full("mvhd", 0, new byte[96])));
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "layout.multiple-moov");
        var finding = ValidateAssert.One(analyzed, "layout.multiple-moov");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(analyzed.Tree.TopLevel().Last(), (int)finding.Subject.A);
        Assert.Equal(analyzed.Tree[(int)finding.Subject.A].Offset, finding.Offset);
    }

    [Fact]
    public void A_missing_ftyp_is_informational_on_the_file()
    {
        var analyzed = Run(new MovieSpec { Ftyp = false });

        ValidateAssert.Rules(analyzed, "layout.no-ftyp");
        var finding = ValidateAssert.One(analyzed, "layout.no-ftyp");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(EntityKey.File, finding.Subject);
    }

    [Fact]
    public void An_ftyp_behind_another_box_is_reported_at_the_ftyp()
    {
        var analyzed = Run(new MovieSpec { Prefix = TestFiles.Box("free", new byte[8]) });

        ValidateAssert.Rules(analyzed, "layout.ftyp-not-first");
        var finding = ValidateAssert.One(analyzed, "layout.ftyp-not-first");
        Assert.Equal(analyzed.Movie.Ftyp!.BoxIndex, (int)finding.Subject.A);
        Assert.Contains("free", finding.Message);
    }

    [Fact]
    public void A_movie_box_after_the_media_data_is_informational_and_not_a_fault_of_a_fragmented_file()
    {
        var late = Run(new MovieSpec { MoovFirst = false });
        ValidateAssert.Rules(late, "layout.moov-after-mdat");
        Assert.Equal(Severity.Info, ValidateAssert.One(late, "layout.moov-after-mdat").Severity);

        // A fragmented file puts moov first by design, so its position is not judged.
        ValidateAssert.Rules(Run(new MovieSpec { MoovFirst = false, Fragmented = true }));
    }

    [Fact]
    public void A_movie_without_an_mvhd_is_an_error_without_follow_up_findings()
    {
        var analyzed = TestPipeline.Run(Mp4Bytes.Renamed(new MovieSpec().Build(), "mvhd", "skip"));

        ValidateAssert.Rules(analyzed, "movie.no-mvhd");
        var finding = ValidateAssert.One(analyzed, "movie.no-mvhd");
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(analyzed.Movie.MoovBoxIndex, (int)finding.Subject.A);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public void A_zero_movie_timescale_points_at_the_field(byte version)
    {
        var analyzed = Run(new MovieSpec { TimeScale = 0, MvhdVersion = version });

        ValidateAssert.Rules(analyzed, "movie.mvhd-zero-timescale");
        var finding = ValidateAssert.One(analyzed, "movie.mvhd-zero-timescale");
        Assert.Equal("mvhd.timescale", finding.FieldPath);
        Assert.Equal(analyzed.Tree[(int)finding.Subject.A].PayloadOffset + (version == 1 ? 20 : 12), finding.Offset);
    }

    [Fact]
    public void A_movie_without_tracks_is_an_error_and_has_no_samples_to_check()
    {
        var analyzed = Run(new MovieSpec { Tracks = [] });

        ValidateAssert.Rules(analyzed, "movie.no-tracks");
        ValidateAssert.Coverage(analyzed, "movie-structure", 0, CoverageState.Complete);
        ValidateAssert.Coverage(analyzed, "samples", 0, CoverageState.Skipped, "no-tracks");
    }

    [Fact]
    public void A_track_id_of_zero_is_a_warning_at_the_field()
    {
        var analyzed = Run(MovieSpec.Of(TrackSpec.Video() with { TrackId = 0 }));

        ValidateAssert.Rules(analyzed, "movie.zero-track-id");
        var finding = ValidateAssert.One(analyzed, "movie.zero-track-id");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal("tkhd.track_id", finding.FieldPath);
        Assert.Equal(analyzed.Tree[(int)finding.Subject.A].PayloadOffset + 12, finding.Offset);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public void A_repeated_track_id_is_reported_on_the_later_track_and_names_the_first(byte version)
    {
        var data = MovieSpec.Of(TrackSpec.Video(0) with { HeaderVersion = version, TrackId = 7 }, TrackSpec.Video(1) with { HeaderVersion = version, TrackId = 7 }).Build();
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "movie.duplicate-track-id");
        var finding = ValidateAssert.One(analyzed, "movie.duplicate-track-id");
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(analyzed.Movie.Tracks[1].Header!.BoxIndex, (int)finding.Subject.A);
        Assert.Equal("1", ValidateAssert.Evidence(finding, "first-track"));
        Assert.Equal(7u, U32At(data, finding));
    }

    [Theory]
    [InlineData(0u, true)]
    [InlineData(3u, true)]
    [InlineData(5u, true)]
    [InlineData(6u, false)]
    [InlineData(uint.MaxValue, false)]
    public void A_next_track_id_that_is_not_above_every_track_id_is_reported_unless_it_is_all_ones(uint next, bool reported)
    {
        var analyzed = Run(new MovieSpec { Tracks = [TrackSpec.Video() with { TrackId = 5 }], NextTrackId = next });

        ValidateAssert.Rules(analyzed, reported ? new[] { "movie.next-track-id-low" } : []);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public void A_low_next_track_id_points_at_the_field(byte version)
    {
        var data = new MovieSpec { Tracks = [TrackSpec.Video() with { TrackId = 5 }], NextTrackId = 3, MvhdVersion = version }.Build();
        var analyzed = TestPipeline.Run(data);

        var finding = ValidateAssert.One(analyzed, "movie.next-track-id-low");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal("mvhd.next_track_id", finding.FieldPath);
        Assert.Equal(3u, U32At(data, finding));
        Assert.Equal("5", ValidateAssert.Evidence(finding, "highest-track-id"));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public void A_zero_media_timescale_points_at_the_field(byte version)
    {
        var analyzed = Run(MovieSpec.Of(TrackSpec.Video() with { TimeScale = 0, HeaderVersion = version }));

        ValidateAssert.Rules(analyzed, "movie.zero-media-timescale");
        var finding = ValidateAssert.One(analyzed, "movie.zero-media-timescale");
        Assert.Equal("mdhd.timescale", finding.FieldPath);
        Assert.Equal(analyzed.Tree[(int)finding.Subject.A].PayloadOffset + (version == 1 ? 20 : 12), finding.Offset);
        Assert.Contains("video track 1", finding.Message);
    }

    [Fact]
    public void A_disabled_track_is_informational_and_points_at_the_flags()
    {
        var data = MovieSpec.Of(TrackSpec.Video() with { TkhdFlags = 2 }).Build();
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "movie.track-disabled");
        var finding = ValidateAssert.One(analyzed, "movie.track-disabled");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal("tkhd.flags", finding.FieldPath);
        Assert.Equal(2, data[(int)finding.Offset! + 2]);
    }

    [Fact]
    public void An_empty_sample_description_box_is_an_error_at_the_entry_count()
    {
        var data = MovieSpec.Of(TrackSpec.Video() with { Entry = null }).Build();
        var analyzed = TestPipeline.Run(data);

        ValidateAssert.Rules(analyzed, "movie.stsd-empty");
        var finding = ValidateAssert.One(analyzed, "movie.stsd-empty");
        Assert.Equal("stsd.entry_count", finding.FieldPath);
        Assert.Equal(0u, U32At(data, finding));
    }

    [Theory]
    [InlineData("vide", "mp4a", "video", "audio")]
    [InlineData("soun", "avc1", "audio", "video")]
    public void A_codec_of_the_wrong_kind_for_the_handler_is_reported_once_per_track(string handler, string entry, string trackKind, string entryKind)
    {
        var track = (handler == "vide" ? TrackSpec.Video() : TrackSpec.Audio(0)) with { Entry = entry };
        var analyzed = Run(MovieSpec.Of(track));

        ValidateAssert.Rules(analyzed, "movie.handler-entry-mismatch");
        var finding = ValidateAssert.One(analyzed, "movie.handler-entry-mismatch");
        Assert.Equal(EntityKey.Track(1), finding.Subject);
        Assert.Contains($"{trackKind} track 1", finding.Message);
        Assert.Contains($"a {entryKind} codec", finding.Message);
    }

    [Fact]
    public void A_missing_container_stops_the_search_below_it()
    {
        var analyzed = TestPipeline.Run(Mp4Bytes.Renamed(new MovieSpec().Build(), "minf", "skip"));

        ValidateAssert.Rules(analyzed, "movie.missing-box");
        var finding = ValidateAssert.One(analyzed, "movie.missing-box");
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(EntityKey.Track(1), finding.Subject);
        Assert.Contains(new EvidenceItem("missing-box", "minf"), finding.Evidence!);
        Assert.Contains(new EvidenceItem("parent-box", "mdia"), finding.Evidence!);
    }

    [Fact]
    public void A_missing_handler_leaves_the_kind_of_track_unknown_and_is_as_serious_as_in_a_video_track()
    {
        var analyzed = TestPipeline.Run(Mp4Bytes.Renamed(new MovieSpec().Build(), "hdlr", "skip"));

        var finding = ValidateAssert.One(analyzed, "movie.missing-box");
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Contains(new EvidenceItem("missing-box", "hdlr"), finding.Evidence!);
        Assert.Contains("track 1 has no hdlr", finding.Message);
    }

    [Fact]
    public void A_movie_cut_off_inside_a_track_says_so_when_it_names_the_missing_box()
    {
        var data = new MovieSpec { MoovFirst = false }.Build();
        var minf = data.AsSpan().IndexOf("minf"u8) - 4;
        var analyzed = TestPipeline.Run(data[..minf]);

        var finding = ValidateAssert.One(analyzed, "movie.missing-box");
        Assert.Contains(new EvidenceItem("missing-box", "minf"), finding.Evidence!);
        Assert.Contains("cuts off", finding.Message);
    }
}
