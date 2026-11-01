using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>Where an entity can be shown in one view. <see cref="Exact"/> is false when the view has no row for the entity itself and <see cref="Key"/> is the nearest one (the box a sample's bytes lie in, the track a box belongs to).</summary>
internal readonly record struct OutlineTarget(EntityKey Key, bool Exact);

/// <summary>
/// Answers "where is this in that view?" for any entity of the snapshot, so a finding can be followed into the box list,
/// a box into its track, a sample into the file bytes. Every answer is a key the view's source can reach, or null when
/// the view has nothing at all to show for the entity.
/// </summary>
internal static class OutlineLocator
{
    public static OutlineTarget? Resolve(MediaSnapshot snapshot, OutlineView view, EntityKey key) => view switch
    {
        OutlineView.Media or OutlineView.Gop => InTimeline(snapshot, view, key, depth: 0),
        OutlineView.Boxes => InBoxes(snapshot, key, depth: 0),
        OutlineView.Findings => InFindings(snapshot, key),
        _ => null
    };

    /// <summary>The view that shows an entity most naturally: the current one when it can, else the one built for that kind of entity.</summary>
    public static OutlineView BestView(EntityKey key, OutlineView current) => key.Kind switch
    {
        EntityKind.Box or EntityKind.Gap => OutlineView.Boxes,
        EntityKind.Finding => OutlineView.Findings,
        EntityKind.Gop => OutlineView.Gop,
        EntityKind.Track or EntityKind.Second or EntityKind.Chunk or EntityKind.Sample =>
            current is OutlineView.Media or OutlineView.Gop ? current : OutlineView.Media,
        _ => current
    };

    private static OutlineTarget? InTimeline(MediaSnapshot snapshot, OutlineView view, EntityKey key, int depth)
    {
        var byGop = view == OutlineView.Gop;
        switch (key.Kind)
        {
            case EntityKind.File:
                return new OutlineTarget(key, true);

            case EntityKind.Track:
                return snapshot.TrackAt(key.TrackOrdinal) is null ? null : new OutlineTarget(key, true);

            case EntityKind.Second or EntityKind.Gop:
            {
                var stats = snapshot.StatisticsOf(key.TrackOrdinal);
                if (stats is null) return null;
                var own = key.Kind == EntityKind.Gop ? stats.Gops : stats.Seconds;
                var run = own.IndexOfLabel(key.B);
                if (run < 0) return null;
                if (byGop == (key.Kind == EntityKind.Gop)) return new OutlineTarget(key, true);
                return new OutlineTarget(EntityKey.Sample(key.TrackOrdinal, own.First(run) + 1L), false);
            }

            case EntityKind.Sample:
            {
                var index = snapshot.IndexOf(key.TrackOrdinal);
                return index is not null && key.B >= 1 && key.B <= index.Count ? new OutlineTarget(key, true) : null;
            }

            case EntityKind.Chunk:
            {
                var index = snapshot.IndexOf(key.TrackOrdinal);
                if (index is null || key.B < 1 || key.B > index.ChunkCount) return null;
                var chunk = index.Chunk((int)(key.B - 1));
                return chunk.SampleCount > 0 && chunk.FirstSample < index.Count
                    ? new OutlineTarget(EntityKey.Sample(key.TrackOrdinal, chunk.FirstSample + 1L), false)
                    : new OutlineTarget(EntityKey.Track(key.TrackOrdinal), false);
            }

            case EntityKind.Box:
            {
                if (key.A < 0 || key.A >= snapshot.Tree.Count) return null;
                var track = TrackContaining(snapshot, (int)key.A);
                return new OutlineTarget(track is null ? EntityKey.File : EntityKey.Track(track.Ordinal), false);
            }

            case EntityKind.Gap:
                return new OutlineTarget(EntityKey.File, false);

            case EntityKind.Finding:
            {
                if (depth > 0 || key.A < 0 || key.A >= snapshot.Listed.Count) return null;
                var finding = snapshot.Listed[(int)key.A];
                var found = InTimeline(snapshot, view, finding.Subject, depth + 1);
                return found is { } target ? target with { Exact = false } : new OutlineTarget(EntityKey.File, false);
            }

            default:
                return null;
        }
    }

    private static OutlineTarget? InBoxes(MediaSnapshot snapshot, EntityKey key, int depth)
    {
        var tree = snapshot.Tree;
        switch (key.Kind)
        {
            case EntityKind.File:
                return new OutlineTarget(key, true);

            case EntityKind.Box:
                return key.A >= 0 && key.A < tree.Count ? new OutlineTarget(key, true) : null;

            case EntityKind.Track:
            {
                var track = snapshot.TrackAt(key.TrackOrdinal);
                if (track is null) return null;
                return track.TrakBoxIndex >= 0 && track.TrakBoxIndex < tree.Count
                    ? new OutlineTarget(EntityKey.Box(track.TrakBoxIndex), true)
                    : new OutlineTarget(EntityKey.File, false);
            }

            case EntityKind.Second or EntityKind.Gop or EntityKind.Sample or EntityKind.Chunk:
            {
                var offset = FirstByte(snapshot, key);
                return offset is null ? null : AtOffset(tree, offset.Value, exact: false);
            }

            case EntityKind.Gap:
                return AtOffset(tree, key.A, exact: true);

            case EntityKind.Finding:
            {
                if (depth > 0 || key.A < 0 || key.A >= snapshot.Listed.Count) return null;
                var finding = snapshot.Listed[(int)key.A];
                var located = finding.Subject.Kind is EntityKind.File ? null : InBoxes(snapshot, finding.Subject, depth + 1);
                if (located is { } target) return target with { Exact = false };
                return finding.Offset is { } offset ? AtOffset(tree, offset, exact: false) : new OutlineTarget(EntityKey.File, false);
            }

            default:
                return null;
        }
    }

    private static OutlineTarget? InFindings(MediaSnapshot snapshot, EntityKey key)
    {
        var listed = snapshot.Listed;
        if (key.Kind == EntityKind.Finding) return key.A >= 0 && key.A < listed.Count ? new OutlineTarget(key, true) : null;
        if (key.Kind == EntityKind.File) return null;

        // The first finding that is about this entity, worst first (the list is already ordered that way).
        for (var i = 0; i < listed.Count; i++)
            if (listed[i].Subject == key) return new OutlineTarget(EntityKey.FindingRow(i), false);
        return null;
    }

    /// <summary>Where the bytes of a sample, chunk, second or group begin in the file, or null when the entity does not exist.</summary>
    private static long? FirstByte(MediaSnapshot snapshot, EntityKey key)
    {
        var index = snapshot.IndexOf(key.TrackOrdinal);
        if (index is null) return null;
        switch (key.Kind)
        {
            case EntityKind.Sample:
                return key.B >= 1 && key.B <= index.Count ? index.Offset((int)(key.B - 1)) : null;
            case EntityKind.Chunk:
                return key.B >= 1 && key.B <= index.ChunkCount ? index.Chunk((int)(key.B - 1)).Offset : null;
            case EntityKind.Second or EntityKind.Gop:
            {
                var stats = snapshot.StatisticsOf(key.TrackOrdinal);
                var groups = key.Kind == EntityKind.Gop ? stats?.Gops : stats?.Seconds;
                var run = groups?.IndexOfLabel(key.B) ?? -1;
                return run >= 0 ? index.Offset(groups!.First(run)) : null;
            }
            default:
                return null;
        }
    }

    private static OutlineTarget AtOffset(BoxTree tree, long offset, bool exact)
    {
        var (box, contains) = BoxAt(tree, offset);
        if (box < 0) return new OutlineTarget(EntityKey.File, false);
        return new OutlineTarget(EntityKey.Box(box), exact && contains);
    }

    /// <summary>
    /// The innermost box that holds a file offset. When no box does (a gap between boxes, or bytes after the last one) it
    /// is the top-level box that precedes the offset, with <c>Contains</c> false; -1 when the offset is before every box.
    /// </summary>
    private static (int Box, bool Contains) BoxAt(BoxTree tree, long offset)
    {
        // Boxes are stored in file order, so the last one starting at or before the offset is the only candidate.
        int low = 0, high = tree.Count - 1, found = -1;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (tree[mid].Offset <= offset) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        if (found < 0) return (-1, false);

        var top = found;
        for (var box = found; box >= 0; box = Up(tree, box))
        {
            if (offset < tree[box].End) return (box, true);
            top = box;
        }
        return (top, false);
    }

    private static int Up(BoxTree tree, int box)
    {
        var parent = tree[box].ParentIndex;
        return parent >= 0 && parent < box ? parent : -1;
    }

    private static TrackModel? TrackContaining(MediaSnapshot snapshot, int box)
    {
        var tree = snapshot.Tree;
        for (var node = box; node >= 0; node = Up(tree, node))
            foreach (var track in snapshot.Movie.Tracks)
                if (track.TrakBoxIndex == node) return track;
        return null;
    }
}
