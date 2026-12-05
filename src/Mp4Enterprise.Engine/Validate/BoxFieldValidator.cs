using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>Runs box-local checks during analysis; opening a details page must never change findings.</summary>
internal static class BoxFieldValidator
{
    public const string Scope = "box-fields";

    public static CoverageEntry Run(ValidationContext context, FindingSink sink)
    {
        var tree = context.Tree;
        var movie = context.Movie;
        var trackIds = movie.Tracks.Select(t => t.TrackId).ToHashSet();
        var tracks = movie.Tracks.ToDictionary(t => t.TrakBoxIndex);
        TrackModel? track = null;
        var trackEnd = -1;
        var skipped = 0;
        var trex = new Dictionary<int, HashSet<uint>>();
        var incompleteTrex = new HashSet<int>();
        foreach (var node in tree.Nodes)
        {
            if (context.Budget.ShouldStop())
                return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, context.Budget.ExhaustedReason!)
                { Detail = "Box field checks stopped at the analysis budget." };
            if (node.Index >= trackEnd) track = null;
            if (tracks.TryGetValue(node.Index, out var current))
            {
                track = current;
                trackEnd = tree.SubtreeEnd(node.Index);
            }
            var parent = tree.ParentOf(node.Index);
            var parentType = parent < 0 ? 0 : tree[parent].TypeCode;
            if (BoxDescribers.Find(node.TypeCode, parentType) is null) continue;
            var isTrex = node.TypeCode == Fcc.Of("trex") && parentType == Fcc.Of("mvex");
            if (node.IsCut)
            {
                skipped++;
                if (isTrex) incompleteTrex.Add(parent);
                continue;
            }
            var prefixOnly = BoxInspection.PrefixOnly(node.TypeCode);
            if (!prefixOnly && node.PayloadSize > BoxInspection.MaxPayloadBytes)
            {
                skipped++;
                if (isTrex) incompleteTrex.Add(parent);
                continue;
            }
            var length = prefixOnly ? 0 : (int)node.PayloadSize;
            var payload = new byte[length];
            context.Reader.ReadExact(node.PayloadOffset, payload);
            var box = new BoxContext(node.PayloadOffset, node.Key, sink, null);
            var entry = BoxInspection.Entry(tree, node, track);
            var samples = track is null ? null : context.Index.ForTrack(track.Ordinal)?.Stats.DeclaredSamples;
            BoxDescribers.TryDescribe(node.TypeCode, parentType, payload, box, movie.IsQuickTime,
                BoxInspection.Hints(node, movie, trackIds, entry, samples));
            if (isTrex)
            {
                var parsed = TrexBox.Parse(payload, new BoxContext(node.PayloadOffset, node.Key, null, null));
                if (parsed is not null)
                {
                    if (!trex.TryGetValue(parent, out var ids)) trex[parent] = ids = [];
                    ids.Add(parsed.TrackId);
                }
                else incompleteTrex.Add(parent);
            }
        }
        foreach (var node in tree.Nodes)
        {
            if (node.TypeCode != Fcc.Of("mvex") || node.IsCut || incompleteTrex.Contains(node.Index)) continue;
            MvexBox.CheckTrexCoverage(trackIds, trex.GetValueOrDefault(node.Index) ?? [],
                new BoxContext(node.PayloadOffset, node.Key, sink, null));
        }
        return skipped == 0 ? CoverageEntry.Complete(ValidateStage.Name, 0, Scope)
            : new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "box-payload-unavailable")
            { Detail = $"{skipped} recognized box(es) were cut or exceeded the 1 MiB field-check limit; their fields were not validated." };
    }
}
