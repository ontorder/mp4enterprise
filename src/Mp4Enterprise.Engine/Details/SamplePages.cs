using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Details;

/// <summary>Where a run of sample bytes lies, in words.</summary>
internal static class SamplePlacement
{
    public static string Describe(DetailsContext context, long offset, long size)
    {
        var length = context.Snapshot.Identity.Length;
        if (offset < 0 || offset >= length) return "past the end of the file";
        if (size > length - offset) return "runs past the end of the file";
        return context.Mdat.Contains(offset, size) ? "inside a media data (mdat) box" : "outside every mdat box";
    }

    /// <summary>The part of [offset, offset + size) that the file really holds, or null when none of it is there.</summary>
    public static ByteRange? Clamp(DetailsContext context, long offset, long size)
    {
        var length = context.Snapshot.Identity.Length;
        if (offset < 0 || offset >= length || size <= 0) return null;
        return new ByteRange(offset, Math.Min(size, length - offset));
    }

    public static string EntryText(TrackModel track, int descriptionIndex)
    {
        foreach (var entry in track.Entries)
            if (entry.DescriptionIndex == descriptionIndex) return Fmt.Dec(descriptionIndex) + ": " + entry.Type;
        return Fmt.Dec(descriptionIndex) + ": no such entry";
    }
}

/// <summary>The page of one sample: where it is in time and in the file, what the codec analyzer made of its bytes, which rules covered it, and its first bytes.</summary>
internal static class SamplePage
{
    private const int PreviewBytes = 32;

    public static DetailsPage Build(DetailsContext context, EntityKey key)
    {
        var snapshot = context.Snapshot;
        var ordinal = key.TrackOrdinal;
        var track = snapshot.TrackAt(ordinal);
        var index = snapshot.IndexOf(ordinal);
        if (track is null || index is null || key.B < 1 || key.B > index.Count)
            return DetailsBuilder.Unknown(key, "This sample is not in the analysed file.");

        var i = (int)(key.B - 1);
        var stats = snapshot.StatisticsOf(ordinal);
        var analysis = snapshot.AnalysisOf(ordinal);
        var head = analysis?.HeadAt(i) ?? default;
        var offset = index.Offset(i);
        var size = index.Size(i);
        var recorder = context.NewRecorder("Sample " + Fmt.Dec(key.B));

        RecordSample(context, track, index, stats, i, offset, size, recorder);
        RecordKind(analysis, head, i, recorder);

        if (analysis is not null && context.CanRead)
        {
            context.ThrowIfCancelled();
            recorder.Section("Bitstream");
            analysis.DescribeSample(i, context.Source, recorder);
        }
        else if (!context.CanRead)
        {
            recorder.Section("Bitstream");
            recorder.Note(context.ReadProblem);
        }

        RecordCovering(snapshot, ordinal, i, recorder);
        recorder.Section("Data");
        if ((index.AssumptionsOf(i) & RunAssumptions.Description) != 0)
            recorder.Note("No sample entry is declared for this sample, so the data reference that says which file holds its bytes is unknown. The bytes at this offset of this file are not shown as the sample's.");
        else if (context.CanRead) HexPreview.Record(context, recorder, offset, size, PreviewBytes);
        else recorder.Note(context.ReadProblem);

        var related = DetailsFindings.Collect(snapshot, finding =>
            finding.Subject.Kind == EntityKind.Sample && finding.Subject.TrackOrdinal == ordinal && finding.Subject.B == key.B);
        var document = recorder.Complete();
        DetailsFindings.Mark(document, related.Findings);
        var label = head.Examined && analysis is not null ? analysis.KindLabel(i) : "Sample";
        return new DetailsPage(key, $"{label} {Fmt.Dec(key.B)}", $"track {Fmt.Dec(ordinal)}, {Fmt.Clock(index.Dts(i), index.TimeScale)}, {Fmt.Dec(size)} bytes", document)
        {
            Status = context.ReadStatus,
            StatusText = context.ReadProblem,
            Findings = related.Items,
            FindingsOmitted = related.Omitted,
            // Without a declared sample entry the data reference is unknown: no range of this file is presented as the sample.
            Bytes = (index.AssumptionsOf(i) & RunAssumptions.Description) != 0 ? null : SamplePlacement.Clamp(context, offset, size)
        };
    }

