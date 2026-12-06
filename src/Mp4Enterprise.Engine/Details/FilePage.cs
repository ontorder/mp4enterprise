using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Details;

/// <summary>Wording shared by the pages. Text that came out of the file is made safe for a single line first.</summary>
internal static class PageText
{
    private const int MaxLine = 240;

    public static string Safe(string text) => CellText.Clean(text, MaxLine);

    /// <summary>"2 errors, 1 warning, 4 infos" for per-severity counts indexed Info, Warning, Error; only non-zero parts are named.</summary>
    public static string Counts(ReadOnlySpan<long> bySeverity)
    {
        List<string> parts = [];
        if (bySeverity[2] > 0) parts.Add(CellText.Plural(bySeverity[2], "error"));
        if (bySeverity[1] > 0) parts.Add(CellText.Plural(bySeverity[1], "warning"));
        if (bySeverity[0] > 0) parts.Add(Fmt.Dec(bySeverity[0]) + " info");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    public static string State(CoverageState state) => state switch
    {
        CoverageState.Complete => "complete",
        CoverageState.Partial => "partial",
        CoverageState.Skipped => "not run",
        _ => "failed"
    };

    /// <summary>The row id of a coverage entry; one id per state so each has its own explanation.</summary>
    public static string CoverageId(CoverageState state) => "coverage." + state switch
    {
        CoverageState.Complete => "complete",
        CoverageState.Partial => "partial",
        CoverageState.Skipped => "skipped",
        _ => "failed"
    };

    public static string CoverageName(CoverageEntry entry) =>
        (entry.Track > 0 ? $"{entry.Stage}, track {Fmt.Dec(entry.Track)}" : entry.Stage) + ": " + entry.Scope;

    public static string CoverageMeaning(CoverageEntry entry)
    {
        var text = entry.Detail is { Length: > 0 } detail ? Safe(detail) : Safe(entry.Reason.Replace('-', ' '));
        return entry.State != CoverageState.Complete && !entry.Degrades ? text + " (requested; it does not make the analysis partial)" : text;
    }

    public static string Time(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}

/// <summary>The page of the whole file: what was analysed and how far, what the movie contains, what the file says about how it was made, and everything that was not checked.</summary>
internal static class FilePage
{
    public static DetailsPage Build(DetailsContext context)
    {
        var snapshot = context.Snapshot;
        var recorder = context.NewRecorder("File");
        RecordFile(snapshot, recorder);
        RecordMovie(snapshot, recorder);
        RecordTracks(snapshot, recorder);
        RecordFindings(snapshot, recorder);
        RecordProducer(snapshot, recorder);
        RecordExternal(snapshot, recorder);
        RecordNotChecked(snapshot, recorder);

        var related = DetailsFindings.Collect(snapshot, static _ => true);
        var name = System.IO.Path.GetFileName(snapshot.Identity.Path);
        return new DetailsPage(EntityKey.File, name.Length == 0 ? "File" : PageText.Safe(name), CellText.Bytes(snapshot.Identity.Length) + " - " + snapshot.State.ToString().ToLowerInvariant(),
            recorder.Complete())
        {
            Findings = related.Items,
            FindingsOmitted = related.Omitted,
            Bytes = new ByteRange(0, snapshot.Identity.Length)
        };
    }

    private static void RecordFile(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        var identity = snapshot.Identity;
        recorder.Section("File");
        recorder.Field("file.path", "Path", PageText.Safe(identity.Path));
        recorder.Field("file.size", "Size", Fmt.Dec(identity.Length), Fmt.Size(identity.Length));
        recorder.Field("file.last_write", "Last modified", PageText.Time(identity.LastWriteUtc), "when the file was last written, as the file system says");
        recorder.Field("file.state", "Analysis", snapshot.State.ToString(), snapshot.State switch
        {
            InspectionState.Completed => "every check that matters ran to the end",
            InspectionState.Partial => "some checks did not run to the end; see 'Not checked' below, because a short list of findings is only reassuring where the checks were complete",
            InspectionState.Cancelled => "the analysis was stopped before it finished",
            _ => "the analysis stopped on an internal failure"
        });
        recorder.Field("file.elapsed", "Analysis time", Fmt.Num(snapshot.Elapsed.TotalSeconds, "0.##") + " s");
        var share = snapshot.Identity.Length > 0 ? $"{Fmt.Num(100.0 * snapshot.BytesRead / snapshot.Identity.Length, "0.#")} % of the file" : null;
        recorder.Field("file.bytes_read", "Bytes read", Fmt.Dec(snapshot.BytesRead), share);
    }

    private static void RecordMovie(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        var movie = snapshot.Movie;
        recorder.Section("Movie");
        if (movie.Ftyp is { } ftyp)
        {
            var compatible = ftyp.CompatibleBrands.Count == 0 ? "no compatible brands listed" : "compatible with " + PageText.Safe(string.Join(", ", ftyp.CompatibleBrands.Select(b => b.Trim())));
            recorder.Field("file.brand", "Brand", PageText.Safe(ftyp.MajorBrand.Trim()), compatible);
        }
        else recorder.Field("file.brand", "Brand", "none", "the file has no ftyp box (allowed for old QuickTime files only)");

        recorder.Field("file.boxes", "Boxes", Fmt.Dec(snapshot.Tree.Count), "boxes found at every depth");
        recorder.Field("file.tracks", "Tracks", Fmt.Dec(movie.Tracks.Count), movie.MoovBoxIndex < 0 ? "there is no moov box, so the file describes no tracks" : null);
        if (movie.Header is { } header)
        {
            var unknown = header.Duration == (header.Version == 0 ? uint.MaxValue : ulong.MaxValue);
            recorder.Field("file.duration", "Duration", unknown ? "unknown" : Fmt.Duration(header.Duration, header.TimeScale),
                unknown ? "the header holds the all-ones value that writers leave while a file is still being recorded" : "from the movie header; each track has its own");
        }
        recorder.Field("file.fragmented", "Fragmented", movie.IsFragmented ? "yes" : "no",
            movie.IsFragmented ? $"{Fmt.Dec(movie.MoofCount)} movie fragment(s); samples live in moof/mdat pairs rather than in the tables of the movie box" : "all samples are described by the tables inside the movie box");
    }

    private static void RecordTracks(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        if (snapshot.Movie.Tracks.Count == 0) return;
        recorder.Section("Tracks");
        foreach (var track in snapshot.Movie.Tracks)
        {
            recorder.Field("tracks.track", $"Track {Fmt.Dec(track.Ordinal)}: {track.Label}",
                PageText.Safe(RowFormatter.TrackSummary(track, snapshot.StatisticsOf(track.Ordinal))), "select the track in the outline for its details");
            if (snapshot.Findings.WorstForTrack(track.Ordinal) is { } worst) recorder.Mark(worst);
        }
    }

    private static void RecordFindings(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        recorder.Section("Findings");
        Span<long> counts = stackalloc long[3];
        foreach (var hit in snapshot.Findings.Hits)
            for (var i = 0; i < 3; i++) counts[i] += hit.Counts[i];
        recorder.Field("file.findings", "Findings", PageText.Counts(counts), "occurrences, not groups: a rule that fired a thousand times counts a thousand");
        var decisive = snapshot.Findings.CountAtLeast(Severity.Error, decisiveOnly: true);
        recorder.Field("file.decisive", "Errors that can fail a job", Fmt.Dec(decisive),
            "errors that rest on the specification or on known player behaviour; heuristics and limitations never count");
        if (counts[0] + counts[1] + counts[2] > 0)
            recorder.Note("The findings that were kept are listed below, worst first; select one to see what it means and where it is.");
    }

    private static void RecordProducer(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        foreach (var group in snapshot.Producer.GroupBy(static clue => clue.Group))
        {
            recorder.Section("Producer clues: " + group.Key);
            foreach (var clue in group)
            {
                var basis = clue.Basis == ClueBasis.Stated ? "Stated in the file." : "Observed by this tool in the structure.";
                recorder.Field(clue.Basis == ClueBasis.Stated ? "producer.stated" : "producer.observed", PageText.Safe(clue.Name), PageText.Safe(clue.Value),
                    clue.Meaning is { Length: > 0 } meaning ? basis + " " + meaning : basis);
            }
        }
    }

    /// <summary>What external tools reported, under its own heading: the tool builds, FFprobe's streams and each decode run with what the decoder said.</summary>
    private static void RecordExternal(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        var external = snapshot.External;
        if (!external.Requested) return;
        recorder.Section("External tools");
        recorder.Note("Observations of the tools named here, not facts of the file. They are kept apart from everything above and change none of it.");
        foreach (var tool in external.Tools)
        {
            if (tool.Identity is { } identity)
                recorder.Field("external.tool", tool.Role, PageText.Safe(identity.Version),
                    PageText.Safe($"SHA-256 {identity.Sha256}; {Fmt.Dec(identity.Length)} bytes; {identity.Path}" +
                        (identity.Libraries.Count > 0 ? "; " + string.Join(", ", identity.Libraries.Take(3)) : "")));
            else
            {
                recorder.Field("external.tool", tool.Role, "not usable", PageText.Safe($"{(tool.Reason ?? "tool-unavailable").Replace('-', ' ')}: {tool.Detail ?? tool.Path}"));
                recorder.Mark(Severity.Warning);
            }
        }
        foreach (var stream in external.Streams)
        {
            var s = stream.Stream;
            var what = string.Join(" ", new[] { s.CodecType, s.CodecName, s.Profile is null ? null : $"({s.Profile})",
                s.Width is { } w && s.Height is { } h ? $"{Fmt.Dec(w)}x{Fmt.Dec(h)}" : null, s.SampleRate is { } rate ? $"{Fmt.Dec(rate)} Hz" : null }.Where(part => part is not null));
            var matched = stream.Track > 0 ? $"matched to track {Fmt.Dec(stream.Track)} by track ID {s.Id}" : $"not matched to a track ({stream.Association.Replace('-', ' ')})";
            var packets = stream.Packets is { } p
                ? $"; {CellText.Plural(p.Count, "packet")}, {Fmt.Dec(p.Compared)} compared with the samples, {Fmt.Dec(p.Mismatched)} differing"
                : "";
            recorder.Field("external.stream", $"FFprobe stream {Fmt.Dec(s.Index)}", PageText.Safe(what.Length == 0 ? "not described" : what), PageText.Safe(matched + packets));
            if (stream.Packets is { Mismatched: > 0 }) recorder.Mark(Severity.Warning);
        }
        if (external.Decodes.Count == 0) return;
        recorder.Note(ExternalRules.DecodeCaveat);
        foreach (var decode in external.Decodes)
        {
            var o = decode.Outcome;
            var where = decode.StartSeconds is { } start ? $"window at timestamp {Fmt.Num(start)} s ({Fmt.Num(decode.DurationSeconds ?? 0)} s)" : "whole stream";
            var said = o.Errors + o.Warnings + o.Concealment == 0
                ? "no errors or warnings reported"
                : $"{CellText.Plural(o.Errors, "error line")}, {CellText.Plural(o.Warnings, "warning line")}, {Fmt.Dec(o.Concealment)} about concealment";
            var ran = !decode.Finished ? "the tool did NOT reach the end of the range"
                : decode.Decoded ? "the tool reached the end of the range"
                : "the tool reached the end of the range WITHOUT reporting any decoded output";
            var output = o.Frames is { } frames ? $"; {CellText.Plural(frames, "frame")} output" : "";
            recorder.Field("external.decode", $"Track {Fmt.Dec(decode.Track)} decode, {where}", said, PageText.Safe($"{ran}{output}; not proof that the data is undamaged"));
            if (o.Errors > 0 && !decode.Seeked) recorder.Mark(Severity.Error);
            else if (o.Errors + o.Warnings + o.Concealment > 0 || !decode.Decoded) recorder.Mark(Severity.Warning);
        }
    }

    private static void RecordNotChecked(MediaSnapshot snapshot, FieldRecorder recorder)
    {
        var entries = snapshot.NotChecked.ToList();
        if (entries.Count == 0) return;
        recorder.Section("Not checked");
        recorder.Note("What follows was not examined, or not examined completely. A file is only known to be sound where its checks were complete.");
        foreach (var entry in entries)
            recorder.Field(PageText.CoverageId(entry.State), PageText.CoverageName(entry), PageText.State(entry.State), PageText.CoverageMeaning(entry));
    }
}
