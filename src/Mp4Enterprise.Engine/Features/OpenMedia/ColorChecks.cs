using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// Compares what the container declares about colour and HDR (the colr, mdcv and clli boxes of each sample entry) with what the
/// bitstream declares in the samples of that entry (the SPS VUI and SEI messages 137 and 144), run by run.
/// <para>
/// Both sides of a conflict are kept: nothing is merged and neither side is called right. A value one side does not declare takes part
/// in no comparison. A comparison that could not be made (a box that is cut, two boxes of one kind, a VUI that ends early, samples the
/// scan did not read) is never silent: the coverage entry of the track names each one, whatever else was or was not complete.
/// </para>
/// </summary>
internal static class ColorChecks
{
    public const string Stage = "color";
    private const string Metadata = "metadata";
    private const string HdrMetadata = "hdr-metadata";

    /// <summary>Sample entries, boxes or runs one sentence kind names before it says how many more there are (a track can have 1,024 sample entries).</summary>
    private const int MaxNamed = 4;

    private const string HypothesisNote = " (the bitstream side was found by parsing with a NAL length size the file does not declare)";
    private const string HdrCheckNote = "The check for missing HDR metadata (color.hdr-incomplete) did not use these colr boxes either.";

    /// <summary>The boxes of one kind (mdcv or clli) in one sample entry: how many there are, how many could be read, and the one to compare.</summary>
    private sealed class HdrBoxes<T>(string type)
    {
        public string Type { get; } = type;
        /// <summary>Boxes of this type in the entry, readable or not. One that cannot be read is still a box: it is not "no box".</summary>
        public int Children { get; set; }
        public int Unreadable { get; set; }
        public int Readable { get; set; }
        public T? Value { get; set; }
        public ChildBoxInfo? Box { get; set; }
        public bool Ambiguous => Readable > 1;
        public bool Comparable => Readable == 1;
    }

    /// <summary>What the container declares for one sample entry, and what of it can be compared.</summary>
    private sealed class EntryState(SampleEntryInfo entry)
    {
        public int Index { get; } = entry.DescriptionIndex;
        /// <summary>The entry is cut: children may lie beyond the cut, so a box that was not seen is not known to be absent.</summary>
        public bool Cut { get; } = entry.Incomplete;
        /// <summary>colr boxes that are cut or end before their fields.</summary>
        public int ColrUnreadable { get; set; }
        /// <summary>Readable colr boxes with colour codes (nclx, nclc). Exactly one is compared; two or more are ambiguous.</summary>
        public int ColrWithCodes { get; set; }
        public ColrInfo? Colr { get; set; }
        public ChildBoxInfo? ColrBox { get; set; }
        /// <summary>
        /// Whole colr boxes whose content is not interpreted: one without colour codes (an ICC profile, or a type this tool does not know),
        /// or one too large to be copied with its sample entry.
        /// </summary>
        public int Unsupported { get; set; }
        /// <summary>What the first of them are, as coverage words it; no more are kept than coverage names.</summary>
        public List<string> UnsupportedKinds { get; } = new(MaxNamed);

        public void NoteUnsupported<T>(T about, Func<T, string> kind)
        {
            if (Unsupported++ < MaxNamed) UnsupportedKinds.Add(kind(about));
        }
        public HdrBoxes<MasteringDisplay> Mdcv { get; } = new("mdcv");
        public HdrBoxes<ContentLightLevel?> Clli { get; } = new("clli");

        public bool ColrAmbiguous => ColrWithCodes > 1;
        /// <summary>The one colr box that is compared, and the only one whose transfer the HDR check may use.</summary>
        public ColrInfo? ComparableColr => ColrWithCodes == 1 ? Colr : null;
    }

