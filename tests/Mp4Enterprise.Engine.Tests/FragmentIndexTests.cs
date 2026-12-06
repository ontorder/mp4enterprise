using System.Text;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Navigation;
using Mp4Enterprise.Engine.Validate;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// S08: samples of self-contained fragmented files are resolved from moof/traf/tfhd/tfdt/trun. Builder files are checked
/// against the independent <see cref="Mp4TableReader"/>; hand-written fragments cover the inheritance, addressing, timing
/// and damage cases the builder never produces.
/// </summary>
public sealed class FragmentIndexTests
{
    private const uint DefaultBaseIsMoof = 0x020000;
    private const uint DurationIsEmpty = 0x010000;
    private const uint SyncFlags = 0x02000000;
    private const uint NonSyncFlags = 0x01010000;

    // ---- hand-written fragments -----------------------------------------------------------------------------------

    private sealed record Run
    {
        public uint[] Sizes { get; init; } = [100, 100];
        public uint[]? Durations { get; init; } = [512, 512];
        public uint[]? Flags { get; init; }
        public int[]? Compositions { get; init; }
        public int Version { get; init; }
        public bool SizesPresent { get; init; } = true;
        public bool DataOffsetPresent { get; init; } = true;
        /// <summary>Explicit data_offset; null = the offset that points at this run's bytes in the mdat that follows.</summary>
        public int? DataOffset { get; init; }
        public uint? FirstFlags { get; init; }
    }

    private sealed record Traf
    {
        public uint TrackId { get; init; } = 1;
        public Run[] Runs { get; init; } = [new()];
        public ulong? Tfdt { get; init; }
        public uint Flags { get; init; } = DefaultBaseIsMoof;
        public ulong? BaseDataOffset { get; init; }
        public uint? Description { get; init; }
        public uint? DefaultDuration { get; init; }
        public uint? DefaultSize { get; init; }
        public uint? DefaultFlags { get; init; }
        public bool Header { get; init; } = true;
    }

    /// <summary>An init segment (ftyp + moov with mvex/trex, empty tables) of video tracks with ids 1..n at timescale 12800.</summary>
    private static byte[] Init(int tracks = 1, string? brand = null, long? mehd = null, bool emptyStss = false, byte[]? stts = null, byte[]? ctts = null)
    {
        var spec = new Mp4Spec { Fragments = new Mp4FragmentSpec { MehdDuration = mehd }, Brand = brand };
        for (var t = 0; t < tracks; t++)
        {
            var track = Mp4TrackSpec.Video(4);
            if (emptyStss) track.StssMode = Mp4TableMode.Force;
            if (stts is not null) track.Raw["stts"] = stts;
            if (ctts is not null) track.Raw["ctts"] = ctts;
            spec.Tracks.Add(track);
        }
        return Mp4Builder.BuildInit(spec).Bytes;
    }

    /// <summary>Appends one moof + mdat per element of <paramref name="fragments"/>; sequence numbers count from 1.</summary>
    private static byte[] File(byte[] init, params Traf[][] fragments)
    {
        var file = init;
        for (var f = 0; f < fragments.Length; f++) file = TestFiles.Join(file, Fragment(file.Length, (uint)f + 1, fragments[f]));
        return file;
    }

    /// <summary>A moof at file offset <paramref name="at"/> followed by an mdat that holds the bytes of every run, in traf/run order.</summary>
    private static byte[] Fragment(long at, uint sequence, params Traf[] trafs)
    {
        var probe = Moof(at, sequence, trafs, null);
        var starts = new List<long>();
        var cursor = at + probe.Length + 8;
        var payload = new List<byte>();
        foreach (var run in trafs.SelectMany(t => t.Runs))
        {
            starts.Add(cursor);
            foreach (var size in run.Sizes)
            {
                for (var i = 0; i < size; i++) payload.Add((byte)(1 + (cursor + i) % 251));
                cursor += size;
            }
        }
        return TestFiles.Join(Moof(at, sequence, trafs, starts), TestFiles.Box("mdat", [.. payload]));
    }

    private static byte[] Moof(long at, uint sequence, Traf[] trafs, List<long>? starts)
    {
        var w = new BoxWriter(at);
        w.Begin("moof");
        w.FullBegin("mfhd", 0, 0);
        w.U32(sequence);
        w.End();
        var k = 0;
        foreach (var traf in trafs)
        {
            w.Begin("traf");
            if (traf.Header)
            {
                var flags = traf.Flags | (traf.BaseDataOffset is null ? 0 : 0x1u) | (traf.Description is null ? 0 : 0x2u)
                    | (traf.DefaultDuration is null ? 0 : 0x8u) | (traf.DefaultSize is null ? 0 : 0x10u) | (traf.DefaultFlags is null ? 0 : 0x20u);
                w.FullBegin("tfhd", 0, (int)flags);
                w.U32(traf.TrackId);
                if (traf.BaseDataOffset is { } b) w.U64(b);
                if (traf.Description is { } d) w.U32(d);
                if (traf.DefaultDuration is { } dd) w.U32(dd);
                if (traf.DefaultSize is { } ds) w.U32(ds);
                if (traf.DefaultFlags is { } df) w.U32(df);
                w.End();
            }
            if (traf.Tfdt is { } tfdt)
            {
                w.FullBegin("tfdt", 1, 0);
                w.U64(tfdt);
                w.End();
            }
            foreach (var run in traf.Runs)
            {
                var flags = (run.DataOffsetPresent ? 0x1 : 0) | (run.FirstFlags is null ? 0 : 0x4) | (run.Durations is null ? 0 : 0x100)
                    | (run.SizesPresent ? 0x200 : 0) | (run.Flags is null ? 0 : 0x400) | (run.Compositions is null ? 0 : 0x800);
                w.FullBegin("trun", run.Version, flags);
                w.U32(run.Sizes.Length);
                if (run.DataOffsetPresent)
                {
                    var baseAt = traf.BaseDataOffset is { } explicitBase ? (long)explicitBase : at;
                    w.I32(run.DataOffset ?? (int)((starts?[k] ?? 0) - baseAt));
                }
                if (run.FirstFlags is { } first) w.U32(first);
                for (var i = 0; i < run.Sizes.Length; i++)
                {
                    if (run.Durations is { } durations) w.U32(durations[i]);
                    if (run.SizesPresent) w.U32(run.Sizes[i]);
                    if (run.Flags is { } sampleFlags) w.U32(sampleFlags[i]);
                    if (run.Compositions is { } compositions) w.I32(compositions[i]);
                }
                w.End();
                k++;
            }
            w.End();
        }
        w.End();
        return w.ToArray();
    }

    /// <summary>Renames every box of type <paramref name="from"/> to <paramref name="to"/> (same size), e.g. to drop tfdt or trex.</summary>
    private static byte[] Renamed(byte[] file, string from, string to)
    {
        var copy = (byte[])file.Clone();
        foreach (var box in Mp4BoxWalker.Walk(copy).Where(b => b.Type == from))
            Encoding.Latin1.GetBytes(to).CopyTo(copy, (int)box.Offset + 4);
        return copy;
    }

    private static CoverageEntry Fragments(Analyzed analyzed) => analyzed.Index.Coverage.Single(c => c.Scope == FragmentIndexer.Scope);

