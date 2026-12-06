using System.Diagnostics;
using System.Text.Json;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Details;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine;

/// <summary>Worker-facing facade. The process owns the source lease; clients exchange only bounded DTOs.</summary>
public sealed class MediaInspection : IDisposable
{
    private readonly FileMediaSource source;
    private readonly FileIdentity identity;
    private readonly string revision = Guid.NewGuid().ToString("N");
    private readonly Dictionary<OutlineView, OutlineTree> views = [];
    private MediaSnapshot? snapshot;
    private RowFormatter? formatter;
    private InspectionReport? report;
    private bool started;

    public MediaInspection(string path)
    {
        source = new FileMediaSource(path);
        try { identity = FileIdentity.Capture(source.Path); }
        catch { source.Dispose(); throw; }
    }

    /// <param name="external">Optional probe and decode checks by external tools. Their observations are added to the report; they never change a native result.</param>
    public InspectionReport Analyze(InspectionLimits limits, BitstreamMode mode,
        IProgress<ProgressDto>? progress = null, CancellationToken token = default, ExternalToolsPlan? external = null)
    {
        if (started) throw new InvalidOperationException("One analysis per source lease.");
        started = true;
        limits.Validate();
        if (!Enum.IsDefined(mode)) throw new ArgumentException("Unsupported bitstream mode.");
        external?.Validate();
        var options = new AnalysisOptions
        {
            Bitstream = mode,
            Timeout = TimeSpan.FromSeconds(limits.TimeoutSeconds),
            MaxReadBytes = limits.MaxReadBytes,
            MaxStateBytes = limits.MaxStateBytes,
            LightBytesPerTrack = limits.LightBytesPerTrack,
            Index = new IndexLimits(limits.MaxSamplesPerTrack, limits.MaxSamplesPerFile, limits.MaxChunksPerTrack),
            External = external
        };
        snapshot = OpenMediaPipeline.Run(source, identity, options, AnalyzerRegistry.Default,
            progress is null ? null : new ProgressAdapter(progress), token);
        formatter = new RowFormatter(snapshot);
        report = Project(limits, mode);
        return report;
    }

    public int ExitCode(string failOn)
    {
        var current = Current();
        if (current.State == InspectionState.Cancelled) return 5;
        if (failOn is not ("none" or "warning" or "error")) throw new ArgumentException("Invalid failOn.");
        if (failOn != "none" && current.Findings.CountAtLeast(failOn == "warning" ? Severity.Warning : Severity.Error, true) > 0) return 1;
        if (current.Coverage.Any(c => c.State == CoverageState.Failed)) return 4;
        return current.Coverage.Any(c => c.Degrades && c.State != CoverageState.Complete) ? 2 : 0;
    }

    public OutlinePageDto Outline(string command, string viewName, long version, long offset, int count,
        string? keyText = null, CancellationToken token = default)
    {
        if (count is < 1 or > 200 || offset < 0) throw new ArgumentException("Invalid outline bounds.");
        var current = Current();
        var view = ParseView(viewName);
        if (!views.TryGetValue(view, out var tree))
        {
            if (command != "outline.open") throw new ArgumentException("Open the view first.");
            tree = new OutlineTree(OutlineViews.Create(current, view));
            if (view != OutlineView.Findings) tree.Expand(EntityKey.File);
            views.Add(view, tree);
        }
        if (command != "outline.open" && version != tree.Version) throw new ArgumentException("Stale view version.");
        long selected = -1;
        var outcome = "ok";
        if (command is "outline.toggle" or "outline.locate")
        {
            if (!EntityKey.TryParse(keyText, out var key)) throw new ArgumentException("Invalid entity key.");
            if (command == "outline.toggle")
                outcome = tree.Toggle(key).Outcome.ToString();
            else
            {
                var target = OutlineLocator.Resolve(current, view, key);
                if (target is null) throw new ArgumentException("Entity is unavailable in this view.");
                outcome = tree.Reveal(target.Value.Key, out selected).Outcome.ToString();
                if (selected >= 0) offset = selected / count * count;
            }
        }
        else if (command is not ("outline.open" or "outline.rows")) throw new ArgumentException("Unknown outline command.");
        if (count is < 1 or > 200 || offset < 0 || offset > tree.RowCount)
            throw new ArgumentException("Invalid outline bounds.");
        var rows = new List<OutlineRowDto>(count);
        var watch = Stopwatch.StartNew();
        for (var i = offset; i < tree.RowCount && rows.Count < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (watch.Elapsed > TimeSpan.FromSeconds(2)) { outcome = "partial-deadline"; break; }
            var row = tree.RowAt(i);
            var cells = formatter!.Cells(row.Key);
            rows.Add(new(row.Index, row.Key.ToString(), row.Depth, row.Expandable, row.Expanded,
                cells.Label, cells.Time, cells.Offset, cells.Size, cells.Info, cells.Mark));
        }
        return new(viewName, tree.Version, tree.RowCount, offset, rows, outcome, selected);
    }

