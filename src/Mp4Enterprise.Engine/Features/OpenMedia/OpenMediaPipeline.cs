using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// Opens a file the way an operator does: structure, then the movie, then where every sample is, then whether it all
/// agrees, then what the compressed data says. Each stage reports what it did not check instead of failing, so the result
/// is always a snapshot of as much of the truth as could be established within the limits.
/// </summary>
/// <remarks>
/// Cancellation before the bitstream stage throws <see cref="OperationCanceledException"/>: there is nothing worth keeping.
/// Cancellation during it yields a snapshot in the Cancelled state with the unfinished tracks marked as not checked.
/// The same holds for the external tools that run after it: a cancelled, failed or missing tool leaves coverage, never an exception.
/// I/O errors always propagate; they mean the file cannot be read reliably, which is a different thing from a damaged file.
/// </remarks>
internal static class OpenMediaPipeline
{
    public const string BitstreamStage = "bitstream";
    public const string BitstreamScope = "bitstream";

    public static MediaSnapshot Run(IMediaSource source, FileIdentity identity, AnalysisOptions options, AnalyzerRegistry registry,
        IProgress<StageEvent>? progress = null, CancellationToken token = default)
    {
        var budget = new AnalysisBudget(options.Timeout, options.MaxReadBytes, options.MaxStateBytes, token);
        var structure = new FindingSink();

        Say(progress, BoxScanner.Stage, 0, StageEventKind.Started, "Reading the box structure");
        var scan = BoxScanner.Scan(source, budget, structure);
        Say(progress, BoxScanner.Stage, 0, StageEventKind.Finished, $"{Fmt(scan.Tree.Count)} box(es)");

        Say(progress, MovieParser.Stage, 0, StageEventKind.Started, "Reading the movie headers and sample descriptions");
        var parsed = MovieParser.Parse(source, scan.Tree, budget, structure);
        var movie = parsed.Movie;
        Say(progress, MovieParser.Stage, 0, StageEventKind.Finished, $"{Fmt(movie.Tracks.Count)} track(s)");

        Say(progress, SampleIndexBuilder.Stage, 0, StageEventKind.Started, "Indexing the sample tables");
        var index = IndexStage.Run(movie, scan.Tree, source, budget, options.Index);
        Say(progress, SampleIndexBuilder.Stage, 0, StageEventKind.Finished, $"{Fmt(index.Tracks.Sum(t => (long)t.Index.Count))} sample(s)");

        Say(progress, ValidateStage.Name, 0, StageEventKind.Started, "Checking the container");
        var validation = ValidateStage.Run(new ValidationContext(scan.Tree, scan.Recognized, movie, index, source, budget));
        Say(progress, ValidateStage.Name, 0, StageEventKind.Finished, $"{Fmt(validation.Findings.Items.Count)} finding(s)");

        var bitstream = RunBitstream(movie, index, source, budget, options, registry, progress, token);
        var colorFindings = new FindingSink();
        var colorCoverage = ColorChecks.Run(movie, bitstream.Tracks, colorFindings);

        var coverage = new List<CoverageEntry>();
        coverage.AddRange(scan.Coverage);
        coverage.AddRange(parsed.Coverage);
        coverage.AddRange(index.Coverage);
        coverage.AddRange(validation.Coverage);
        foreach (var track in bitstream.Tracks) coverage.AddRange(track.Coverage);
        coverage.AddRange(colorCoverage);

        // External tools run last and only add their own records: nothing above is changed by what they report.
        var external = !bitstream.Cancelled
            ? ExternalStage.Run(options.External, movie, index, source.Path, budget, options.Index.MaxSamplesPerFile, progress)
            : options.External is { Requested: true } plan ? ExternalStage.NotRun(plan, "cancelled") : ExternalStage.NotRequested;
        coverage.AddRange(external.Coverage);

        var findings = FrozenFindings.Combine([structure.Freeze(), index.Findings, validation.Findings, bitstream.Findings, colorFindings.Freeze(), external.Findings]);
        var statistics = index.Tracks.Select(TrackStatistics.Build).ToList();
        return new MediaSnapshot
        {
            Identity = identity,
            Options = options,
            Scan = scan,
            Movie = movie,
            Index = index,
            Validation = validation,
            Bitstreams = bitstream.Tracks,
            External = external,
            Statistics = statistics,
            Producer = ProducerClues.Collect(movie, scan.Tree, index, bitstream.Tracks),
            Findings = findings,
            Coverage = coverage,
            State = MediaSnapshot.Judge(coverage, bitstream.Cancelled || external.Cancelled),
            Elapsed = budget.Elapsed,
            BytesRead = budget.ReadBytes
        };
    }

