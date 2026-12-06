using System.Buffers.Binary;
using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;
using static Mp4Enterprise.Engine.Tests.Mp4Bytes;

namespace Mp4Enterprise.Engine.Tests;

public sealed class SampleIndexTests
{
    private sealed record Built(BoxTree Tree, MovieModel Movie, IReadOnlyList<TrackIndexResult> Tracks, FrozenFindings Findings);

    /// <summary>Scans and parses with an unlimited budget so that <paramref name="indexBudget"/> only constrains the index stage.</summary>
    private static Built Build(byte[] data, IndexLimits? limits = null, AnalysisBudget? indexBudget = null, long? fileQuota = null)
    {
        using var source = new MemoryMediaSource(data);
        var parseBudget = AnalysisBudget.Unlimited();
        var scan = BoxScanner.Scan(source, parseBudget, new FindingSink());
        var movie = MovieParser.Parse(source, scan.Tree, parseBudget, new FindingSink()).Movie;
        var sink = new FindingSink();
        limits ??= IndexLimits.Default;
        indexBudget ??= AnalysisBudget.Unlimited();
        var quota = new SampleQuota(fileQuota ?? limits.MaxSamplesPerFile);
        var classic = movie.Tracks
            .Select(t => SampleIndexBuilder.Build(t, source, indexBudget, sink, limits, quota, movie.IsFragmented))
            .ToList();
        var tracks = FragmentIndexer.Run(movie, scan.Tree, source, indexBudget, sink, limits, quota, classic).Tracks.ToList();
        return new Built(scan.Tree, movie, tracks, sink.Freeze());
    }

    private static string[] Rules(Built built) => built.Findings.Items.Select(f => f.RuleId).Distinct().Order(StringComparer.Ordinal).ToArray();

    private static TrackIndexResult Only(Built built) => Assert.Single(built.Tracks);

    // ---- hand-built movies -------------------------------------------------------------------------------------

