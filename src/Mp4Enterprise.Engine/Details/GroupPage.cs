using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// The page of a second or of a group of pictures. Neither is an object of the file: they are runs of samples that the outline
/// groups for navigation, so the page says what the run adds up to and does not pretend it has fields of its own.
/// </summary>
internal static class GroupPage
{
    private const int PatternLimit = 200;

    public static DetailsPage Build(DetailsContext context, EntityKey key)
    {
        var snapshot = context.Snapshot;
        var ordinal = key.TrackOrdinal;
        var isSecond = key.Kind == EntityKind.Second;
        var stats = snapshot.StatisticsOf(ordinal);
        var index = snapshot.IndexOf(ordinal);
        var groups = isSecond ? stats?.Seconds : stats?.Gops;
        var run = groups?.IndexOfLabel(key.B) ?? -1;
        if (stats is null || index is null || groups is null || run < 0)
            return DetailsBuilder.Unknown(key, isSecond ? "This second is not in the analysed file." : "This group of pictures is not in the analysed file.");

        var first = groups.First(run);
        var end = groups.End(run);
        var title = isSecond ? "Second " + CellText.Clock(groups.Second(run)) : key.B == 0 ? "Leading samples" : "GOP " + Fmt.Dec(key.B);
        var recorder = context.NewRecorder(title);
        recorder.Section(isSecond ? "Second" : key.B == 0 ? "Leading samples" : "Group of pictures");
        recorder.Note(isSecond
            ? "A second is not an object of the file: the outline groups the samples that start in the same second of decode time, to make a long track easier to walk."
            : key.B == 0
                ? "These samples come before the first sync sample, so they are not a group of pictures: a decoder that starts at the beginning of the track cannot decode them."
                : "A group of pictures is not an object of the file: it is the run of samples from one sync sample up to the next, as the sync sample table lists them.");
        if (isSecond && groups.StepsBack(run))
            recorder.Note("Decode time goes back at the first sample of this second: it starts earlier than the samples listed before it, so the same second can appear more than once in the list.");

        recorder.Field("group.samples", "Samples", Fmt.Dec(end - first), $"samples {Fmt.Dec(first + 1)} to {Fmt.Dec(end)} of the track, in decode order");
        if (snapshot.Findings.WorstInRange(ordinal, first, end - 1) is { } worst) recorder.Mark(worst);
        recorder.Field("group.start", "Decode time of the first sample", Fmt.Clock(index.Dts(first), index.TimeScale),
            $"{Fmt.Dec(index.Dts(first))} ticks of 1/{Fmt.Dec(index.TimeScale)} s");
        if (index.TimeScale != 0)
        {
            var span = (double)RowFormatter.SpanTicks(index, first, end) / index.TimeScale;
            recorder.Field("group.span", "Length", Fmt.Num(span, "0.###") + " s", "from the first sample's decode time to the end of the last sample");
            if (RowFormatter.SumBytes(index, first, end) is { } total && span > 0)
                recorder.Field("group.bitrate", "Bitrate", CellText.Bitrate(total * 8.0 / span), "sample data of the run divided by its length");
        }

        if (RowFormatter.SumBytes(index, first, end) is { } bytes)
            recorder.Field("group.bytes", "Sample data", Fmt.Size(bytes), "the sum of the sample sizes");
        else
            recorder.Field("group.bytes", "Sample data", "not summed", "the run holds more than 100,000 samples");
        if (RowFormatter.CountSync(index, first, end) is { } sync)
            recorder.Field("group.sync", "Sync samples", Fmt.Dec(sync), sync == end - first ? "every sample can be decoded without the ones before it" : null);
        recorder.Field("group.offset", "File offset of the first sample", Fmt.Dec(index.Offset(first)), Fmt.Hex((ulong)Math.Max(0, index.Offset(first))));

        if (snapshot.AnalysisOf(ordinal) is { } analysis && RowFormatter.Pattern(analysis, first, end, PatternLimit) is { Length: > 0 } pattern)
            recorder.Field("group.pattern", "Picture types", pattern, "in decode order: I intra, P predicted, B bi-predicted, ? not classified");

        var related = DetailsFindings.Collect(snapshot, finding =>
            finding.Subject.Kind == EntityKind.Sample && finding.Subject.TrackOrdinal == ordinal && finding.Subject.B >= first + 1L && finding.Subject.B <= end);
        return new DetailsPage(key, title, $"track {Fmt.Dec(ordinal)}, {CellText.Plural(end - first, "sample")}", recorder.Complete())
        {
            Findings = related.Items,
            FindingsOmitted = related.Omitted
        };
    }
}
