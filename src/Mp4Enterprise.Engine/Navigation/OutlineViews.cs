using Mp4Enterprise.Engine.Features.OpenMedia;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The ways one snapshot can be laid out as a list. Each is a different hierarchy over the same entities, so any
/// finding can be shown in whichever view fits it.
/// </summary>
internal enum OutlineView : byte
{
    /// <summary>File, tracks, seconds of decode time, samples. Seconds are list structure only; they are not objects of the file.</summary>
    Media,
    /// <summary>File, tracks, groups of pictures (runs that start at a sync sample), samples.</summary>
    Gop,
    /// <summary>File and its boxes exactly as they lie in the file.</summary>
    Boxes,
    /// <summary>Findings, worst first.</summary>
    Findings
}

internal static class OutlineViews
{
    public static IOutlineSource Create(MediaSnapshot snapshot, OutlineView view) => view switch
    {
        OutlineView.Media => new TimelineOutlineSource(snapshot, byGop: false),
        OutlineView.Gop => new TimelineOutlineSource(snapshot, byGop: true),
        OutlineView.Boxes => new BoxOutlineSource(snapshot.Tree),
        OutlineView.Findings => new FindingOutlineSource(snapshot.Listed.Count),
        _ => throw new ArgumentOutOfRangeException(nameof(view))
    };
}