    /// <summary>A minimal movie with one video track whose sample table holds the given boxes (stsd is added).</summary>
    private static byte[] Movie(params byte[][] tables)
    {
        var visual = new byte[78];
        visual[7] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(visual.AsSpan(24), 96);
        BinaryPrimitives.WriteUInt16BigEndian(visual.AsSpan(26), 64);
        var stsd = Full("stsd", 0, U32(1), TestFiles.Box("avc1", visual));
        var stbl = TestFiles.Box("stbl", [stsd, .. tables]);

        var mvhd = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(12), 1000);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(96), 2);
        var tkhd = new byte[84];
        tkhd[3] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12), 1);
        var mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12), 1000);
        var hdlr = new byte[25];
        "vide"u8.CopyTo(hdlr.AsSpan(8));

        var minf = TestFiles.Box("minf", stbl);
        var mdia = TestFiles.Box("mdia", TestFiles.Box("mdhd", mdhd), TestFiles.Box("hdlr", hdlr), minf);
        var trak = TestFiles.Box("trak", TestFiles.Box("tkhd", tkhd), mdia);
        var moov = TestFiles.Box("moov", TestFiles.Box("mvhd", mvhd), trak);
        return TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", new byte[1000]), moov);
    }

    private static long[] OffsetsOf(TrackIndex index) => Enumerable.Range(0, index.Count).Select(index.Offset).ToArray();
    private static long[] DtsOf(TrackIndex index) => Enumerable.Range(0, index.Count).Select(index.Dts).ToArray();
    private static uint[] SizesOf(TrackIndex index) => Enumerable.Range(0, index.Count).Select(index.Size).ToArray();

    [Fact]
    public void Hand_built_tables_resolve_to_the_expected_positions_times_and_flags()
    {
        var built = Build(Movie(
            Stts((4, 10), (6, 20)),
            Ctts(1, (2, 20), (3, 0xFFFFFFF6u), (5, 0)),
            Stss(1, 5, 9),
            Stsc((1, 3, 1), (3, 2, 1)),
            Stsz(10, 20, 30, 40, 50, 60, 70, 80, 90, 100),
            Stco(100, 400, 700, 900)));

        var result = Only(built);
        var index = result.Index;
        Assert.Empty(built.Findings.Items);
        Assert.Equal(CoverageState.Complete, result.Coverage.State);
        Assert.Equal(10, index.Count);
        Assert.Equal(10, index.DeclaredCount);
        Assert.Equal(1000u, index.TimeScale);
        Assert.Equal([100L, 110, 130, 400, 440, 490, 700, 770, 900, 990], OffsetsOf(index));
        Assert.Equal([10u, 20, 30, 40, 50, 60, 70, 80, 90, 100], SizesOf(index));
        Assert.Equal([0L, 10, 20, 30, 40, 60, 80, 100, 120, 140], DtsOf(index));
        Assert.Equal([20, 20, -10, -10, -10, 0, 0, 0, 0, 0], Enumerable.Range(0, 10).Select(index.CompositionOffset).ToArray());
        Assert.Equal([20L, 30, 10, 20, 30, 60, 80, 100, 120, 140], Enumerable.Range(0, 10).Select(i => index.Cts(i)).ToArray());
        Assert.Equal([true, false, false, false, true, false, false, false, true, false], Enumerable.Range(0, 10).Select(index.IsSync).ToArray());
        Assert.Equal([0, 0, 0, 1, 1, 1, 2, 2, 3, 3], Enumerable.Range(0, 10).Select(index.ChunkOf).ToArray());

        Assert.Equal(4, index.ChunkCount);
        Assert.Equal(new ChunkInfo(100, 0, 3, 1), index.Chunk(0));
        Assert.Equal(new ChunkInfo(400, 3, 3, 1), index.Chunk(1));
        Assert.Equal(new ChunkInfo(700, 6, 2, 1), index.Chunk(2));
        Assert.Equal(new ChunkInfo(900, 8, 2, 1), index.Chunk(3));
        Assert.Equal(5, index.FindByDts(75));
        Assert.Equal(6, index.FindByDts(80));
        Assert.Equal(9, index.FindByDts(long.MaxValue));
        Assert.Equal(-1, index.FindByDts(-1));

        var stats = result.Stats;
        Assert.Equal(550UL, stats.PlacedBytes);
        Assert.Equal(10UL, stats.SttsSamples);
        Assert.Equal((UInt128)160, stats.SttsDuration);
        Assert.Equal(20u, stats.SttsMaxDelta);
        Assert.Equal(10UL, stats.CttsSamples);
        Assert.Equal(-10, stats.CttsMin);
        Assert.Equal(20, stats.CttsMax);
        Assert.Equal(3UL, stats.CttsNegativeSamples);
        Assert.Equal(0UL, stats.CttsWrappedSamples);
        Assert.Equal(10, stats.MinCts);
        Assert.Equal(160, stats.MaxCtsEnd);
        Assert.Equal(160, stats.DtsEnd);
    }

    [Fact]
    public void A_constant_sample_size_and_64_bit_offsets_are_supported()
    {
        var wide = 1UL << 33;
        var built = Build(Movie(Stts((6, 1)), Stsc((1, 3, 1)), StszConstant(4, 6), Co64(wide, wide + 100)));

        var index = Only(built).Index;
        Assert.Empty(built.Findings.Items);
        Assert.Equal(6, index.Count);
        Assert.Equal([(long)wide, (long)wide + 4, (long)wide + 8, (long)wide + 100, (long)wide + 104, (long)wide + 108], OffsetsOf(index));
        Assert.All(SizesOf(index), size => Assert.Equal(4u, size));
    }

    [Theory]
    [InlineData(4, new uint[] { 1, 2, 3, 4, 5 })]
    [InlineData(4, new uint[] { 15, 0, 7 })]
    [InlineData(8, new uint[] { 200, 7, 255 })]
    [InlineData(16, new uint[] { 65000, 7, 256, 0 })]
    public void Compact_sample_sizes_are_unpacked(int bits, uint[] sizes)
    {
        var built = Build(Movie(Stts(((uint)sizes.Length, 1)), Stsc((1, (uint)sizes.Length, 1)), Stz2(bits, sizes), Stco(50)));

        var index = Only(built).Index;
        Assert.Empty(built.Findings.Items);
        Assert.Equal(sizes, SizesOf(index));
    }

    [Fact]
    public void Composition_offsets_in_version_0_that_look_negative_are_kept_signed_and_counted()
    {
        var built = Build(Movie(
            Stts((3, 10)), Ctts(0, (1, 0), (2, 0xFFFFFFF6u)), Stsc((1, 3, 1)), Stsz(1, 1, 1), Stco(10)));

        var result = Only(built);
        Assert.Equal([0, -10, -10], Enumerable.Range(0, 3).Select(result.Index.CompositionOffset).ToArray());
        Assert.Equal(2UL, result.Stats.CttsWrappedSamples);
        Assert.Equal(2UL, result.Stats.CttsNegativeSamples);
        Assert.Equal((byte)0, result.Stats.CttsVersion);
    }

    [Fact]
    public void A_missing_stss_means_every_sample_is_sync_and_an_empty_one_means_none()
    {
        var all = Only(Build(Movie(Stts((3, 1)), Stsc((1, 3, 1)), Stsz(1, 1, 1), Stco(10))));
        var none = Only(Build(Movie(Stts((3, 1)), Stsc((1, 3, 1)), Stsz(1, 1, 1), Stco(10), Stss())));

        Assert.All(Enumerable.Range(0, 3), i => Assert.True(all.Index.IsSync(i)));
        Assert.All(Enumerable.Range(0, 3), i => Assert.False(none.Index.IsSync(i)));
        Assert.False(all.Stats.HasStss);
        Assert.True(none.Stats.HasStss);
        Assert.Equal(0, none.Stats.StssEntries);
    }

    [Fact]
    public void Unsorted_duplicate_and_out_of_range_stss_entries_are_flagged_but_still_mapped()
    {
        var built = Build(Movie(
            Stts((6, 1)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(10), Stss(3, 1, 3, 0, 99)));

        var result = Only(built);
        Assert.Equal([true, false, true, false, false, false], Enumerable.Range(0, 6).Select(result.Index.IsSync).ToArray());
        Assert.Equal(1, result.Stats.StssOutOfOrder);
        Assert.Equal(2, result.Stats.StssOutOfRange);
        Assert.Equal([TableRules.StssOrder.Id, TableRules.StssRange.Id], Rules(built));
        Assert.All(built.Findings.Items, f => Assert.Equal(Severity.Error == f.Severity ? TableRules.StssRange.Id : TableRules.StssOrder.Id, f.RuleId));
    }

    [Theory]
    [InlineData(5u, Severity.Warning, 1)]
    [InlineData(4u, Severity.Error, 2)]
    [InlineData(0u, Severity.Error, 6)]
    public void Samples_without_a_duration_entry_are_given_zero_and_reported(uint covered, Severity severity, int gap)
    {
        var built = Build(Movie(Stts((covered, 7)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(10)));

        var result = Only(built);
        Assert.Equal(6, result.Index.Count);
        for (var i = 0; i < 6; i++) Assert.Equal(i < covered ? 7u : 0u, result.Index.Duration(i));
        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(TableRules.SttsCountMismatch.Id, finding.RuleId);
        Assert.Equal(severity, finding.Severity);
        Assert.Contains($"last {gap}", finding.Message);
        Assert.Equal(covered, (uint)result.Stats.SttsSamples);
    }

    [Fact]
    public void Duration_entries_for_samples_that_do_not_exist_only_warn()
    {
        var built = Build(Movie(Stts((8, 7)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(10)));

        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(TableRules.SttsCountMismatch.Id, finding.RuleId);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal((UInt128)56, Only(built).Stats.SttsDuration);
    }

    [Fact]
    public void Composition_offsets_that_cover_fewer_samples_warn_and_extra_ones_are_informational()
    {
        var fewer = Build(Movie(Stts((4, 1)), Ctts(0, (3, 5)), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1), Stco(10)));
        var more = Build(Movie(Stts((4, 1)), Ctts(0, (9, 5)), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1), Stco(10)));

        Assert.Equal(Severity.Warning, Assert.Single(fewer.Findings.Items).Severity);
        Assert.Equal(0, Only(fewer).Index.CompositionOffset(3));
        Assert.Equal(Severity.Info, Assert.Single(more.Findings.Items).Severity);
        Assert.Equal(TableRules.CttsCountMismatch.Id, Assert.Single(more.Findings.Items).RuleId);
    }

    [Fact]
    public void Chunk_tables_that_place_fewer_samples_than_the_size_table_are_an_error_with_partial_coverage()
    {
        var built = Build(Movie(Stts((6, 1)), Stsc((1, 2, 1)), Stsz(1, 2, 3, 4, 5, 6), Stco(10, 20)));

        var result = Only(built);
        Assert.Equal(4, result.Index.Count);
        Assert.Equal(6, result.Index.DeclaredCount);
        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(TableRules.StscSampleMismatch.Id, finding.RuleId);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(EntityKey.Track(1), finding.Subject);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("samples-unplaced", result.Coverage.Reason);
        Assert.True(result.Coverage.Degrades);
        Assert.Equal(6UL, result.Stats.SttsSamples);
    }

    [Fact]
    public void Chunk_tables_with_room_for_more_samples_than_listed_only_warn()
    {
        var built = Build(Movie(Stts((6, 1)), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(10, 20)));

        var result = Only(built);
        Assert.Equal(6, result.Index.Count);
        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(TableRules.StscSampleMismatch.Id, finding.RuleId);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(CoverageState.Complete, result.Coverage.State);
        Assert.Equal(2, result.Index.Chunk(1).SampleCount);
    }

    [Fact]
    public void Surplus_chunks_after_the_last_sample_are_kept_empty_and_counted_as_room()
    {
        var built = Build(Movie(Stts((3, 1)), Stsc((1, 3, 1)), Stsz(1, 1, 1), Stco(10, 20, 30)));

        var index = Only(built).Index;
        Assert.Equal(3, index.ChunkCount);
        Assert.Equal(0, index.Chunk(1).SampleCount);
        Assert.Equal(0, index.Chunk(2).SampleCount);
        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Contains("6 more samples", finding.Message);
    }

    [Fact]
    public void Chunk_run_problems_are_reported_where_they_are_found()
    {
        // entry 1 starts at chunk 2 (applied from chunk 1), entry 2 repeats chunk 2 (ignored), entry 3 holds no
        // samples, entry 4 selects a description that does not exist, entry 5 starts after the last chunk.
        var built = Build(Movie(
            Stts((6, 1)),
            Stsc((2, 2, 1), (2, 5, 1), (3, 0, 1), (4, 2, 9), (40, 3, 1)),
            Stsz(1, 1, 1, 1, 1, 1),
            Stco(10, 20, 30, 40)));

        Assert.Equal(
            [TableRules.StscChunkRange.Id, TableRules.StscDescriptionIndex.Id, TableRules.StscOrder.Id, TableRules.StscZeroRun.Id],
            Rules(built));
        Assert.Equal(2, built.Findings.Items.Count(f => f.RuleId == TableRules.StscOrder.Id));
        Assert.Contains(built.Findings.Items, f => f.RuleId == TableRules.StscDescriptionIndex.Id && f.Severity == Severity.Error);

        var result = Only(built);
        var index = result.Index;
        Assert.Equal(6, index.Count);
        Assert.Equal(CoverageState.Complete, result.Coverage.State);
        Assert.Equal([2, 2, 0, 2], Enumerable.Range(0, 4).Select(c => index.Chunk(c).SampleCount).ToArray());
        Assert.Equal(1, index.DescriptionIndex(0));
        Assert.Equal(9, index.DescriptionIndex(5));
    }

    [Fact]
    public void Stsc_entries_that_leave_chunks_empty_while_samples_remain_are_an_error()
    {
        var built = Build(Movie(Stts((4, 1)), Stsc((1, 2, 1), (2, 0, 1)), Stsz(1, 1, 1, 1), Stco(10, 20, 30)));

        var result = Only(built);
        Assert.Equal(2, result.Index.Count);
        Assert.Equal(
            [TableRules.StscSampleMismatch.Id, TableRules.StscZeroRun.Id],
            Rules(built));
        Assert.Equal(Severity.Error, built.Findings.Items.Single(f => f.RuleId == TableRules.StscSampleMismatch.Id).Severity);
        Assert.Equal("samples-unplaced", result.Coverage.Reason);
    }

    [Fact]
    public void Missing_tables_are_reported_once_each_and_leave_the_track_unindexed_but_its_timing_totalled()
    {
        var built = Build(Movie(Stts((6, 5)), Stsz(1, 1, 1, 1, 1, 1)));

        var result = Only(built);
        Assert.Equal(0, result.Index.Count);
        Assert.Equal(2, built.Findings.Items.Count(f => f.RuleId == TableRules.Missing.Id));
        Assert.All(built.Findings.Items, f => Assert.Equal(EntityKey.Box(result.Track.StblBoxIndex), f.Subject));
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("tables-missing", result.Coverage.Reason);
        Assert.Equal((UInt128)30, result.Stats.SttsDuration);
    }

    [Fact]
    public void Stts_entries_beyond_the_tracks_samples_stay_as_evidence_but_add_no_duration()
    {
        // Six samples; stts lists ten: 4 of 5 ticks, then 6 of 7 ticks. Only the first two of the second entry are samples.
        var data = Movie(Stts((4, 5), (6, 7)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(100));
        var built = Build(data);
        var result = Only(built);
        var stats = result.Stats;

        Assert.Equal((10UL, (UInt128)62), (stats.SttsSamples, stats.SttsDuration));
        Assert.Equal((6UL, (UInt128)34), (stats.SttsAppliedSamples, stats.SttsAppliedDuration));
        Assert.Equal((4UL, (UInt128)28), (stats.SttsSurplusSamples, stats.SttsSurplusDuration));
        Assert.Equal((6UL, (UInt128)34), (stats.TimedSamples, stats.TotalDuration));
        Assert.Equal(34, stats.DtsEnd);
        var finding = Assert.Single(built.Findings.Items, f => f.RuleId == TableRules.SttsCountMismatch.Id);
        Assert.Contains("are not counted in the duration of the track", finding.Message);

        // Everything derived from the duration uses the six samples: statistics, bitrate and the mdhd comparison.
        var analyzed = TestPipeline.Run(data);
        var mdhd = Assert.Single(analyzed.Validation.Findings.Items, f => f.RuleId == "time.duration-mdhd-vs-stts");
        Assert.Contains("0.034 s", mdhd.Message);
        Assert.DoesNotContain("0.062", mdhd.Message);
        var statistics = Snapshots.Open(data).StatisticsOf(1)!;
        Assert.Equal(0.034, statistics.DurationSeconds, 6);
        Assert.Equal(6 * 8 / 0.034, statistics.AverageBitrate!.Value, 3);
    }

    [Fact]
    public void A_corrupt_delta_in_a_surplus_stts_entry_is_not_taken_for_a_sample_duration()
    {
        var surplus = TestPipeline.Run(Movie(Stts((6, 5), (1, 0x80000000)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(100)));
        var applied = TestPipeline.Run(Movie(Stts((5, 5), (1, 0x80000000)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(100)));

        Assert.Equal(0x80000000u, surplus.Index.Tracks[0].Stats.SttsMaxDelta);
        Assert.Equal(5u, surplus.Index.Tracks[0].Stats.SttsAppliedMaxDelta);
        Assert.DoesNotContain("time.huge-delta", surplus.ValidationRules);
        Assert.Contains("time.huge-delta", applied.ValidationRules);
    }

    [Fact]
    public void Ctts_entries_beyond_the_tracks_samples_stay_as_evidence_but_are_not_offsets_of_samples()
    {
        // Four samples; ctts (version 1) lists nine: 3 of +10, then 6 of -50. Only the first of the second entry is a sample.
        var data = Movie(Stts((4, 10)), Ctts(1, (3, 10), (6, 0xFFFFFFCEu)), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1), Stco(100));
        var built = Build(data);
        var stats = Only(built).Stats;

        Assert.Equal((9UL, -50, 10, 6UL), (stats.CttsSamples, stats.CttsMin, stats.CttsMax, stats.CttsNegativeSamples));
        Assert.Equal((4UL, -50, 10, 1UL), (stats.CttsAppliedSamples, stats.CttsAppliedMin, stats.CttsAppliedMax, stats.CttsAppliedNegativeSamples));
        Assert.Equal((5UL, -50, -50, 5UL), (stats.CttsSurplusSamples, stats.CttsSurplusMin, stats.CttsSurplusMax, stats.CttsSurplusNegativeSamples));
        Assert.Equal([10, 10, 10, -50], Enumerable.Range(0, 4).Select(Only(built).Index.CompositionOffset));
        var finding = Assert.Single(built.Findings.Items, f => f.RuleId == TableRules.CttsCountMismatch.Id);
        Assert.Contains("describe no sample", finding.Message);
        Assert.Contains(finding.Evidence!, e => e is { Name: "surplus-smallest-offset", Value: "-50" });

        // The one sample that does have the negative offset is the one the validator counts.
        var negative = Assert.Single(TestPipeline.Run(data).Of("time.negative-composition-offset"));
        Assert.StartsWith("1 samples have a negative composition offset", negative.Message);
    }

    [Fact]
    public void Offsets_in_surplus_ctts_entries_lead_to_no_conclusion_about_the_samples()
    {
        byte[] Four(byte version, params (uint Count, uint Offset)[] ctts) =>
            Movie(Stts((4, 10)), Ctts(version, ctts), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1), Stco(100));

        // Negative, wrapped and absurdly large offsets, each once in an entry past the last sample and once on a real sample.
        var surplusNegative = TestPipeline.Run(Four(1, (4, 10), (3, 0xFFFFFFCEu)));
        var sampleNegative = TestPipeline.Run(Four(1, (3, 10), (1, 0xFFFFFFCEu)));
        var surplusWrapped = TestPipeline.Run(Four(0, (4, 10), (3, 0xFFFFFFCEu)));
        var sampleWrapped = TestPipeline.Run(Four(0, (3, 10), (1, 0xFFFFFFCEu)));
        var surplusLarge = TestPipeline.Run(Four(1, (4, 10), (3, 0x7FFFFFFFu)));
        var sampleLarge = TestPipeline.Run(Four(1, (3, 10), (1, 0x7FFFFFFFu)));

        Assert.DoesNotContain("time.negative-composition-offset", surplusNegative.ValidationRules);
        Assert.Contains("time.negative-composition-offset", sampleNegative.ValidationRules);
        Assert.DoesNotContain("time.ctts-v0-signed", surplusWrapped.ValidationRules);
        Assert.Contains("time.ctts-v0-signed", sampleWrapped.ValidationRules);
        Assert.DoesNotContain("time.ctts-large", surplusLarge.ValidationRules);
        Assert.Contains("time.ctts-large", sampleLarge.ValidationRules);

        // The range of the track is that of its samples; the table's own range is still there to look at.
        var stats = surplusLarge.Index.Tracks[0].Stats;
        Assert.Equal((10, 10), (stats.CompositionMin, stats.CompositionMax));
        Assert.Equal((10, int.MaxValue), (stats.CttsMin, stats.CttsMax));
        Assert.Equal((int.MaxValue, int.MaxValue), (stats.CttsSurplusMin, stats.CttsSurplusMax));
    }

    [Fact]
    public void Samples_ctts_does_not_reach_count_as_offset_zero_in_the_range_of_the_track()
    {
        var stats = Only(Build(Movie(Stts((4, 10)), Ctts(0, (3, 10)), Stsc((1, 4, 1)), Stsz(1, 1, 1, 1), Stco(100)))).Stats;

        Assert.Equal((3UL, 0UL), (stats.CttsAppliedSamples, stats.CttsSurplusSamples));
        Assert.Equal((0, 10), (stats.CompositionMin, stats.CompositionMax));
    }

    [Fact]
    public void A_per_track_sample_cap_ends_in_partial_coverage_with_complete_totals()
    {
        var built = Build(
            Movie(Stts((10, 3)), Stsc((1, 10, 1)), Stsz(1, 1, 1, 1, 1, 1, 1, 1, 1, 1), Stco(10)),
            new IndexLimits(MaxSamplesPerTrack: 4));

        var result = Only(built);
        Assert.Equal(4, result.Index.Count);
        Assert.Equal(10, result.Index.DeclaredCount);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("sample-cap", result.Coverage.Reason);
        Assert.Equal(10UL, result.Stats.SttsSamples);
        Assert.Equal((UInt128)30, result.Stats.SttsDuration);
        Assert.Empty(built.Findings.Items);
    }

    [Fact]
    public void The_file_wide_sample_allowance_is_shared_and_unused_samples_are_handed_back()
    {
        var data = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var built = Build(data, fileQuota: 70);

        var video = built.Tracks[0];
        var audio = built.Tracks[1];
        Assert.Equal(CoverageState.Complete, video.Coverage.State);
        Assert.Equal(60, video.Index.Count);
        Assert.Equal(CoverageState.Partial, audio.Coverage.State);
        Assert.Equal("sample-cap", audio.Coverage.Reason);
        Assert.Equal(10, audio.Index.Count);

        var quota = new SampleQuota(100);
        Assert.Equal(60, quota.Take(60));
        Assert.Equal(40, quota.Take(500));
        Assert.Equal(0, quota.Take(1));
        quota.Return(25);
        Assert.Equal(25, quota.Remaining);
    }

    [Fact]
    public void An_exhausted_file_allowance_leaves_a_later_track_with_partial_coverage_and_no_samples()
    {
        var built = Build(TestFiles.FixtureBytes("avc_aac_bframes.mp4"), fileQuota: 60);

        Assert.Equal(60, built.Tracks[0].Index.Count);
        Assert.Equal(0, built.Tracks[1].Index.Count);
        Assert.Equal("sample-cap", built.Tracks[1].Coverage.Reason);
    }

    [Fact]
    public void A_hostile_sample_count_is_capped_without_allocating_for_it()
    {
        var built = Build(
            Movie(Stts((uint.MaxValue, 1)), Stsc((1, uint.MaxValue, 1)), StszConstant(1, uint.MaxValue), Stco(10)),
            new IndexLimits(MaxSamplesPerTrack: 5000));

        var result = Only(built);
        Assert.Equal(5000, result.Index.Count);
        Assert.Equal(uint.MaxValue, (uint)result.Index.DeclaredCount);
        Assert.Equal("sample-cap", result.Coverage.Reason);
        Assert.Equal(1, result.Index.ChunkCount);
    }

    [Fact]
    public void Running_out_of_state_budget_is_partial_coverage_not_an_exception()
    {
        var budget = new AnalysisBudget(TimeSpan.FromDays(1), long.MaxValue, 1000, CancellationToken.None);
        var built = Build(Movie(Stts((6, 1)), Stsc((1, 6, 1)), Stsz(1, 1, 1, 1, 1, 1), Stco(10)), indexBudget: budget);

        var result = Only(built);
        Assert.Equal(0, result.Index.Count);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("state-budget", result.Coverage.Reason);
    }

    private static byte[] LongTrack() =>
        Movie(Stts((10_000, 1)), Stsc((1, 10_000, 1)), StszConstant(1, 10_000), Stco(10));

    [Fact]
    public void An_expired_time_budget_stops_placement_at_the_next_poll()
    {
        var budget = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, CancellationToken.None);
        var built = Build(LongTrack(), indexBudget: budget);

        var result = Only(built);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("time-budget", result.Coverage.Reason);
        Assert.Equal(4096, result.Index.Count);
        Assert.Equal(10_000, result.Index.DeclaredCount);
    }

    [Fact]
    public void Caller_cancellation_propagates_instead_of_being_reported_as_a_budget()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var budget = AnalysisBudget.Unlimited(cancel.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => Build(LongTrack(), indexBudget: budget));
    }

    [Fact]
    public void Empty_moov_tables_of_a_fragmented_movie_are_not_reported_and_its_samples_come_from_the_track_runs()
    {
        var built = Build(TestFiles.FixtureBytes("avc_fragmented.mp4"));

        Assert.True(built.Movie.IsFragmented);
        Assert.Empty(built.Findings.Items);
        Assert.All(built.Tracks, t =>
        {
            Assert.Equal(CoverageState.Complete, t.Coverage.State);
            Assert.Equal(0, t.Stats.DeclaredSamples);
            Assert.True(t.Index.Count > 0);
            Assert.Equal(t.Index.Count, t.Stats.FragmentSamples);
            Assert.Equal(t.Index.Count, t.Index.DeclaredCount);
            Assert.All(Enumerable.Range(0, t.Index.ChunkCount), c => Assert.True(t.Index.Chunk(c).IsFragmentRun));
        });
    }

    // ---- real files against the ffprobe oracle --------------------------------------------------------------------

    private sealed record Packet(long Pts, long Dts, long Duration, uint Size, long Pos, bool Key);

    private static Dictionary<int, List<Packet>> OraclePackets(string fixture)
    {
        static long Num(string text) =>
            long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : long.MinValue;

        var streams = new Dictionary<int, List<Packet>>();
        foreach (var line in File.ReadLines(TestFiles.Fixture(Path.GetFileNameWithoutExtension(fixture) + ".raw.packets.csv")))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var f = line.Split(',');
            var stream = int.Parse(f[0], CultureInfo.InvariantCulture);
            if (!streams.TryGetValue(stream, out var list)) streams[stream] = list = [];
            list.Add(new Packet(Num(f[1]), Num(f[2]), Num(f[3]), (uint)Num(f[4]), Num(f[5]), f[6].StartsWith('K')));
        }
        return streams;
    }

    [Theory]
    [MemberData(nameof(MovieParserTests.Fixtures), MemberType = typeof(MovieParserTests))]
    public void Healthy_fixture_index_matches_the_ffprobe_packets(string fixture)
    {
        var built = Build(TestFiles.FixtureBytes(fixture));
        Assert.Empty(built.Findings.Items);
        Assert.All(built.Tracks, t => Assert.Equal(CoverageState.Complete, t.Coverage.State));
        if (built.Movie.IsFragmented && built.Movie.MoofCount == 0)
        {
            // An initialization segment: the tracks are declared, their samples live in separate media segments.
            Assert.All(built.Tracks, t => Assert.Equal(0, t.Index.Count));
            return;
        }

        var oracle = OraclePackets(fixture);
        foreach (var track in built.Tracks)
        {
            Assert.True(oracle.TryGetValue(track.Track.Ordinal - 1, out var packets), $"no oracle packets for track {track.Track.Ordinal}");
            var index = track.Index;
            Assert.Equal(packets!.Count, index.Count);

            // FFmpeg rebases negative-ctts tracks even with edits disabled; DTS and CTS can shift independently.
            var dtsShift = index.Dts(0) - packets[0].Dts;
            var ctsShift = index.Cts(0) - packets[0].Pts;
            for (var i = 0; i < packets.Count; i++)
            {
                var where = $"{fixture} track {track.Track.Ordinal} sample {i + 1}";
                Assert.True(packets[i].Size == index.Size(i), $"size of {where}");
                Assert.True(packets[i].Pos == index.Offset(i), $"offset of {where}");
                Assert.True(dtsShift == index.Dts(i) - packets[i].Dts, $"dts of {where}");
                Assert.True(ctsShift == index.Cts(i) - packets[i].Pts, $"pts of {where}");
                Assert.True(packets[i].Key == index.IsSync(i), $"sync flag of {where}");
                if (i < packets.Count - 1) Assert.True(packets[i].Duration == index.Duration(i), $"duration of {where}");
            }
            AssertConsistent(track);
        }
    }

    private static void AssertConsistent(TrackIndexResult result)
    {
        var index = result.Index;
        Assert.True(index.Count <= Math.Max(index.DeclaredCount, 0));
        long placed = 0;
        for (var chunk = 0; chunk < index.ChunkCount; chunk++)
        {
            var info = index.Chunk(chunk);
            Assert.Equal(placed, info.FirstSample);
            Assert.True(info.SampleCount >= 0);
            if (info.SampleCount > 0) Assert.Equal(info.Offset, index.Offset(info.FirstSample));
            for (var k = 0; k < info.SampleCount; k++) Assert.Equal(chunk, index.ChunkOf(info.FirstSample + k));
            placed += info.SampleCount;
        }
        if (index.ChunkCount > 0) Assert.Equal(index.Count, placed);

        ulong bytes = 0;
        UInt128 duration = 0;
        for (var i = 0; i < index.Count; i++)
        {
            Assert.True(index.Offset(i) >= 0);
            if (i > 0) Assert.True(index.Dts(i) >= index.Dts(i - 1));
            bytes += index.Size(i);
            duration += index.Duration(i);
        }
        Assert.Equal(bytes, result.Stats.PlacedBytes);
        // Σstts covers the whole table, so it only equals the indexed durations when the table covers no extra samples.
        if (result.Coverage.State == CoverageState.Complete && result.Stats.HasStts && result.Stats.SttsSamples == (ulong)index.Count)
            Assert.Equal(duration, result.Stats.SttsDuration);
        if (result.Coverage.State == CoverageState.Partial) Assert.False(string.IsNullOrEmpty(result.Coverage.Reason));
    }

    // ---- damaged real files -------------------------------------------------------------------------------------

    private static byte[] Patched(string fixture, string type, int occurrence, int payloadOffset, uint value)
    {
        var data = TestFiles.FixtureBytes(fixture);
        var node = Build(data).Tree.Nodes.Where(n => n.Type == type).ElementAt(occurrence);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan((int)node.PayloadOffset + payloadOffset), value);
        return data;
    }

    [Fact]
    public void A_size_table_one_sample_short_is_reported_from_every_table_that_disagrees()
    {
        // stsz sample_count 60 -> 59 for the video track.
        var built = Build(Patched("avc_aac_bframes.mp4", "stsz", 0, 8, 59));

        Assert.Equal([TableRules.CttsCountMismatch.Id, TableRules.StscSampleMismatch.Id, TableRules.SttsCountMismatch.Id], Rules(built));
        Assert.Equal(59, built.Tracks[0].Index.Count);
        Assert.Equal(105, built.Tracks[1].Index.Count);
        Assert.Equal(Severity.Warning, built.Findings.Items.Single(f => f.RuleId == TableRules.SttsCountMismatch.Id).Severity);
        Assert.Equal(Severity.Info, built.Findings.Items.Single(f => f.RuleId == TableRules.CttsCountMismatch.Id).Severity);
    }

    [Fact]
    public void A_size_count_beyond_the_table_adds_no_second_finding_when_the_other_tables_agree_with_what_is_stored()
    {
        // stsz sample_count 60 -> 61 with only 60 entries present: the count/payload finding comes from the movie parser.
        var built = Build(Patched("avc_aac_bframes.mp4", "stsz", 0, 8, 61));

        Assert.Empty(built.Findings.Items);
        var video = built.Tracks[0];
        Assert.Equal(60, video.Index.Count);
        Assert.Equal(61, video.Index.DeclaredCount);
        Assert.Equal(CoverageState.Complete, video.Coverage.State);
    }

    [Fact]
    public void Bad_sync_sample_numbers_in_a_real_file_are_flagged_with_the_entry_position()
    {
        var data = Patched("avc_aac_bframes.mp4", "stss", 0, 8, 0);
        var built = Build(data);

        var finding = Assert.Single(built.Findings.Items);
        Assert.Equal(TableRules.StssRange.Id, finding.RuleId);
        var stss = built.Tree.Nodes.First(n => n.Type == "stss");
        Assert.Equal(stss.PayloadOffset + 8, finding.Offset);
        Assert.Equal(EntityKey.Box(stss.Index), finding.Subject);
        Assert.False(built.Tracks[0].Index.IsSync(0));
    }

    [Fact]
    public void A_chunk_offset_table_that_lost_its_name_leaves_the_track_unindexed()
    {
        var data = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var stco = Build(data).Tree.Nodes.First(n => n.Type == "stco");
        "free"u8.CopyTo(data.AsSpan((int)stco.Offset + 4));

        var built = Build(data);

        Assert.Equal(0, built.Tracks[0].Index.Count);
        Assert.Equal("tables-missing", built.Tracks[0].Coverage.Reason);
        Assert.Equal(105, built.Tracks[1].Index.Count);
        Assert.Equal(TableRules.Missing.Id, Assert.Single(built.Findings.Items).RuleId);
    }

    [Theory]
    [InlineData("avc_aac_bframes.mp4")]
    [InlineData("avc_vfr_gaps.mp4")]
    [InlineData("aac_only.m4a")]
    [InlineData("avc_aac_quicktime.mov")]
    [InlineData("avc_open_gop.mp4")]
    public void Random_corruption_of_the_movie_box_never_throws_and_leaves_a_consistent_index(string fixture)
    {
        var original = TestFiles.FixtureBytes(fixture);
        var moov = Build(original).Tree.Nodes.First(n => n.Type == "moov");
        var random = new Random(20260607);
        var limits = new IndexLimits(MaxSamplesPerTrack: 200_000, MaxSamplesPerFile: 400_000, MaxChunksPerTrack: 200_000);

        for (var round = 0; round < 200; round++)
        {
            var data = (byte[])original.Clone();
            for (var flips = random.Next(1, 6); flips > 0; flips--)
                data[random.Next((int)moov.PayloadOffset, (int)moov.End)] = (byte)random.Next(256);

            var built = Build(data, limits);

            foreach (var track in built.Tracks) AssertConsistent(track);
        }
    }
}