    public static IReadOnlyList<CoverageEntry> Run(MovieModel movie, IReadOnlyList<TrackBitstream> tracks, FindingSink sink)
    {
        var coverage = new List<CoverageEntry>();
        foreach (var track in movie.Tracks.Where(t => t.IsVideo))
        {
            var color = tracks.FirstOrDefault(t => t.Track == track.Ordinal)?.Analysis?.Color;
            if (color is null)
            {
                // No comparison was made at all, and this one entry says so.
                coverage.Add(new(Stage, track.Ordinal, Metadata, CoverageState.Skipped, "no-bitstream-color", false));
                continue;
            }
            CheckTrack(track, color, sink, coverage);
        }
        return coverage;
    }

    private static void CheckTrack(TrackModel track, BitstreamColorEvidence color, FindingSink sink, List<CoverageEntry> coverage)
    {
        var subject = EntityKey.Track(track.Ordinal);
        var entries = new List<EntryState>(track.Entries.Count);
        foreach (var entry in track.Entries) entries.Add(Read(entry, subject));

        // The evidence is complete when nothing of the bitstream is left unread that could hold HDR metadata, and none of it rests on a
        // guessed NAL length size (an analyzer reports such a scan as not complete; the stage does not lean on that).
        var complete = color.ScanComplete && color.SeiUnparsedSamples == 0 && !color.RunsTruncated && color.HypothesisedEntries.Count == 0;
        var pqDeclared = false;
        var hdrIncomplete = false;
        foreach (var entry in entries)
        {
            var hypothesised = color.HypothesisedEntries.Contains(entry.Index);
            var colour = color.Colour.Where(run => run.Entry == entry.Index).ToList();
            var mastering = color.Mastering.Where(run => run.Entry == entry.Index).ToList();
            var light = color.ContentLight.Where(run => run.Entry == entry.Index).ToList();

            if (entry.ComparableColr is { } colr) CompareColr(entry, colr, colour, hypothesised, subject, sink);
            if (entry.Mdcv is { Comparable: true, Value: { } display, Box: { } mdcvBox })
                CompareMastering(entry.Index, display, mdcvBox, mastering, hypothesised, subject, sink);
            if (entry.Clli is { Comparable: true, Value: { } level, Box: { } clliBox })
                CompareLight(entry.Index, level, clliBox, light, hypothesised, subject, sink);

            // A run whose VUI was cut declares nothing that could be read: its Transfer is null and never counts here.
            var pq = entry.ComparableColr?.Transfer == 16 || colour.Any(run => run.Vui.Transfer == 16);
            pqDeclared |= pq;
            // "No mdcv box" is said of an entry that was read to its end only: a cut entry may hold one beyond the cut.
            if (pq && mastering.Count == 0 && entry.Mdcv.Children == 0 && !entry.Cut && complete) hdrIncomplete = true;
        }
        if (hdrIncomplete)
            sink.Report(ColorRules.HdrIncomplete, subject,
                "PQ transfer is declared, but no mastering display metadata was observed in the container or scanned bitstream.");

        coverage.Add(MetadataCoverage(track.Ordinal, entries, color));
        coverage.Add(new(Stage, track.Ordinal, "decoded-pixels", CoverageState.Skipped, "decoder-not-implemented", false)
        { Detail = "Pixel range, clipping and actual HDR appearance were not checked; only metadata and compressed headers were inspected." });

        var hdrInPlay = pqDeclared || color.Mastering.Count > 0 || color.ContentLight.Count > 0
            || entries.Any(e => e.Mdcv.Children > 0 || e.Clli.Children > 0);
        if (hdrInPlay && HdrCoverage(track.Ordinal, entries, color) is { } hdr) coverage.Add(hdr);
    }

    // Container side

