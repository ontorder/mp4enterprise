using System.Buffers.Binary;
using System.Numerics;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>What the fragment pass produced: the track results with their fragment samples appended, and the file-level fragment coverage (null for a movie that is not fragmented).</summary>
internal sealed record FragmentIndexResult(IReadOnlyList<TrackIndexResult> Tracks, CoverageEntry? Coverage);

/// <summary>
/// Resolves the samples of a self-contained fragmented file: every top-level moof is visited in file order, each traf is
/// attributed to its track through tfhd, its defaults are inherited (trun, then tfhd, then trex), its data is located
/// (base_data_offset, default-base-is-moof, the first-traf rule or the end of the previous traf's data, then each run's
/// data_offset or the end of the previous run) and its decode time continues from tfdt or from the end of the track's
/// previous samples. Each run becomes one entry of <see cref="TrackIndex"/> after the samples of the moov tables.
/// </summary>
/// <remarks>
/// Run entries are streamed, never loaded as a whole. Box syntax (cut or short boxes) is judged by the box field checks;
/// this pass reports how the fragments resolve, and says through coverage what it could not resolve. A file with moof
/// but no moov is a media segment whose initialization segment is elsewhere: nothing can be resolved and coverage says so.
/// Profile rules (CMAF) apply only when the file declares such a brand.
/// </remarks>
internal sealed class FragmentIndexer
{
    public const string Scope = "fragments";
    private const int PollMask = 4096 - 1;
    private const int MaxHeaderPayload = 64;
    private const int MaxBrandPayload = 16 * 1024;
    private const uint HugeDelta = 1u << 31;
    private static readonly string[] CmafBrands = ["cmfc", "cmf2"];

    private readonly MovieModel movie;
    private readonly BoxTree tree;
    private readonly IMediaSource source;
    private readonly AnalysisBudget budget;
    private readonly FindingSink findings;
    private readonly IndexLimits limits;
    private readonly SampleQuota quota;
    private readonly PageReader pages;
    private readonly Dictionary<uint, TrackState> byId = [];
    private readonly List<TrackState> states = [];
    private bool cmaf;
    private string? fileReason;
    private string? fileDetail;
    private bool budgetCut;
    private long fragmentCount;
    private long runCount;
    private long sampleCount;
    private long unattributedSamples;
    private long work;
    private MehdInfo? mehd;
    private int mehdBox = -1;

    private FragmentIndexer(MovieModel movie, BoxTree tree, IMediaSource source, AnalysisBudget budget, FindingSink findings,
        IndexLimits limits, SampleQuota quota)
    {
        this.movie = movie;
        this.tree = tree;
        this.source = source;
        this.budget = budget;
        this.findings = findings;
        this.limits = limits;
        this.quota = quota;
        pages = new PageReader(source, 4096, budget);
    }

    public static FragmentIndexResult Run(MovieModel movie, BoxTree tree, IMediaSource source, AnalysisBudget budget, FindingSink findings,
        IndexLimits limits, SampleQuota quota, IReadOnlyList<TrackIndexResult> tracks)
    {
        if (!movie.IsFragmented) return new FragmentIndexResult(tracks, null);
        return new FragmentIndexer(movie, tree, source, budget, findings, limits, quota).Resolve(tracks);
    }

    private FragmentIndexResult Resolve(IReadOnlyList<TrackIndexResult> tracks)
    {
        if (movie.MoofCount == 0)
            return new FragmentIndexResult(tracks, new CoverageEntry(SampleIndexBuilder.Stage, 0, Scope, CoverageState.Skipped, "no-fragments", false)
            {
                Detail = "The movie declares fragments (mvex) but this file holds none: it is an initialization segment, or a fragmented recording that stopped before its first fragment. Media segments stored as separate files are not part of this inspection."
            });
        if (movie.MoovBoxIndex < 0)
            return new FragmentIndexResult(tracks, new CoverageEntry(SampleIndexBuilder.Stage, 0, Scope, CoverageState.Skipped, "missing-init")
            {
                Detail = $"The file holds {Fmt.Dec(movie.MoofCount)} movie fragment(s) but no movie box: it is a media segment. Its samples can only be resolved with the initialization segment (track ids, defaults, timescales and codec setup), which is not part of this file, so none was indexed."
            });

        var trex = ReadTrex();
        ReadMehd();
        cmaf = DeclaresCmaf();
        foreach (var result in tracks)
        {
            var state = new TrackState(result, trex.GetValueOrDefault(result.Track.TrackId));
            states.Add(state);
            byId.TryAdd(result.Track.TrackId, state);
        }
        // The budget may have run out while the movie-level boxes were read, before any track state existed to be told.
        if (budgetCut) Cut();

        uint? previousSequence = null;
        foreach (var moof in tree.TopLevel())
        {
            if (budgetCut) break;
            if (tree[moof].TypeCode != Fcc.Moof) continue;
            if (budget.ShouldStop())
            {
                Cut();
                break;
            }
            fragmentCount++;
            previousSequence = CheckSequence(moof, previousSequence);
            ReadFragment(moof);
            if (budgetCut) break;
            if (tree[moof].IsCut)
                Incomplete("fragment-cut", "The last movie fragment is cut by the end of the file; only what lies inside the file was read.");
        }

        // The last reads can take the job past its budget after the last poll: that is still a budget that ran out during this stage.
        // Nothing below reads the file (mehd was read before the fragments), so this is the stage's last word on its budget.
        if (!budgetCut && budget.ShouldStop()) Cut();

        var results = new List<TrackIndexResult>(states.Count);
        foreach (var state in states) results.Add(Finish(state));
        CheckMehd(results);
        return new FragmentIndexResult(results, FileCoverage());
    }

    // ---- movie-level inputs ----

