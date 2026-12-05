using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using static Mp4Enterprise.Engine.Tests.Mp4Bytes;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Where the samples sit in the file and what the sync table says about them, on hand-made movies with one defect each.</summary>
public sealed class SampleValidateTests
{
    private static Analyzed Run(params TrackSpec[] tracks) => TestPipeline.Run(MovieSpec.Of(tracks).Build());

    private static RuleHits Hits(Analyzed analyzed, string rule) =>
        Assert.Single(analyzed.Validation.Findings.Hits, h => h.Rule.Id == rule);

    [Fact]
    public void A_file_cut_inside_the_media_data_names_the_first_sample_that_does_not_fit()
    {
        // Ten samples of 100 bytes: cutting 450 bytes off the end keeps samples 1 to 5 and half of sample 6.
        var analyzed = TestPipeline.Run(new MovieSpec().Build()[..^450]);

        ValidateAssert.Rules(analyzed, "table.offset-past-eof");
        var hits = Hits(analyzed, "table.offset-past-eof");
        Assert.Equal(5, hits.Total);
        Assert.Equal(6, hits.FirstSample);
        Assert.Equal(10, hits.LastSample);
        var first = analyzed.Of("table.offset-past-eof").First();
        Assert.Equal(Severity.Error, first.Severity);
        Assert.Equal(EntityKey.Sample(1, 6), first.Subject);
        Assert.Contains("first one that does not fit", first.Message);
        Assert.Contains("Sample 5 is the last complete one", first.Message);
        ValidateAssert.Coverage(analyzed, "sample-positions", 1, CoverageState.Complete);
    }

    [Fact]
    public void Samples_that_lie_inside_the_file_but_outside_the_media_data_are_reported_per_sample()
    {
        // The chunk starts 500 bytes before mdat, in the movie box, so samples 1 to 5 are outside and 6 to 10 inside.
        var analyzed = Run(TrackSpec.Video().Chunks(-500));

        ValidateAssert.Rules(analyzed, "table.offset-outside-mdat");
        var hits = Hits(analyzed, "table.offset-outside-mdat");
        Assert.Equal(5, hits.Total);
        Assert.Equal(1, hits.FirstSample);
        Assert.Equal(5, hits.LastSample);
        Assert.Equal(Severity.Warning, hits.Worst);
    }

    [Fact]
    public void A_sample_outside_the_media_data_of_a_fragmented_movie_is_judged_like_any_other()
    {
        var spec = new MovieSpec { Tracks = [TrackSpec.Video().Chunks(-500)], Fragmented = true };

        ValidateAssert.Rules(TestPipeline.Run(spec.Build()), "table.offset-outside-mdat");
    }

    [Theory]
    [InlineData("vide", Severity.Warning)]
    [InlineData("soun", Severity.Warning)]
    [InlineData("text", Severity.Info)]
    public void A_sample_of_zero_bytes_is_a_warning_in_video_and_audio_and_informational_elsewhere(string handler, Severity severity)
    {
        var track = handler switch
        {
            "vide" => TrackSpec.Video(),
            "soun" => TrackSpec.Audio(0),
            _ => TrackSpec.Video() with { Handler = "text", Entry = "tx3g" }
        };
        var analyzed = Run(track.Table(Stsz(100, 100, 0, 100, 100, 100, 100, 100, 100, 100)));

        ValidateAssert.Rules(analyzed, "table.sample-size-zero");
        var hits = Hits(analyzed, "table.sample-size-zero");
        Assert.Equal(severity, hits.Worst);
        Assert.Equal(1, hits.Total);
        Assert.Equal(3, hits.FirstSample);
    }

    [Fact]
    public void A_video_track_that_does_not_start_with_a_sync_sample_names_the_first_one_that_is()
    {
        var analyzed = Run(TrackSpec.Video().Table(Stss(2, 6)));

        ValidateAssert.Rules(analyzed, "table.first-sample-not-sync");
        var finding = ValidateAssert.One(analyzed, "table.first-sample-not-sync");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(EntityKey.Sample(1, 1), finding.Subject);
        Assert.Contains("the first sync sample is sample 2", finding.Message);
    }

    [Theory]
    [InlineData("rap ", false)]
    [InlineData("roll", false)]
    [InlineData("seig", true)]
    public void Random_access_sample_groups_excuse_a_first_sample_that_stss_does_not_list(string grouping, bool reported)
    {
        var analyzed = Run(TrackSpec.Video().Table(Stss(2)).Table(Sbgp(grouping)));

        ValidateAssert.Rules(analyzed, reported ? new[] { "table.first-sample-not-sync" } : []);
    }