    /// <summary>
    /// Reads the colour boxes of a sample entry. Nothing is reported here: the structure pass has raised the box rules for these boxes
    /// already, and a second report would count them twice.
    /// </summary>
    private static EntryState Read(SampleEntryInfo entry, EntityKey subject)
    {
        var state = new EntryState(entry);
        foreach (var child in entry.Children)
        {
            var context = new BoxContext(child.PayloadOffset, subject, null, null);
            switch (child.Type)
            {
                case "colr":
                    if (!child.Cut && child.Payload is null)
                    {
                        // Not in the task's table, which files "no payload" under unreadable. The box is whole and only too large to be
                        // copied with its entry (a large ICC profile, in a healthy file); "cut or truncated" would be false of it.
                        state.NoteUnsupported(child.PayloadLength, static length =>
                            $"whose payload of {Fmt.Dec(length)} bytes is larger than the {Fmt.Dec(SampleEntryParser.MaxChildCopy)} bytes read from a child of a sample entry");
                        break;
                    }
                    var colr = child.Cut ? null : ColrBox.Parse(child.Payload!, context);
                    if (colr is null || colr.Truncated)
                    {
                        state.ColrUnreadable++;
                    }
                    else if (colr.HasColourCodes)
                    {
                        state.ColrWithCodes++;
                        state.Colr = colr;
                        state.ColrBox = child;
                    }
                    else
                    {
                        state.NoteUnsupported(colr.TypeName, static type => $"of type {type} (ICC profile or unknown)");
                    }
                    break;
                case "mdcv":
                    state.Mdcv.Children++;
                    var mdcv = child.Cut || child.Payload is not { Length: >= MdcvBox.Size } ? null : MdcvBox.Parse(child.Payload, context);
                    if (mdcv is null)
                    {
                        state.Mdcv.Unreadable++;
                    }
                    else
                    {
                        state.Mdcv.Readable++;
                        state.Mdcv.Value = mdcv.Display;
                        state.Mdcv.Box = child;
                    }
                    break;
                case "clli":
                    state.Clli.Children++;
                    var clli = child.Cut || child.Payload is not { Length: >= ClliBox.Size } ? null : ClliBox.Parse(child.Payload, context);
                    if (clli is null)
                    {
                        state.Clli.Unreadable++;
                    }
                    else
                    {
                        state.Clli.Readable++;
                        state.Clli.Value = clli.Level;
                        state.Clli.Box = child;
                    }
                    break;
            }
        }
        return state;
    }

    // Comparisons

    /// <summary>Runs that declare the same value share one finding: it names the first run and counts the others.</summary>
    private readonly record struct Declared<T>(T Value, SampleSpan First, int More)
    {
        public string Where => First.Text + (More > 0 ? $" and {Fmt.Dec(More)} more range(s)" : "");
    }

    private static List<Declared<T>> Distinct<T>(IEnumerable<(T Value, SampleSpan Span)> runs, Func<T, T, bool> same)
    {
        var found = new List<Declared<T>>();
        foreach (var (value, span) in runs)
        {
            var at = found.FindIndex(known => same(known.Value, value));
            if (at < 0) found.Add(new Declared<T>(value, span, 0));
            else found[at] = found[at] with { More = found[at].More + 1 };
        }
        return found;
    }