    public DetailsDto Details(string keyText, long firstRow, int count, int fieldOffset, CancellationToken token = default)
    {
        if (!EntityKey.TryParse(keyText, out var key) || firstRow < 0 || count is < 1 or > 200 || fieldOffset < 0)
            throw new ArgumentException("Invalid details request.");
        var current = Current();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var bounded = new RequestSource(source, deadline.Token);
        var page = new DetailsBuilder(current, bounded, identity.Verify).Build(new(key) { FirstRow = firstRow, Rows = count }, deadline.Token);
        var all = page.Document.Sections.SelectMany(s => s.Rows.Select(r => (Section: s.Title, Row: r))).ToArray();
        var fields = new List<FieldDto>();
        var bytes = 0;
        foreach (var (section, row) in all.Skip(fieldOffset).Take(200))
        {
            var item = new FieldDto(Clean(section), row.Depth, row.Path, Clean(row.Name), Clean(row.Raw), CleanOptional(row.Meaning),
                row.Offset, row.Length, row.BitStart, row.BitLength, row.IsGroup, row.Mark, Help(row.Path));
            bytes += JsonSerializer.SerializeToUtf8Bytes(item, WireJson.Options).Length;
            if (bytes > 600_000) break;
            fields.Add(item);
        }
        var findings = new List<FindingDto>();
        var findingBytes = 0;
        foreach (var related in page.Findings)
        {
            var finding = Finding(current.Listed[(int)related.Key.A], (int)related.Key.A);
            findingBytes += JsonSerializer.SerializeToUtf8Bytes(finding, WireJson.Options).Length;
            if (findingBytes > 200_000) break;
            findings.Add(finding);
        }
        return new(keyText, Clean(page.Title), Clean(page.Subtitle), page.Status.ToString(), Clean(page.StatusText),
            all.Length, fieldOffset, page.Document.Truncated || fieldOffset + fields.Count < all.Length,
            fields, findings, page.Subject?.ToString(), Map(page.Help))
        { FindingsOmitted = page.FindingsOmitted + page.Findings.Count - findings.Count };
    }

    public HelpDto? Help(string id) => Map(EngineHelp.Catalog.Resolve(id));
    public void RequireRevision(string? requested)
    {
        if (report is null || requested != revision) throw new ArgumentException("Unavailable or mismatched evidence revision.");
    }

