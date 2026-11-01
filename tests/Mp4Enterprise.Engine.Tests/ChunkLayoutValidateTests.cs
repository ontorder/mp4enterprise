using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.IndexSamples;
using static Mp4Enterprise.Engine.Tests.Mp4Bytes;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Where chunks sit relative to each other and to the media data, and what the validators say when they could not look at everything.</summary>
public sealed class ChunkLayoutValidateTests
{
    private static Analyzed Run(params TrackSpec[] tracks) => TestPipeline.Run(MovieSpec.Of(tracks).Build());

    private static long PayloadStart(Analyzed analyzed) => analyzed.Tree.Nodes.First(n => n.Type == "mdat").PayloadOffset;

    /// <summary>Ten 100-byte samples in two chunks of five, at the given positions relative to the media data.</summary>
    private static TrackSpec TwoChunks(params long[] relative) => TrackSpec.Video().Table(Stsc((1, 5, 1))).Chunks(relative);

    // ---- overlap --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_chunk_that_starts_before_the_previous_one_ends_is_reported_at_the_later_chunk()
    {
        var analyzed = Run(TwoChunks(0, 300));

        ValidateAssert.Rules(analyzed, "table.chunk-overlap");
        var finding = ValidateAssert.One(analyzed, "table.chunk-overlap");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(EntityKey.Chunk(1, 2), finding.Subject);
        Assert.Equal(PayloadStart(analyzed) + 300, finding.Offset);
        Assert.Equal("200", ValidateAssert.Evidence(finding, "overlap-bytes"));
        Assert.Equal("1", ValidateAssert.Evidence(finding, "other-track"));
        Assert.Equal("1", ValidateAssert.Evidence(finding, "other-chunk"));
        Assert.Contains("overlaps chunk 1 of track 1", finding.Message);
    }

    [Fact]
    public void A_chunk_listed_twice_overlaps_itself_completely()
    {
        var analyzed = Run(TwoChunks(0, 0));

        ValidateAssert.Rules(analyzed, "table.chunk-overlap");
        Assert.Equal("500", ValidateAssert.Evidence(ValidateAssert.One(analyzed, "table.chunk-overlap"), "overlap-bytes"));
    }

    [Fact]
    public void Chunks_that_touch_without_overlapping_are_fine()
    {
        ValidateAssert.Rules(Run(TwoChunks(0, 500)));
    }

    [Fact]
    public void Chunks_of_different_tracks_that_share_bytes_name_both_tracks()
    {
        // Video covers bytes 0 to 1000 of the media data, audio 500 to 1500.
        var analyzed = Run(TrackSpec.Video(), TrackSpec.Audio(1).Chunks(500));

        ValidateAssert.Rules(analyzed, "table.chunk-overlap");
        var finding = ValidateAssert.One(analyzed, "table.chunk-overlap");
        Assert.Equal(EntityKey.Chunk(2, 1), finding.Subject);
        Assert.Equal("500", ValidateAssert.Evidence(finding, "overlap-bytes"));
        Assert.Equal("1", ValidateAssert.Evidence(finding, "other-track"));
        Assert.Contains("Chunk 1 of track 2", finding.Message);
        Assert.Contains("overlaps chunk 1 of track 1", finding.Message);
    }

    [Fact]
    public void An_overlap_is_measured_against_the_chunk_that_reaches_furthest_not_the_one_before()
    {
        // Chunk 1 spans 0 to 1000 and chunk 2 (a 100-byte sample) sits inside it; chunk 3 starts at 900, inside chunk 1 only.
        var track = TrackSpec.Video()
            .Table(Stsc((1, 1, 1)))
            .Table(Stsz(1000, 100, 100))
            .Table(Stts((3, 100)))
            .Chunks(0, 200, 900);
        var analyzed = Run(track with { MdhdDuration = 300, TkhdDuration = 300 });

        var overlaps = analyzed.Of("table.chunk-overlap").Where(f => f.Subject.Kind == EntityKind.Chunk).ToList();
        Assert.Contains(overlaps, f => f.Subject == EntityKey.Chunk(1, 3) && ValidateAssert.Evidence(f, "other-chunk") == "1" && ValidateAssert.Evidence(f, "overlap-bytes") == "100");
    }

    // ---- unreferenced media data ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(4095, false)]
    [InlineData(4096, true)]
    public void Unreferenced_media_data_matters_from_4096_bytes(int extra, bool reported)
    {
        var analyzed = TestPipeline.Run(new MovieSpec { MdatSize = 1000 + extra }.Build());

        ValidateAssert.Rules(analyzed, reported ? new[] { "table.unreferenced-mdat" } : []);
        if (!reported) return;
        var finding = ValidateAssert.One(analyzed, "table.unreferenced-mdat");
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(EntityKey.Gap(PayloadStart(analyzed) + 1000), finding.Subject);
        Assert.Equal("4096", ValidateAssert.Evidence(finding, "unreferenced-bytes"));
        Assert.Equal("1", ValidateAssert.Evidence(finding, "areas"));
        Assert.Equal("4096", ValidateAssert.Evidence(finding, "tail-bytes"));
        Assert.Contains("The last ", finding.Message);
    }

