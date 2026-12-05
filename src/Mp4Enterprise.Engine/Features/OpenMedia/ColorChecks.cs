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
            if (track.Entries.Count != 1 || color.ChangesInStream)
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
            if (container is not null)
                Compare(container, color, track.Ordinal, colrBoxes[0].PayloadOffset, sink);
            var transfer = container?.Transfer ?? color.TransferCharacteristics;
            if (transfer == 16 && color.MasteringDisplay is null &&
                !entry.Children.Any(c => c.Type == "mdcv" && !c.Cut && c.Payload is { Length: >= 24 }))
                sink.Report(ColorRules.HdrIncomplete, EntityKey.Track(track.Ordinal),
                    "PQ transfer is declared, but no mastering display metadata was observed in the container or scanned bitstream.");
            coverage.Add(CoverageEntry.Complete(Stage, track.Ordinal, "metadata"));
            coverage.Add(new(Stage, track.Ordinal, "decoded-pixels", CoverageState.Skipped, "decoder-not-implemented", false)
            { Detail = "Pixel range, clipping and actual HDR appearance were not checked; only metadata and compressed headers were inspected." });
        }
        return coverage;
    }

    private static void Compare(ColrInfo container, BitstreamColorInfo bitstream, int track, long offset, FindingSink sink)
    {
        void Conflict(string field, string name, int outer, int inner, int delta)
        {
            sink.Report(ColorRules.MetadataConflict, EntityKey.Track(track),
                $"{name}: colr declares {outer}, AVC VUI declares {inner}. The container takes precedence; decoded pixel values were not checked.",
                offset + delta, fieldPath: "colr." + field);
        }
        if (bitstream.HasColourDescription)
        {
            if (container.Primaries != 2 && bitstream.ColourPrimaries != 2 && container.Primaries != bitstream.ColourPrimaries)
                Conflict("colour_primaries", "Colour primaries", container.Primaries, bitstream.ColourPrimaries, 4);
            if (container.Transfer != 2 && bitstream.TransferCharacteristics != 2 && container.Transfer != bitstream.TransferCharacteristics)
                Conflict("transfer_characteristics", "Transfer characteristics", container.Transfer, bitstream.TransferCharacteristics, 6);
            if (container.Matrix != 2 && bitstream.MatrixCoefficients != 2 && container.Matrix != bitstream.MatrixCoefficients)
                Conflict("matrix_coefficients", "Matrix coefficients", container.Matrix, bitstream.MatrixCoefficients, 8);
        }
        if (container.HasRangeFlag && bitstream.HasVideoSignalType && container.FullRange != bitstream.FullRange)
            Conflict("full_range_flag", "Full range flag", container.FullRange ? 1 : 0, bitstream.FullRange ? 1 : 0, 10);
    }
}
