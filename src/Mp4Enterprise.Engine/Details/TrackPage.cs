using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Details;

/// <summary>The page of one track: what its headers say, what its sample tables add up to, what the codec analyzer found, what was and was not checked, and which rules fired.</summary>
internal static class TrackPage
{
    private const int MaxEntries = 16;
    private const int MaxEpochs = 8;

    public static DetailsPage Build(DetailsContext context, int ordinal)
    {
        var snapshot = context.Snapshot;
        if (snapshot.TrackAt(ordinal) is not { } track)
            return DetailsBuilder.Unknown(EntityKey.Track(ordinal), "This track is not in the analysed file.");

        var stats = snapshot.StatisticsOf(ordinal);
        var recorder = context.NewRecorder("Track " + Fmt.Dec(ordinal));
        RecordHeaders(track, recorder);
        RecordSamples(track, stats, snapshot.IndexOf(ordinal), snapshot.Index.ForTrack(ordinal)?.Stats, recorder);
        RecordEntries(track, recorder);
        RecordAnalysis(context, snapshot.AnalysisOf(ordinal), recorder);
        RecordChecks(snapshot, ordinal, recorder);
        RecordRules(snapshot, ordinal, recorder);

        var related = DetailsFindings.Collect(snapshot, finding => Concerns(snapshot, finding, ordinal));
        return new DetailsPage(EntityKey.Track(ordinal), $"Track {Fmt.Dec(ordinal)}: {track.Label}", PageText.Safe(RowFormatter.TrackSummary(track, stats)), recorder.Complete())
        {
            Findings = related.Items,
            FindingsOmitted = related.Omitted
        };
    }

    private static bool Concerns(MediaSnapshot snapshot, Finding finding, int ordinal)
    {
        var subject = finding.Subject;
        if (subject.Kind == EntityKind.Box)
            return snapshot.TrackContaining((int)Math.Clamp(subject.A, 0, int.MaxValue))?.Ordinal == ordinal;
        return subject.TrackOrdinal == ordinal;
    }

    private static void RecordHeaders(TrackModel track, FieldRecorder recorder)
    {
        recorder.Section("Track");
        recorder.Field("track.ordinal", "Position", Fmt.Dec(track.Ordinal),
            "the place of the trak box among the tracks of the movie; this tool numbers tracks by position because the track ID can be wrong or repeated in a damaged file");
        if (track.Header is { } header)
        {
            recorder.Field("track.id", "Track ID", Fmt.Dec(header.TrackId), "the identifier other boxes use to refer to this track");
            recorder.Field("track.enabled", "Enabled", header.Enabled ? "yes" : "no",
                header.Enabled ? "players use the track" : "the enabled flag of the track header is clear: players are expected to ignore the track");
            if (track.IsVideo && (header.Width != 0 || header.Height != 0))
                recorder.Field("track.display_size", "Display size", $"{Fmt.Num(header.DisplayWidth, "0.##")} x {Fmt.Num(header.DisplayHeight, "0.##")}",
                    "the size the track header asks players to show the picture at, after pixel aspect and rotation are applied by the matrix; the sample entry holds the coded size");
        }
        else recorder.Field("track.id", "Track ID", "unknown", "the track has no readable header (tkhd)");

        recorder.Field("track.handler", "Handler", PageText.Safe(track.HandlerType.Length == 0 ? "unknown" : track.HandlerType), track.Label + " track");
        if (track.Handler is { Name.Length: > 0 } handler)
            recorder.Field("track.handler_name", "Handler name", PageText.Safe(handler.Name), "free text; muxers often put their own name here");

        if (track.Media is { } media)
        {
            recorder.Field("track.language", "Language", media.LanguageCode ?? "undetermined", "ISO 639-2 code from the media header");
            recorder.Field("track.timescale", "Timescale", Fmt.Dec(media.TimeScale), "ticks per second of this track's own clock; every time below is counted in these ticks");
            recorder.Field("track.media_duration", "Media duration", media.DurationUnknown ? "unknown" : Fmt.Duration(media.Duration, media.TimeScale),
                media.DurationUnknown ? "the header holds the all-ones value that writers leave while a file is still being recorded" : "from the media header, before edits are applied");
        }
        else recorder.Field("track.timescale", "Timescale", "unknown", "the track has no readable media header (mdhd)");

        recorder.Field("track.edits", "Edit list", EditText(track.Edits), EditMeaning(track.Edits));
    }

