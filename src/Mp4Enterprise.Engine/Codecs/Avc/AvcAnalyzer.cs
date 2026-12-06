using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Bitstream analysis of H.264/AVC tracks (sample entries avc1, avc2, avc3, avc4).</summary>
internal sealed class AvcAnalyzer : ICodecAnalyzer
{
    public string Name => "avc";

    public bool Handles(string sampleEntryType) => sampleEntryType is "avc1" or "avc2" or "avc3" or "avc4";

    public TrackAnalysisOutcome Analyze(TrackAnalysisContext context) => new AvcTrackScanner(context).Run();
}

/// <summary>What the analyzer keeps about one sample entry of the track.</summary>
internal sealed class AvcEntryState(SampleEntryInfo info)
{
    public SampleEntryInfo Info { get; } = info;
    public bool Handled { get; } = info.Type is "avc1" or "avc2" or "avc3" or "avc4";
    /// <summary>avc1/avc2: the parameter sets belong in the sample entry and must not change in the stream.</summary>
    public bool Strict { get; } = info.Type is "avc1" or "avc2";
    public AvcDecoderConfig? Config { get; set; }
    public byte[]? ConfigPayload { get; set; }
    public long ConfigOffset { get; set; }
    public int LengthSize { get; set; } = 4;
    public bool ReportMissing { get; set; }
    public int BaseEpoch { get; set; } = -1;
    public bool SizeChecked { get; set; }
}

/// <summary>Counters and first sightings collected while scanning, shared with the fact builder and the fingerprint.</summary>
internal sealed class AvcTrackTotals
{
    public const int FeatureSlots = 32;

    public AvcFeature Features;
    public readonly int[] FirstFeatureSample = CreateFirstSamples();
    public ushort NalUnion;
    public ulong SeiTypes;
    public byte SeiHdrTypes;
    public bool SeiOther;
    public string? X264Banner;
    public string? OtherUserDataUuid;
    public bool Atsc1Captions;
    public MasteringDisplay? Mastering;
    public ContentLightLevel? ContentLight;
    public int PreferredTransfer = -1;
    public readonly int[] SliceHistogram = new int[18];
    public int Idr, I, P, B, Other, Unknown;
    public int FieldSamples, FieldPairSamples, MbaffSamples, Mmco5Samples, RecoverySamples, InbandSetSamples, AudSamples;
    public int MaxBRun;
    public bool PyramidSeen;
    public readonly Dictionary<int, int> KeyIntervals = [];
    public int MaxReorderDepth;
    public bool EpochsTruncated;

    private static int[] CreateFirstSamples()
    {
        var values = new int[FeatureSlots];
        Array.Fill(values, -1);
        return values;
    }

    public void Count(AvcSampleResult r)
    {
        switch (r.Kind)
        {
            case SampleKind.Idr: Idr++; break;
            case SampleKind.I: I++; break;
            case SampleKind.P: P++; break;
            case SampleKind.B: B++; break;
            case SampleKind.Other: Other++; break;
            default: Unknown++; break;
        }
        var pic = r.PicFlags;
        if ((pic & AvcPicFlags.Field) != 0)
        {
            if ((pic & AvcPicFlags.FieldPair) != 0) FieldPairSamples++;
            else FieldSamples++;
        }
        if ((pic & AvcPicFlags.Mbaff) != 0) MbaffSamples++;
        if ((pic & AvcPicFlags.Mmco5) != 0) Mmco5Samples++;
        if ((pic & AvcPicFlags.Recovery) != 0) RecoverySamples++;
        if ((r.NalMask & (AvcNalMask.Sps | AvcNalMask.Pps)) != 0) InbandSetSamples++;
        if ((r.NalMask & AvcNalMask.Aud) != 0) AudSamples++;
        if (r.SliceCount > 0) SliceHistogram[Math.Min(r.SliceCount, 17)]++;
        NalUnion |= r.NalMask;
    }

    public void AddSei(AvcSeiInfo sei)
    {
        SeiTypes |= sei.TypeMask;
        SeiHdrTypes |= sei.HdrTypeMask;
        SeiOther |= sei.OtherTypes;
        Atsc1Captions |= sei.Atsc1Captions;
        X264Banner ??= sei.X264Banner;
        OtherUserDataUuid ??= sei.OtherUserDataUuid;
        Mastering ??= sei.Mastering;
        ContentLight ??= sei.ContentLight;
        if (PreferredTransfer < 0 && sei.PreferredTransfer >= 0) PreferredTransfer = sei.PreferredTransfer;
    }