    [Theory]
    [InlineData(39_590, 400_000, true)]
    [InlineData(49_590, 500_000, false)]
    public void Unreferenced_media_data_also_has_to_be_a_hundredth_of_the_whole(int sampleSize, int mdat, bool reported)
    {
        // Both leave 4100 bytes outside the samples, which is over a hundredth of 400 000 but not of 500 000.
        var track = TrackSpec.Video().Table(Stsz(Enumerable.Repeat((uint)sampleSize, 10).ToArray()));
        var analyzed = TestPipeline.Run(new MovieSpec { Tracks = [track], MdatSize = mdat }.Build());

        ValidateAssert.Rules(analyzed, reported ? new[] { "table.unreferenced-mdat" } : []);
        if (reported) Assert.Equal("4100", ValidateAssert.Evidence(ValidateAssert.One(analyzed, "table.unreferenced-mdat"), "unreferenced-bytes"));
    }

    [Fact]
    public void Media_data_before_the_first_chunk_is_not_described_as_a_cut_off_recording()
    {
        var analyzed = TestPipeline.Run(new MovieSpec { Tracks = [TrackSpec.Video().Chunks(5000)], MdatSize = 6000 }.Build());

        var finding = ValidateAssert.One(analyzed, "table.unreferenced-mdat");
        Assert.Equal(EntityKey.Gap(PayloadStart(analyzed)), finding.Subject);
        Assert.Equal("5000", ValidateAssert.Evidence(finding, "unreferenced-bytes"));
        Assert.Equal("0", ValidateAssert.Evidence(finding, "tail-bytes"));
        Assert.DoesNotContain("The last ", finding.Message);
    }

    [Fact]
    public void Gaps_before_and_after_the_samples_are_added_up_and_the_largest_is_named()
    {
        var analyzed = TestPipeline.Run(new MovieSpec { Tracks = [TrackSpec.Video().Chunks(2000)], MdatSize = 8000 }.Build());

        var finding = ValidateAssert.One(analyzed, "table.unreferenced-mdat");
        Assert.Equal(EntityKey.Gap(PayloadStart(analyzed) + 3000), finding.Subject);
        Assert.Equal("7000", ValidateAssert.Evidence(finding, "unreferenced-bytes"));
        Assert.Equal("2", ValidateAssert.Evidence(finding, "areas"));
        Assert.Equal("5000", ValidateAssert.Evidence(finding, "largest-bytes"));
        Assert.Equal("5000", ValidateAssert.Evidence(finding, "tail-bytes"));
        Assert.Contains("2 areas", finding.Message);
    }

    [Fact]
    public void Media_data_used_by_another_track_is_not_unreferenced()
    {
        var analyzed = TestPipeline.Run(MovieSpec.Of(TrackSpec.Video(), TrackSpec.Audio(1)).Build());

        ValidateAssert.Rules(analyzed);
    }

    // ---- what could not be checked --------------------------------------------------------------------------------

    [Fact]
    public void A_sample_cap_leaves_the_chunk_comparison_partial_because_the_unreferenced_area_cannot_be_told()
    {
        var data = new MovieSpec { MdatSize = 1000 }.Build();
        var analyzed = TestPipeline.Run(data, limits: new IndexLimits(MaxSamplesPerTrack: 5, MaxSamplesPerFile: 5, MaxChunksPerTrack: 5));

        ValidateAssert.Coverage(analyzed, "chunk-layout", 0, CoverageState.Partial, "index-incomplete");
        Assert.DoesNotContain("table.unreferenced-mdat", analyzed.ValidationRules);
        Assert.Equal(CoverageState.Partial, analyzed.Coverage("sample-positions", 1).State);
    }

    [Fact]
    public void An_expired_time_budget_ends_every_stage_as_partial_not_complete()
    {
        var data = MovieSpec.Of(TrackSpec.Video().Timed((4, 100), (1, 0), (5, 100))).Build();
        var budget = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, default);

        var analyzed = TestPipeline.Run(data, budget);

        ValidateAssert.Coverage(analyzed, "sample-positions", 1, CoverageState.Partial, "time-budget");
        ValidateAssert.Coverage(analyzed, "chunk-layout", 0, CoverageState.Partial, "time-budget");
        ValidateAssert.Coverage(analyzed, "timing", 1, CoverageState.Partial, "time-budget");
    }

    [Fact]
    public void Too_little_state_budget_for_the_chunk_list_is_partial_coverage_not_a_failure()
    {
        var budget = new AnalysisBudget(TimeSpan.FromMinutes(1), long.MaxValue, 1, default);

        var analyzed = TestPipeline.Run(MovieSpec.Of(TrackSpec.Video()).Build(), budget);

        ValidateAssert.Coverage(analyzed, "chunk-layout", 0, CoverageState.Partial, "state-budget");
        Assert.DoesNotContain(analyzed.Validation.Coverage, c => c.State == CoverageState.Failed);
    }

    [Fact]
    public void Caller_cancellation_is_not_swallowed_as_a_failed_check()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var budget = new AnalysisBudget(TimeSpan.FromMinutes(1), long.MaxValue, long.MaxValue, cancel.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => TestPipeline.Run(new MovieSpec().Build(), budget));
    }
}