    [Fact]
    public void An_empty_sync_table_on_a_track_with_several_samples_is_reported_instead_of_the_first_sample()
    {
        var analyzed = Run(TrackSpec.Video().Table(Stss()));

        ValidateAssert.Rules(analyzed, "table.stss-empty");
        Assert.Equal(Severity.Warning, ValidateAssert.One(analyzed, "table.stss-empty").Severity);
    }

    [Fact]
    public void A_video_track_with_empty_tables_plays_nothing()
    {
        var empty = TrackSpec.Video().Table(Stts()).Table(Stsc()).Table(StszConstant(0, 0)).Chunks().Without("stss") with
        {
            MdhdDuration = 0,
            TkhdDuration = 0
        };
        var analyzed = Run(empty);

        ValidateAssert.Rules(analyzed, "movie.track-no-samples");
        var finding = ValidateAssert.One(analyzed, "movie.track-no-samples");
        Assert.Equal(EntityKey.Track(1), finding.Subject);
        Assert.Contains("video track 1", finding.Message);
    }

    [Fact]
    public void A_track_whose_samples_are_in_another_file_is_not_checked_and_the_coverage_says_so()
    {
        var analyzed = Run(TrackSpec.Video() with { Dinf = ExternalDinf() });

        ValidateAssert.Rules(analyzed, "movie.dref-external");
        ValidateAssert.Coverage(analyzed, "sample-positions", 1, CoverageState.Partial, "external-data");
        ValidateAssert.Coverage(analyzed, "chunk-layout", 0, CoverageState.Partial, "external-data");
        ValidateAssert.Coverage(analyzed, "timing", 1, CoverageState.Complete);
    }

    [Fact]
    public void A_chunk_offset_that_fell_back_to_a_small_number_in_a_file_over_four_gibibytes_is_a_wrap()
    {
        var track = TrackSpec.Video().Table(Stsc((1, 5, 1))).Table(_ => Stco(0xFFFFFF00u, 0x100u));
        var analyzed = TestPipeline.Run(MovieSpec.Of(track).Build(), validateSource: inner => new ClaimedLengthSource(inner, 5L << 30));

        var finding = ValidateAssert.One(analyzed, "table.stco-wrap");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal("2", ValidateAssert.Evidence(finding, "first-chunk"));
        Assert.Equal("1", ValidateAssert.Evidence(finding, "drops"));
        var stco = analyzed.Movie.Tracks[0].Tables.Stco!;
        Assert.Equal(EntityKey.Box(stco.BoxIndex), finding.Subject);
    }

    [Fact]
    public void The_same_offsets_in_a_small_file_are_not_taken_for_a_wrap()
    {
        var track = TrackSpec.Video().Table(Stsc((1, 5, 1))).Table(_ => Stco(0xFFFFFF00u, 0x100u));
        var analyzed = TestPipeline.Run(MovieSpec.Of(track).Build());

        Assert.DoesNotContain("table.stco-wrap", analyzed.ValidationRules);
        Assert.Contains("table.offset-past-eof", analyzed.ValidationRules);
    }

    [Fact]
    public void Positions_are_checked_for_every_track_and_each_track_gets_its_own_coverage()
    {
        var analyzed = Run(TrackSpec.Video(0), TrackSpec.Audio(1).Chunks(1500));

        ValidateAssert.Rules(analyzed, "table.offset-past-eof");
        Assert.Equal(2, Hits(analyzed, "table.offset-past-eof").Track);
        ValidateAssert.Coverage(analyzed, "sample-positions", 1, CoverageState.Complete);
        ValidateAssert.Coverage(analyzed, "sample-positions", 2, CoverageState.Complete);
    }

    [Fact]
    public void The_offset_of_a_finding_is_where_the_sample_is_stored()
    {
        var data = new MovieSpec().Build();
        var analyzed = TestPipeline.Run(data[..^450]);

        var first = analyzed.Of("table.offset-past-eof").First();
        // The cut keeps 550 payload bytes; sample 6 starts at payload byte 500.
        Assert.Equal(data.Length - 1000L + 500, first.Offset);
        Assert.Equal("100", ValidateAssert.Evidence(first, "size"));
        Assert.Equal((data.Length - 450L).ToString(System.Globalization.CultureInfo.InvariantCulture), ValidateAssert.Evidence(first, "file-length"));
    }
}