    public void AddFeatures(AvcFeature features, int sample)
    {
        var fresh = features & ~Features;
        if (fresh != 0)
        {
            for (var bit = 0; bit < FeatureSlots; bit++)
                if (((uint)fresh & (1u << bit)) != 0) FirstFeatureSample[bit] = sample;
        }
        Features |= features;
    }
}

/// <summary>One scan of one track: reads the samples of the planned windows, feeds the walker, collects observations, findings and totals.</summary>
internal sealed partial class AvcTrackScanner
{
    public const string Stage = "bitstream";
    public const string Scope = "avc-samples";

    private const int LightSliceWindow = 1024;
    private const int LightSetWindow = 8192;
    private const int MaxFullNal = 64 << 20;
    private const int MaxConfigBytes = 1 << 20;

    private readonly TrackAnalysisContext ctx;
    private readonly TrackInfo track;
    private readonly ITrackIndex index;
    private readonly FindingSink findings;
    private readonly AnalysisBudget budget;
    private readonly IMediaSource source;
    private readonly PageReader pages;
    private readonly bool full;
    private readonly AvcAccessUnitWalker walker = new();
    private readonly AvcObservationStore obs;
    private readonly AvcEpochTable epochs;
    private readonly AvcEntryState[] entries;
    private readonly AvcTrackTotals totals = new();
    private readonly List<AvcStoredSet> pending = [];
    private readonly AvcParameterSets emptySets = new();
    private AvcSps? pendingSps;
    private int curEpoch;
    private byte[] nalBuf = new byte[LightSetWindow];
    private long reserved;
    private string? stopReason;
    private bool stopped;
    private int beyondEnd;
    private int partlyBeyondEnd;
    private int unsupported;
    private int scanned;
    private long planned;

    public AvcTrackScanner(TrackAnalysisContext context)
    {
        ctx = context;
        track = context.Track;
        index = track.Index;
        findings = context.Findings;
        budget = context.Budget;
        source = context.Source;
        full = context.Mode == BitstreamMode.Full;
        pages = new PageReader(source, 4096, budget);
        obs = new AvcObservationStore(index.Count, budget);
        epochs = new AvcEpochTable(budget);
        entries = new AvcEntryState[track.Entries.Count];
        for (var i = 0; i < entries.Length; i++) entries[i] = new AvcEntryState(track.Entries[i]);
    }

    private EntityKey TrackKey => EntityKey.Track(track.Ordinal);
    private EntityKey SampleKey(int sample) => EntityKey.Sample(track.Ordinal, sample + 1L);

    private void StopFor(string reason)
    {
        stopped = true;
        stopReason ??= reason;
    }

    public TrackAnalysisOutcome Run()
    {
        if (ctx.Mode == BitstreamMode.Off)
            return new TrackAnalysisOutcome(null, [new CoverageEntry(Stage, track.Ordinal, Scope, CoverageState.Skipped, "not-requested", false)]);

        IReadOnlyList<SampleWindow> windows = [];
        var failed = false;
        try
        {
            PrepareEntries();
            windows = SamplePlan.Create(index, ctx.ByteBudget, full);
            foreach (var window in windows) planned += window.Count;
            foreach (var window in windows)
            {
                ScanWindow(window);
                if (stopped) break;
            }
            RunTrackRules();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not IOException)
        {
            failed = true;
        }
        finally
        {
            if (reserved > 0) budget.ReleaseState(reserved);
            reserved = 0;
        }
        ctx.Progress(1);
        return Finish(windows, failed);
    }

    // Sample entries

    private void PrepareEntries()
    {
        foreach (var entry in entries)
            if (entry.Handled) LoadConfig(entry);
    }

    private void LoadConfig(AvcEntryState entry)
    {
        var info = entry.Info;
        var child = info.Child("avcC");
        if (child is null)
        {
            findings.Report(AvcRules.ConfigInvalid, TrackKey, $"the {info.Type} sample entry (description {info.DescriptionIndex}) has no avcC box, so the decoder gets neither NAL length size nor parameter sets",
                info.Offset, fieldPath: "avcC");
            return;
        }

        var payload = child.Payload;
        if (payload is null)
        {
            var wanted = (int)Math.Min(child.PayloadLength, MaxConfigBytes);
            var readable = (int)Math.Max(0, Math.Min(wanted, source.Length - child.PayloadOffset));
            payload = new byte[readable];
            ReadExact(child.PayloadOffset, payload);
        }

        entry.ConfigPayload = payload;
        entry.ConfigOffset = child.PayloadOffset;
        var config = AvcDecoderConfig.Parse(payload, child.PayloadOffset, null, info.Type);
        entry.Config = config;
        entry.LengthSize = config.LengthSize;
        entry.ReportMissing = !config.SetsUnreliable;
        foreach (var issue in config.Issues)
            findings.Report(issue.Rule, TrackKey, issue.Message, issue.Offset, issue.Severity, issue.FieldPath);

        var anySps = false;
        foreach (var item in config.SpsList)
            if (item.Sps is { IsUsable: true }) anySps = true;
        if (anySps) CheckEntrySize(entry, null);
    }

