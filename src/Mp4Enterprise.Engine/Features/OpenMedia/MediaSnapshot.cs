using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>What the bitstream stage did for one track: which analyzer ran, what it learned, and what it did not check.</summary>
internal sealed record TrackBitstream(int Track, string? Analyzer, ITrackAnalysis? Analysis, IReadOnlyList<CoverageEntry> Coverage);

/// <summary>
/// Everything one analysis of one file produced, immutable once built and safe to read from any thread. It is the source
/// of truth that every view, detail panel and report is derived from; nothing in it is ever recomputed from the file
/// except when a detail view re-reads a few bytes to show them. Findings are listed in a fixed order so that
/// <see cref="EntityKey.FindingRow"/> keys stay valid for the life of the snapshot.
/// </summary>
internal sealed class MediaSnapshot
{
    public required FileIdentity Identity { get; init; }
    public required AnalysisOptions Options { get; init; }
    public required BoxScanResult Scan { get; init; }
    public required MovieModel Movie { get; init; }
    public required IndexResult Index { get; init; }
    public required ValidateResult Validation { get; init; }
    public required IReadOnlyList<TrackBitstream> Bitstreams { get; init; }
    /// <summary>What external tools reported. Observations of those tools only: no other member of the snapshot is derived from it.</summary>
    public ExternalResult External { get; init; } = ExternalResult.Empty;
    public required IReadOnlyList<TrackStatistics> Statistics { get; init; }
    public required IReadOnlyList<ProducerClue> Producer { get; init; }
    public required FrozenFindings Findings { get; init; }
    public required IReadOnlyList<CoverageEntry> Coverage { get; init; }
    public required InspectionState State { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required long BytesRead { get; init; }

    public BoxTree Tree => Scan.Tree;

    /// <summary>Individual findings ordered by severity (worst first), then rule, track, location. The position in this list is the finding's key.</summary>
    public IReadOnlyList<Finding> Listed => listed ??= Order(Findings.Items);
    private IReadOnlyList<Finding>? listed;

    public TrackModel? TrackAt(int ordinal) => ordinal >= 1 && ordinal <= Movie.Tracks.Count ? Movie.Tracks[ordinal - 1] : null;

    /// <summary>The track whose <c>trak</c> box is this box or one of its ancestors, or null for boxes outside every track.</summary>
    public TrackModel? TrackContaining(int box)
    {
        for (var node = box; node >= 0 && node < Tree.Count; node = Tree.ParentOf(node))
            foreach (var track in Movie.Tracks)
                if (track.TrakBoxIndex == node) return track;
        return null;
    }
    public TrackStatistics? StatisticsOf(int ordinal) => ordinal >= 1 && ordinal <= Statistics.Count ? Statistics[ordinal - 1] : null;
    public ITrackIndex? IndexOf(int ordinal) => Index.ForTrack(ordinal)?.Index;
    public ITrackAnalysis? AnalysisOf(int ordinal) => ordinal >= 1 && ordinal <= Bitstreams.Count ? Bitstreams[ordinal - 1].Analysis : null;

    /// <summary>Every coverage entry that is not <see cref="CoverageState.Complete"/>: the "not checked" list shown next to the findings. Empty when everything that was meant to be checked was checked.</summary>
    public IEnumerable<CoverageEntry> NotChecked => Coverage.Where(c => c.State != CoverageState.Complete);

    private static IReadOnlyList<Finding> Order(IReadOnlyList<Finding> items)
    {
        var order = new (Finding Finding, int Position)[items.Count];
        for (var i = 0; i < order.Length; i++) order[i] = (items[i], i);
        Array.Sort(order, static (a, b) =>
        {
            var byRank = b.Finding.Severity.CompareTo(a.Finding.Severity);
            if (byRank != 0) return byRank;
            byRank = string.CompareOrdinal(a.Finding.RuleId, b.Finding.RuleId);
            if (byRank != 0) return byRank;
            byRank = a.Finding.Subject.TrackOrdinal.CompareTo(b.Finding.Subject.TrackOrdinal);
            if (byRank != 0) return byRank;
            byRank = (a.Finding.Count > 1).CompareTo(b.Finding.Count > 1);
            if (byRank != 0) return byRank;
            byRank = Location(a.Finding).CompareTo(Location(b.Finding));
            return byRank != 0 ? byRank : a.Position.CompareTo(b.Position);
        });
        var sorted = new Finding[order.Length];
        for (var i = 0; i < sorted.Length; i++) sorted[i] = order[i].Finding;
        return sorted;
    }

    private static long Location(Finding finding) => finding.Offset ?? (finding.Subject.Kind == EntityKind.Sample ? finding.Subject.B : long.MaxValue);

    /// <summary>Completed when every check that matters ran to the end; otherwise Partial, or Cancelled when the caller stopped the analysis.</summary>
    public static InspectionState Judge(IEnumerable<CoverageEntry> coverage, bool cancelled)
    {
        if (cancelled) return InspectionState.Cancelled;
        foreach (var entry in coverage)
            if (entry.Degrades && entry.State != CoverageState.Complete) return InspectionState.Partial;
        return InspectionState.Completed;
    }
}