    private static void RecordSample(DetailsContext context, TrackModel track, ITrackIndex index, TrackStatistics? stats, int i, long offset, uint size, FieldRecorder recorder)
    {
        var scale = index.TimeScale;
        var dts = index.Dts(i);
        var cts = index.Cts(i);
        var composition = index.CompositionOffset(i);
        var chunk = index.ChunkOf(i);
        var run = chunk >= 0 && chunk < index.ChunkCount ? index.Chunk(chunk) : (ChunkInfo?)null;
        var fragment = run is { IsFragmentRun: true };
        recorder.Section("Sample");
        recorder.Field("sample.number", "Number", Fmt.Dec(i + 1L), $"{Fmt.Dec(i + 1L)} of {Fmt.Dec(index.Count)} (samples are counted from 1, in decode order)");
        recorder.Field("sample.dts", "Decode time", Fmt.Clock(dts, scale), fragment
            ? $"{Fmt.Dec(dts)} ticks of 1/{Fmt.Dec(scale)} s: the decode time of its track fragment (tfdt, or the end of the previous samples) plus the trun durations before it; edit lists are not applied"
            : $"{Fmt.Dec(dts)} ticks of 1/{Fmt.Dec(scale)} s: the sum of the stts durations before this sample; edit lists are not applied");
        recorder.Field("sample.cts", "Composition time", Fmt.Clock(cts, scale),
            $"{Fmt.Dec(cts)} ticks: decode time plus the composition offset; the moment the picture is shown");
        recorder.Field("sample.composition_offset", "Composition offset", Fmt.Dec(composition), composition == 0
            ? "none: the sample is shown when it is decoded"
            : $"the {(fragment ? "trun" : "ctts")} value: the delay between decoding and showing, which B-frame reordering needs");
        recorder.Field("sample.duration", "Duration", scale == 0 ? Fmt.Dec(index.Duration(i)) + " ticks" : Fmt.Num(index.Duration(i) * 1000.0 / scale, "0.###") + " ms",
            $"{Fmt.Dec(index.Duration(i))} ticks ({(fragment ? "from the trun, or the tfhd or trex default" : "the stts delta")})");
        recorder.Field("sample.size", "Size", Fmt.Dec(size), Fmt.Size(size) + (size == 0 ? "; a sample without bytes cannot be decoded" : ""));
        var descriptionAssumed = run is { } described && (described.Assumed & RunAssumptions.Description) != 0;
        recorder.Field("sample.offset", "File offset", Fmt.Dec(offset), Fmt.Hex((ulong)Math.Max(0, offset)) + ", "
            + (descriptionAssumed ? "not checked against this file: without a declared sample entry the data reference is unknown" : SamplePlacement.Describe(context, offset, size)));

        if (run is { } info)
            recorder.Field("sample.chunk", info.IsFragmentRun ? "Track run" : "Chunk", Fmt.Dec(chunk + 1L),
                $"sample {Fmt.Dec(i - info.FirstSample + 1L)} of the {Fmt.Dec(info.SampleCount)} in this {(info.IsFragmentRun ? "track run of a movie fragment" : "chunk")}");
        recorder.Field("sample.description", "Sample entry", descriptionAssumed ? "not declared" : SamplePlacement.EntryText(track, index.DescriptionIndex(i)),
            descriptionAssumed
                ? "neither tfhd nor trex gives a sample_description_index, so the file does not say which sample entry applies; none is assumed and the bytes of the sample are not examined"
                : "the entry of the sample description box that says how this sample is encoded");
        var onlySync = stats is not null && stats.SyncSamples == stats.Samples;
        if (!index.IsSyncDeclared(i))
            recorder.Field("sample.sync", "Sync sample", "not declared",
                "no sample flags apply to this sample (none in trun, tfhd or trex), so whether decoding can start here is unknown; no sync check judges it and no group of pictures is derived from it");
        else
            recorder.Field("sample.sync", "Sync sample", index.IsSync(i) ? "yes" : "no", index.IsSync(i)
                ? onlySync ? "every sample of the track is a sync sample" : "decoding can start at this sample"
                : "this sample needs earlier samples to be decoded");
    }

    private static void RecordKind(Codecs.ITrackAnalysis? analysis, Codecs.ObservationHead head, int i, FieldRecorder recorder)
    {
        recorder.Section("Analysis");
        if (analysis is null)
        {
            recorder.Field("sample.kind", "Type", "not analysed", "no analyzer handles the codec of this track, so its samples are listed from the tables only");
            return;
        }
        if (!head.Examined)
        {
            recorder.Field("sample.kind", "Type", "not examined", "the bitstream stage did not read this sample (light mode, or its byte budget ran out), so nothing is known about it");
            return;
        }
        var flags = head.Flags;
        List<string> notes = [];
        if ((flags & Codecs.ObservationFlags.Damaged) != 0) notes.Add("a rule found a violation in this sample");
        if ((flags & Codecs.ObservationFlags.Incomplete) != 0) notes.Add("reading it was cut short, so what is shown may be incomplete");
        if ((flags & Codecs.ObservationFlags.Reference) != 0) notes.Add("other samples may use it for reference");
        if ((flags & Codecs.ObservationFlags.MixedSlices) != 0) notes.Add("its slices disagree about their type");
        var summary = analysis.Summary(i);
        recorder.Field("sample.kind", "Type", analysis.KindLabel(i), string.Join("; ", new[] { summary }.Concat(notes).Where(static text => text.Length > 0)));
        if ((flags & Codecs.ObservationFlags.Damaged) != 0) recorder.Mark(Severity.Warning);
    }