    private void CheckEntrySize(AvcEntryState entry, AvcSps? inband)
    {
        if (entry.SizeChecked) return;
        entry.SizeChecked = true;
        var info = entry.Info;
        if (info.Width <= 0 || info.Height <= 0) return;

        var candidates = new List<AvcSps>();
        if (inband is not null) candidates.Add(inband);
        else if (entry.Config is { } config)
            foreach (var item in config.SpsList)
                if (item.Sps is { IsUsable: true } sps) candidates.Add(sps);

        foreach (var sps in candidates)
        {
            if ((sps.Width == info.Width && sps.Height == info.Height) || (sps.CroppedWidth == info.Width && sps.CroppedHeight == info.Height)) return;
        }
        if (candidates.Count == 0) return;
        var first = candidates[0];
        findings.Report(AvcRules.EntrySizeMismatch, TrackKey,
            $"the sample entry says {info.Width}x{info.Height}, but the SPS has {first.Width}x{first.Height} coded and {first.CroppedWidth}x{first.CroppedHeight} displayed (cropped)",
            info.Offset, fieldPath: "stsd.width");
    }

    // Windows and samples

    private void ScanWindow(SampleWindow window)
    {
        var at = window.First;
        while (at < window.End && !stopped)
        {
            var description = index.DescriptionIndex(at);
            var end = at + 1;
            while (end < window.End && index.DescriptionIndex(end) == description) end++;
            var entry = description >= 1 && description <= entries.Length ? entries[description - 1] : null;
            ScanSegment(at, end, entry, certainStart: at == 0 || at != window.First);
            at = end;
        }
    }

    private void ScanSegment(int first, int end, AvcEntryState? entry, bool certainStart)
    {
        if (entry is null || !entry.Handled)
        {
            unsupported += end - first;
            return;
        }

        walker.StartWindow(entry.Config?.Sets ?? emptySets, entry.LengthSize, entry.Strict, certainStart, entry.ReportMissing, full);
        if (entry.BaseEpoch < 0)
        {
            entry.BaseEpoch = epochs.AddRoot((ushort)entry.Info.DescriptionIndex, entry.Config?.FirstSps);
            if (entry.BaseEpoch < 0)
            {
                StopFor("state-budget");
                return;
            }
        }
        curEpoch = entry.BaseEpoch;
        pending.Clear();
        pendingSps = null;

        var done = first;
        for (var sample = first; sample < end; sample++)
        {
            if (budget.ShouldStop())
            {
                StopFor(budget.ExhaustedReason ?? "time-budget");
                break;
            }
            if (!ScanSample(sample, entry)) break;
            done = sample + 1;
            if ((++scanned & 63) == 0 && planned > 0) ctx.Progress((double)scanned / planned);
        }
        AnalyzeSegment(first, done);
    }

    /// <returns>False when the scan has to stop.</returns>
    private bool ScanSample(int sample, AvcEntryState entry)
    {
        var offset = index.Offset(sample);
        var size = (long)index.Size(sample);
        if (size > 0 && (offset < 0 || offset >= source.Length))
        {
            beyondEnd++;
            if (obs.RecordUnreadable(sample)) return true;
            StopFor("state-budget");
            return false;
        }

        walker.StartSample(offset, size);
        var available = size == 0 ? 0 : Math.Min(size, source.Length - offset);
        if (available < size)
        {
            partlyBeyondEnd++;
            walker.MarkIncomplete();
        }
        if (size > 0) ReadNals(offset, size, available);
        var result = walker.EndSample();
        foreach (var issue in walker.Issues)
            findings.Report(issue.Rule, SampleKey(sample), issue.Message, issue.Offset, issue.Severity, issue.FieldPath);
        return RecordSample(sample, entry, result) && !stopped;
    }