    private InspectionReport Project(InspectionLimits limits, BitstreamMode mode)
    {
        var current = Current();
        var summary = new InspectionSummary(revision, current.State, identity.Path, identity.Length, current.Tree.Count,
            current.Movie.Tracks.Count, current.Index.Tracks.Sum(t => (long)t.Index.Count), current.BytesRead,
            current.Elapsed.TotalMilliseconds, current.Findings.CountAtLeast(Severity.Error),
            current.Findings.CountAtLeast(Severity.Warning) - current.Findings.CountAtLeast(Severity.Error),
            current.Findings.CountAtLeast(Severity.Info) - current.Findings.CountAtLeast(Severity.Warning), current.Movie.IsFragmented,
            Scope(current.External));
        var tracks = current.Movie.Tracks.Select(t =>
        {
            var index = current.IndexOf(t.Ordinal)!;
            var stats = current.StatisticsOf(t.Ordinal)!;
            var analysis = current.AnalysisOf(t.Ordinal);
            return new TrackDto(t.Ordinal, t.TrackId, t.HandlerType, string.Join(", ", t.Entries.Select(e => e.Type)),
                t.TimeScale, index.Count, index.DeclaredCount, stats.Bytes, stats.DurationSeconds, analysis?.SamplesAnalyzed ?? 0,
                analysis?.Facts.Select(f => new FactDto(f.Group, Clean(f.Name), Clean(f.Value), CleanOptional(f.Meaning))).ToArray() ?? []);
        }).ToArray();
        return new(summary, limits, mode, tracks,
            current.Coverage.Select(c => new CoverageDto(c.Stage, c.Track, c.Scope, c.State.ToString(), c.Reason, c.Degrades, CleanOptional(c.Detail))).ToArray(),
            current.Listed.Select(Finding).ToArray(),
            RuleCatalog.Default.All.Select(r => new RuleDto(r.Id, r.Revision, r.DefaultSeverity, r.Basis, r.Title,
                r.Explanation, r.WhatToCheck, r.Source is null ? null : r.Source.Standard + ": " + r.Source.Where)
            { Parameters = r.Parameters.Select(p => new RuleParameterDto(p.Name, p.Value, p.Meaning)).ToArray() }).ToArray(),
            current.Producer.Select(p => new ProducerDto(p.Basis.ToString(), Clean(p.Name), Clean(p.Value), CleanOptional(p.Meaning))).ToArray())
        {
            RuleHits = current.Findings.Hits.Select(h => new RuleHitsDto(h.Rule.Id, h.Track, h.Counts,
                h.Ranges.Select(r => (IReadOnlyList<SampleRangeDto>)r.Select(p => new SampleRangeDto(p.First, p.Last)).ToArray()).ToArray(),
                h.RangesTruncated)).ToArray(),
            ExternalTools = External(current.External)
        };
    }

    private const string NativeScope = "Read-only container, sample timing (moov tables and self-contained movie fragments), AVC headers and AAC configuration checks. Media segments are not joined with a separate initialization segment. No pixel-range validation or repair.";

    /// <summary>What the analysis covered, in one paragraph. A decode that ran is named with its limits and never as a verdict.</summary>
    private static string Scope(ExternalResult external)
    {
        var probe = external.Probe switch
        {
            ProbeMode.Off => "",
            ProbeMode.Streams => " FFprobe stream observations were requested.",
            _ => " FFprobe stream and packet observations were requested; packets are compared with the sample index by offset and size."
        };
        var decode = external.Decode switch
        {
            DecodeMode.Off => " Nothing was decoded.",
            DecodeMode.Sampled => " A sampled FFmpeg decode was requested: only the listed windows were decoded. " + ExternalRules.DecodeCaveat,
            _ => " A full FFmpeg decode was requested. " + ExternalRules.DecodeCaveat
        };
        return NativeScope + probe + decode + (external.Requested ? " See the coverage entries for what actually ran." : "");
    }