    private sealed record BitstreamStageResult(List<TrackBitstream> Tracks, FrozenFindings Findings, bool Cancelled);

    private static BitstreamStageResult RunBitstream(MovieModel movie, IndexResult index, IMediaSource source, AnalysisBudget budget,
        AnalysisOptions options, AnalyzerRegistry registry, IProgress<StageEvent>? progress, CancellationToken token)
    {
        var sink = new FindingSink();
        var tracks = new List<TrackBitstream>(movie.Tracks.Count);
        var cancelled = false;
        Say(progress, BitstreamStage, 0, StageEventKind.Started, "Reading the compressed data");
        foreach (var track in movie.Tracks)
        {
            if (cancelled)
            {
                tracks.Add(Unchecked(track, CoverageState.Skipped, "cancelled", degrades: true));
                continue;
            }
            try
            {
                tracks.Add(AnalyzeTrack(track, index.ForTrack(track.Ordinal)!, source, sink, budget, options, registry, progress));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled = true;
                tracks.Add(Unchecked(track, CoverageState.Partial, "cancelled", degrades: true));
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or IOException))
            {
                tracks.Add(new TrackBitstream(track.Ordinal, null, null,
                [
                    new CoverageEntry(BitstreamStage, track.Ordinal, BitstreamScope, CoverageState.Failed, "internal-error")
                    {
                        Detail = $"The compressed data of {track.Name} could not be examined because of an internal error ({exception.GetType().Name}: {exception.Message})."
                    }
                ]));
            }
        }
        Say(progress, BitstreamStage, 0, StageEventKind.Finished, cancelled ? "Cancelled" : "Done");
        return new BitstreamStageResult(tracks, sink.Freeze(), cancelled);
    }

    private static TrackBitstream AnalyzeTrack(TrackModel track, TrackIndexResult result, IMediaSource source, FindingSink sink,
        AnalysisBudget budget, AnalysisOptions options, AnalyzerRegistry registry, IProgress<StageEvent>? progress)
    {
        if (options.Bitstream == BitstreamMode.Off) return Unchecked(track, CoverageState.Skipped, "not-requested", degrades: false);
        if (result.Index.Count == 0) return Unchecked(track, CoverageState.Skipped, "no-samples", degrades: false);

        var analyzer = track.Entries.Count > 0 ? registry.For(track.Entries[0].Type) : null;
        if (analyzer is null)
        {
            var examined = track.IsVideo || track.IsAudio;
            var entry = track.Entries.Count > 0 ? track.Entries[0].Type : "";
            return new TrackBitstream(track.Ordinal, null, null,
            [
                new CoverageEntry(BitstreamStage, track.Ordinal, BitstreamScope, CoverageState.Skipped, examined ? "no-analyzer" : "not-applicable", examined)
                {
                    Detail = examined
                        ? $"The compressed data of {track.Name} ({(entry.Length == 0 ? "no sample entry" : $"'{entry}'")}) is not examined: this version has no analyzer for that codec."
                        : $"{track.Name} carries {track.Label.ToLowerInvariant()} data, which has no bitstream checks."
                }
            ]);
        }

        var info = new TrackInfo(track.Ordinal, track.TrackId, track.HandlerType, track.TimeScale, result.Index, track.Entries);
        var byteBudget = options.Bitstream == BitstreamMode.Full ? long.MaxValue : options.LightBytesPerTrack;
        var context = new TrackAnalysisContext(info, source, sink, budget, options.Bitstream, byteBudget,
            fraction => Say(progress, BitstreamStage, track.Ordinal, StageEventKind.Progress, track.Name, fraction));
        Say(progress, BitstreamStage, track.Ordinal, StageEventKind.Started, $"Examining {track.Name} ({analyzer.Name})");
        var outcome = analyzer.Analyze(context);
        Say(progress, BitstreamStage, track.Ordinal, StageEventKind.Finished, track.Name);
        return new TrackBitstream(track.Ordinal, analyzer.Name, outcome.Analysis, outcome.Coverage);
    }

    private static TrackBitstream Unchecked(TrackModel track, CoverageState state, string reason, bool degrades) =>
        new(track.Ordinal, null, null, [new CoverageEntry(BitstreamStage, track.Ordinal, BitstreamScope, state, reason, degrades)]);

    private static void Say(IProgress<StageEvent>? progress, string stage, int track, StageEventKind kind, string message, double fraction = 0) =>
        progress?.Report(new StageEvent(stage, track, kind, message, fraction));

    private static string Fmt(long value) => Fields.Fmt.Dec(value);
}
