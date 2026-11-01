using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>Everything the index stage produced: one index per track, their timelines, the table-structure findings and the coverage.</summary>
internal sealed record IndexResult(
    IReadOnlyList<TrackIndexResult> Tracks,
    IReadOnlyList<TrackTimeline> Timelines,
    FrozenFindings Findings,
    IReadOnlyList<CoverageEntry> Coverage)
{
    public TrackIndexResult? ForTrack(int ordinal) => ordinal >= 1 && ordinal <= Tracks.Count ? Tracks[ordinal - 1] : null;
    public TrackTimeline? TimelineOf(int ordinal) => ordinal >= 1 && ordinal <= Timelines.Count ? Timelines[ordinal - 1] : null;
}

/// <summary>Builds the sample index of every track of a movie under one shared sample allowance.</summary>
internal static class IndexStage
{
    public static IndexResult Run(MovieModel movie, IMediaSource source, AnalysisBudget budget, IndexLimits? limits = null)
    {
        limits ??= IndexLimits.Default;
        var sink = new FindingSink();
        var quota = new SampleQuota(limits.MaxSamplesPerFile);
        var tracks = new List<TrackIndexResult>(movie.Tracks.Count);
        foreach (var track in movie.Tracks)
            tracks.Add(SampleIndexBuilder.Build(track, source, budget, sink, limits, quota, movie.IsFragmented));

        var timelines = new List<TrackTimeline>(tracks.Count);
        foreach (var track in tracks) timelines.Add(TrackTimeline.Build(track, movie.TimeScale));

        return new IndexResult(tracks, timelines, sink.Freeze(), tracks.ConvertAll(t => t.Coverage));
    }
}
