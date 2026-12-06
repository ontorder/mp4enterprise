using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// Turns a key into the text of its row. It owns no state beyond two lazily built lookups, never throws for a key that
/// does not belong to the snapshot (a stale or hostile key reads as an unknown row), and does bounded work per row:
/// summing a run of samples stops at <see cref="SummedSampleLimit"/>, so a track whose every sample lies in one second
/// costs the same as any other.
/// </summary>
internal sealed class RowFormatter
{
    private const int SummedSampleLimit = 100_000;
    private const int PatternLength = 48;
    private const int MaxPattern = 256;
    private const int MaxText = 240;

    private readonly MediaSnapshot snapshot;
    private readonly Lazy<BoxMarks> boxMarks;
    private readonly Lazy<Dictionary<int, string>> boxInfo;

    public RowFormatter(MediaSnapshot snapshot)
    {
        this.snapshot = snapshot;
        boxMarks = new Lazy<BoxMarks>(() => BoxMarks.Build(snapshot));
        boxInfo = new Lazy<Dictionary<int, string>>(() => BoxInfo.Build(snapshot));
    }

    public OutlineCells Cells(EntityKey key)
    {
        var cells = key.Kind switch
        {
            EntityKind.File => FileRow(),
            EntityKind.Track => TrackRow((int)Math.Clamp(key.A, 0, int.MaxValue)),
            EntityKind.Second => SecondRow(key),
            EntityKind.Gop => GopRow(key),
            EntityKind.Sample => SampleRow(key),
            EntityKind.Box => BoxRow(key.A),
            EntityKind.Finding => FindingRow(key.A),
            _ => OutlineCells.Unknown(key.ToString())
        };
        return cells with { Label = CellText.Clean(cells.Label, MaxText), Info = CellText.Clean(cells.Info, MaxText) };
    }

    private OutlineCells FileRow()
    {
        var movie = snapshot.Movie;
        var path = snapshot.Identity.Path;
        var name = System.IO.Path.GetFileName(path);
        if (name.Length == 0) name = path;

        List<string> info = [];
        if (movie.Ftyp is { } ftyp && ftyp.MajorBrand.Trim().Length > 0) info.Add("brand " + ftyp.MajorBrand.Trim());
        if (movie.MoovBoxIndex < 0) info.Add("no movie box");
        else info.Add(CellText.Plural(movie.Tracks.Count, "track"));
        if (movie.IsFragmented) info.Add("fragmented");

        var time = "";
        if (movie.Header is { } header && header.TimeScale != 0 && header.Duration <= long.MaxValue
            && header.Duration != (header.Version == 0 ? uint.MaxValue : ulong.MaxValue))
            time = Fmt.Clock((long)header.Duration, header.TimeScale);

        Severity? worst = null;
        foreach (var hit in snapshot.Findings.Hits)
            worst = Max(worst, hit.Worst);
        return new OutlineCells(name, time, "", CellText.Bytes(snapshot.Identity.Length), string.Join(", ", info), worst);
    }

    private OutlineCells TrackRow(int ordinal)
    {
        var track = snapshot.TrackAt(ordinal);
        if (track is null) return OutlineCells.Unknown("Track " + Fmt.Dec(ordinal));
        var stats = snapshot.StatisticsOf(ordinal);

        var label = $"Track {Fmt.Dec(ordinal)}: {track.Label}";
        if (track.TrackId != 0 && track.TrackId != ordinal) label += $" (ID {Fmt.Dec(track.TrackId)})";

        var time = stats is { Samples: > 0 } ? CellText.Clock(stats.DurationSeconds) : "";
        var size = stats is { Samples: > 0 } ? CellText.Bytes(stats.Bytes) : "";
        var mark = Max(snapshot.Findings.WorstForTrack(ordinal), boxMarks.Value.Inside(track.TrakBoxIndex));
        return new OutlineCells(label, time, "", size, TrackSummary(track, stats), mark);
    }

    internal static string TrackSummary(TrackModel track, TrackStatistics? stats)
    {
        List<string> parts = [];
        if (track.Entries.Count > 0)
        {
            var entry = track.Entries[0];
            var format = entry.Type;
            if (track.IsVideo && entry.Width > 0 && entry.Height > 0) format += $" {Fmt.Dec(entry.Width)}x{Fmt.Dec(entry.Height)}";
            else if (track.IsAudio && entry.ChannelCount > 0)
            {
                var rate = entry.ExactSampleRate is { } exact ? Fmt.Num(exact, "0.###") : Fmt.Dec(entry.SampleRate);
                format += $" {Fmt.Dec(entry.ChannelCount)} ch {rate} Hz";
            }
            if (track.Entries.Count > 1) format += $" (+{Fmt.Dec(track.Entries.Count - 1)} more)";
            parts.Add(format);
        }
        else parts.Add(track.HandlerType.Length == 0 ? "no sample description" : track.HandlerType);

        if (track.IsVideo && stats is { Samples: > 1 })
        {
            if (stats.Rate == RateClass.Variable && stats.AverageRate is { } average) parts.Add(Fmt.Num(average, "0.##") + " fps (variable)");
            else if (stats.ModalRate is { } modal) parts.Add(Fmt.Num(modal, "0.###") + " fps");
        }
        if (stats?.AverageBitrate is { } bitrate) parts.Add(CellText.Bitrate(bitrate));
        if (stats is { Samples: 0 }) parts.Add("no samples");
        return string.Join(", ", parts);
    }