    /// <summary>
    /// The colr box against every colour run of its sample entry. A value takes part only when both sides declare it: the VUI has the
    /// field and neither side says "unspecified" (2). A run whose VUI ends before its colour fields is not compared for any field.
    /// </summary>
    private static void CompareColr(EntryState entry, ColrInfo colr, List<ColourRun> runs, bool hypothesised, EntityKey subject, FindingSink sink)
    {
        var offset = entry.ColrBox!.PayloadOffset;
        var readable = runs.Where(run => !run.Vui.Cut).ToList();

        void Field(string path, string name, int delta, int outer, Func<VuiColour, int?> declared)
        {
            var values = readable.Select(run => (Value: declared(run.Vui), run.Span)).Where(v => v.Value is not null).Select(v => (v.Value!.Value, v.Span));
            foreach (var value in Distinct(values, static (a, b) => a == b))
            {
                sink.Report(ColorRules.MetadataConflict, subject,
                    $"{name}: the colr box of sample entry {Fmt.Dec(entry.Index)} declares {Fmt.Dec(outer)}; the SPS VUI declares {Fmt.Dec(value.Value)} in {value.Where}"
                    + "; decoded pixel values were not checked." + (hypothesised ? HypothesisNote : ""),
                    offset + delta, fieldPath: "colr." + path, underHypothesis: hypothesised);
            }
        }

        // Null: the VUI does not declare the field, one side says "unspecified", or both agree. Nothing to report then.
        int? Code(VuiColour vui, int? inner, int outer) =>
            vui.DescriptionPresent && inner is { } value && outer != 2 && value != 2 && value != outer ? value : null;

        Field("colour_primaries", "Colour primaries", 4, colr.Primaries, vui => Code(vui, vui.Primaries, colr.Primaries));
        Field("transfer_characteristics", "Transfer characteristics", 6, colr.Transfer, vui => Code(vui, vui.Transfer, colr.Transfer));
        Field("matrix_coefficients", "Matrix coefficients", 8, colr.Matrix, vui => Code(vui, vui.Matrix, colr.Matrix));
        if (colr.HasRangeFlag)
        {
            Field("full_range_flag", "Full range flag", 10, colr.FullRange ? 1 : 0,
                vui => vui.SignalTypePresent && vui.FullRange is { } full && full != colr.FullRange ? (full ? 1 : 0) : null);
        }
    }

    /// <summary>The mdcv box against SEI message 137 in every run of its sample entry. The ten values are compared as they are stored, also when all are zero.</summary>
    private static void CompareMastering(int entry, MasteringDisplay box, ChildBoxInfo child, List<SeiRun<MasteringDisplay>> runs, bool hypothesised,
        EntityKey subject, FindingSink sink)
    {
        foreach (var value in Distinct(runs.Select(run => (run.Value, run.Span)), SameDisplay))
        {
            if (SameDisplay(box, value.Value)) continue;
            sink.Report(ColorRules.HdrMetadataConflict, subject,
                $"Mastering display: the mdcv box of sample entry {Fmt.Dec(entry)} declares {Text(box)}; SEI message 137 declares {Text(value.Value)} in {value.Where}."
                + (hypothesised ? HypothesisNote : ""),
                child.PayloadOffset, fieldPath: "mdcv", underHypothesis: hypothesised);
        }
    }

    /// <summary>The clli box against SEI message 144 in every run of its sample entry.</summary>
    private static void CompareLight(int entry, ContentLightLevel box, ChildBoxInfo child, List<SeiRun<ContentLightLevel>> runs, bool hypothesised,
        EntityKey subject, FindingSink sink)
    {
        foreach (var value in Distinct(runs.Select(run => (run.Value, run.Span)), static (a, b) => a == b))
        {
            if (value.Value == box) continue;
            sink.Report(ColorRules.HdrMetadataConflict, subject,
                $"Content light level: the clli box of sample entry {Fmt.Dec(entry)} declares MaxCLL {Fmt.Dec(box.MaxContentLightLevel)}, MaxFALL {Fmt.Dec(box.MaxFrameAverageLightLevel)}; "
                + $"SEI message 144 declares MaxCLL {Fmt.Dec(value.Value.MaxContentLightLevel)}, MaxFALL {Fmt.Dec(value.Value.MaxFrameAverageLightLevel)} in {value.Where}."
                + (hypothesised ? HypothesisNote : ""),
                child.PayloadOffset, fieldPath: "clli", underHypothesis: hypothesised);
        }
    }

    /// <summary>A mastering display holds arrays, so its values are compared one by one.</summary>
    private static bool SameDisplay(MasteringDisplay a, MasteringDisplay b) =>
        a.WhiteX == b.WhiteX && a.WhiteY == b.WhiteY && a.MaxLuminance == b.MaxLuminance && a.MinLuminance == b.MinLuminance
        && a.PrimariesX.AsSpan().SequenceEqual(b.PrimariesX) && a.PrimariesY.AsSpan().SequenceEqual(b.PrimariesY);