    private static ExternalToolsDto? External(ExternalResult external)
    {
        if (!external.Requested) return null;
        return new ExternalToolsDto(external.Probe, external.Decode, ExternalRules.DecodeCaveat,
            external.Tools.Select(t => new ToolDto(t.Role, Clean(t.Path), t.Available, t.Reason, CleanOptional(t.Detail), t.Identity?.Length,
                t.Identity?.Sha256, CleanOptional(t.Identity?.VersionLine), CleanOptional(t.Identity?.Version),
                t.Identity?.Configuration is { } configuration ? CellText.Clean(configuration, 8192) : null)
            {
                Libraries = t.Identity?.Libraries.Select(Clean).ToArray() ?? [],
                Capabilities = t.Identity?.Capabilities.Select(Clean).ToArray() ?? []
            }).ToArray(),
            external.Runs.Select(r => new ToolRunDto(r.Purpose, r.Track, Clean(r.Run.Program), r.Run.Arguments.Select(a => CellText.Clean(a, 4096)).ToArray(),
                r.Run.End.ToString(), r.Run.ExitCode, r.Run.Elapsed.TotalMilliseconds, r.Run.StdoutBytes, r.Run.StderrBytes, r.Run.StderrLines,
                r.Run.StderrKept.Select(Clean).ToArray(), CleanOptional(r.Run.Detail))).ToArray(),
            external.Streams.Select(s => new ProbeStreamDto(s.Stream.Index, CleanOptional(s.Stream.Id), CleanOptional(s.Stream.CodecType),
                CleanOptional(s.Stream.CodecName), CleanOptional(s.Stream.Profile), s.Stream.Width, s.Stream.Height, CleanOptional(s.Stream.PixelFormat),
                s.Stream.SampleRate, s.Stream.Channels,
                s.Stream.TimeBaseNumerator is { } numerator && s.Stream.TimeBaseDenominator is { } denominator ? $"{numerator}/{denominator}" : null,
                s.Stream.StartPts, s.Stream.DurationTs, s.Stream.Frames, s.Track, s.Association)
            {
                Packets = s.Packets is { } p ? new ProbePacketsDto(p.Count, p.Bytes, p.Key, p.FlaggedCorrupt, p.Compared, p.Mismatched,
                    p.FirstMismatch < 0 ? null : p.FirstMismatch + 1, p.NotJudged) : null
            }).ToArray(),
            external.Decodes.Select(d => new DecodeRunDto(d.Track, d.StreamIndex, d.StartSeconds, d.DurationSeconds, d.RunIndex, d.Outcome.ReachedEnd,
                d.Outcome.Frames, d.Outcome.OutTimeMicroseconds, d.Outcome.Errors, d.Outcome.Warnings, d.Outcome.Concealment,
                d.Outcome.OutputSideLines, d.Outcome.OtherLines, d.Outcome.LinesNotListed,
                d.Outcome.Messages.Select(m => new DecodeMessageDto(m.Kind.ToString(), Clean(m.Level), Clean(m.Component), Clean(m.Text), Clean(m.Example),
                    m.Count, m.OutputSide)).ToArray())).ToArray());
    }

    private static FindingDto Finding(Finding f, int index) => new(EntityKey.FindingRow(index).ToString(),
        f.RuleId, f.Severity, f.Basis, Clean(f.Message), f.Subject.ToString(), f.Offset, f.FieldPath, f.Count)
    { Evidence = f.Evidence?.Select(e => new EvidenceDto(Clean(e.Name), Clean(e.Value))).ToArray() ?? [] };
    private static HelpDto? Map(HelpEntry? help) => help is null ? null : new(help.Id, help.Summary, help.Detail, help.Source);
    private static string Clean(string text) => CellText.Clean(text, 1024);
    private static string? CleanOptional(string? text) => text is null ? null : CellText.Clean(text, 1024);
    private MediaSnapshot Current() => snapshot ?? throw new InvalidOperationException("Analysis is not complete.");
    private static OutlineView ParseView(string name) => name switch
    {
        "media" => OutlineView.Media,
        "gop" => OutlineView.Gop,
        "boxes" => OutlineView.Boxes,
        "findings" => OutlineView.Findings,
        _ => throw new ArgumentException("Unknown view.")
    };

    private sealed class ProgressAdapter(IProgress<ProgressDto> target) : IProgress<StageEvent>
    {
        public void Report(StageEvent value) => target.Report(new(value.Stage, value.Track,
            value.Kind.ToString(), Clean(value.Message), value.Fraction));
    }

    private sealed class RequestSource(IMediaSource inner, CancellationToken token) : IMediaSource
    {
        private long bytes;
        public string Path => inner.Path;
        public long Length => inner.Length;
        public int Read(long offset, Span<byte> destination)
        {
            token.ThrowIfCancellationRequested();
            if (destination.Length > (8L << 20) - bytes)
                throw new OperationCanceledException("Details byte budget reached.");
            var read = inner.Read(offset, destination);
            bytes += read;
            return read;
        }
        public void Dispose() { }
    }

    public void Dispose() => source.Dispose();
}
