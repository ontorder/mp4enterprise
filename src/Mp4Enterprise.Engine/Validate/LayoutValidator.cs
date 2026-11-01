using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>File-level structure: which of ftyp, moov and mdat exist, and in what order. Reads the box tree only.</summary>
internal static class LayoutValidator
{
    public const string Scope = "layout";

    public static CoverageEntry Run(ValidationContext context, FindingSink sink)
    {
        var tree = context.Tree;
        var movie = context.Movie;
        // An unrecognised file already carries layout.format-unconfirmed; asking for a moov in it would only add noise.
        if (!context.Recognized || tree.Count == 0) return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);

        var top = tree.TopLevel().ToList();
        var mdatCount = 0;
        long mdatBytes = 0;
        var firstMdat = -1;
        var moovs = new List<int>();
        foreach (var index in top)
        {
            var node = tree[index];
            if (node.TypeCode == Fcc.Mdat)
            {
                mdatCount++;
                mdatBytes += node.PayloadSize;
                if (firstMdat < 0) firstMdat = index;
            }
            else if (node.TypeCode == Fcc.Moov) moovs.Add(index);
        }

        if (moovs.Count == 0)
        {
            var segment = movie.MoofCount > 0;
            var message = segment
                ? $"The file has no movie box (moov) but {Fmt.Dec(movie.MoofCount)} movie fragment box(es) (moof): it looks like a media segment of a fragmented stream, which is played together with its initialization segment."
                : mdatCount == 0
                    ? "The file has no movie box (moov), so its tracks and sample tables are unknown, and it holds no media data either."
                    : $"The file has no movie box (moov), so its tracks and sample tables are unknown. It does hold {Fmt.Dec(mdatCount)} media data box{(mdatCount == 1 ? "" : "es")} with {Fmt.Size(mdatBytes)}, which may be recoverable.";
            sink.Report(LayoutRules.NoMoov, EntityKey.File, message, severity: segment ? Severity.Info : Severity.Error,
                evidence: [new("mdat-boxes", Fmt.Dec(mdatCount)), new("mdat-bytes", Fmt.Dec(mdatBytes)), new("moof-boxes", Fmt.Dec(movie.MoofCount))]);
        }

        for (var i = 1; i < moovs.Count; i++)
        {
            var node = tree[moovs[i]];
            sink.Report(LayoutRules.MultipleMoov, node.Key,
                $"This is movie box {Fmt.Dec(i + 1)} of {Fmt.Dec(moovs.Count)}, at offset {Fmt.Dec(node.Offset)}; the first one is at offset {Fmt.Dec(tree[moovs[0]].Offset)}. Only the first is used by most players.",
                node.Offset, evidence: [new("moov-boxes", Fmt.Dec(moovs.Count))]);
        }

        if (movie.Ftyp is null)
        {
            sink.Report(LayoutRules.NoFtyp, EntityKey.File, $"The file has no ftyp box; its first box is {Fmt.FourCc(tree[top[0]].TypeCode)}.");
        }
        else if (top.Count > 0 && top[0] != movie.Ftyp.BoxIndex)
        {
            var node = tree[movie.Ftyp.BoxIndex];
            var before = top.TakeWhile(i => i != movie.Ftyp.BoxIndex).Select(i => tree[i].Type).Take(4);
            sink.Report(LayoutRules.FtypNotFirst, node.Key,
                $"ftyp is not the first box; it comes after {string.Join(", ", before)}.", node.Offset);
        }

        if (!movie.IsFragmented && moovs.Count > 0 && firstMdat >= 0 && moovs[0] > firstMdat)
        {
            var node = tree[moovs[0]];
            sink.Report(LayoutRules.MoovAfterMdat, node.Key,
                $"moov starts at offset {Fmt.Dec(node.Offset)}, after the media data (mdat at offset {Fmt.Dec(tree[firstMdat].Offset)}); the file cannot start playing before it has been read up to the end.",
                node.Offset);
        }

        return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);
    }
}