    /// <summary>The values as the box and the SEI store them, in the order of the syntax; no unit is applied.</summary>
    private static string Text(MasteringDisplay display)
    {
        var primaries = new List<string>(3);
        for (var i = 0; i < display.PrimariesX.Length && i < display.PrimariesY.Length; i++)
            primaries.Add($"({Fmt.Dec(display.PrimariesX[i])},{Fmt.Dec(display.PrimariesY[i])})");
        return $"luminance {Fmt.Dec(display.MinLuminance)}-{Fmt.Dec(display.MaxLuminance)}, primaries {string.Join(" ", primaries)}, "
            + $"white point ({Fmt.Dec(display.WhiteX)},{Fmt.Dec(display.WhiteY)})";
    }

    // Coverage

    private readonly record struct Row(CoverageState State, string Reason, string Detail);

    /// <summary>
    /// The sentences of one kind. The first few are written, the others only counted: an entry can hold as many child boxes as the box
    /// scan allows, and coverage names four of them.
    /// </summary>
    private sealed class Sentences
    {
        private readonly List<string> shown = new(MaxNamed);
        private int total;

        public void Note<T>(T about, Func<T, string> sentence)
        {
            if (total++ < MaxNamed) shown.Add(sentence(about));
        }

        /// <summary>The first few sentences, then how many more there are. Null when there is none.</summary>
        public string? Text()
        {
            if (total == 0) return null;
            var text = string.Join(" ", shown);
            return total <= MaxNamed ? text : text[..^1] + $", and {Fmt.Dec(total - MaxNamed)} more.";
        }
    }

    /// <summary>The entry is named by the first row that applies; its Detail holds the sentence of every row that applies, in the order of the rows.</summary>
    private static CoverageEntry? Combine(int track, string scope, List<Row> rows, string? closing = null)
    {
        if (rows.Count == 0) return null;
        var detail = string.Join(" ", rows.Select(row => row.Detail));
        if (closing is not null) detail += " " + closing;
        return new CoverageEntry(Stage, track, scope, rows[0].State, rows[0].Reason) { Detail = detail };
    }