    private OutlineCells SecondRow(EntityKey key)
    {
        var ordinal = key.TrackOrdinal;
        var stats = snapshot.StatisticsOf(ordinal);
        var index = snapshot.IndexOf(ordinal);
        var run = stats?.Seconds.IndexOfLabel(key.B) ?? -1;
        if (stats is null || index is null || run < 0) return OutlineCells.Unknown("Second " + Fmt.Dec(key.B));

        var groups = stats.Seconds;
        var first = groups.First(run);
        var end = groups.End(run);
        var bytes = SumBytes(index, first, end);

        List<string> info = [CellText.Plural(end - first, "sample")];
        if (groups.StepsBack(run)) info.Add("decode time goes back");
        var sync = CountSync(index, first, end);
        if (sync is { } syncCount && syncCount != end - first) info.Add(syncCount == 0 ? "no sync sample" : CellText.Plural(syncCount, "sync sample"));
        if (bytes is { } total && index.TimeScale != 0)
        {
            var spanTicks = SpanTicks(index, first, end);
            var span = Math.Min(1.0, (double)spanTicks / index.TimeScale);
            if (span > 0) info.Add(CellText.Bitrate(total * 8.0 / span));
        }
        return new OutlineCells(CellText.Clock(groups.Second(run)), "", Fmt.Dec(index.Offset(first)), bytes is { } sum ? CellText.Bytes(sum) : "",
            string.Join(", ", info), snapshot.Findings.WorstInRange(ordinal, first, end - 1));
    }

    private OutlineCells GopRow(EntityKey key)
    {
        var ordinal = key.TrackOrdinal;
        var stats = snapshot.StatisticsOf(ordinal);
        var index = snapshot.IndexOf(ordinal);
        var run = stats?.Gops.IndexOfLabel(key.B) ?? -1;
        if (stats is null || index is null || run < 0) return OutlineCells.Unknown("GOP " + Fmt.Dec(key.B));

        var groups = stats.Gops;
        var first = groups.First(run);
        var end = groups.End(run);
        var bytes = SumBytes(index, first, end);

        List<string> info = [CellText.Plural(end - first, "sample")];
        if (index.TimeScale != 0)
            info.Add(Fmt.Num((double)SpanTicks(index, first, end) / index.TimeScale, "0.###") + " s");
        if (snapshot.AnalysisOf(ordinal) is { } analysis)
        {
            var pattern = Pattern(analysis, first, end);
            if (pattern.Length > 0) info.Add(pattern);
        }
        var label = key.B == 0 ? "Leading samples" : "GOP " + Fmt.Dec(key.B);
        return new OutlineCells(label, Fmt.Clock(index.Dts(first), index.TimeScale), Fmt.Dec(index.Offset(first)),
            bytes is { } sum ? CellText.Bytes(sum) : "", string.Join(", ", info), snapshot.Findings.WorstInRange(ordinal, first, end - 1));
    }

    private OutlineCells SampleRow(EntityKey key)
    {
        var ordinal = key.TrackOrdinal;
        var index = snapshot.IndexOf(ordinal);
        if (index is null || key.B < 1 || key.B > index.Count) return OutlineCells.Unknown("Sample " + Fmt.Dec(key.B));

        var i = (int)(key.B - 1);
        var stats = snapshot.StatisticsOf(ordinal);
        var analysis = snapshot.AnalysisOf(ordinal);
        var head = analysis?.HeadAt(i) ?? default;
        var examined = analysis is not null && head.Examined;

        var label = (examined ? analysis!.KindLabel(i) : "Sample") + " " + Fmt.Dec(key.B);
        List<string> info = [];
        if (index.IsSync(i) && stats is not null && stats.SyncSamples != stats.Samples) info.Add("sync");
        var offset = index.CompositionOffset(i);
        if (offset != 0) info.Add("pts " + Fmt.Clock(index.Cts(i), index.TimeScale));
        if (stats is not null && index.Duration(i) != stats.ModalDelta && index.TimeScale != 0)
            info.Add("duration " + Fmt.Num(index.Duration(i) * 1000.0 / index.TimeScale, "0.###") + " ms");
        if (examined && analysis!.Summary(i) is { Length: > 0 } summary) info.Add(summary);

        Severity? mark = null;
        foreach (var (_, severity) in snapshot.Findings.CoveringSample(ordinal, i)) mark = Max(mark, severity);
        return new OutlineCells(label, Fmt.Clock(index.Dts(i), index.TimeScale), Fmt.Dec(index.Offset(i)), Fmt.Dec(index.Size(i)),
            string.Join(", ", info), mark, examined ? TagOf(head.Kind) : "");
    }