    private bool RecordSample(int sample, AvcEntryState entry, AvcSampleResult result)
    {
        var events = walker.ParamEvents;
        foreach (var item in events)
            if (!item.AfterPicture) AddPending(item);
        if (!Materialize()) return false;

        if (!obs.Record(sample, result, (ushort)curEpoch))
        {
            StopFor("state-budget");
            return false;
        }
        var epoch = epochs[curEpoch];
        if (epoch.FirstSample < 0) epoch.FirstSample = sample;

        foreach (var item in events)
        {
            if (item.AfterPicture) AddPending(item);
            if (item.Sps is { } sps && !entry.SizeChecked && (entry.Config is null || !HasUsableSps(entry.Config))) CheckEntrySize(entry, sps);
        }

        if (result.Examined) totals.Count(result);
        if (walker.SampleFeatures != AvcFeature.None) totals.AddFeatures(walker.SampleFeatures, sample);
        if (walker.SampleSei.MessageCount > 0) totals.AddSei(walker.SampleSei);
        CheckProfile(sample, result);
        return true;
    }

    private static bool HasUsableSps(AvcDecoderConfig config)
    {
        foreach (var item in config.SpsList)
            if (item.Sps is { IsUsable: true }) return true;
        return false;
    }

    private void AddPending(AvcParamEvent item)
    {
        if (item.Sps is { } sps)
        {
            pending.Add(new AvcStoredSet(sps.Raw ?? [], sps.Offset, sps));
            pendingSps ??= sps;
        }
        else if (item.Pps is { } pps)
        {
            pending.Add(new AvcStoredSet(pps.Raw ?? [], pps.Offset));
        }
    }

    private bool Materialize()
    {
        if (pending.Count == 0) return true;
        var next = epochs.Derive(curEpoch, pending, pendingSps);
        pending.Clear();
        pendingSps = null;
        if (epochs.StateRefused)
        {
            StopFor("state-budget");
            return false;
        }
        totals.EpochsTruncated = epochs.Overflowed;
        curEpoch = next;
        return true;
    }

    // Reading the NAL units of one sample

    private void ReadExact(long offset, Span<byte> destination)
    {
        if (destination.IsEmpty) return;
        var read = pages.Read(offset, destination);
        if (read < destination.Length)
            throw new SourceChangedException($"The file ended at offset {offset + read}, before the {source.Length} bytes it reported; it changed while it was analysed.");
    }

    private long WantedBytes(int type, long declared)
    {
        if (full) return Math.Min(declared, MaxFullNal);
        return type switch
        {
            AvcNal.Slice or AvcNal.IdrSlice => Math.Min(declared, LightSliceWindow),
            AvcNal.Sps or AvcNal.Pps or AvcNal.Sei or AvcNal.SubsetSps or AvcNal.SpsExtension => Math.Min(declared, LightSetWindow),
            _ => 1
        };
    }

    /// <summary>Makes the NAL buffer large enough for <paramref name="wanted"/> bytes if the state budget allows; returns how many fit.</summary>
    private int Fit(long wanted)
    {
        if (wanted > nalBuf.Length)
        {
            var target = (int)Math.Min(Math.Max(wanted, nalBuf.Length * 2L), MaxFullNal);
            var extra = target - nalBuf.Length;
            if (extra > 0 && budget.TryReserveState(extra))
            {
                reserved += extra;
                Array.Resize(ref nalBuf, target);
            }
        }
        return (int)Math.Min(wanted, nalBuf.Length);
    }

    private void ReadNals(long offset, long size, long available)
    {
        var lengthSize = walker.LengthSize;
        Span<byte> prefix = stackalloc byte[4];
        Span<byte> head = stackalloc byte[16];
        long position = 0;
        var steps = 0;
        while (position < size && !walker.StopSample)
        {
            if ((++steps & 1023) == 0 && budget.ShouldStop())
            {
                StopFor(budget.ExhaustedReason ?? "time-budget");
                walker.MarkIncomplete();
                return;
            }

            var remaining = size - position;
            if (remaining < lengthSize)
            {
                walker.NoteTail(offset + position, remaining);
                return;
            }
            if (position + lengthSize > available)
            {
                walker.MarkIncomplete();
                return;
            }

            ReadExact(offset + position, prefix[..lengthSize]);
            long declared = AvcNal.ReadLength(prefix, lengthSize);
            if (declared == 0)
            {
                walker.NoteZeroLength(offset + position);
                position += lengthSize;
                continue;
            }

            var body = remaining - lengthSize;
            var nalOffset = offset + position + lengthSize;
            var inFile = Math.Min(body, available - position - lengthSize);
            var first = (int)Math.Min(Math.Min(declared, inFile), 1024);
            if (first <= 0)
            {
                walker.MarkIncomplete();
                return;
            }
            ReadExact(nalOffset, nalBuf.AsSpan(0, first));

            if (position == 0)
            {
                prefix[..lengthSize].CopyTo(head);
                var extra = Math.Min(first, head.Length - lengthSize);
                nalBuf.AsSpan(0, extra).CopyTo(head[lengthSize..]);
                if (AvcAccessUnitWalker.LooksLikeAnnexB(head[..(lengthSize + extra)], lengthSize, size))
                {
                    walker.NoteAnnexB(offset);
                    return;
                }
            }

            var give = Fit(Math.Min(WantedBytes(AvcNal.TypeOf(nalBuf[0]), declared), inFile));
            if (give > first) ReadExact(nalOffset + first, nalBuf.AsSpan(first, give - first));
            give = Math.Max(give, 1);

            if (declared > body)
            {
                walker.NoteOverrun(offset + position, declared, body);
                walker.ProcessNal(nalBuf.AsSpan(0, give), declared, nalOffset);
                return;
            }
            walker.ProcessNal(nalBuf.AsSpan(0, give), declared, nalOffset);
            position += lengthSize + declared;
        }
    }