    private static string[] IndexRules(Analyzed analyzed) =>
        analyzed.Index.Findings.Items.Select(f => f.RuleId).Distinct().Order(StringComparer.Ordinal).ToArray();

    private static Finding IndexFinding(Analyzed analyzed, string rule) => Assert.Single(analyzed.Index.Findings.Items, f => f.RuleId == rule);

    private static ITrackIndex Track(Analyzed analyzed, int ordinal = 1) => analyzed.Index.Tracks[ordinal - 1].Index;

    private static long MdatPayload(Analyzed analyzed, int which = 0) =>
        analyzed.Tree.TopLevel().Select(i => analyzed.Tree[i]).Where(n => n.Type == "mdat").ElementAt(which).PayloadOffset;

    // ---- builder files against the independent reader ---------------------------------------------------------------

    public static TheoryData<string> Variants() => new() { "video", "video+audio", "bframes", "tfdt-v1", "cmaf", "one-sample-fragments" };

    private static Mp4Spec Variant(string name)
    {
        var fragments = new Mp4FragmentSpec { SamplesPerFragment = 5 };
        var spec = new Mp4Spec { Fragments = fragments };
        switch (name)
        {
            case "video":
                spec.Tracks.Add(Mp4TrackSpec.Video(24));
                break;
            case "video+audio":
                spec.Tracks.Add(Mp4TrackSpec.Video(24));
                spec.Tracks.Add(Mp4TrackSpec.Audio(40));
                fragments.SamplesPerFragment = 8;
                break;
            case "bframes":
                spec.Tracks.Add(Mp4TrackSpec.Video(24, reorderBFrames: 2));
                break;
            case "tfdt-v1":
                spec.Tracks.Add(Mp4TrackSpec.Video(24));
                fragments.TfdtVersion1 = true;
                break;
            case "cmaf":
                spec.Tracks.Add(Mp4TrackSpec.Video(24));
                spec.Tracks.Add(Mp4TrackSpec.Audio(40));
                fragments.Cmaf = true;
                fragments.StypBrand = "cmfc";
                fragments.StypCompatibleBrands.Clear();
                fragments.StypCompatibleBrands.AddRange(["cmfc", "iso6"]);
                break;
            case "one-sample-fragments":
                spec.Tracks.Add(Mp4TrackSpec.Video(6));
                spec.Tracks.Add(Mp4TrackSpec.Audio(6));
                fragments.SamplesPerFragment = 1;
                break;
            default:
                throw new ArgumentException(name);
        }
        return spec;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void Builder_fragments_resolve_to_the_samples_the_independent_reader_finds(string variant)
    {
        var built = Mp4Builder.Build(Variant(variant));
        var analyzed = TestPipeline.Run(built.Bytes);
        var expected = Mp4TableReader.Read(built.Bytes);

        Assert.DoesNotContain(analyzed.Everything, f => f.Severity >= Severity.Warning);
        Assert.Equal(CoverageState.Complete, Fragments(analyzed).State);
        for (var t = 0; t < analyzed.Index.Tracks.Count; t++)
        {
            var result = analyzed.Index.Tracks[t];
            var index = result.Index;
            var samples = expected.Where(s => s.Track == t).ToList();
            Assert.Equal(CoverageState.Complete, result.Coverage.State);
            Assert.Equal(samples.Count, index.Count);
            Assert.Equal(samples.Count, index.DeclaredCount);
            Assert.Equal(samples.Count, result.Stats.FragmentSamples);
            for (var i = 0; i < samples.Count; i++)
            {
                var where = $"{variant} track {t + 1} sample {i + 1}";
                Assert.True(samples[i].Offset == index.Offset(i), $"offset of {where}");
                Assert.True(samples[i].Size == index.Size(i), $"size of {where}");
                Assert.True(samples[i].Dts == index.Dts(i), $"dts of {where}");
                Assert.True(samples[i].Cts == index.Cts(i), $"cts of {where}");
                Assert.True(samples[i].Duration == index.Duration(i), $"duration of {where}");
                Assert.True(samples[i].IsSync == index.IsSync(i), $"sync of {where}");
                Assert.True(samples[i].EntryIndex == index.DescriptionIndex(i), $"entry of {where}");
            }

            // One index run per trun of the track, each pointing back at its box.
            var runs = Enumerable.Range(0, index.ChunkCount).Select(index.Chunk).ToList();
            Assert.All(runs, r => Assert.Equal("trun", analyzed.Tree[r.RunBox].Type));
            Assert.Equal(samples.Select(s => s.Chunk).Distinct().Count(), runs.Count);
            Assert.Equal(samples.Sum(s => s.Duration), (long)result.Stats.TotalDuration);
        }
    }

    [Fact]
    public void A_fragmented_file_opens_completed_with_its_bitstream_examined()
    {
        var bytes = TestFiles.FixtureBytes("avc_fragmented.mp4");
        using var source = new MemoryMediaSource(bytes);
        var snapshot = OpenMediaPipeline.Run(source, new FileIdentity("memory", bytes.Length, DateTime.UnixEpoch), AnalysisOptions.Default, AnalyzerRegistry.Default);

        Assert.Equal(InspectionState.Completed, snapshot.State);
        Assert.All(snapshot.Bitstreams.Where(b => b.Analyzer is not null), b =>
            Assert.DoesNotContain(b.Coverage, c => c.Reason == "no-samples"));
        Assert.Contains(snapshot.Bitstreams, b => b.Analyzer is not null);
        Assert.All(snapshot.Statistics, s => Assert.True(s.Samples > 0 && s.DurationSeconds > 0));
    }

    // ---- resolution rules -------------------------------------------------------------------------------------------

    [Fact]
    public void Samples_inherit_trun_then_tfhd_then_trex_values_and_first_sample_flags_apply_to_the_first_sample_only()
    {
        var traf = new Traf
        {
            DefaultDuration = 400,
            DefaultSize = 50,
            DefaultFlags = NonSyncFlags,
            Runs = [new Run { Sizes = [50, 50, 50], Durations = null, SizesPresent = false, FirstFlags = SyncFlags }]
        };
        var analyzed = TestPipeline.Run(File(Init(), [traf]));
        var index = Track(analyzed);

        Assert.Empty(IndexRules(analyzed));
        Assert.Equal(3, index.Count);
        Assert.Equal([0L, 400, 800], Enumerable.Range(0, 3).Select(index.Dts));
        Assert.All(Enumerable.Range(0, 3), i => Assert.Equal(50u, index.Size(i)));
        Assert.Equal([true, false, false], Enumerable.Range(0, 3).Select(index.IsSync));
        Assert.True(analyzed.Index.Tracks[0].Stats.FragmentFlagsKnown);
    }

    [Fact]
    public void Without_default_base_is_moof_a_later_traf_and_a_run_without_data_offset_continue_after_the_previous_data()
    {
        var first = new Traf
        {
            TrackId = 1,
            Flags = 0,
            Runs = [new Run { Sizes = [10, 20] }, new Run { Sizes = [30], Durations = [512], DataOffsetPresent = false }]
        };
        var second = new Traf { TrackId = 2, Flags = 0, Runs = [new Run { Sizes = [40, 50], DataOffsetPresent = false }] };
        var analyzed = TestPipeline.Run(File(Init(2), [first, second]));
        var data = MdatPayload(analyzed);

        Assert.Empty(IndexRules(analyzed));
        Assert.Equal([data, data + 10, data + 30], Enumerable.Range(0, 3).Select(Track(analyzed, 1).Offset));
        Assert.Equal([data + 60, data + 100], Enumerable.Range(0, 2).Select(Track(analyzed, 2).Offset));
        Assert.Equal(2, Track(analyzed, 1).ChunkCount);
        Assert.Equal(CoverageState.Complete, Fragments(analyzed).State);
    }

    [Fact]
    public void An_explicit_base_data_offset_addresses_the_data_from_that_position()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { Flags = 0, BaseDataOffset = 0 }]));

        Assert.Empty(IndexRules(analyzed));
        Assert.Equal(MdatPayload(analyzed), Track(analyzed).Offset(0));
    }

    [Fact]
    public void Fragments_after_the_moov_samples_continue_their_numbering_and_decode_time()
    {
        var movie = new MovieSpec { Tracks = [TrackSpec.Video()], Fragmented = true }.Build();
        var analyzed = TestPipeline.Run(TestFiles.Join(movie, Fragment(movie.Length, 1, new Traf())));
        var result = analyzed.Index.Tracks[0];
        var index = result.Index;
        var moovSamples = result.Stats.DeclaredSamples;

        Assert.Equal(moovSamples + 2, index.Count);
        Assert.Equal(2, result.Stats.FragmentSamples);
        Assert.False(index.Chunk(0).IsFragmentRun);
        Assert.True(index.Chunk(index.ChunkCount - 1).IsFragmentRun);
        Assert.Equal(index.Dts((int)moovSamples - 1) + index.Duration((int)moovSamples - 1), index.Dts((int)moovSamples));
        Assert.Equal(CoverageState.Complete, result.Coverage.State);
    }

    [Fact]
    public void A_tfdt_gap_is_informational_a_tfdt_going_back_is_a_warning_and_tfdt_sets_the_decode_time()
    {
        var analyzed = TestPipeline.Run(File(Init(),
            [new Traf { Tfdt = 0 }],
            [new Traf { Tfdt = 5000 }],
            [new Traf { Tfdt = 100 }]));
        var index = Track(analyzed);
        var jumps = analyzed.Index.Findings.Items.Where(f => f.RuleId == FragmentRules.DecodeTimeJump.Id).ToList();

        Assert.Equal([0L, 512, 5000, 5512, 100, 612], Enumerable.Range(0, 6).Select(index.Dts));
        Assert.Equal([Severity.Info, Severity.Warning], jumps.Select(f => f.Severity));
    }

    [Fact]
    public void Run_level_time_facts_are_reported_like_their_table_counterparts()
    {
        var analyzed = TestPipeline.Run(File(Init(),
            [new Traf { Runs = [new Run { Compositions = [-512, 0], Version = 0 }] }],
            [new Traf { Runs = [new Run { Compositions = [-1024, 0], Version = 1 }] }]));

        Assert.Equal(["time.ctts-v0-signed", "time.negative-composition-offset"], IndexRules(analyzed));
        Assert.Equal(-512, Track(analyzed).CompositionOffset(0));
    }

    // ---- damage and its coverage ----------------------------------------------------------------------------------

    [Fact]
    public void A_fragment_of_an_unknown_track_is_reported_and_its_samples_are_counted_as_unattributed()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { TrackId = 9 }]));

        Assert.Equal([FragmentRules.UnknownTrack.Id], IndexRules(analyzed));
        Assert.Equal(0, Track(analyzed).Count);
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
        Assert.Equal("samples-unattributed", Fragments(analyzed).Reason);
        // The media data those samples occupy is unaccounted for, so its layout was not judged either.
        Assert.Equal((CoverageState.Partial, "index-incomplete"), (analyzed.Coverage("chunk-layout").State, analyzed.Coverage("chunk-layout").Reason));
    }

    [Fact]
    public void A_traf_without_tfhd_is_reported()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { Header = false }]));

        Assert.Equal([FragmentRules.TfhdMissing.Id], IndexRules(analyzed));
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
    }

    [Fact]
    public void A_size_or_duration_with_no_source_leaves_the_run_unindexed_and_later_samples_wait_for_a_tfdt()
    {
        var init = Renamed(Init(), "trex", "free");
        var declared = new Traf { Description = 1, DefaultFlags = SyncFlags };
        var analyzed = TestPipeline.Run(File(init,
            [declared with { Runs = [new Run { SizesPresent = false }] }],
            [declared with { Runs = [new Run { Durations = null }] }],
            [declared],
            [declared with { Tfdt = 4096 }]));
        var result = analyzed.Index.Tracks[0];
        var missing = analyzed.Index.Findings.Items.Where(f => f.RuleId == FragmentRules.MissingDefault.Id).ToList();

        // No size: not located. No duration: not timed, and the fragment after it has no tfdt to restore the decode time.
        Assert.Equal([Severity.Error, Severity.Error], missing.Select(f => f.Severity));
        Assert.Equal([4096L, 4608], Enumerable.Range(0, result.Index.Count).Select(result.Index.Dts));
        Assert.All(Enumerable.Range(0, result.Index.Count), i => Assert.Equal(512u, result.Index.Duration(i)));
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("samples-unplaced", result.Coverage.Reason);
        Assert.Equal(8, result.Index.DeclaredCount);
    }

    [Fact]
    public void A_sample_description_index_outside_stsd_is_reported()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { Description = 3 }]));

        Assert.Equal([FragmentRules.DescriptionIndex.Id], IndexRules(analyzed));
        Assert.Equal(3, Track(analyzed).DescriptionIndex(0));
    }

    [Fact]
    public void Sequence_numbers_that_do_not_increase_are_reported()
    {
        var init = Init();
        var first = Fragment(init.Length, 2, new Traf());
        var file = TestFiles.Join(init, first, Fragment(init.Length + first.Length, 1, new Traf()));
        var analyzed = TestPipeline.Run(file);

        Assert.Equal([FragmentRules.SequenceOrder.Id], IndexRules(analyzed));
    }

    [Fact]
    public void First_sample_flags_together_with_sample_flags_are_reported_and_the_per_sample_value_wins()
    {
        var run = new Run { Flags = [NonSyncFlags, SyncFlags], FirstFlags = SyncFlags };
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { Runs = [run] }]));

        Assert.Equal([FragmentRules.FlagsConflict.Id], IndexRules(analyzed));
        Assert.False(Track(analyzed).IsSync(0));
    }

    [Fact]
    public void A_fragment_flagged_empty_that_lists_samples_is_reported_and_its_samples_are_indexed()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf { Flags = DefaultBaseIsMoof | DurationIsEmpty }]));

        Assert.Equal([FragmentRules.EmptyWithSamples.Id], IndexRules(analyzed));
        Assert.Equal(2, Track(analyzed).Count);
    }

    [Fact]
    public void A_data_offset_before_the_start_of_the_file_leaves_the_run_unindexed()
    {
        var init = Init();
        var analyzed = TestPipeline.Run(File(init, [new Traf { Runs = [new Run { DataOffset = -(init.Length + 100) }] }]));
        var result = analyzed.Index.Tracks[0];

        Assert.Equal([FragmentRules.DataOffsetInvalid.Id], IndexRules(analyzed));
        Assert.Equal(0, result.Index.Count);
        Assert.Equal("samples-unplaced", result.Coverage.Reason);
    }

    [Fact]
    public void Fragment_samples_cut_off_by_the_end_of_the_file_are_indexed_and_judged_by_the_position_checks()
    {
        var file = File(Init(), [new Traf()], [new Traf()]);
        var analyzed = TestPipeline.Run(file[..^50]);

        Assert.Equal(4, Track(analyzed).Count);
        Assert.Equal(CoverageState.Complete, analyzed.Index.Tracks[0].Coverage.State);
        Assert.Contains("table.offset-past-eof", analyzed.ValidationRules);
    }

    [Fact]
    public void A_track_run_cut_by_the_end_of_the_file_makes_the_fragment_coverage_partial()
    {
        var file = File(Init(), [new Traf()], [new Traf { Runs = [new Run { Sizes = [10, 10, 10, 10], Durations = [1, 1, 1, 1] }] }]);
        var layout = Mp4BoxWalker.Walk(file);
        var lastRun = layout.Last(b => b.Type == "trun");
        var analyzed = TestPipeline.Run(file[..(int)(lastRun.Offset + 8 + 8 + 4 + 12)]);
        var result = analyzed.Index.Tracks[0];

        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
        Assert.Equal("fragment-cut", Fragments(analyzed).Reason);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("run-cut", result.Coverage.Reason);
        Assert.Equal(3, result.Index.Count);
    }

    [Fact]
    public void A_media_segment_without_its_initialization_segment_is_explicitly_unresolved()
    {
        var analyzed = TestPipeline.Run(TestFiles.FixtureBytes("avc_aac_cmaf_segment.m4s"));
        var fragments = Fragments(analyzed);

        Assert.Equal(CoverageState.Skipped, fragments.State);
        Assert.Equal("missing-init", fragments.Reason);
        Assert.True(fragments.Degrades);
        Assert.Empty(analyzed.Index.Tracks);
    }

    [Fact]
    public void An_initialization_segment_has_nothing_to_resolve_and_says_so_without_degrading()
    {
        var analyzed = TestPipeline.Run(Init());
        var fragments = Fragments(analyzed);

        Assert.Equal(CoverageState.Skipped, fragments.State);
        Assert.Equal("no-fragments", fragments.Reason);
        Assert.False(fragments.Degrades);
        Assert.All(analyzed.Index.Tracks, t => Assert.Equal(CoverageState.Complete, t.Coverage.State));
    }

    // ---- profiles, limits and budgets -----------------------------------------------------------------------------

    [Theory]
    [InlineData("cmfc", true)]
    [InlineData("msdh", false)]
    public void A_missing_tfdt_is_a_finding_only_under_a_cmaf_brand(string brand, bool reported)
    {
        var fragments = new Mp4FragmentSpec { Cmaf = true, StypBrand = brand };
        fragments.StypCompatibleBrands.Clear();
        fragments.StypCompatibleBrands.Add(brand);
        var spec = new Mp4Spec { Fragments = fragments };
        spec.Tracks.Add(Mp4TrackSpec.Video(8));
        var built = Mp4Builder.Build(spec);
        var analyzed = TestPipeline.Run(Renamed(built.Bytes, "tfdt", "free"));
        var expected = Mp4TableReader.Read(built.Bytes);

        Assert.Equal(reported, IndexRules(analyzed).Contains(FragmentRules.CmafTfdtMissing.Id));
        Assert.Equal(expected.Select(s => s.Dts), Enumerable.Range(0, Track(analyzed).Count).Select(Track(analyzed).Dts));
    }

    [Fact]
    public void A_cmaf_fragment_that_does_not_address_its_data_from_the_moof_is_reported()
    {
        var analyzed = TestPipeline.Run(File(Init(brand: "cmfc"), [new Traf { Flags = 0, BaseDataOffset = 0, Tfdt = 0 }]));

        Assert.Equal([FragmentRules.CmafBaseOffset.Id], IndexRules(analyzed));
    }

    [Theory]
    [InlineData(960, false)]
    [InlineData(5000, true)]
    public void The_mehd_duration_is_compared_with_the_longest_track(long mehd, bool reported)
    {
        var spec = new Mp4Spec { Fragments = new Mp4FragmentSpec { MehdDuration = mehd } };
        spec.Tracks.Add(Mp4TrackSpec.Video(24));
        var analyzed = TestPipeline.Run(Mp4Builder.Build(spec).Bytes);

        Assert.Equal(reported, IndexRules(analyzed).Contains(FragmentRules.MehdDuration.Id));
    }

    [Fact]
    public void The_per_track_sample_cap_applies_across_fragments()
    {
        var spec = new Mp4Spec { Fragments = new Mp4FragmentSpec { SamplesPerFragment = 5 } };
        spec.Tracks.Add(Mp4TrackSpec.Video(24));
        var analyzed = TestPipeline.Run(Mp4Builder.Build(spec).Bytes, limits: new IndexLimits(MaxSamplesPerTrack: 7));
        var result = analyzed.Index.Tracks[0];

        Assert.Equal(7, result.Index.Count);
        Assert.Equal(24, result.Index.DeclaredCount);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("sample-cap", result.Coverage.Reason);
    }

    private static IndexResult IndexOnly(byte[] data, AnalysisBudget budget)
    {
        using var source = new MemoryMediaSource(data);
        var unlimited = AnalysisBudget.Unlimited();
        var scan = BoxScanner.Scan(source, unlimited, new FindingSink());
        var movie = MovieParser.Parse(source, scan.Tree, unlimited, new FindingSink()).Movie;
        return IndexStage.Run(movie, scan.Tree, source, budget);
    }

    [Fact]
    public void An_exhausted_read_budget_yields_partial_fragment_coverage_and_cancellation_propagates()
    {
        var spec = new Mp4Spec { Fragments = new Mp4FragmentSpec() };
        spec.Tracks.Add(Mp4TrackSpec.Video(24));
        var bytes = Mp4Builder.Build(spec).Bytes;

        var starved = IndexOnly(bytes, new AnalysisBudget(TimeSpan.FromMinutes(1), 1, long.MaxValue, default));
        var fragments = starved.Coverage.Single(c => c.Scope == FragmentIndexer.Scope);
        Assert.Equal(CoverageState.Partial, fragments.State);
        Assert.Equal("read-budget", fragments.Reason);
        Assert.False(starved.Tracks[0].TotalsComplete);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => IndexOnly(bytes, AnalysisBudget.Unlimited(cancel.Token)));
    }

    // ---- review regressions: uncertainty and discontinuities ------------------------------------------------------

    /// <summary>Sets bits of the 24-bit flags of the <paramref name="which"/>-th trun in place.</summary>
    private static byte[] WithTrunFlags(byte[] file, int which, uint set)
    {
        var copy = (byte[])file.Clone();
        var trun = Mp4BoxWalker.Walk(copy).Where(b => b.Type == "trun").ElementAt(which);
        var at = (int)trun.Offset + 9;
        var flags = ((uint)copy[at] << 16 | (uint)copy[at + 1] << 8 | copy[at + 2]) | set;
        (copy[at], copy[at + 1], copy[at + 2]) = ((byte)(flags >> 16), (byte)(flags >> 8), (byte)flags);
        return copy;
    }

    /// <summary>Overwrites the sample_count of the <paramref name="which"/>-th trun.</summary>
    private static byte[] WithTrunCount(byte[] file, int which, uint count)
    {
        var copy = (byte[])file.Clone();
        var trun = Mp4BoxWalker.Walk(copy).Where(b => b.Type == "trun").ElementAt(which);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan((int)trun.Offset + 12), count);
        return copy;
    }

    private static MediaSnapshot Open(byte[] bytes)
    {
        using var source = new MemoryMediaSource(bytes);
        return OpenMediaPipeline.Run(source, new FileIdentity("memory", bytes.Length, DateTime.UnixEpoch), AnalysisOptions.Default, AnalyzerRegistry.Default);
    }

    /// <summary>Cancels its token once a number of reads went through, to cancel in the middle of a stage.</summary>
    private sealed class CancelAfterReads(IMediaSource inner, int reads, CancellationTokenSource cancel) : IMediaSource
    {
        private int count;
        public int Reads => count;
        public string Path => inner.Path;
        public long Length => inner.Length;
        public int Read(long offset, Span<byte> destination)
        {
            if (++count == reads) cancel.Cancel();
            return inner.Read(offset, destination);
        }
        public void Dispose() { }
    }

    private static byte[] ManyShortRuns(int runs) =>
        File(Init(), [new Traf { Runs = [.. Enumerable.Range(0, runs).Select(_ => new Run { Sizes = [4], Durations = [1] })] }]);

    [Fact]
    public void The_budget_is_polled_between_short_runs_so_a_read_budget_cuts_them_off()
    {
        var bytes = ManyShortRuns(1000);
        var starved = IndexOnly(bytes, new AnalysisBudget(TimeSpan.FromMinutes(1), 5000, long.MaxValue, default));
        var fragments = starved.Coverage.Single(c => c.Scope == FragmentIndexer.Scope);

        Assert.Equal(CoverageState.Partial, fragments.State);
        Assert.Equal("read-budget", fragments.Reason);
        Assert.True(starved.Tracks[0].Index.Count < 1000);
        Assert.Equal(CoverageState.Partial, starved.Tracks[0].Coverage.State);
    }

    [Fact]
    public void Cancellation_in_the_middle_of_many_short_runs_stops_the_indexing()
    {
        var bytes = ManyShortRuns(1000);
        using var cancel = new CancellationTokenSource();
        using var raw = new MemoryMediaSource(bytes);
        var unlimited = AnalysisBudget.Unlimited();
        var scan = BoxScanner.Scan(raw, unlimited, new FindingSink());
        var movie = MovieParser.Parse(raw, scan.Tree, unlimited, new FindingSink()).Movie;
        var source = new CancelAfterReads(raw, 3, cancel);

        Assert.ThrowsAny<OperationCanceledException>(() => IndexStage.Run(movie, scan.Tree, source, AnalysisBudget.Unlimited(cancel.Token)));
    }

    [Fact]
    public void Runs_that_cannot_be_placed_still_move_the_decode_time_by_their_known_durations()
    {
        var init = Init();
        var analyzed = TestPipeline.Run(File(init,
            [new Traf { Tfdt = 0, Runs = [new Run { DataOffset = -(init.Length + 100) }, new Run()] }]));
        var index = Track(analyzed);

        Assert.Equal(2, index.Count);
        Assert.Equal([1024L, 1536], Enumerable.Range(0, 2).Select(index.Dts));
        Assert.Equal("samples-unplaced", analyzed.Index.Tracks[0].Coverage.Reason);
    }

    [Fact]
    public void A_decode_time_beyond_the_supported_range_is_not_replaced_and_the_samples_wait_for_the_next_tfdt()
    {
        var analyzed = TestPipeline.Run(File(Init(),
            [new Traf { Tfdt = (1UL << 63) + 100 }],
            [new Traf { Tfdt = 2048 }]));
        var result = analyzed.Index.Tracks[0];

        Assert.Equal([2048L, 2560], Enumerable.Range(0, result.Index.Count).Select(result.Index.Dts));
        Assert.Equal(4, result.Index.DeclaredCount);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("decode-time-unsupported", result.Coverage.Reason);
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
    }

    [Fact]
    public void Decode_time_going_back_keeps_every_second_and_sample_reachable_in_the_media_view()
    {
        var snapshot = Open(File(Init(),
            [new Traf { Tfdt = 0 }],
            [new Traf { Tfdt = 2 * 12800 }],
            [new Traf { Tfdt = 100 }]));
        var seconds = snapshot.StatisticsOf(1)!.Seconds;

        Assert.Equal([0L, 2, 0], Enumerable.Range(0, seconds.Count).Select(seconds.Second));
        Assert.Equal(seconds.Count, Enumerable.Range(0, seconds.Count).Select(seconds.Label).Distinct().Count());
        Assert.True(seconds.StepsBack(2));
        for (var sample = 1; sample <= 6; sample++)
        {
            var key = EntityKey.Sample(1, sample);
            Assert.Equal(new OutlineTarget(key, true), OutlineLocator.Resolve(snapshot, OutlineView.Media, key));
            var tree = new OutlineTree(OutlineViews.Create(snapshot, OutlineView.Media));
            var change = tree.Reveal(key, out var row);
            Assert.True(change.Outcome is OutlineOutcome.Changed or OutlineOutcome.NoChange, $"sample {sample}: {change.Outcome}");
            Assert.True(tree.TryRowAt(row, out var found) && found.Key == key, $"sample {sample} is not at row {row}");
        }
    }

    [Fact]
    public void A_run_without_composition_offsets_counts_as_offset_zero_beside_runs_that_have_them()
    {
        var analyzed = TestPipeline.Run(File(Init(),
            [new Traf { Tfdt = 0, Runs = [new Run { Sizes = [100], Durations = [512], Compositions = [512] }, new Run { Sizes = [100], Durations = [512] }] }]));

        Assert.True(analyzed.Index.Tracks[0].Stats.FragmentImplicitZero);
        Assert.Equal((0, 512), (analyzed.Index.Tracks[0].Stats.CompositionMin, analyzed.Index.Tracks[0].Stats.CompositionMax));
        Assert.Contains(TimeRules.DuplicatePts.Id, analyzed.ValidationRules);
    }

    [Theory]
    [InlineData(10_080, false)] // the end of the timeline, gap included
    [InlineData(160, false)]    // the sum of the sample durations
    [InlineData(5_000, true)]
    public void The_mehd_duration_may_be_the_timeline_end_or_the_sum_of_the_durations(long mehd, bool reported)
    {
        var analyzed = TestPipeline.Run(File(Init(mehd: mehd),
            [new Traf { Tfdt = 0 }],
            [new Traf { Tfdt = 10 * 12800 }]));

        Assert.Equal(reported, IndexRules(analyzed).Contains(FragmentRules.MehdDuration.Id));
    }

    [Fact]
    public void A_run_cut_inside_its_header_makes_the_track_coverage_partial_like_the_file_coverage()
    {
        var file = File(Init(), [new Traf { DefaultSize = 100, Runs = [new Run { SizesPresent = false, Durations = null, DataOffsetPresent = false }] }]);
        var analyzed = TestPipeline.Run(WithTrunFlags(file, 0, 0x1));
        var result = analyzed.Index.Tracks[0];

        Assert.Equal(0, result.Index.Count);
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("run-cut", result.Coverage.Reason);
        Assert.NotEqual(CoverageState.Complete, analyzed.Coverage("chunk-layout").State);
    }

    [Fact]
    public void Undeclared_sample_flags_and_sample_entries_are_stored_as_unknown_and_drive_no_grouping_or_codec_analysis()
    {
        var init = Renamed(Init(), "trex", "free");
        var bytes = File(init,
            [new Traf { Runs = [new Run()] }],
            [new Traf { Runs = [new Run { FirstFlags = NonSyncFlags }] }],
            [new Traf { Description = 1, DefaultFlags = SyncFlags, Runs = [new Run()] }]);
        var analyzed = TestPipeline.Run(bytes);
        var index = Track(analyzed);

        Assert.Equal(RunAssumptions.Flags | RunAssumptions.Description, index.Chunk(0).Assumed);
        Assert.Equal(RunAssumptions.Flags | RunAssumptions.FirstFlagsDeclared | RunAssumptions.Description, index.Chunk(1).Assumed);
        Assert.Equal(RunAssumptions.None, index.Chunk(2).Assumed);
        Assert.Equal([false, false, true, false, true, true], Enumerable.Range(0, 6).Select(index.IsSyncDeclared));
        // Nothing is filled in: an undeclared sync state is not "sync", an undeclared sample entry is no entry.
        Assert.Equal([false, false, false, false, true, true], Enumerable.Range(0, 6).Select(index.IsSync));
        Assert.Equal(new ushort[] { 0, 0, 0, 0, 1, 1 }, Enumerable.Range(0, 6).Select(index.DescriptionIndex));
        Assert.True(index.HasUndeclaredSync);
        Assert.All(analyzed.Index.Findings.Items.Where(f => f.RuleId == FragmentRules.MissingDefault.Id), f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.Contains(FragmentRules.MissingDefault.Id, IndexRules(analyzed));
        Assert.DoesNotContain(FragmentRules.DescriptionIndex.Id, IndexRules(analyzed));

        var snapshot = Open(bytes);
        var stats = snapshot.StatisticsOf(1)!;
        Assert.True(stats.Gops.IsFlat && stats.Gops.SyncUndeclared);
        Assert.Null(stats.Gop);
        Assert.Equal((2, 3), (stats.SyncSamples, stats.SyncUndeclaredSamples));
        // The four samples without a declared sample entry are not examined by the codec analyzer.
        Assert.Contains(snapshot.Bitstreams[0].Coverage, c => c.State == CoverageState.Partial && c.Reason == "unsupported-entry");
        Assert.True(snapshot.AnalysisOf(1)!.SamplesAnalyzed <= 2);
    }

    [Fact]
    public void An_undeclared_sync_state_is_not_reported_as_a_first_sample_that_is_not_sync()
    {
        // An empty stss in the initialization track makes the sync checks run; the fragment samples have no flags at all.
        var init = Renamed(Init(emptyStss: true), "trex", "free");
        Assert.Contains(Mp4BoxWalker.Walk(init), b => b.Type == "stss");
        var undeclared = TestPipeline.Run(File(init, [new Traf { Description = 1 }]));
        var declared = TestPipeline.Run(File(init, [new Traf { Description = 1, DefaultFlags = NonSyncFlags }]));
        var later = TestPipeline.Run(File(init,
            [new Traf { Description = 1, DefaultFlags = NonSyncFlags }],
            [new Traf { Description = 1 }]));

        Assert.False(Track(undeclared).IsSyncDeclared(0));
        Assert.DoesNotContain("table.first-sample-not-sync", undeclared.ValidationRules);
        Assert.Contains("table.first-sample-not-sync", declared.ValidationRules);
        var finding = Assert.Single(later.Validation.Findings.Items, f => f.RuleId == "table.first-sample-not-sync");
        Assert.Contains("from there on the sync state is not declared", finding.Message);
        Assert.DoesNotContain("no sample of the track is a sync sample", finding.Message);
    }

    [Fact]
    public void Samples_without_a_declared_sample_entry_are_not_judged_as_data_of_this_file()
    {
        var init = Renamed(Init(), "trex", "free");
        var flagged = new Traf { DefaultFlags = SyncFlags };
        var whole = File(init, [flagged], [flagged]);
        var undeclared = TestPipeline.Run(whole[..^150]);
        var declared = TestPipeline.Run(File(init, [flagged with { Description = 1 }], [flagged with { Description = 1 }])[..^150]);

        // The same damage is judged when the sample entry (and with it the data reference) is declared...
        Assert.Contains("table.offset-past-eof", declared.ValidationRules);
        Assert.Equal(CoverageState.Complete, declared.Coverage("chunk-layout").State);
        // ...and left unjudged, with coverage that says why, when no sample entry is declared.
        Assert.Equal(4, Track(undeclared).Count);
        Assert.DoesNotContain("table.offset-past-eof", undeclared.ValidationRules);
        Assert.DoesNotContain("table.offset-outside-mdat", undeclared.ValidationRules);
        Assert.Equal((CoverageState.Partial, "sample-entry-unknown"), (undeclared.Coverage("sample-positions", 1).State, undeclared.Coverage("sample-positions", 1).Reason));
        Assert.Equal((CoverageState.Partial, "sample-entry-unknown"), (undeclared.Coverage("chunk-layout").State, undeclared.Coverage("chunk-layout").Reason));
    }

    [Fact]
    public void External_packets_are_not_held_against_samples_without_a_declared_sample_entry()
    {
        var init = Renamed(Init(), "trex", "free");
        var flagged = new Traf { DefaultFlags = SyncFlags };
        var undeclared = TestPipeline.Run(File(init, [flagged], [flagged]));
        var declared = TestPipeline.Run(File(init, [flagged with { Description = 1 }], [flagged with { Description = 1 }]));

        // A demuxer that places every packet four bytes later than the tables place the sample.
        static ExternalResult Probe(Analyzed file) => ExternalStage.Run(
            new ExternalToolsPlan
            {
                Probe = ProbeMode.Packets,
                Prober = new FakeProber
                {
                    Streams = ExternalFakes.StreamsOf(file),
                    Packets = ExternalFakes.PacketsOf(file).Select(p => p with { Position = p.Position + 4 }).ToList()
                }
            }, file.Movie, file.Index, @"C:\mediaragments.mp4", AnalysisBudget.Unlimited(), long.MaxValue);

        // With the sample entry declared the difference is a finding at the first sample...
        var judged = Probe(declared);
        var finding = Assert.Single(judged.Findings.Items);
        Assert.Equal(("probe.packet-layout-mismatch", EntityKey.Sample(1, 1)), (finding.RuleId, finding.Subject));
        Assert.Equal(CoverageState.Complete, judged.Coverage.Single(c => c.Scope == "packet-cross-check").State);
        // ...and without it the file does not say which data the samples refer to, so nothing is compared and nothing is reported.
        var unjudged = Probe(undeclared);
        Assert.Empty(unjudged.Findings.Items);
        var entry = unjudged.Coverage.Single(c => c.Scope == "packet-cross-check");
        Assert.Equal((CoverageState.Partial, "packets-not-judged", false), (entry.State, entry.Reason, entry.Degrades));
        Assert.Equal((4, 0, 4), (unjudged.Streams[0].Packets!.Count, unjudged.Streams[0].Packets!.Compared, unjudged.Streams[0].Packets!.NotJudged));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_last_run_that_takes_the_job_past_its_read_budget_is_not_reported_complete(bool withMehd)
    {
        // The first fragment is larger than a read-cache page, so mehd (in moov) and the last fragment are on different pages:
        // reading mehd after the fragments would be a read of its own, after the last budget check.
        var bytes = File(Init(mehd: withMehd ? 160 : null), [new Traf { Runs = [new Run { Sizes = [5000, 100] }] }], [new Traf()]);
        var layout = Mp4BoxWalker.Walk(bytes);
        Assert.NotEqual(layout.First(b => b.Type == "mvex").Offset / 4096, layout.Last(b => b.Type == "moof").Offset / 4096);
        var measure = AnalysisBudget.Unlimited();
        IndexOnly(bytes, measure);
        var needed = measure.ReadBytes;

        var enough = IndexOnly(bytes, new AnalysisBudget(TimeSpan.FromMinutes(1), needed + 1, long.MaxValue, default));
        Assert.Equal(CoverageState.Complete, enough.Coverage.Single(c => c.Scope == FragmentIndexer.Scope).State);

        var short1 = IndexOnly(bytes, new AnalysisBudget(TimeSpan.FromMinutes(1), needed - 1, long.MaxValue, default));
        var fragments = short1.Coverage.Single(c => c.Scope == FragmentIndexer.Scope);
        Assert.Equal(CoverageState.Partial, fragments.State);
        Assert.Equal("read-budget", fragments.Reason);
        Assert.Equal(CoverageState.Partial, short1.Tracks[0].Coverage.State);
    }

    [Fact]
    public void A_run_that_passes_the_supported_decode_time_range_stops_being_indexed_there()
    {
        var start = long.MaxValue - 600;
        var analyzed = TestPipeline.Run(File(Init(),
            [new Traf { Tfdt = (ulong)start, Runs = [new Run { Sizes = [10, 10, 10], Durations = [512, 512, 512] }] }],
            [new Traf()],
            [new Traf { Tfdt = 1024 }]));
        var result = analyzed.Index.Tracks[0];

        // Sample 1 ends inside the range; sample 2 would end past 2^63 - 1, so it, sample 3 and the fragment without tfdt are left out.
        Assert.Equal([start, 1024L, 1536], Enumerable.Range(0, result.Index.Count).Select(result.Index.Dts));
        Assert.Equal(7, result.Index.DeclaredCount);
        Assert.Equal(CoverageState.Partial, result.Coverage.State);
        Assert.Equal("decode-time-unsupported", result.Coverage.Reason);
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
    }

    [Fact]
    public void Samples_past_the_cap_in_default_only_runs_are_skipped_without_walking_them()
    {
        var file = File(Init(), [new Traf { DefaultSize = 4, DefaultDuration = 1, Runs = [new Run { SizesPresent = false, Durations = null, Sizes = [4, 4] }] }]);
        var huge = WithTrunCount(file, 0, int.MaxValue);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var analyzed = TestPipeline.Run(huge, limits: new IndexLimits(MaxSamplesPerTrack: 7));
        var result = analyzed.Index.Tracks[0];

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Equal(7, result.Index.Count);
        Assert.Equal(int.MaxValue, result.Index.DeclaredCount);
        Assert.Equal("sample-cap", result.Coverage.Reason);
    }

    [Fact]
    public void A_state_budget_too_small_for_a_run_entry_indexes_no_sample_without_one_and_fails_no_check()
    {
        // No trex and no tfhd values: every run carries "not declared" markers, which live in its run entry.
        var bytes = File(Renamed(Init(), "trex", "free"), [new Traf()], [new Traf()]);
        var states = new List<(long Budget, int Samples)>();
        for (long stateBytes = 100_000; stateBytes <= 600_000; stateBytes += 20_000)
        {
            using var source = new MemoryMediaSource(bytes);
            var options = AnalysisOptions.Default with { MaxStateBytes = stateBytes };
            var snapshot = OpenMediaPipeline.Run(source, new FileIdentity("memory", bytes.Length, DateTime.UnixEpoch), options, AnalyzerRegistry.Default);
            var index = snapshot.IndexOf(1);
            if (index is null) continue;

            Assert.DoesNotContain(snapshot.Coverage, c => c.State == CoverageState.Failed);
            Assert.All(Enumerable.Range(0, index.Count), i =>
            {
                Assert.InRange(index.ChunkOf(i), 0, index.ChunkCount - 1);
                Assert.Equal(RunAssumptions.Flags | RunAssumptions.Description, index.AssumptionsOf(i));
                Assert.False(index.IsSyncDeclared(i));
            });
            if (index.Count < 4)
                Assert.Contains(snapshot.Coverage, c => c.Scope == SampleIndexBuilder.Scope && c.State == CoverageState.Partial && c.Reason == "state-budget");
            states.Add((stateBytes, index.Count));
        }

        // The sweep crosses the point where the run entries fit but the samples do not, and the point where both fit.
        Assert.Contains(states, s => s.Samples == 0);
        Assert.Contains(states, s => s.Samples == 4);
    }

    [Fact]
    public void Track_runs_count_against_the_per_track_chunk_limit()
    {
        var analyzed = TestPipeline.Run(File(Init(), [new Traf()], [new Traf()], [new Traf()]), limits: new IndexLimits(MaxChunksPerTrack: 1));
        var result = analyzed.Index.Tracks[0];

        Assert.Equal((2, 1), (result.Index.Count, result.Index.ChunkCount));
        Assert.Equal(6, result.Index.DeclaredCount);
        Assert.Equal((CoverageState.Partial, "chunk-cap"), (result.Coverage.State, result.Coverage.Reason));
        Assert.Equal(CoverageState.Partial, Fragments(analyzed).State);
        Assert.NotEqual(CoverageState.Complete, analyzed.Coverage("chunk-layout").State);
    }

    [Fact]
    public void Time_tables_of_moov_that_list_samples_its_empty_size_table_does_not_have_are_reported()
    {
        // stts: version/flags, one entry, 3 samples of 512 ticks; stsz and stco of the initialization track stay empty.
        byte[] stts = [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 3, 0, 0, 2, 0];
        var inconsistent = TestPipeline.Run(File(Init(stts: stts), [new Traf()]));
        var consistent = TestPipeline.Run(File(Init(), [new Traf()]));

        var finding = IndexFinding(inconsistent, TableRules.SttsCountMismatch.Id);
        Assert.Contains("stts accounts for 3 samples but the track has 0", finding.Message);
        Assert.Equal(2, Track(inconsistent).Count);
        Assert.DoesNotContain(TableRules.SttsCountMismatch.Id, IndexRules(consistent));
    }

    [Fact]
    public void Reading_the_movie_level_boxes_of_a_fragmented_file_polls_the_budget_and_cancellation()
    {
        // Twenty segment type boxes, each on pages of its own, come before the only fragment.
        var styp = TestFiles.Box("styp", [.. "isom"u8, 0, 0, 0, 0, .. new byte[8192]]);
        var prefix = Init();
        for (var i = 0; i < 20; i++) prefix = TestFiles.Join(prefix, styp);
        var bytes = File(prefix, [new Traf()]);

        var starved = new AnalysisBudget(TimeSpan.FromMinutes(1), 1, long.MaxValue, default);
        var result = IndexOnly(bytes, starved);
        Assert.Equal("read-budget", result.Coverage.Single(c => c.Scope == FragmentIndexer.Scope).Reason);
        Assert.True(starved.ReadBytes < 2 * 8192, $"read {starved.ReadBytes} bytes after the budget ran out");

        using var cancel = new CancellationTokenSource();
        using var raw = new MemoryMediaSource(bytes);
        var unlimited = AnalysisBudget.Unlimited();
        var scan = BoxScanner.Scan(raw, unlimited, new FindingSink());
        var movie = MovieParser.Parse(raw, scan.Tree, unlimited, new FindingSink()).Movie;
        var source = new CancelAfterReads(raw, 2, cancel);
        Assert.ThrowsAny<OperationCanceledException>(() => IndexStage.Run(movie, scan.Tree, source, AnalysisBudget.Unlimited(cancel.Token)));
        Assert.True(source.Reads <= 3, $"{source.Reads} reads were made, most of them after the cancellation");
    }

    [Fact]
    public void Details_of_samples_and_runs_without_a_declared_sample_entry_offer_no_bytes_of_this_file()
    {
        var init = Renamed(Init(), "trex", "free");
        var flagged = new Traf { DefaultFlags = SyncFlags };
        using var opened = Snapshots.Keep(File(init, [flagged], [flagged with { Description = 1 }]));
        var details = new Mp4Enterprise.Engine.Details.DetailsBuilder(opened.Snapshot, opened.Source);

        Assert.Null(details.Build(new(EntityKey.Sample(1, 1))).Bytes);
        Assert.Null(details.Build(new(EntityKey.Chunk(1, 1))).Bytes);
        // The run whose sample entry is declared still points at its bytes.
        Assert.NotNull(details.Build(new(EntityKey.Sample(1, 3))).Bytes);
        Assert.NotNull(details.Build(new(EntityKey.Chunk(1, 2))).Bytes);
    }

    [Fact]
    public void Surplus_stts_entries_of_an_initialization_track_stay_as_evidence_but_add_no_duration()
    {
        // moov: stts lists 3 samples of 512 ticks, but the track has none there. Fragment: 2 samples of 512 ticks at 12800 Hz.
        byte[] stts = [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 3, 0, 0, 2, 0];
        var bytes = File(Init(stts: stts), [new Traf()]);
        var clean = TestPipeline.Run(File(Init(), [new Traf()]));
        var analyzed = TestPipeline.Run(bytes);
        var stats = analyzed.Index.Tracks[0].Stats;

        // The table's own totals are kept...
        Assert.Equal((3UL, (UInt128)1536), (stats.SttsSamples, stats.SttsDuration));
        Assert.Equal((3UL, (UInt128)1536), (stats.SttsSurplusSamples, stats.SttsSurplusDuration));
        // ...and none of it is media: the track lasts what its two fragment samples last.
        Assert.Equal((0UL, (UInt128)0), (stats.SttsAppliedSamples, stats.SttsAppliedDuration));
        Assert.Equal((2UL, (UInt128)1024), (stats.TimedSamples, stats.TotalDuration));
        Assert.Equal([0L, 512], Enumerable.Range(0, 2).Select(Track(analyzed).Dts));
        Assert.Equal(clean.ValidationRules, analyzed.ValidationRules);

        using var opened = Snapshots.Keep(bytes);
        var statistics = opened.Snapshot.StatisticsOf(1)!;
        Assert.Equal(0.08, statistics.DurationSeconds, 6);
        Assert.Equal(200 * 8 / 0.08, statistics.AverageBitrate!.Value, 3);
        var page = new Mp4Enterprise.Engine.Details.DetailsBuilder(opened.Snapshot, opened.Source).Build(new(EntityKey.Track(1)));
        var text = string.Join("\n", page.Document.Rows.Select(f => f.Path + "=" + f.Raw + " | " + f.Meaning));
        Assert.Contains("track.stts_total=0.12 s", text);
        Assert.Contains("3 samples more than the track has", text);
    }

    [Fact]
    public void Surplus_ctts_entries_of_an_initialization_track_stay_as_evidence_but_are_not_offsets_of_samples()
    {
        // moov: ctts (version 1) lists 3 samples with an offset of -512, but the track has none there. Fragment: 2 samples without offsets.
        byte[] ctts = [1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 3, 0xFF, 0xFF, 0xFE, 0x00];
        var bytes = File(Init(ctts: ctts), [new Traf()]);
        var clean = TestPipeline.Run(File(Init(), [new Traf()]));
        var analyzed = TestPipeline.Run(bytes);
        var stats = analyzed.Index.Tracks[0].Stats;

        // The table's own totals are kept...
        Assert.Equal((3UL, -512, -512, 3UL), (stats.CttsSamples, stats.CttsMin, stats.CttsMax, stats.CttsNegativeSamples));
        Assert.Equal((3UL, -512, -512), (stats.CttsSurplusSamples, stats.CttsSurplusMin, stats.CttsSurplusMax));
        // ...and none of it belongs to a sample: the track has no composition offsets at all.
        Assert.Equal((0UL, 0UL), (stats.CttsAppliedSamples, stats.CttsAppliedNegativeSamples));
        Assert.False(stats.HasCompositionOffsets);
        Assert.Equal((0, 0), (stats.CompositionMin, stats.CompositionMax));
        Assert.Equal([0, 0], Enumerable.Range(0, 2).Select(Track(analyzed).CompositionOffset));
        Assert.Contains(analyzed.Index.Findings.Items, f => f.RuleId == TableRules.CttsCountMismatch.Id && f.Message.Contains("describe no sample"));
        Assert.Equal(clean.ValidationRules, analyzed.ValidationRules);

        using var opened = Snapshots.Keep(bytes);
        var page = new Mp4Enterprise.Engine.Details.DetailsBuilder(opened.Snapshot, opened.Source).Build(new(EntityKey.Track(1)));
        var text = string.Join("\n", page.Document.Rows.Select(f => f.Path + "=" + f.Raw + " | " + f.Meaning));
        Assert.Contains("track.ctts_total=3 samples, offsets -512 to -512 ticks", text);
        Assert.Contains("3 samples more than the track has", text);
        Assert.Contains("3 of them negative", text);
    }
}