    private static string EditText(EditList? edits)
    {
        if (edits is null || edits.Entries.Count == 0) return "none";
        var first = edits.Entries[0];
        var kind = first.IsEmpty ? "starts with an empty edit" : first.MediaTime == 0 ? "plays from the start of the media" : "starts at media time " + Fmt.Dec(first.MediaTime);
        return $"{Fmt.Dec(edits.DeclaredCount)} edit(s), {kind}";
    }

    private static string EditMeaning(EditList? edits) => edits is null || edits.Entries.Count == 0
        ? "without an edit list the track plays from the first sample"
        : "the elst box maps the movie timeline onto the media: an empty first edit delays the start, a first edit inside the media trims it (encoder delay, audio priming)";

    /// <summary>The raw stts total, shown as evidence when the table lists more samples than the track has; it is never the track's duration.</summary>
    private static void RecordSttsTotal(TrackModel track, TableStats? statsOfIndex, FieldRecorder recorder)
    {
        if (statsOfIndex is not { SttsSurplusSamples: > 0 } raw) return;
        recorder.Field("track.stts_total", "stts table total",
            track.TimeScale == 0 ? Fmt.Dec128(raw.SttsDuration) + " ticks" : Fmt.Seconds128(raw.SttsDuration, track.TimeScale),
            $"what the stts table adds up to as stored: {Fmt.Dec(raw.SttsSamples)} samples, {Fmt.Dec128(raw.SttsDuration)} ticks. It lists {Fmt.Dec(raw.SttsSurplusSamples)} samples more than the track has ({Fmt.Dec128(raw.SttsSurplusDuration)} ticks); those entries describe no sample and are not part of the track's duration");
    }

    /// <summary>The raw ctts totals, shown as evidence when the table lists more samples than the track has; the surplus offsets belong to no sample.</summary>
    private static void RecordCttsTotal(TableStats? statsOfIndex, FieldRecorder recorder)
    {
        if (statsOfIndex is not { CttsSurplusSamples: > 0 } raw) return;
        var negative = raw.CttsSurplusNegativeSamples > 0 ? $", {Fmt.Dec(raw.CttsSurplusNegativeSamples)} of them negative" : "";
        recorder.Field("track.ctts_total", "ctts table total",
            $"{Fmt.Dec(raw.CttsSamples)} samples, offsets {Fmt.Dec(raw.CttsMin)} to {Fmt.Dec(raw.CttsMax)} ticks",
            $"what the ctts table holds as stored. It lists {Fmt.Dec(raw.CttsSurplusSamples)} samples more than the track has, with offsets from {Fmt.Dec(raw.CttsSurplusMin)} to {Fmt.Dec(raw.CttsSurplusMax)} ticks{negative}; those entries describe no sample and take no part in the checks of the track's composition times");
    }

