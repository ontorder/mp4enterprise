using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Surrounding facts shared by analysis-time checks and on-demand field descriptions.</summary>
internal static class BoxInspection
{
    public const int MaxPayloadBytes = 1 << 20;

    public static bool PrefixOnly(uint type) =>
        type == Fcc.Mdat || type == Fcc.Of("free") || type == Fcc.Of("skip") || type == Fcc.Of("wide");

    public static SampleEntryInfo? Entry(BoxTree tree, BoxNode node, TrackModel? track)
    {
        if (track is null) return null;
        for (var parent = tree.ParentOf(node.Index); parent >= 0; parent = tree.ParentOf(parent))
        {
            var ancestor = tree[parent];
            if (ancestor.ParentIndex < 0 || tree[ancestor.ParentIndex].TypeCode != Fcc.Stsd) continue;
            return track.Entries.FirstOrDefault(e => e.Offset == ancestor.Offset);
        }
        return null;
    }

    public static BoxHints Hints(BoxNode node, MovieModel movie, IReadOnlyCollection<uint> trackIds,
        SampleEntryInfo? entry, long? samples, long first = 0, int rows = BoxParse.DefaultPage) => new()
        {
            PayloadLength = node.PayloadSize,
            HeaderSize = node.HeaderSize,
            DeclaredSize = node.DeclaredSize > long.MaxValue ? long.MaxValue : (long)node.DeclaredSize,
            EntryWidth = entry?.Width ?? 0,
            EntryHeight = entry?.Height ?? 0,
            TrackIds = trackIds,
            SampleCount = samples,
            MovieTimeScale = movie.TimeScale,
            FirstEntry = Math.Max(0, first),
            MaxEntries = rows
        };
}