    private OutlineCells BoxRow(long position)
    {
        var tree = snapshot.Tree;
        if (position < 0 || position >= tree.Count) return OutlineCells.Unknown("Box " + Fmt.Dec(position));
        var box = (int)position;
        var node = tree[box];

        var label = node.UserType is null ? node.Type : node.Type + " " + node.UserType;
        string info;
        if (boxInfo.Value.TryGetValue(box, out var known)) info = known;
        else if (node.Disposition == BoxDisposition.Container && tree.ChildCount(box) > 0) info = CellText.Plural(tree.ChildCount(box), "box");
        else info = EngineHelp.Catalog.ForBox(node.Type)?.Summary ?? "";
        if (node.IsCut) info = Problem(node) + (info.Length > 0 ? "; " + info : "");
        return new OutlineCells(label, "", Fmt.Dec(node.Offset), CellText.Bytes(node.AvailableSize), info, boxMarks.Value.Inside(box));
    }

    private static string Problem(BoxNode node) => node.Disposition switch
    {
        BoxDisposition.TruncatedExtent => $"cut: declares {Fmt.Dec(node.DeclaredSize)} bytes, {Fmt.Dec(node.AvailableSize)} present",
        BoxDisposition.InvalidExtent => $"invalid size {Fmt.Dec(node.DeclaredSize)}",
        BoxDisposition.TruncatedHeader => "incomplete header",
        _ => ""
    };

    private OutlineCells FindingRow(long position)
    {
        var listed = snapshot.Listed;
        if (position < 0 || position >= listed.Count) return OutlineCells.Unknown("Finding " + Fmt.Dec(position));
        var finding = listed[(int)position];

        var time = "";
        if (finding.Subject.Kind == EntityKind.Sample && snapshot.IndexOf(finding.Subject.TrackOrdinal) is { } index
            && finding.Subject.B >= 1 && finding.Subject.B <= index.Count)
            time = Fmt.Clock(index.Dts((int)(finding.Subject.B - 1)), index.TimeScale);

        var info = finding.RuleId + (finding.Count > 1 ? " x" + Fmt.Dec(finding.Count) : "");
        return new OutlineCells(finding.Message, time, finding.Offset is { } offset ? Fmt.Dec(offset) : "", "", info, finding.Severity,
            finding.Basis.ToString().ToLowerInvariant());
    }

    private static string TagOf(SampleKind kind) => kind switch
    {
        SampleKind.Idr => "idr",
        SampleKind.I => "i",
        SampleKind.P => "p",
        SampleKind.B => "b",
        SampleKind.Audio => "audio",
        SampleKind.Other => "other",
        _ => ""
    };

    /// <summary>The picture types of a run in decode order ("IPBBPBB"), cut off at <paramref name="limit"/> samples (never more than <see cref="MaxPattern"/>).</summary>
    internal static string Pattern(ITrackAnalysis analysis, int first, int end, int limit = PatternLength)
    {
        limit = Math.Clamp(limit, 1, MaxPattern);
        Span<char> kinds = stackalloc char[MaxPattern];
        var length = 0;
        for (var i = first; i < end && length < limit; i++)
        {
            var head = analysis.HeadAt(i);
            if (!head.Examined) return "";
            kinds[length++] = head.Kind switch
            {
                SampleKind.Idr or SampleKind.I => 'I',
                SampleKind.P => 'P',
                SampleKind.B => 'B',
                _ => '?'
            };
        }
        if (length == 0) return "";
        return end - first > limit ? new string(kinds[..length]) + "..." : new string(kinds[..length]);
    }

    internal static long? SumBytes(ITrackIndex index, int first, int end)
    {
        if (end - first > SummedSampleLimit) return null;
        long total = 0;
        for (var i = first; i < end; i++) total += index.Size(i);
        return total;
    }

    /// <summary>Sync samples of a run, or null when it is too long to count or holds a sample whose sync state the file does not declare.</summary>
    internal static int? CountSync(ITrackIndex index, int first, int end)
    {
        if (end - first > SummedSampleLimit) return null;
        var undeclared = index.HasUndeclaredSync;
        var count = 0;
        for (var i = first; i < end; i++)
        {
            if (index.IsSync(i)) count++;
            else if (undeclared && !index.IsSyncDeclared(i)) return null;
        }
        return count;
    }

    /// <summary>Decode-time ticks from the first sample of a run to the end of its last one.</summary>
    internal static long SpanTicks(ITrackIndex index, int first, int end)
    {
        if (end <= first) return 0;
        var last = end - 1;
        return Math.Max(0, index.Dts(last) + index.Duration(last) - index.Dts(first));
    }

    private static Severity? Max(Severity? a, Severity? b) => a is null ? b : b is null ? a : a.Value >= b.Value ? a : b;
}