    private static void RecordCovering(MediaSnapshot snapshot, int ordinal, int sample, FieldRecorder recorder)
    {
        var covering = snapshot.Findings.CoveringSample(ordinal, sample).OrderByDescending(static pair => pair.Severity).ThenBy(static pair => pair.Hits.Rule.Id, StringComparer.Ordinal).ToList();
        if (covering.Count == 0) return;
        recorder.Section("Rules that fired here");
        foreach (var (hits, severity) in covering)
        {
            recorder.Field("finding.rule", hits.Rule.Id, severity.ToString(), hits.Rule.Title);
            recorder.Mark(severity);
        }
    }
}

/// <summary>The page of one chunk: a run of samples stored side by side in the file.</summary>
internal static class ChunkPage
{
    public static DetailsPage Build(DetailsContext context, EntityKey key)
    {
        var snapshot = context.Snapshot;
        var ordinal = key.TrackOrdinal;
        var track = snapshot.TrackAt(ordinal);
        var index = snapshot.IndexOf(ordinal);
        if (track is null || index is null || key.B < 1 || key.B > index.ChunkCount)
            return DetailsBuilder.Unknown(key, "This chunk is not in the analysed file.");

        var chunk = index.Chunk((int)(key.B - 1));
        var first = chunk.FirstSample;
        var end = Math.Min(index.Count, first + (long)chunk.SampleCount);
        var fragment = chunk.IsFragmentRun;
        var noun = fragment ? "track run" : "chunk";
        var title = (fragment ? "Track run " : "Chunk ") + Fmt.Dec(key.B);
        var recorder = context.NewRecorder(title);
        recorder.Section(fragment ? "Track run" : "Chunk");
        recorder.Field("chunk.number", "Number", Fmt.Dec(key.B), fragment
            ? $"{Fmt.Dec(key.B)} of {Fmt.Dec(index.ChunkCount)} runs of samples of this track: a track run (trun) of a movie fragment lists samples stored side by side"
            : $"{Fmt.Dec(key.B)} of {Fmt.Dec(index.ChunkCount)}: a chunk is a run of samples stored side by side");

        long? size = first >= 0 && first <= end ? RowFormatter.SumBytes(index, first, (int)end) : null;
        recorder.Field("chunk.offset", "File offset", Fmt.Dec(chunk.Offset),
            Fmt.Hex((ulong)Math.Max(0, chunk.Offset)) + ", " + ((chunk.Assumed & RunAssumptions.Description) != 0
                ? "not checked against this file: without a declared sample entry the data reference is unknown"
                : SamplePlacement.Describe(context, chunk.Offset, size ?? 1)));
        recorder.Field("chunk.first_sample", "First sample", Fmt.Dec(first + 1L), $"the number of the first sample stored in the {noun}");
        recorder.Field("chunk.samples", "Samples", Fmt.Dec(chunk.SampleCount), fragment
            ? $"from the trun box at offset {Fmt.Dec(snapshot.Scan.Tree[chunk.RunBox].Offset)}, with the defaults of its tfhd and trex"
            : "from the sample-to-chunk table (stsc)");
        recorder.Field("chunk.description", "Sample entry", (chunk.Assumed & RunAssumptions.Description) != 0 ? "not declared" : SamplePlacement.EntryText(track, chunk.DescriptionIndex),
            (chunk.Assumed & RunAssumptions.Description) != 0
                ? "neither tfhd nor trex gives a sample_description_index, so no sample entry is known to apply; none is assumed"
                : $"the sample entry every sample of the {noun} uses");
        if ((chunk.Assumed & RunAssumptions.Flags) != 0)
            recorder.Field("chunk.flags", "Sample flags", "not declared", (chunk.Assumed & RunAssumptions.FirstFlagsDeclared) != 0
                ? "only the first sample has flags (first_sample_flags); trun, tfhd and trex give none for the others, so their sync state is unknown"
                : "trun, tfhd and trex give no sample flags, so the sync state of these samples is unknown");
        if (size is { } total)
        {
            recorder.Field("chunk.size", "Size", Fmt.Size(total), "the sum of the sizes of its samples");
            recorder.Field("chunk.end", "End offset", Fmt.Dec(chunk.Offset + total), $"the first byte after the {noun}, if its samples are stored without gaps");
        }

        var related = DetailsFindings.Collect(snapshot, finding => finding.Subject.Kind == EntityKind.Chunk && finding.Subject.TrackOrdinal == ordinal && finding.Subject.B == key.B);
        return new DetailsPage(key, title, $"track {Fmt.Dec(ordinal)}, {CellText.Plural(chunk.SampleCount, "sample")}", recorder.Complete())
        {
            Findings = related.Items,
            FindingsOmitted = related.Omitted,
            Bytes = size is { } length && (chunk.Assumed & RunAssumptions.Description) == 0 ? SamplePlacement.Clamp(context, chunk.Offset, length) : null
        };
    }
}