    private Dictionary<uint, TrexInfo> ReadTrex()
    {
        var map = new Dictionary<uint, TrexInfo>();
        var mvex = tree.FindChild(movie.MoovBoxIndex, "mvex");
        if (mvex < 0) return map;
        foreach (var index in tree.FindChildren(mvex, "trex"))
        {
            if (Exhausted()) break;
            var node = tree[index];
            if (node.IsCut) continue;
            var info = TrexBox.Parse(ReadSmall(node), Quiet(node));
            if (info is not null) map.TryAdd(info.TrackId, info);
        }
        return map;
    }

    /// <summary>Read up front, so that judging it after the fragments needs no further read.</summary>
    private void ReadMehd()
    {
        var mvex = tree.FindChild(movie.MoovBoxIndex, "mvex");
        var index = mvex < 0 ? -1 : tree.FindChild(mvex, "mehd");
        if (index < 0 || tree[index].IsCut || Exhausted()) return;
        var node = tree[index];
        mehd = MehdBox.Parse(ReadSmall(node), Quiet(node));
        mehdBox = index;
    }

    private bool DeclaresCmaf()
    {
        if (movie.Ftyp is { } ftyp && CmafBrands.Any(ftyp.Declares)) return true;
        foreach (var index in tree.TopLevel())
        {
            var node = tree[index];
            if (node.TypeCode != Fcc.Styp || node.IsCut) continue;
            if (Exhausted()) return false;
            var payload = new byte[(int)Math.Min(node.PayloadSize, MaxBrandPayload)];
            if (payload.Length > 0) pages.ReadExact(node.PayloadOffset, payload);
            for (var at = 0; at + 4 <= payload.Length; at += 4)
            {
                if (at == 4) continue; // minor_version
                var brand = Fmt.FourCc(BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(at)));
                if (Array.IndexOf(CmafBrands, brand) >= 0) return true;
            }
        }
        return false;
    }

    private uint? CheckSequence(int moof, uint? previous)
    {
        var mfhd = tree.FindChild(moof, "mfhd");
        if (mfhd < 0) return previous;
        var node = tree[mfhd];
        if (node.IsCut || node.PayloadSize < 8) return previous;
        var payload = ReadSmall(node);
        var sequence = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(4));
        if (previous is { } before && sequence <= before)
            findings.Report(FragmentRules.SequenceOrder, node.Key,
                $"Movie fragment {Fmt.Dec(fragmentCount)} has sequence number {Fmt.Dec(sequence)}, which is not larger than the {Fmt.Dec(before)} of the fragment before it.",
                node.PayloadOffset + 4, fieldPath: "mfhd.sequence_number",
                evidence: [new("sequence-number", Fmt.Dec(sequence)), new("previous", Fmt.Dec(before))]);
        return sequence;
    }

    // ---- one moof ----

    private void ReadFragment(int moof)
    {
        var moofStart = tree[moof].Offset;
        long? previousEnd = null;
        var position = 0;
        foreach (var traf in tree.FindChildren(moof, "traf"))
        {
            if (budget.ShouldStop())
            {
                Cut();
                return;
            }
            position++;
            previousEnd = ReadTraf(traf, moofStart, position == 1, previousEnd);
            if (budgetCut) return;
        }
    }

    /// <summary>Indexes one track fragment. Returns where its data ends, or null when that cannot be told (the base of a following traf that relies on it is then unknown).</summary>
    private long? ReadTraf(int traf, long moofStart, bool firstInMoof, long? previousEnd)
    {
        var trafNode = tree[traf];
        var tfhdIndex = tree.FindChild(traf, "tfhd");
        if (tfhdIndex < 0)
        {
            if (!trafNode.IsCut)
                findings.Report(FragmentRules.TfhdMissing, trafNode.Key,
                    $"Track fragment {Fmt.Dec(SiblingNumber(traf))} of movie fragment {Fmt.Dec(fragmentCount)} has no tfhd box, so its runs belong to no known track.",
                    trafNode.Offset);
            Unattributed(traf);
            return null;
        }
        var tfhdNode = tree[tfhdIndex];
        var tfhd = tfhdNode.IsCut ? null : TfhdBox.Parse(ReadSmall(tfhdNode), Quiet(tfhdNode));
        if (tfhd is null)
        {
            Incomplete("fragment-cut", "A track fragment header (tfhd) is cut or too short, so the samples of its fragment could not be attributed.");
            Unattributed(traf);
            return null;
        }
        if (!byId.TryGetValue(tfhd.TrackId, out var state))
        {
            findings.Report(FragmentRules.UnknownTrack, tfhdNode.Key,
                $"A track fragment of movie fragment {Fmt.Dec(fragmentCount)} names track id {Fmt.Dec(tfhd.TrackId)}, but the movie has no track with that id.",
                tfhdNode.PayloadOffset + 4, fieldPath: "tfhd.track_ID", evidence: [new("track-id", Fmt.Dec(tfhd.TrackId))]);
            Unattributed(traf);
            return null;
        }
        state.Fragments++;

        // Where the data of this track fragment is counted from.
        long? baseOffset;
        if (tfhd.BaseDataOffset is { } explicitBase)
        {
            baseOffset = explicitBase > long.MaxValue ? null : (long)explicitBase;
            if (cmaf)
                findings.Report(FragmentRules.CmafBaseOffset, tfhdNode.Key,
                    $"A track fragment of the {state.Track.Name} gives an explicit base_data_offset ({Fmt.Dec(explicitBase)}) instead of addressing its data from the start of its moof.",
                    tfhdNode.PayloadOffset + 8, fieldPath: "tfhd.base_data_offset");
        }
        else
        {
            if (cmaf && !tfhd.DefaultBaseIsMoof)
                findings.Report(FragmentRules.CmafBaseOffset, tfhdNode.Key,
                    $"A track fragment of the {state.Track.Name} does not set default-base-is-moof.", tfhdNode.PayloadOffset + 1, fieldPath: "tfhd.flags");
            baseOffset = tfhd.DefaultBaseIsMoof || firstInMoof ? moofStart : previousEnd;
        }
        var trex = state.Trex;
        var declaredDescription = tfhd.SampleDescriptionIndex ?? trex?.DefaultSampleDescriptionIndex;
        var defaults = new RunDefaults(
            declaredDescription ?? 0,
            declaredDescription is null,
            tfhd.DefaultSampleDuration ?? trex?.DefaultSampleDuration,
            tfhd.DefaultSampleSize ?? trex?.DefaultSampleSize,
            tfhd.DefaultSampleFlags ?? trex?.DefaultSampleFlags);
        var entries = state.Track.Entries.Count;
        if (declaredDescription is null)
            findings.Report(FragmentRules.MissingDefault, tfhdNode.Key,
                $"A track fragment of the {state.Track.Name} has no sample description index: tfhd gives none and the movie has no trex default. No sample entry is known to apply, so the bytes of its samples are not examined.",
                tfhdNode.PayloadOffset, Severity.Warning);
        else if (defaults.Description == 0 || (entries > 0 && defaults.Description > entries))
            findings.Report(FragmentRules.DescriptionIndex, tfhdNode.Key,
                $"A track fragment of the {state.Track.Name} uses sample description {Fmt.Dec(defaults.Description)}{(tfhd.SampleDescriptionIndex is null ? " (the trex default)" : "")}, but stsd holds {Fmt.Dec(entries)}.",
                tfhdNode.PayloadOffset, evidence: [new("description-index", Fmt.Dec(defaults.Description)), new("entries", Fmt.Dec(entries))]);

        ReadTfdt(traf, state);

        if (baseOffset is null)
        {
            var unplaced = DeclaredSamples(traf);
            findings.Report(FragmentRules.DataOffsetInvalid, tfhdNode.Key,
                tfhd.BaseDataOffset is { } tooLarge
                    ? $"A track fragment of the {state.Track.Name} gives a base_data_offset of {Fmt.Dec(tooLarge)}, which is not a position in any file; its {Fmt.Dec(unplaced)} samples were not indexed."
                    : $"A track fragment of the {state.Track.Name} counts its data from the end of the previous track fragment, whose data could not be located; its {Fmt.Dec(unplaced)} samples were not indexed.",
                tfhdNode.PayloadOffset, evidence: [new("samples", Fmt.Dec(unplaced))]);
            state.Incomplete("samples-unplaced", "Some fragment samples could not be located in the file.");
        }

        var before = state.Index.DeclaredCount;
        var end = ReadRuns(traf, state, baseOffset, defaults);
        var listed = state.Index.DeclaredCount - before;
        if (tfhd.DurationIsEmpty && listed > 0)
            findings.Report(FragmentRules.EmptyWithSamples, tfhdNode.Key,
                $"A track fragment of the {state.Track.Name} is flagged duration-is-empty but its runs list {Fmt.Dec(listed)} samples.",
                tfhdNode.PayloadOffset + 1, fieldPath: "tfhd.flags");
        return end;
    }

    private void ReadTfdt(int traf, TrackState state)
    {
        var index = tree.FindChild(traf, "tfdt");
        if (index < 0)
        {
            if (cmaf)
                findings.Report(FragmentRules.CmafTfdtMissing, tree[traf].Key,
                    $"A track fragment of the {state.Track.Name} in movie fragment {Fmt.Dec(fragmentCount)} has no tfdt box.", tree[traf].Offset);
            return;
        }
        var node = tree[index];
        var tfdt = node.IsCut ? null : TfdtBox.Parse(ReadSmall(node), Quiet(node));
        if (tfdt is null)
        {
            // The box field checks report the damage; its samples have no decode time this pass can stand behind.
            state.LoseClock("decode-time-unknown", "A tfdt box is cut or unreadable, so the samples of its track fragment have no known decode time and were not indexed.");
            return;
        }
        if (tfdt.BaseMediaDecodeTime > long.MaxValue)
        {
            state.LoseClock("decode-time-unsupported",
                $"A tfdt box gives a decode time of {Fmt.Dec(tfdt.BaseMediaDecodeTime)} ticks, beyond the range this inspection handles (2^63 - 1); the samples that depend on it were not indexed.");
            return;
        }
        var time = (long)tfdt.BaseMediaDecodeTime;
        if (state.HasTimeline && state.ClockKnown && time != state.Clock)
        {
            var back = time < state.Clock;
            var scale = state.Track.TimeScale;
            var difference = back ? state.Clock - time : time - state.Clock;
            findings.Report(FragmentRules.DecodeTimeJump, node.Key,
                back
                    ? $"The {state.Track.Name} continues at decode time {Fmt.Clock(time, scale)} in movie fragment {Fmt.Dec(fragmentCount)}, {Fmt.Seconds(difference, scale)} before its previous samples end ({Fmt.Clock(state.Clock, scale)}): decode times go backwards."
                    : $"The {state.Track.Name} continues at decode time {Fmt.Clock(time, scale)} in movie fragment {Fmt.Dec(fragmentCount)}, {Fmt.Seconds(difference, scale)} after its previous samples end ({Fmt.Clock(state.Clock, scale)}), leaving a gap.",
                node.PayloadOffset + 4, back ? Severity.Warning : Severity.Info, "tfdt.baseMediaDecodeTime",
                [new("tfdt", Fmt.Dec(time)), new("expected", Fmt.Dec(state.Clock)), new("difference-ticks", (back ? "-" : "") + Fmt.Dec(difference))]);
        }
        state.Clock = time;
        state.ClockKnown = true;
        state.HasTimeline = true;
    }

    /// <summary>What a traf's samples inherit. <see cref="Description"/> is 0 when <see cref="DescriptionUndeclared"/>: no entry is guessed.</summary>
    private readonly record struct RunDefaults(uint Description, bool DescriptionUndeclared, uint? Duration, uint? Size, uint? Flags);

    /// <summary>Indexes the runs of a traf. Returns the end of its data, or null when a run could not be followed to its end.</summary>
    private long? ReadRuns(int traf, TrackState state, long? baseOffset, RunDefaults defaults)
    {
        long? runEnd = baseOffset;
        var first = true;
        var description = (ushort)Math.Min(defaults.Description, ushort.MaxValue);
        foreach (var trunIndex in tree.FindChildren(traf, "trun"))
        {
            // Polled per run as well as per sample: a file of many short runs must stop (or cancel) as promptly as one long run.
            if (budget.ShouldStop())
            {
                Cut();
                return null;
            }
            var node = tree[trunIndex];
            var head = ReadSmall(node);
            if (head.Length < 8)
            {
                Incomplete("fragment-cut", "A track run (trun) is cut before its sample count, so its samples are unknown.");
                state.Incomplete("run-cut", "A track run is cut before its sample count, so its samples are unknown.");
                state.LoseClock("run-cut", "A track run is cut before its sample count, so its samples are unknown.");
                return null;
            }
            var version = head[0];
            var flags = BinaryPrimitives.ReadUInt32BigEndian(head) & 0xFFFFFF;
            var count = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            state.Index.AddDeclared(count);
            var hasDuration = (flags & TrunBox.SampleDurationPresent) != 0;
            var hasSize = (flags & TrunBox.SampleSizePresent) != 0;
            var hasFlags = (flags & TrunBox.SampleFlagsPresent) != 0;
            var headerBytes = 8;
            int? dataOffset = null;
            uint? firstFlags = null;
            var headerCut = false;
            if ((flags & TrunBox.DataOffsetPresent) != 0)
            {
                if (head.Length < headerBytes + 4) headerCut = true;
                else dataOffset = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(headerBytes));
                headerBytes += 4;
            }
            if (!headerCut && (flags & TrunBox.FirstSampleFlagsPresent) != 0)
            {
                if (head.Length < headerBytes + 4) headerCut = true;
                else firstFlags = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(headerBytes));
                headerBytes += 4;
            }
            if (headerCut)
            {
                Incomplete("fragment-cut", "A track run (trun) is cut inside its header.");
                state.Unplaced += count;
                state.Incomplete("run-cut", $"A track run is cut inside its header; its {Fmt.Dec(count)} samples could not be indexed.");
                state.Advance(count, hasDuration, defaults.Duration);
                return null;
            }

            long? start = baseOffset is null ? null : dataOffset is { } relative ? Add(baseOffset.Value, relative) : first ? baseOffset : runEnd;
            first = false;
            var placeable = true;
            if (baseOffset is null) placeable = false; // reported once for the whole traf
            else if (start is null)
            {
                placeable = false;
                state.Incomplete("samples-unplaced", "Some fragment samples could not be located in the file.");
                findings.Report(FragmentRules.DataOffsetInvalid, node.Key,
                    dataOffset is { } bad
                        ? $"A track run of the {state.Track.Name} has data_offset {Fmt.Dec(bad)} from base {Fmt.Dec(baseOffset.Value)}, which is before the start of the file; its {Fmt.Dec(count)} samples were not indexed."
                        : $"A track run of the {state.Track.Name} continues after the previous run, whose end could not be determined; its {Fmt.Dec(count)} samples were not indexed.",
                    node.PayloadOffset + 8, fieldPath: dataOffset is null ? null : "trun.data_offset", evidence: [new("samples", Fmt.Dec(count))]);
            }
            else if (!hasSize && defaults.Size is null)
            {
                placeable = false;
                state.Incomplete("samples-unplaced", "Some fragment samples have no size, so they could not be located.");
                findings.Report(FragmentRules.MissingDefault, node.Key,
                    $"A track run of the {state.Track.Name} has no sample sizes and neither tfhd nor trex supplies a default size; its {Fmt.Dec(count)} samples cannot be located.",
                    node.PayloadOffset, Severity.Error, evidence: [new("samples", Fmt.Dec(count))]);
            }
            var timed = hasDuration || defaults.Duration is not null;
            if (!timed && count > 0)
            {
                state.Incomplete("durations-unknown", "Some fragment samples have no duration in trun, tfhd or trex, so they could not be timed and were not indexed.");
                findings.Report(FragmentRules.MissingDefault, node.Key,
                    $"A track run of the {state.Track.Name} has no sample durations and neither tfhd nor trex supplies a default; its {Fmt.Dec(count)} samples cannot be timed and were not indexed, and the decode time after them is unknown until the next tfdt.",
                    node.PayloadOffset, Severity.Error, evidence: [new("samples", Fmt.Dec(count))]);
            }
            if (firstFlags is not null && hasFlags)
                findings.Report(FragmentRules.FlagsConflict, node.Key,
                    $"A track run of the {state.Track.Name} has both first_sample_flags and per-sample flags.", node.PayloadOffset + 1, fieldPath: "trun.flags");

            var assumed = defaults.DescriptionUndeclared ? RunAssumptions.Description : RunAssumptions.None;
            if (!hasFlags && defaults.Flags is null)
            {
                assumed |= RunAssumptions.Flags;
                if (firstFlags is not null) assumed |= RunAssumptions.FirstFlagsDeclared;
                if (firstFlags is null || count > 1)
                {
                    state.FlagsKnown = false;
                    findings.Report(FragmentRules.MissingDefault, node.Key,
                        $"A track run of the {state.Track.Name} has no sample flags and neither tfhd nor trex supplies a default; the sync state of {(firstFlags is null ? Fmt.Dec(count) : Fmt.Dec(count - 1L))} samples is unknown.",
                        node.PayloadOffset, Severity.Warning, evidence: [new("samples", Fmt.Dec(count))]);
                }
            }

            var perSample = 4 * BitOperations.PopCount(flags & (TrunBox.SampleDurationPresent | TrunBox.SampleSizePresent | TrunBox.SampleFlagsPresent | TrunBox.SampleCompositionOffsetPresent));
            var room = node.PayloadSize - headerBytes;
            var available = perSample == 0 ? count : (uint)Math.Min(count, Math.Max(0, room) / perSample);

            var run = new RunShape(trunIndex, node, version, flags, available, headerBytes, perSample, firstFlags, description, assumed);
            var end = PlaceRun(state, run, placeable ? start : null, timed, defaults);
            if (budgetCut) return null;
            if (available < count)
            {
                state.Unplaced += count - available;
                state.Incomplete("run-cut", "A track run lists more samples than its box holds; only the listed entries were indexed.");
                state.Advance(count - available, hasDuration, defaults.Duration);
            }
            runEnd = available < count ? null : end;
        }
        return runEnd;
    }

    /// <summary>What <see cref="PlaceRun"/> needs to know of one trun.</summary>
    private readonly record struct RunShape(int Box, BoxNode Node, byte Version, uint Flags, uint Available, int HeaderBytes, int PerSample,
        uint? FirstFlags, ushort Description, RunAssumptions Assumed);

    /// <summary>
    /// Streams the entries of one run into the index and moves the track's decode clock past all of them, indexed or not. A run
    /// that cannot be placed (<paramref name="start"/> null), samples past the sample caps and samples without a known decode
    /// time are not indexed but still advance time; entries that carry neither size nor duration are skipped arithmetically
    /// rather than read. Returns the end of the run's data, or null when it cannot be told.
    /// </summary>
    private long? PlaceRun(TrackState state, in RunShape run, long? start, bool timed, RunDefaults defaults)
    {
        var index = state.Index;
        var flags = run.Flags;
        var available = run.Available;
        var hasDuration = (flags & TrunBox.SampleDurationPresent) != 0;
        var hasSize = (flags & TrunBox.SampleSizePresent) != 0;
        var hasFlags = (flags & TrunBox.SampleFlagsPresent) != 0;
        var hasComposition = (flags & TrunBox.SampleCompositionOffsetPresent) != 0;

        long granted = 0;
        var lostBefore = !state.ClockKnown;
        // The run's entry is secured before its samples: it carries what the file does not declare about them, so a sample is
        // never indexed without it.
        var indexable = start is not null && timed && state.ClockKnown && !state.Stopped && available > 0;
        // A track run takes one of the chunk entries the per-track limit allows, like a chunk of the moov tables.
        if (indexable && index.ChunkCount >= limits.MaxChunksPerTrack)
        {
            state.Stop("chunk-cap", $"Only the first {Fmt.Dec(limits.MaxChunksPerTrack)} chunks and track runs of the track were indexed.");
            indexable = false;
        }
        if (indexable && !index.TryReserveChunk())
            state.Stop("state-budget", "There was not enough analysis memory to index every fragment run.");
        if (start is not null && timed && state.ClockKnown && !state.Stopped)
        {
            var room = Math.Max(0L, limits.MaxSamplesPerTrack - (long)index.Count);
            granted = quota.Take(Math.Min(available, room));
            if (granted < available)
                state.Incomplete("sample-cap", room < available
                    ? $"Only the first {Fmt.Dec(limits.MaxSamplesPerTrack)} samples of the track were indexed."
                    : "The per-file sample limit was used up before every fragment sample was indexed.");
        }

        var payloadStart = run.Node.PayloadOffset + run.HeaderBytes;
        SequentialReader? reader = run.PerSample == 0 ? null
            : new SequentialReader(source, payloadStart, payloadStart + (long)available * run.PerSample, budget,
                (int)Math.Min((long)available * run.PerSample, 64 * 1024));

        var firstSample = index.Count;
        var position = start ?? 0;
        long appended = 0, walked = 0;
        var broken = false;
        // Indexed samples: every field is read.
        for (; walked < granted && !state.Stopped && state.ClockKnown; walked++)
        {
            if ((++work & PollMask) == 0 && budget.ShouldStop())
            {
                Cut();
                break;
            }
            uint duration = defaults.Duration ?? 0, size = defaults.Size ?? 0, sampleFlags = defaults.Flags ?? 0, raw = 0;
            if (walked == 0 && run.FirstFlags is { } initial) sampleFlags = initial;
            if (reader is not null
                && ((hasDuration && !reader.TryReadU32(out duration)) || (hasSize && !reader.TryReadU32(out size))
                    || (hasFlags && !reader.TryReadU32(out sampleFlags)) || (hasComposition && !reader.TryReadU32(out raw))))
            {
                broken = true;
                break;
            }
            var composition = unchecked((int)raw);
            var dts = state.Clock;
            if (duration > long.MaxValue - dts || Math.Max(composition, 0) > long.MaxValue - dts - duration)
            {
                // The sample's own end (decode or composition) passes the supported range: neither it nor what follows is indexed.
                state.LoseClock("decode-time-unsupported", "Decode time passes 2^63 - 1 ticks, beyond the range this inspection handles; the samples from that point on were not indexed.");
                position = size > long.MaxValue - position ? long.MaxValue : position + size;
                walked++;
                break;
            }
            // Without sample flags the sync state is unknown: it is stored as not sync and marked on the run, never assumed.
            var declared = hasFlags || defaults.Flags is not null || (walked == 0 && run.FirstFlags is not null);
            var sync = declared && (sampleFlags & SampleFlagsText.NonSync) == 0;
            if (!index.TryAppend(position, size, dts, composition, duration, sync, index.ChunkCount, run.Description))
            {
                state.Stop("state-budget", "There was not enough analysis memory to index every fragment sample.");
                Step(state, ref position, size, duration);
                walked++;
                break;
            }
            appended++;
            state.Note(size, dts, composition, duration, hasComposition, run.Version, raw, run.Box);
            Step(state, ref position, size, duration);
        }
        quota.Return(granted - appended);

        // The rest is only walked for its time and length.
        var rest = available - walked;
        if (!budgetCut && !broken && rest > 0)
        {
            if (!hasDuration && !hasSize)
            {
                position = Saturate(position, (UInt128)rest * (defaults.Size ?? 0));
                state.Advance(rest, false, defaults.Duration);
            }
            else
            {
                var walker = reader!;
                var skip = run.PerSample - 4 * ((hasDuration ? 1 : 0) + (hasSize ? 1 : 0));
                for (var i = 0L; i < rest; i++)
                {
                    if ((++work & PollMask) == 0 && budget.ShouldStop())
                    {
                        Cut();
                        break;
                    }
                    uint duration = defaults.Duration ?? 0, size = defaults.Size ?? 0;
                    if ((hasDuration && !walker.TryReadU32(out duration)) || (hasSize && !walker.TryReadU32(out size)) || (skip > 0 && !walker.TrySkip(skip)))
                    {
                        broken = true;
                        break;
                    }
                    Step(state, ref position, size, duration);
                }
            }
        }
        var notIndexed = available - appended;
        if (!budgetCut && notIndexed > 0)
        {
            // Left out for a reason of their own (no place, no duration, no decode time), or only because of a cap.
            if (start is null || !timed || lostBefore || !state.ClockKnown) state.Unplaced += notIndexed;
            else state.Skipped += notIndexed;
            if (start is not null && timed && (lostBefore || !state.ClockKnown))
                state.Incomplete(state.ClockReason ?? "decode-time-unknown", state.ClockDetail ?? "Some fragment samples have no known decode time and were not indexed.");
        }
        if (!timed && available > 0)
            state.LoseClock("durations-unknown", "Some fragment samples have no duration in trun, tfhd or trex, so the decode times after them are not known and the samples that depend on them were not indexed.");
        if (broken)
        {
            state.Incomplete("run-cut", "A track run could not be read to its end.");
            state.LoseClock("run-cut", "A track run could not be read to its end, so the decode times after it are not known.");
        }

        if (appended > 0)
        {
            if (!index.AddChunk(start!.Value, firstSample, (int)appended, run.Description, run.Box, run.Assumed))
                state.Stop("state-budget", "There was not enough analysis memory to index every fragment run.");
            state.Runs++;
            runCount++;
            sampleCount += appended;
        }
        return start is null || broken || budgetCut ? null : position;
    }

    private static void Step(TrackState state, ref long position, uint size, uint duration)
    {
        position = size > long.MaxValue - position ? long.MaxValue : position + size;
        state.Advance(1, false, duration);
    }

    private static long Saturate(long value, UInt128 add) => add > (UInt128)(long.MaxValue - value) ? long.MaxValue : value + (long)add;

    // ---- results ----

    private TrackIndexResult Finish(TrackState state)
    {
        var classic = state.Classic;
        var stats = classic.Stats;
        var timedMedia = state.Track.IsVideo || state.Track.IsAudio;
        ReportRunFacts(state, timedMedia);

        var merged = stats with
        {
            PlacedSamples = state.Index.Count,
            PlacedBytes = stats.PlacedBytes + state.Bytes,
            ZeroSizeSamples = stats.ZeroSizeSamples + state.ZeroSize,
            MinCts = state.Samples == 0 ? stats.MinCts : stats.PlacedSamples == 0 ? state.MinCts : Math.Min(stats.MinCts, state.MinCts),
            MaxCtsEnd = state.Samples == 0 ? stats.MaxCtsEnd : stats.PlacedSamples == 0 ? state.MaxCtsEnd : Math.Max(stats.MaxCtsEnd, state.MaxCtsEnd),
            DtsEnd = state.Samples == 0 ? stats.DtsEnd : state.DtsEnd,
            Fragments = state.Fragments,
            FragmentRuns = state.Runs,
            FragmentSamples = state.Samples,
            FragmentDuration = state.Duration,
            FragmentZeroDurationSamples = state.ZeroDuration,
            FragmentHasComposition = state.AnyComposition,
            FragmentCompositionMin = state.CompositionMin,
            FragmentCompositionMax = state.CompositionMax,
            FragmentImplicitZero = state.ImplicitZero,
            FragmentFlagsKnown = state.Samples > 0 && state.FlagsKnown
        };
        return classic with { Stats = merged, Coverage = Coverage(state) };
    }

    private CoverageEntry Coverage(TrackState state)
    {
        var classic = state.Classic.Coverage;
        var ordinal = state.Track.Ordinal;
        var counts = $"Indexed {Fmt.Dec(state.Index.Count)} samples ({Fmt.Dec(state.Classic.Stats.PlacedSamples)} from the moov tables, {Fmt.Dec(state.Samples)} from {Fmt.Dec(state.Runs)} track runs in {Fmt.Dec(state.Fragments)} track fragments).";
        if (classic.State != CoverageState.Complete)
            return classic with { Detail = $"{classic.Detail} {counts}".Trim() };
        var reason = state.StopReason ?? (budgetCut ? budget.ExhaustedReason ?? "time-budget" : null);
        if (reason is null) return CoverageEntry.Complete(SampleIndexBuilder.Stage, ordinal, SampleIndexBuilder.Scope);
        var detail = state.StopDetail ?? "The analysis budget ran out while the fragments were being indexed.";
        if (state.Unplaced > 0) detail += $" {Fmt.Dec(state.Unplaced)} fragment samples were not indexed.";
        return new CoverageEntry(SampleIndexBuilder.Stage, ordinal, SampleIndexBuilder.Scope, CoverageState.Partial, reason) { Detail = $"{detail} {counts}" };
    }

    private CoverageEntry FileCoverage()
    {
        var summary = $"{Fmt.Dec(fragmentCount)} movie fragment(s), {Fmt.Dec(runCount)} track run(s) and {Fmt.Dec(sampleCount)} sample(s) were indexed{(cmaf ? "; CMAF fragment rules applied" : "")}.";
        if (budgetCut)
            return new CoverageEntry(SampleIndexBuilder.Stage, 0, Scope, CoverageState.Partial, budget.ExhaustedReason ?? "time-budget")
            { Detail = $"The analysis budget ran out while the fragments were being indexed. {summary}" };
        foreach (var state in states)
            if (state.StopReason is { } reason)
                Incomplete(reason, $"The {state.Track.Name}: {state.StopDetail}");
        if (unattributedSamples > 0)
            Incomplete("samples-unattributed", $"{Fmt.Dec(unattributedSamples)} fragment samples belong to no known track and were not indexed.");
        if (fileReason is not null)
            return new CoverageEntry(SampleIndexBuilder.Stage, 0, Scope, CoverageState.Partial, fileReason) { Detail = $"{fileDetail} {summary}" };
        return new CoverageEntry(SampleIndexBuilder.Stage, 0, Scope, CoverageState.Complete, "complete", false) { Detail = summary };
    }

    /// <summary>Table-level time facts of the runs, worded like their stts/ctts counterparts.</summary>
    private void ReportRunFacts(TrackState state, bool timedMedia)
    {
        var track = state.Track;
        var scale = track.TimeScale;
        if (timedMedia && state.MaxDelta >= HugeDelta && state.MaxDeltaBox >= 0)
            findings.Report(TimeRules.HugeDelta, EntityKey.Box(state.MaxDeltaBox),
                $"A fragment sample of the {track.Name} lasts {Fmt.Dec(state.MaxDelta)} ticks ({Fmt.Seconds(state.MaxDelta, scale)}); a value that large is a corrupt trun entry, not a frame duration.",
                evidence: [new("max-delta", Fmt.Dec(state.MaxDelta)), new("time-scale", Fmt.Dec(scale))]);
        if (state.Wrapped > 0 && state.WrappedBox >= 0)
            findings.Report(TimeRules.CttsV0Signed, EntityKey.Box(state.WrappedBox),
                $"{Fmt.Dec(state.Wrapped)} fragment samples of the {track.Name} come from version 0 track runs with a composition offset of 2^31 or more; they were read as negative numbers (the smallest is {Fmt.Dec(state.CompositionMin)} ticks, {Fmt.Seconds(state.CompositionMin, scale)}).",
                evidence: [new("wrapped-samples", Fmt.Dec(state.Wrapped)), new("smallest-offset", Fmt.Dec(state.CompositionMin))]);
        if (state.Negative > 0 && state.NegativeBox >= 0)
            findings.Report(TimeRules.NegativeCompositionOffset, EntityKey.Box(state.NegativeBox),
                $"{Fmt.Dec(state.Negative)} fragment samples of the {track.Name} have a negative composition offset (version 1 track runs), down to {Fmt.Dec(state.CompositionMin)} ticks ({Fmt.Seconds(state.CompositionMin, scale)}).",
                evidence: [new("negative-samples", Fmt.Dec(state.Negative)), new("smallest-offset", Fmt.Dec(state.CompositionMin))]);
    }

    /// <summary>mehd against the longest track, once every sample of every track was indexed.</summary>
    private void CheckMehd(IReadOnlyList<TrackIndexResult> results)
    {
        if (budgetCut || fileReason is not null || movie.TimeScale == 0) return;
        if (mehd is null || mehdBox < 0 || mehd.FragmentDuration == 0) return;
        var node = tree[mehdBox];

        // mehd is the duration of the longest track. Writers count it either as the sum of the sample durations or as the end of
        // the track's timeline (which includes a non-zero first tfdt or gaps between fragments), so a value that matches either is accepted.
        UInt128 longestSum = 0, longestEnd = 0, tolerance = (UInt128)Math.Max(1u, movie.TimeScale / 10);
        foreach (var result in results)
        {
            if (result.Coverage.State != CoverageState.Complete) return;
            var scale = result.Track.TimeScale;
            var samples = result.Stats.TimedSamples;
            if (scale == 0 || samples == 0) continue;
            var total = result.Stats.TotalDuration;
            longestSum = UInt128.Max(longestSum, total * movie.TimeScale / scale);
            if (result.Stats.DtsEnd > 0) longestEnd = UInt128.Max(longestEnd, (UInt128)result.Stats.DtsEnd * movie.TimeScale / scale);
            tolerance = UInt128.Max(tolerance, (total / samples) * movie.TimeScale / scale + 1);
        }
        if (longestSum == 0 && longestEnd == 0) return;
        var declared = (UInt128)mehd.FragmentDuration;
        static UInt128 Distance(UInt128 a, UInt128 b) => a > b ? a - b : b - a;
        if (Distance(declared, longestSum) <= tolerance || (longestEnd > 0 && Distance(declared, longestEnd) <= tolerance)) return;
        var longest = UInt128.Max(longestSum, longestEnd);
        findings.Report(FragmentRules.MehdDuration, node.Key,
            longestEnd > 0 && longestEnd != longestSum
                ? $"mehd declares a fragmented movie duration of {Fmt.Seconds128(declared, movie.TimeScale)}, but the longest track lasts {Fmt.Seconds128(longestSum, movie.TimeScale)} of samples and its timeline ends at {Fmt.Seconds128(longestEnd, movie.TimeScale)} once its fragments are added."
                : $"mehd declares a fragmented movie duration of {Fmt.Seconds128(declared, movie.TimeScale)}, but the longest track lasts {Fmt.Seconds128(longest, movie.TimeScale)} once its fragments are added.",
            node.PayloadOffset + 4, fieldPath: "mehd.fragment_duration",
            evidence: [new("mehd-duration", Fmt.Dec128(declared)), new("longest-track", Fmt.Dec128(longestSum)), new("timeline-end", Fmt.Dec128(longestEnd))]);
    }

    // ---- helpers ----

    private void Unattributed(int traf) => unattributedSamples += DeclaredSamples(traf);

    /// <summary>The sample counts the runs of a traf declare, for coverage wording when the traf cannot be resolved.</summary>
    private long DeclaredSamples(int traf)
    {
        long total = 0;
        foreach (var trun in tree.FindChildren(traf, "trun"))
        {
            if (Exhausted()) break;
            var head = ReadSmall(tree[trun]);
            if (head.Length >= 8) total += BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
        }
        return total;
    }

    private int SiblingNumber(int box)
    {
        var parent = tree.ParentOf(box);
        var number = 0;
        foreach (var child in tree.FindChildren(parent, tree[box].Type))
        {
            number++;
            if (child == box) break;
        }
        return number;
    }

    private static long? Add(long baseOffset, int relative)
    {
        if (relative > 0 && baseOffset > long.MaxValue - relative) return null;
        var sum = baseOffset + relative;
        return sum < 0 ? null : sum;
    }

    private byte[] ReadSmall(BoxNode node)
    {
        var buffer = new byte[(int)Math.Min(node.PayloadSize, MaxHeaderPayload)];
        if (buffer.Length > 0) pages.ReadExact(node.PayloadOffset, buffer);
        return buffer;
    }

    private static BoxContext Quiet(BoxNode node) => new(node.PayloadOffset, node.Key, null, null);

    /// <summary>Polls the budget (and cancellation) before a read outside the per-fragment loops; true when the stage must stop.</summary>
    private bool Exhausted()
    {
        if (budgetCut) return true;
        if (!budget.ShouldStop()) return false;
        Cut();
        return true;
    }

    private void Cut()
    {
        budgetCut = true;
        foreach (var state in states) state.Stop(budget.ExhaustedReason ?? "time-budget", "The analysis budget ran out while the fragments were being indexed.");
    }

    private void Incomplete(string reason, string detail)
    {
        fileReason ??= reason;
        fileDetail ??= detail;
    }

    /// <summary>Everything accumulated for one track while its fragments are read.</summary>
    private sealed class TrackState(TrackIndexResult classic, TrexInfo? trex)
    {
        public TrackIndexResult Classic { get; } = classic;
        public TrackModel Track => Classic.Track;
        public TrackIndex Index => Classic.Index;
        public TrexInfo? Trex { get; } = trex;

        /// <summary>Decode time at which the next fragment sample starts, absent a tfdt.</summary>
        public long Clock = classic.Index.Count > 0 ? classic.Stats.DtsEnd : 0;
        /// <summary>The track already has samples (or a tfdt), so a tfdt that does not continue them is a jump.</summary>
        public bool HasTimeline = classic.Index.Count > 0;
        /// <summary>False from a decode time this pass cannot stand behind (unsupported or unreadable tfdt, unreadable durations) until the next valid tfdt; samples are not indexed meanwhile.</summary>
        public bool ClockKnown = true;
        public string? ClockReason;
        public string? ClockDetail;

        public long Fragments;
        public long Runs;
        public long Samples;
        public long Skipped;
        public long Unplaced;
        public ulong Bytes;
        public long ZeroSize;
        public UInt128 Duration;
        public ulong ZeroDuration;
        public long MinCts = long.MaxValue;
        public long MaxCtsEnd = long.MinValue;
        public long DtsEnd;
        public bool AnyComposition;
        public bool ImplicitZero;
        public int CompositionMin;
        public int CompositionMax;
        public bool FlagsKnown = true;
        public uint MaxDelta;
        public int MaxDeltaBox = -1;
        public ulong Wrapped;
        public int WrappedBox = -1;
        public ulong Negative;
        public int NegativeBox = -1;
        public string? StopReason;
        public string? StopDetail;
        public bool Stopped;

        public void Note(uint size, long dts, int composition, uint duration, bool hasComposition, byte version, uint raw, int trun)
        {
            Samples++;
            Bytes += size;
            if (size == 0) ZeroSize++;
            Duration += duration;
            if (duration == 0) ZeroDuration++;
            if (duration > MaxDelta)
            {
                MaxDelta = duration;
                if (duration >= HugeDelta) MaxDeltaBox = trun;
            }
            if (!hasComposition) ImplicitZero = true;
            else
            {
                if (!AnyComposition) { CompositionMin = CompositionMax = composition; AnyComposition = true; }
                else
                {
                    if (composition < CompositionMin) CompositionMin = composition;
                    if (composition > CompositionMax) CompositionMax = composition;
                }
                if (version == 0 && raw > int.MaxValue)
                {
                    Wrapped++;
                    if (WrappedBox < 0) WrappedBox = trun;
                }
                else if (version >= 1 && composition < 0)
                {
                    Negative++;
                    if (NegativeBox < 0) NegativeBox = trun;
                }
            }
            var cts = dts + composition;
            if (cts < MinCts) MinCts = cts;
            if (cts + duration > MaxCtsEnd) MaxCtsEnd = cts + duration;
            DtsEnd = dts + duration;
        }

        /// <summary>Moves the decode clock past samples that are not read one by one: by their default duration, or to unknown when each has its own.</summary>
        public void Advance(long samples, bool perSampleDuration, uint? defaultDuration)
        {
            if (!ClockKnown || samples <= 0) return;
            if (perSampleDuration)
            {
                LoseClock("decode-time-unknown", "The durations of some fragment samples could not be read, so the decode times after them are not known.");
                return;
            }
            if (defaultDuration is not { } each)
            {
                LoseClock("durations-unknown", "Some fragment samples have no duration in trun, tfhd or trex, so the decode times after them are not known and the samples that depend on them were not indexed.");
                return;
            }
            var step = (UInt128)samples * each;
            if (step > (UInt128)(long.MaxValue - Clock))
            {
                LoseClock("decode-time-unsupported", "Decode time passes 2^63 - 1 ticks, beyond the range this inspection handles; the samples after that point were not indexed.");
                return;
            }
            Clock += (long)step;
            HasTimeline = true;
        }

        /// <summary>From here on the decode time is unknown until a tfdt sets it again.</summary>
        public void LoseClock(string reason, string detail)
        {
            ClockKnown = false;
            ClockReason = reason;
            ClockDetail = detail;
        }

        /// <summary>No further sample is appended; the reason is kept for coverage.</summary>
        public void Stop(string reason, string detail)
        {
            Stopped = true;
            Incomplete(reason, detail);
        }

        public void Incomplete(string reason, string detail)
        {
            StopReason ??= reason;
            StopDetail ??= detail;
        }
    }
}
