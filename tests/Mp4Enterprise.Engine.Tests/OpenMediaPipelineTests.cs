using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class OpenMediaPipelineTests
{
    private sealed class Collected : IProgress<StageEvent>
    {
        public List<StageEvent> Events { get; } = [];
        public void Report(StageEvent value) => Events.Add(value);
    }

    private sealed class StubAnalysis : ITrackAnalysis
    {
        public string Codec => "stub";
        public int SamplesAnalyzed => 0;
        public ObservationHead HeadAt(int sample) => default;
        public string KindLabel(int sample) => "?";
        public string Summary(int sample) => "";
        public void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder) { }
        public int EpochCount => 0;
        public void DescribeEpoch(int epoch, FieldRecorder recorder) { }
        public IReadOnlyList<AnalysisFact> Facts { get; } = [new("producer", "producer", "stub encoder 1.0", "from a test")];
        public BitstreamColorEvidence? Color => null;
    }

    private sealed class StubAnalyzer(Func<TrackAnalysisContext, TrackAnalysisOutcome> analyze) : ICodecAnalyzer
    {
        public string Name => "stub";
        public bool Handles(string sampleEntryType) => true;
        public TrackAnalysisOutcome Analyze(TrackAnalysisContext context) => analyze(context);
    }

    private static AnalyzerRegistry Registry(Func<TrackAnalysisContext, TrackAnalysisOutcome> analyze) => new([new StubAnalyzer(analyze)]);

    private static TrackAnalysisOutcome Fine(TrackAnalysisContext context) => new(new StubAnalysis(),
        [CoverageEntry.Complete(OpenMediaPipeline.BitstreamStage, context.Track.Ordinal, "stub")]);

    private static MediaSnapshot Open(byte[] data, AnalysisOptions? options = null, AnalyzerRegistry? registry = null,
        IProgress<StageEvent>? progress = null, CancellationToken token = default)
    {
        using var source = new MemoryMediaSource(data);
        var identity = new FileIdentity("memory", data.Length, DateTime.UnixEpoch);
        return OpenMediaPipeline.Run(source, identity, options ?? AnalysisOptions.Default, registry ?? AnalyzerRegistry.None, progress, token);
    }

    private static byte[] TwoTracks() => MovieSpec.Of(TrackSpec.Video(), TrackSpec.Audio()).Build();

    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void A_healthy_fixture_opens_without_findings_above_info_and_says_what_it_skipped(string fixture)
    {
        var snapshot = Open(TestFiles.FixtureBytes(fixture), new AnalysisOptions { Bitstream = BitstreamMode.Off });

        Assert.DoesNotContain(snapshot.Listed, f => f.Severity >= Severity.Warning);
        Assert.Equal(snapshot.Movie.Tracks.Count, snapshot.Bitstreams.Count);
        Assert.Equal(InspectionState.Completed, snapshot.State);
        Assert.True(snapshot.BytesRead > 0);
        if (snapshot.Movie.IsFragmented)
        {
            // Fragments are indexed; an initialization segment says that its media segments were not part of the file.
            var fragments = Assert.Single(snapshot.Coverage, c => c.Scope == "fragments");
            Assert.Equal(snapshot.Movie.MoofCount == 0 ? "no-fragments" : "complete", fragments.Reason);
        }
    }

    [Fact]
    public void Turning_the_bitstream_stage_off_is_reported_but_does_not_make_the_result_partial()
    {
        var snapshot = Open(TwoTracks(), new AnalysisOptions { Bitstream = BitstreamMode.Off });

        Assert.Equal(InspectionState.Completed, snapshot.State);
        var skipped = snapshot.Coverage.Where(c => c.Stage == OpenMediaPipeline.BitstreamStage).ToList();
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, c =>
        {
            Assert.Equal(CoverageState.Skipped, c.State);
            Assert.Equal("not-requested", c.Reason);
            Assert.False(c.Degrades);
        });
    }

    [Fact]
    public void A_video_or_audio_track_nobody_analyzes_makes_the_result_partial_but_a_text_track_does_not()
    {
        var text = TrackSpec.Video(1) with { Handler = "text", Entry = "tx3g" };

        var plain = Open(MovieSpec.Of(TrackSpec.Video(), text).Build());
        Assert.Equal(InspectionState.Partial, plain.State);
        Assert.Equal("no-analyzer", plain.Bitstreams[0].Coverage.Single().Reason);
        Assert.Equal("not-applicable", plain.Bitstreams[1].Coverage.Single().Reason);
        Assert.False(plain.Bitstreams[1].Coverage.Single().Degrades);

        var analyzed = Open(MovieSpec.Of(TrackSpec.Video(), text).Build(), registry: Registry(Fine));
        Assert.Equal(InspectionState.Completed, analyzed.State);
        Assert.NotNull(analyzed.AnalysisOf(1));
        Assert.Equal("stub", analyzed.Bitstreams[0].Analyzer);
    }

    [Fact]
    public void A_track_without_samples_is_not_given_to_an_analyzer()
    {
        var empty = TrackSpec.Video() with { Tables = [] };
        var called = 0;
        var snapshot = Open(MovieSpec.Of(empty).Build(), registry: Registry(context => { called++; return Fine(context); }));

        Assert.Equal(0, called);
        Assert.Equal("no-samples", snapshot.Bitstreams[0].Coverage.Single().Reason);
    }

    [Fact]
    public void An_analyzer_that_fails_takes_down_only_its_own_track()
    {
        var snapshot = Open(TwoTracks(), registry: Registry(context =>
            context.Track.Ordinal == 1 ? throw new InvalidOperationException("boom") : Fine(context)));

        Assert.Equal(InspectionState.Partial, snapshot.State);
        var failed = snapshot.Bitstreams[0].Coverage.Single();
        Assert.Equal(CoverageState.Failed, failed.State);
        Assert.Equal("internal-error", failed.Reason);
        Assert.Contains("boom", failed.Detail);
        Assert.NotNull(snapshot.AnalysisOf(2));
        Assert.Null(snapshot.AnalysisOf(1));
    }

    [Fact]
    public void An_input_error_in_an_analyzer_is_not_swallowed()
    {
        Assert.Throws<IOException>(() => Open(TwoTracks(), registry: Registry(_ => throw new IOException("disk gone"))));
    }

    [Fact]
    public void Cancelling_while_tracks_are_analyzed_returns_what_is_known_and_marks_the_rest()
    {
        using var cancel = new CancellationTokenSource();
        var snapshot = Open(MovieSpec.Of(TrackSpec.Video(), TrackSpec.Audio(), TrackSpec.Video(2)).Build(), token: cancel.Token,
            registry: Registry(context =>
            {
                if (context.Track.Ordinal == 1) return Fine(context);
                cancel.Cancel();
                context.Budget.ShouldStop();
                throw new InvalidOperationException("the budget must have thrown");
            }));

        Assert.Equal(InspectionState.Cancelled, snapshot.State);
        Assert.NotNull(snapshot.AnalysisOf(1));
        Assert.Equal((CoverageState.Partial, "cancelled"), (snapshot.Bitstreams[1].Coverage.Single().State, snapshot.Bitstreams[1].Coverage.Single().Reason));
        Assert.Equal((CoverageState.Skipped, "cancelled"), (snapshot.Bitstreams[2].Coverage.Single().State, snapshot.Bitstreams[2].Coverage.Single().Reason));
        Assert.Equal(3, snapshot.Movie.Tracks.Count);
    }

    [Fact]
    public void Cancelling_before_anything_was_learned_throws()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => Open(TwoTracks(), token: cancel.Token));
    }

    [Fact]
    public void An_exhausted_time_budget_gives_a_partial_snapshot_that_names_the_limit()
    {
        var snapshot = Open(TwoTracks(), new AnalysisOptions { Timeout = TimeSpan.Zero, Bitstream = BitstreamMode.Off });

        Assert.Equal(InspectionState.Partial, snapshot.State);
        Assert.Contains(snapshot.NotChecked, c => c.Reason == "time-budget");
    }

    [Fact]
    public void Progress_reports_every_stage_in_order_and_a_track_progress_for_each_analyzed_track()
    {
        var progress = new Collected();
        Open(TwoTracks(), registry: Registry(context =>
        {
            context.Progress(0.5);
            return Fine(context);
        }), progress: progress);

        var stages = progress.Events.Where(e => e.Kind == StageEventKind.Started && e.Track == 0).Select(e => e.Stage).ToArray();
        Assert.Equal(["structure", "movie", "index", "validate", "bitstream"], stages);
        Assert.Equal(progress.Events.Count(e => e.Kind == StageEventKind.Started), progress.Events.Count(e => e.Kind == StageEventKind.Finished));
        Assert.Equal(2, progress.Events.Count(e => e.Kind == StageEventKind.Progress && e.Fraction == 0.5));
    }

    [Fact]
    public void Findings_are_listed_worst_first_in_a_stable_order()
    {
        var data = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var snapshot = Open(data[..(data.Length * 6 / 10)], new AnalysisOptions { Bitstream = BitstreamMode.Off });

        var listed = snapshot.Listed;
        Assert.NotEmpty(listed);
        Assert.Same(listed, snapshot.Listed);
        for (var i = 1; i < listed.Count; i++)
        {
            Assert.True(listed[i - 1].Severity >= listed[i].Severity, $"finding {i} is more severe than finding {i - 1}");
            if (listed[i - 1].Severity == listed[i].Severity)
                Assert.True(string.CompareOrdinal(listed[i - 1].RuleId, listed[i].RuleId) <= 0, $"finding {i} is out of rule order");
        }
        Assert.Equal(snapshot.Findings.Items.Count, listed.Count);
    }

    [Fact]
    public void Producer_clues_include_what_an_analyzer_states_about_the_encoder()
    {
        var snapshot = Open(TwoTracks(), registry: Registry(Fine));

        Assert.Contains(snapshot.Producer, c => c.Group == "Brand" && c.Name == "major brand");
        Assert.Contains(snapshot.Producer, c => c.Group == "Encoder" && c.Value == "stub encoder 1.0" && c.Basis == ClueBasis.Stated);
    }

    [Fact]
    public void Layout_clues_notice_where_the_movie_box_sits()
    {
        var fast = Open(new MovieSpec().Build(), new AnalysisOptions { Bitstream = BitstreamMode.Off });
        var late = Open((new MovieSpec { MoovFirst = false }).Build(), new AnalysisOptions { Bitstream = BitstreamMode.Off });

        Assert.Equal("before the media data", fast.Producer.Single(c => c.Name == "movie box position").Value);
        Assert.Equal("after the media data", late.Producer.Single(c => c.Name == "movie box position").Value);
    }

    [Fact]
    public void A_file_changed_after_it_was_analyzed_is_noticed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Mp4EnterpriseTests", "identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "movie.mp4");
            File.WriteAllBytes(path, TwoTracks());
            var identity = FileIdentity.Capture(path);
            Assert.Null(identity.Verify());

            File.AppendAllText(path, "more");
            Assert.Equal("source-changed", identity.Verify());

            File.Delete(path);
            Assert.Equal("source-missing", identity.Verify());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
