using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// Everything the container validators read: the box tree, the movie model and the sample index, plus the source for the
/// few header bytes the model does not keep. Single-threaded; small derived facts are cached on first use.
/// </summary>
internal sealed class ValidationContext
{
    private readonly bool[]?[] externalDescriptions;

    public ValidationContext(BoxTree tree, bool recognized, MovieModel movie, IndexResult index, IMediaSource source, AnalysisBudget budget)
    {
        Tree = tree;
        Recognized = recognized;
        Movie = movie;
        Index = index;
        Source = source;
        Budget = budget;
        Reader = new PageReader(source, 4096, budget);
        externalDescriptions = new bool[]?[movie.Tracks.Count];
    }

    public BoxTree Tree { get; }
    /// <summary>The scanner found a top-level ftyp, styp, moov or moof, so the file is ISO base media.</summary>
    public bool Recognized { get; }
    public MovieModel Movie { get; }
    public IndexResult Index { get; }
    public IMediaSource Source { get; }
    public AnalysisBudget Budget { get; }
    public PageReader Reader { get; }

    /// <summary>For each sample description of the track (1-based), whether its data lies outside this file.</summary>
    public bool[] ExternalDescriptions(TrackModel track) =>
        externalDescriptions[track.Ordinal - 1] ??= TrackBoxes.ExternalDescriptions(Tree, Reader, track);
}

internal sealed record ValidateResult(FrozenFindings Findings, IReadOnlyList<CoverageEntry> Coverage);

/// <summary>
/// Judges the movie against the container rules: file layout, where the samples sit in the file, and whether the
/// times, edit lists and durations agree with each other. Each validator is independent and reports what it did not
/// check as coverage; an internal fault in one is isolated to a failed coverage entry and never hides the others.
/// </summary>
internal static class ValidateStage
{
    public const string Name = "validate";

    public static ValidateResult Run(ValidationContext context)
    {
        var sink = new FindingSink();
        var coverage = new List<CoverageEntry>();

        Isolated("layout", 0, coverage, () => coverage.Add(LayoutValidator.Run(context, sink)));
        Isolated(MovieValidator.Scope, 0, coverage, () => coverage.Add(MovieValidator.Run(context, sink)));
        Isolated(BoxFieldValidator.Scope, 0, coverage, () => coverage.Add(BoxFieldValidator.Run(context, sink)));

        var movie = context.Movie;
        if (movie.MoovCount == 0 || movie.Tracks.Count == 0)
        {
            coverage.Add(new CoverageEntry(Name, 0, "samples", CoverageState.Skipped, movie.MoovCount == 0 ? "no-moov" : "no-tracks")
            {
                Detail = movie.MoovCount == 0
                    ? "The file has no movie box, so there are no sample tables to validate."
                    : "The movie box lists no tracks, so there are no sample tables to validate."
            });
            return new ValidateResult(sink.Freeze(), coverage);
        }

        var mdats = MdatRanges.Of(context.Tree);
        Isolated(SampleTableValidator.Scope, 0, coverage, () => coverage.AddRange(SampleTableValidator.Run(context, sink, mdats)));
        Isolated(ChunkLayoutValidator.Scope, 0, coverage, () => coverage.Add(ChunkLayoutValidator.Run(context, sink, mdats)));
        Isolated(TimingValidator.Scope, 0, coverage, () => coverage.AddRange(TimingValidator.Run(context, sink)));
        return new ValidateResult(sink.Freeze(), coverage);
    }

    private static void Isolated(string scope, int track, List<CoverageEntry> coverage, Action run)
    {
        var before = coverage.Count;
        try
        {
            run();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or IOException))
        {
            coverage.RemoveRange(before, coverage.Count - before);
            coverage.Add(new CoverageEntry(Name, track, scope, CoverageState.Failed, "internal-error")
            {
                Detail = $"The {scope} checks stopped on an internal error ({exception.GetType().Name}: {exception.Message}); their results are not available."
            });
        }
    }
}