    private static void RecordSamples(TrackModel track, TrackStatistics? stats, ITrackIndex? index, TableStats? statsOfIndex, FieldRecorder recorder)
    {
        recorder.Section("Samples");
        if (stats is null || index is null || stats.Samples == 0)
        {
            recorder.Note(statsOfIndex is { Fragments: > 0 } ? "The track fragments of this track list no samples that could be indexed."
                : track.Tables.IsEmpty ? "The track has no sample tables, so it holds no samples."
                : "The sample tables describe no samples; in a fragmented movie the samples are in the fragments, and this file holds none for the track.");
            RecordSttsTotal(track, statsOfIndex, recorder);
            RecordCttsTotal(statsOfIndex, recorder);
            return;
        }

        var declares = statsOfIndex is { FragmentSamples: > 0 } ? "the tables and the track runs declare" : "the sample size table declares";
        recorder.Field("track.samples", "Samples", Fmt.Dec(stats.Samples), index.DeclaredCount > stats.Samples
            ? $"{declares} {Fmt.Dec(index.DeclaredCount)}; only these could be read, so everything below describes this part"
            : statsOfIndex is { FragmentSamples: > 0 }
                ? "the number of samples (frames for video, audio frames for audio) in the tables of moov and the track runs of the fragments"
                : "the number of samples (frames for video, audio frames for audio) in the tables");
        var fragmentSamples = statsOfIndex?.FragmentSamples ?? 0;
        recorder.Field("track.chunks", fragmentSamples > 0 ? "Chunks and runs" : "Chunks", Fmt.Dec(index.ChunkCount), fragmentSamples > 0
            ? $"samples are stored in runs: {Fmt.Dec(statsOfIndex!.FragmentRuns)} track runs (trun) in {Fmt.Dec(statsOfIndex.Fragments)} track fragments hold {Fmt.Dec(fragmentSamples)} of the samples; the rest, if any, sit in chunks of the moov tables"
            : "samples are stored in runs called chunks; interleaving writers alternate chunks of different tracks");
        recorder.Field("track.bytes", "Sample data", Fmt.Size((long)Math.Min(stats.Bytes, long.MaxValue)), "the sum of all sample sizes");
        recorder.Field("track.duration", "Duration", CellText.Clock(stats.DurationSeconds), "the sum of the durations of the track's samples (stts and track runs), before edits are applied");
        RecordSttsTotal(track, statsOfIndex, recorder);
        RecordCttsTotal(statsOfIndex, recorder);
        recorder.Field("track.rate", "Rate", RateText(stats), RateMeaning(stats));
        if (stats.AverageBitrate is { } average)
            recorder.Field("track.bitrate", "Average bitrate", CellText.Bitrate(average), "sample data divided by duration; container overhead is not counted");
        if (stats.PeakBitrate is { } peak)
            recorder.Field("track.peak_bitrate", "Peak bitrate", CellText.Bitrate(peak), $"the busiest whole second of decode time, the one that starts at {CellText.Clock(stats.PeakSecond)}");
        recorder.Field("track.sample_size", "Sample size", $"{Fmt.Dec(stats.SmallestSample)} to {Fmt.Dec(stats.LargestSample)} bytes", "smallest and largest sample");

        if (stats.SyncUndeclaredSamples > 0)
            recorder.Field("track.sync", "Sync samples", $"{Fmt.Dec(stats.SyncSamples)} declared, {Fmt.Dec(stats.SyncUndeclaredSamples)} not declared",
                "some fragment samples have no sample flags (none in trun, tfhd or trex), so whether decoding can start at them is unknown; no group of pictures is derived for this track");
        else
            recorder.Field("track.sync", "Sync samples", Fmt.Dec(stats.SyncSamples), stats.SyncSamples == stats.Samples
                ? "every sample is a sync sample: decoding can start anywhere (audio, or video that uses only intra pictures)"
                : $"{Fmt.Num(100.0 * stats.SyncSamples / stats.Samples, "0.##")} % of the samples; decoding can only start at one of them");
        if (stats.Gop is { } gop)
        {
            var lengths = gop.Regular ? $"all {Fmt.Dec(gop.MinLength)} samples long" : $"{Fmt.Dec(gop.MinLength)} to {Fmt.Dec(gop.MaxLength)} samples long";
            recorder.Field("track.gop", "Groups of pictures", Fmt.Dec(gop.Count),
                $"{lengths} ({Fmt.Num(gop.MinSeconds, "0.###")} to {Fmt.Num(gop.MaxSeconds, "0.###")} s); the last group is cut by the end of the track and is not counted in these lengths");
        }
        recorder.Field("track.reorder", "Reordering", stats.HasReordering ? "yes" : "no", stats.HasReordering
            ? $"some samples are shown earlier than ones decoded before them, as with B-frames; the largest step back is {Fmt.Num(stats.ReorderSeconds, "0.###")} s"
            : "samples are shown in the order they are decoded");
    }

    private static string RateText(TrackStatistics stats) => stats.Rate switch
    {
        RateClass.Constant when stats.ModalRate is { } rate => Fmt.Num(rate, "0.###") + " per second",
        RateClass.Variable when stats.AverageRate is { } rate => "variable, " + Fmt.Num(rate, "0.###") + " per second on average",
        _ => stats.AverageRate is { } rate ? Fmt.Num(rate, "0.###") + " per second on average" : "unknown"
    };

    private static string RateMeaning(TrackStatistics stats) => stats.Rate switch
    {
        RateClass.Constant when stats.RateRounded => "sample durations differ by one tick, which is how a rate such as 29.97 appears at a coarse timescale",
        RateClass.Constant => "every sample lasts the same time (the last one may differ)",
        RateClass.Variable => "sample durations differ: variable frame rate, or timestamps that were rounded unevenly",
        _ => "too few samples, or no usable timescale"
    };

    private static void RecordEntries(TrackModel track, FieldRecorder recorder)
    {
        if (track.Entries.Count == 0) return;
        recorder.Section("Sample entries");
        foreach (var entry in track.Entries.Take(MaxEntries))
        {
            var text = entry.Type;
            if (entry.Width > 0 && entry.Height > 0) text += $" {Fmt.Dec(entry.Width)}x{Fmt.Dec(entry.Height)}";
            else if (entry.ChannelCount > 0)
                text += $" {Fmt.Dec(entry.ChannelCount)} ch {(entry.ExactSampleRate is { } exact ? Fmt.Num(exact, "0.###") : Fmt.Dec(entry.SampleRate))} Hz";

            List<string> meaning = [$"data reference {Fmt.Dec(entry.DataReferenceIndex)}"];
            if (entry.CompressorName is { Length: > 0 } compressor) meaning.Add($"compressor name '{PageText.Safe(compressor)}'");
            if (entry.Incomplete) meaning.Add("cut short: later fields or child boxes may be missing");
            recorder.Field("track.entry", $"Entry {Fmt.Dec(entry.DescriptionIndex)}", PageText.Safe(text), string.Join("; ", meaning),
                entry.Offset, (int)Math.Min(entry.Size, int.MaxValue));
        }
        if (track.Entries.Count > MaxEntries) recorder.Note($"{Fmt.Dec(track.Entries.Count - MaxEntries)} further entries are not listed.");
    }

    private static void RecordAnalysis(DetailsContext context, ITrackAnalysis? analysis, FieldRecorder recorder)
    {
        if (analysis is null) return;
        foreach (var group in analysis.Facts.GroupBy(static fact => fact.Group))
        {
            recorder.Section("Analysis: " + Capitalised(group.Key));
            foreach (var fact in group)
                recorder.Field("analysis.fact", PageText.Safe(fact.Name), PageText.Safe(fact.Value), fact.Meaning is { } meaning ? PageText.Safe(meaning) : null);
        }

        var count = analysis.EpochCount;
        for (var epoch = 0; epoch < Math.Min(count, MaxEpochs); epoch++)
        {
            context.ThrowIfCancelled();
            recorder.Section(count == 1 ? "Configuration" : $"Configuration {Fmt.Dec(epoch + 1)} of {Fmt.Dec(count)}");
            analysis.DescribeEpoch(epoch, recorder);
        }
        if (count > MaxEpochs)
        {
            recorder.Section("Configuration");
            recorder.Note($"{Fmt.Dec(count - MaxEpochs)} further configuration(s) are not listed.");
        }
    }

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static void RecordChecks(MediaSnapshot snapshot, int ordinal, FieldRecorder recorder)
    {
        var entries = snapshot.Coverage.Where(entry => entry.Track == ordinal).ToList();
        if (entries.Count == 0) return;
        recorder.Section("Checks");
        foreach (var entry in entries)
        {
            recorder.Field(PageText.CoverageId(entry.State), PageText.CoverageName(entry), PageText.State(entry.State), PageText.CoverageMeaning(entry));
            if (entry.State == CoverageState.Failed) recorder.Mark(Severity.Error);
        }
    }

    private static void RecordRules(MediaSnapshot snapshot, int ordinal, FieldRecorder recorder)
    {
        var hits = snapshot.Findings.Hits.Where(hit => hit.Track == ordinal).OrderByDescending(static hit => hit.Worst).ThenBy(static hit => hit.Rule.Id, StringComparer.Ordinal).ToList();
        if (hits.Count == 0) return;
        recorder.Section("Findings by rule");
        foreach (var hit in hits)
        {
            recorder.Field("finding.rule", hit.Rule.Id, PageText.Counts(hit.Counts), hit.Rule.Title);
            recorder.Mark(hit.Worst);
        }
    }
}