    // Result

    private TrackAnalysisOutcome Finish(IReadOnlyList<SampleWindow> windows, bool failed)
    {
        var count = index.Count;
        var examined = obs.Examined;
        IReadOnlyList<AnalysisFact> facts = [];
        BitstreamColorInfo? color = null;
        var fingerprint = AvcFingerprint.Empty;
        try
        {
            fingerprint = AvcFingerprint.Compute(Catalog, entries, totals);
            facts = AvcFactBuilder.Build(entries, Catalog, totals, obs, examined, fingerprint);
            color = BuildColor();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed = true;
        }
        var detail = CoverageText(windows, examined, count);
        var analysis = new AvcTrackAnalysis(track, entries, epochs, obs, totals, facts, color, fingerprint);

        CoverageEntry coverage;
        var cut = beyondEnd + partlyBeyondEnd;
        if (failed)
        {
            coverage = new CoverageEntry(Stage, track.Ordinal, Scope, CoverageState.Failed, "internal-error")
            {
                Detail = "the H.264 analysis of this track stopped on an internal error; its results are incomplete. " + detail
            };
        }
        else if (examined >= count && cut == 0 && unsupported == 0 && stopReason is null)
        {
            coverage = CoverageEntry.Complete(Stage, track.Ordinal, Scope);
        }
        else
        {
            var reason = stopReason
                ?? (planned < count ? "sampled"
                    : cut > 0 ? "samples-unreadable"
                    : unsupported > 0 ? "unsupported-entry"
                    : "sampled");
            coverage = new CoverageEntry(Stage, track.Ordinal, Scope, CoverageState.Partial, reason) { Detail = detail };
        }
        if (totals.Mmco5Samples > 0)
        {
            return new TrackAnalysisOutcome(analysis,
            [
                coverage,
                new CoverageEntry(Stage, track.Ordinal, "avc-picture-order", CoverageState.Partial, "mmco5-boundary")
                {
                    Detail = $"{totals.Mmco5Samples:N0} MMCO 5 reset picture(s) were excluded from POC/CTS order comparisons; their slice headers and reset POC were still inspected."
                }
            ]);
        }
        return new TrackAnalysisOutcome(analysis, [coverage]);
    }

    private string CoverageText(IReadOnlyList<SampleWindow> windows, int examined, int count)
    {
        var text = $"scanned {examined:N0} of {count:N0} samples";
        if (windows.Count > 1)
        {
            long head = 0, tail = 0, middle = 0;
            foreach (var window in windows)
            {
                var seen = 0;
                for (var s = window.First; s < window.End; s++)
                    if (obs.IsExamined(s)) seen++;
                if (window.First == 0) head += seen;
                else if (window.End == count) tail += seen;
                else middle += seen;
            }
            text += $" (first {head:N0}, last {tail:N0}, {middle:N0} sampled in the middle)";
        }
        if (beyondEnd + partlyBeyondEnd > 0) text += $"; {beyondEnd + partlyBeyondEnd:N0} sample(s) lie beyond the end of the file, wholly or in part";
        if (unsupported > 0) text += $"; {unsupported:N0} sample(s) belong to a sample entry that is not H.264, or to no declared sample entry";
        if (stopReason is "time-budget" or "read-budget") text += "; the analysis budget ran out";
        else if (stopReason == "state-budget") text += "; the memory budget for observations ran out";
        return text;
    }
}
