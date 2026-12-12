using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

internal static class ColorChecks
{
    public const string Stage = "color";

    public static IReadOnlyList<CoverageEntry> Run(MovieModel movie, IReadOnlyList<TrackBitstream> tracks, FindingSink sink)
    {
        var coverage = new List<CoverageEntry>();
        foreach (var track in movie.Tracks.Where(t => t.IsVideo))
        {
            var color = tracks.FirstOrDefault(t => t.Track == track.Ordinal)?.Analysis?.Color;
            if (color is null)
            {
                coverage.Add(new(Stage, track.Ordinal, "metadata", CoverageState.Skipped, "no-bitstream-color", false));
                continue;
            }
            // Until the comparison is made per sample entry and per run, it is only made when the whole track has one declaration to
            // compare: one entry, at most one run in each list, every list complete, nothing read under a hypothesis or from a cut VUI.
            if (track.Entries.Count != 1 || color.Colour.Count > 1 || color.Mastering.Count > 1 || color.ContentLight.Count > 1
                || color.PreferredTransfer.Count > 1 || color.RunsTruncated || color.HypothesisedEntries.Count > 0 || color.Colour.Any(run => run.Vui.Cut))
            {
                coverage.Add(new(Stage, track.Ordinal, "metadata", CoverageState.Partial, "changing-configuration")
                { Detail = "Cross-checking colour across multiple sample entries or changing SPS generations is not implemented." });
                continue;
            }
            var entry = track.Entries[0];
            var colrBoxes = entry.Children.Where(c => c.Type == "colr").ToArray();
            if (colrBoxes.Length > 1 || colrBoxes.Any(c => c.Cut || c.Payload is null))
            {
                coverage.Add(new(Stage, track.Ordinal, "metadata", CoverageState.Partial, "ambiguous-container-color"));
                continue;
            }
            ColrInfo? container = null;
            if (colrBoxes.FirstOrDefault() is { Payload: { } payload } box)
                container = ColrBox.Parse(payload, new BoxContext(box.PayloadOffset, EntityKey.Track(track.Ordinal), null, null));
            if (container is { Truncated: true } || container is { HasColourCodes: false })
            {
                coverage.Add(new(Stage, track.Ordinal, "metadata", CoverageState.Skipped, "unsupported-container-color"));
                continue;
            }
            // Without a colour run the stream declares nothing here: there is nothing to compare and nothing that could conflict.
            var vui = color.Colour.Count == 1 ? color.Colour[0].Vui : null;
            if (container is not null && vui is not null)
                Compare(container, vui, track.Ordinal, colrBoxes[0].PayloadOffset, sink);
            var transfer = container?.Transfer ?? vui?.Transfer;
            if (transfer == 16 && color.Mastering.Count == 0 &&
                !entry.Children.Any(c => c.Type == "mdcv" && !c.Cut && c.Payload is { Length: >= 24 }))
                sink.Report(ColorRules.HdrIncomplete, EntityKey.Track(track.Ordinal),
                    "PQ transfer is declared, but no mastering display metadata was observed in the container or scanned bitstream.");
            coverage.Add(CoverageEntry.Complete(Stage, track.Ordinal, "metadata"));
            coverage.Add(new(Stage, track.Ordinal, "decoded-pixels", CoverageState.Skipped, "decoder-not-implemented", false)
            { Detail = "Pixel range, clipping and actual HDR appearance were not checked; only metadata and compressed headers were inspected." });
        }
        return coverage;
    }

    /// <summary>Compares what both sides declare. A value the VUI does not declare is null and takes part in no comparison.</summary>
    private static void Compare(ColrInfo container, VuiColour bitstream, int track, long offset, FindingSink sink)
    {
        void Conflict(string field, string name, int outer, int inner, int delta)
        {
            sink.Report(ColorRules.MetadataConflict, EntityKey.Track(track),
                $"{name}: colr declares {outer}, AVC VUI declares {inner}. The container takes precedence; decoded pixel values were not checked.",
                offset + delta, fieldPath: "colr." + field);
        }
        if (bitstream.DescriptionPresent)
        {
            if (bitstream.Primaries is { } primaries && container.Primaries != 2 && primaries != 2 && container.Primaries != primaries)
                Conflict("colour_primaries", "Colour primaries", container.Primaries, primaries, 4);
            if (bitstream.Transfer is { } transfer && container.Transfer != 2 && transfer != 2 && container.Transfer != transfer)
                Conflict("transfer_characteristics", "Transfer characteristics", container.Transfer, transfer, 6);
            if (bitstream.Matrix is { } matrix && container.Matrix != 2 && matrix != 2 && container.Matrix != matrix)
                Conflict("matrix_coefficients", "Matrix coefficients", container.Matrix, matrix, 8);
        }
        if (container.HasRangeFlag && bitstream.SignalTypePresent && bitstream.FullRange is { } full && container.FullRange != full)
            Conflict("full_range_flag", "Full range flag", container.FullRange ? 1 : 0, full ? 1 : 0, 10);
    }
}