    /// <summary>
    /// What of the colour comparison was not made, and why. Every reason stands for itself: a box that could not be read is named whether
    /// or not the bitstream scan was complete, and the other way round.
    /// </summary>
    private static CoverageEntry MetadataCoverage(int track, List<EntryState> entries, BitstreamColorEvidence color)
    {
        var rows = new List<Row>();
        void Add(CoverageState state, string reason, string? detail)
        {
            if (detail is not null) rows.Add(new Row(state, reason, detail));
        }

        var unreadable = new Sentences();
        var ambiguous = new Sentences();
        var unsupported = new Sentences();
        foreach (var entry in entries)
        {
            if (entry.ColrUnreadable > 0)
                unreadable.Note(entry.Index, static e => $"The colr box of sample entry {Fmt.Dec(e)} is cut or truncated and was not compared.");
            if (entry.ColrAmbiguous)
                ambiguous.Note((entry.Index, entry.ColrWithCodes),
                    static e => $"Sample entry {Fmt.Dec(e.Index)} has {Fmt.Dec(e.ColrWithCodes)} colr boxes with colour codes; none was compared with the bitstream.");
            // A sentence is written for the first few boxes only, and those are the ones whose kind was kept.
            for (var i = 0; i < entry.Unsupported; i++)
                unsupported.Note((entry, i),
                    static e => $"Sample entry {Fmt.Dec(e.entry.Index)} has a colr box {e.entry.UnsupportedKinds[e.i]}; its content is not interpreted.");
        }
        var cutVui = new Sentences();
        foreach (var run in color.Colour)
        {
            if (run.Vui.Cut) cutVui.Note(run.Span, static span => $"The VUI of the SPS used in {span.Text} ends before its colour fields; it was not compared.");
        }
        var hypothesised = new Sentences();
        foreach (var entry in color.HypothesisedEntries)
            hypothesised.Note(entry,
                static e => $"Sample entry {Fmt.Dec(e)} was parsed with a NAL length size the file does not declare; comparisons that use it rest on that guess.");

        Add(CoverageState.Partial, "container-color-unreadable", unreadable.Text());
        Add(CoverageState.Partial, "ambiguous-container-color", ambiguous.Text());
        var notUsed = rows.Count > 0;
        if (color.UnresolvedSamples > 0)
            Add(CoverageState.Partial, "parameter-sets-unresolved",
                $"{Fmt.Dec(color.UnresolvedSamples)} scanned sample(s) refer to parameter sets that were not found; their colour declaration is unknown.");
        Add(CoverageState.Partial, "bitstream-color-unreadable", cutVui.Text());
        if (color.RunsTruncated)
            Add(CoverageState.Partial, "history-limit", "More colour or HDR changes were found than are recorded; later ones were not compared.");
        Add(CoverageState.Partial, "nal-length-size-hypothesised", hypothesised.Text());
        if (!color.ScanComplete)
            Add(CoverageState.Partial, "bitstream-partially-scanned",
                "The bitstream scan of this track is not complete; colour was compared for the samples scanned only.");
        Add(CoverageState.Skipped, "unsupported-container-color", unsupported.Text());

        // A colr box that is not compared is not used to decide whether HDR metadata is missing either.
        return Combine(track, Metadata, rows, notUsed ? HdrCheckNote : null) ?? CoverageEntry.Complete(Stage, track, Metadata);
    }

    /// <summary>What of the HDR comparison was not made. Null when nothing was left out.</summary>
    private static CoverageEntry? HdrCoverage(int track, List<EntryState> entries, BitstreamColorEvidence color)
    {
        var rows = new List<Row>();
        void Add(string reason, string? detail)
        {
            if (detail is not null) rows.Add(new Row(CoverageState.Partial, reason, detail));
        }

        var unreadable = new Sentences();
        var ambiguous = new Sentences();
        foreach (var entry in entries)
        {
            Note(entry.Index, entry.Mdcv.Type, entry.Mdcv.Unreadable, entry.Mdcv.Readable);
            Note(entry.Index, entry.Clli.Type, entry.Clli.Unreadable, entry.Clli.Readable);
            // Not in the task's table: a cut entry is the other way a container HDR box can go unread.
            if (entry.Cut) unreadable.Note(entry.Index, static e => $"Sample entry {Fmt.Dec(e)} is cut; an mdcv or clli box beyond the cut was not seen.");
        }

        void Note(int entry, string type, int unread, int read)
        {
            for (var i = 0; i < unread; i++)
                unreadable.Note((entry, type),
                    static e => $"The {e.type} box of sample entry {Fmt.Dec(e.entry)} is cut or shorter than its syntax and was not compared with the SEI messages.");
            if (read > 1)
                ambiguous.Note((entry, type, read), static e => $"Sample entry {Fmt.Dec(e.entry)} has {Fmt.Dec(e.read)} {e.type} boxes; none was compared with the SEI messages.");
        }

        Add("container-hdr-unreadable", unreadable.Text());
        Add("ambiguous-container-hdr", ambiguous.Text());
        if (color.SeiUnparsedSamples > 0)
            Add("sei-unparsed", $"{Fmt.Dec(color.SeiUnparsedSamples)} sample(s) carry SEI data that was not read completely; HDR metadata in them was not compared.");
        if (!color.ScanComplete || color.RunsTruncated)
            Add("bitstream-partially-scanned", "The bitstream scan of this track is not complete; HDR SEI messages outside the scanned samples were not seen.");
        return Combine(track, HdrMetadata, rows);
    }
}
