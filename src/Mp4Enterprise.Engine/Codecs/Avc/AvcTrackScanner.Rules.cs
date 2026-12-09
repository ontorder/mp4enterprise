using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Judgments that need more than one sample: random access, picture order against composition time, reordering depth, profile and level.</summary>
internal sealed partial class AvcTrackScanner
{
    private const int BlockPictures = 64;
    private const int MinComparedPictures = 8;
    private const int MinDisplacedForStrong = 4;
    private const int MaxRecordedBlocks = 4096;
    private const int ReorderWindow = 32;
    private const int MaxKeyIntervals = 256;
    private const int MaxDistinctDurations = 16;

    /// <summary>A stretch of consecutive pictures whose display order by picture order count differs from the one by composition time.</summary>
    private readonly record struct OrderBlock(int First, int Count, int Displaced);

    private readonly List<OrderBlock> orderBlocks = [];
    private readonly int[] blockSamples = new int[BlockPictures];
    private readonly int[] blockPocs = new int[BlockPictures];
    private readonly long[] blockCts = new long[BlockPictures];
    private readonly int[] blockOrder = new int[BlockPictures];
    private readonly bool[] blockDisplaced = new bool[BlockPictures];
    private readonly int[] lisTail = new int[BlockPictures];
    private readonly int[] lisTailPos = new int[BlockPictures];
    private readonly int[] lisPrev = new int[BlockPictures];
    private readonly int[] reorderRing = new int[ReorderWindow];
    private readonly Dictionary<int, uint> profileSeen = [];
    private readonly Dictionary<int, uint> profileSeenGuessed = [];
    private AvcEntryState? segmentEntry;
    private AvcCatalog? catalog;
    private bool orderBlocksOverflow;
    private int comparedBlocks;
    private int strongBlocks;
    private int blockCount;
    private bool blockHasLoneField;
    private int reorderCount;
    private bool reorderOff;
    private bool interlaceReported;
    private bool interlaceReportedGuessed;
    private bool rateComputed;
    private (double Fps, uint Duration, int Equal, int Total)? containerRate;

    public AvcCatalog Catalog => catalog ??= AvcCatalog.Build(entries, epochs);

    /// <summary>True when the order check found out-of-order stretches in so many places that it is a property of the track, not an accident.</summary>
    private bool OrderIsSystematic => (strongBlocks >= 2 && strongBlocks * 4 >= comparedBlocks) || (comparedBlocks == 1 && strongBlocks == 1);

    // One stretch of samples with one sample entry

    private void AnalyzeSegment(int first, int end, AvcEntryState entry)
    {
        segmentEntry = entry;
        blockCount = 0;
        blockHasLoneField = false;
        reorderCount = 0;
        reorderOff = false;
        var lastRap = -1;
        var bRun = 0;
        var polls = 0;

        for (var sample = first; sample < end; sample++)
        {
            if ((++polls & 4095) == 0) budget.ShouldStop();
            var head = obs.Head(sample);
            if (!head.Examined || (head.Flags & ObservationFlags.Incomplete) != 0)
            {
                bRun = 0;
                lastRap = -1;
                continue;
            }

            var kind = head.Kind;
            var pic = obs.PicFlags(sample);
            var recovery = (pic & AvcPicFlags.Recovery) != 0;

            var isRap = kind == SampleKind.Idr || (kind == SampleKind.I && recovery);
            if (isRap)
            {
                if (lastRap >= 0) AddKeyInterval(sample - lastRap);
                lastRap = sample;
            }
            if (kind == SampleKind.B)
            {
                if (++bRun > totals.MaxBRun) totals.MaxBRun = bRun;
                if ((head.Flags & ObservationFlags.Reference) != 0) totals.PyramidSeen = true;
            }
            else
            {
                bRun = 0;
            }

            CheckRandomAccess(sample, kind, recovery, isRap);
            if ((pic & AvcPicFlags.HasPicture) != 0) FollowPictureOrder(sample, head, pic);
        }
        FlushBlock();
    }

    private void AddKeyInterval(int distance)
    {
        var intervals = totals.KeyIntervals;
        if (intervals.TryGetValue(distance, out var seen)) intervals[distance] = seen + 1;
        else if (intervals.Count < MaxKeyIntervals) intervals[distance] = 1;
    }

    private static string PictureLabel(SampleKind kind) => kind switch
    {
        SampleKind.Idr => "IDR",
        SampleKind.I => "I",
        SampleKind.P => "P",
        SampleKind.B => "B",
        _ => "?"
    };

    private void CheckRandomAccess(int sample, SampleKind kind, bool recovery, bool isRap)
    {
        var key = SampleKey(sample);
        if (sample == 0 && (kind is SampleKind.I or SampleKind.P or SampleKind.B))
        {
            var severity = recovery ? Severity.Info : Severity.Warning;
            if (HitFor(segmentEntry, AvcRules.FirstSampleNotRandomAccess, key, severity))
            {
                var message = recovery
                    ? $"the first sample holds a {PictureLabel(kind)} picture with a recovery-point SEI instead of an IDR picture: an open-GOP or gradual-refresh start, so the first pictures after it may be incomplete"
                    : $"the first sample holds a {PictureLabel(kind)} picture, not an IDR picture, and has no recovery-point SEI: decoding cannot start cleanly at the beginning of the track";
                ExampleFor(segmentEntry, AvcRules.FirstSampleNotRandomAccess, key, message, index.Offset(sample), severity, "nal.slice.slice_type");
            }
            return;
        }

        // A fragment sample without any sample flags has no declared sync state: there is no marking to judge.
        if (!index.IsSyncDeclared(sample)) return;
        var sync = index.IsSync(sample);
        if (sync && (kind is SampleKind.P or SampleKind.B) && !recovery)
        {
            if (HitFor(segmentEntry, AvcRules.SyncSampleIsInter, key))
            {
                ExampleFor(segmentEntry, AvcRules.SyncSampleIsInter, key,
                    $"the sample table marks this sample as a sync sample, but it holds a {PictureLabel(kind)} picture without a recovery-point SEI",
                    index.Offset(sample), null, "nal.slice.slice_type");
            }
        }
        else if (!sync && isRap)
        {
            if (HitFor(segmentEntry, AvcRules.RandomAccessNotMarked, key))
            {
                ExampleFor(segmentEntry, AvcRules.RandomAccessNotMarked, key,
                    kind == SampleKind.Idr
                        ? "this IDR picture is not listed as a sync sample in the sample table"
                        : "this I picture with a recovery-point SEI is not listed as a sync sample in the sample table",
                    index.Offset(sample), null, "nal.slice.slice_type");
            }
        }
    }

    // Picture order

    private void FollowPictureOrder(int sample, ObservationHead head, byte pic)
    {
        if ((pic & AvcPicFlags.Mmco5) != 0)
        {
            // MMCO 5 also adjusts this picture's POC; exclude the reset picture from comparisons across numbering epochs.
            FlushBlock();
            reorderCount = 0;
            return;
        }

        var poc = obs.Poc(sample);
        if (head.Kind == SampleKind.Idr)
        {
            FlushBlock();
            reorderCount = 0;
            if (poc != 0 && HitFor(segmentEntry, AvcRules.PocIdrNonzero, SampleKey(sample)))
            {
                ExampleFor(segmentEntry, AvcRules.PocIdrNonzero, SampleKey(sample),
                    $"the IDR picture has picture order count {poc}; the first picture of a coded video sequence normally has 0",
                    index.Offset(sample), null, "nal.slice.pic_order_cnt_lsb");
            }
        }

        var lone = (pic & AvcPicFlags.Field) != 0 && (pic & AvcPicFlags.FieldPair) == 0;
        blockSamples[blockCount] = sample;
        blockPocs[blockCount] = poc;
        blockCts[blockCount] = index.Cts(sample);
        if (lone) blockHasLoneField = true;
        if (++blockCount == BlockPictures) FlushBlock();

        if (lone)
        {
            reorderOff = true;
            return;
        }
        if (!reorderOff) CheckReorderDepth(sample, head, poc);
    }

    /// <summary>The number of pictures decoded earlier but shown later (within the last 32) is the reordering delay the decoder needs.</summary>
    private void CheckReorderDepth(int sample, ObservationHead head, int poc)
    {
        var known = Math.Min(reorderCount, ReorderWindow);
        var depth = 0;
        for (var i = 0; i < known; i++)
            if (reorderRing[i] > poc) depth++;
        reorderRing[reorderCount % ReorderWindow] = poc;
        reorderCount++;

        if (depth > totals.MaxReorderDepth) totals.MaxReorderDepth = depth;
        if (depth == 0) return;
        var sps = epochs[head.Epoch].Sps;
        if (sps?.Vui is not { BitstreamRestriction: true } vui || depth <= vui.MaxNumReorderFrames) return;
        var key = SampleKey(sample);
        if (HitFor(segmentEntry, AvcRules.ReorderExceedsVui, key))
        {
            ExampleFor(segmentEntry, AvcRules.ReorderExceedsVui, key,
                $"{depth} earlier pictures are shown after this one, but the VUI declares max_num_reorder_frames {vui.MaxNumReorderFrames}",
                index.Offset(sample), null, SpsPath(sps) + "vui.max_num_reorder_frames");
        }
    }

    /// <summary>Field path prefix of the SPS in the field viewer: avcC.sps. when it came from a sample entry, nal.sps. when it was sent inside the stream.</summary>
    private string SpsPath(AvcSps sps)
    {
        foreach (var entry in entries)
        {
            if (entry.Config is not { } config) continue;
            foreach (var item in config.SpsList)
                if (ReferenceEquals(item.Sps, sps)) return "avcC.sps.";
        }
        return "nal.sps.";
    }

    private void FlushBlock()
    {
        var count = blockCount;
        var lone = blockHasLoneField;
        blockCount = 0;
        blockHasLoneField = false;
        if (count == 0 || lone) return;

        var displaced = EvaluateBlock(count);
        ReportDuplicates(count);
        if (count >= MinComparedPictures)
        {
            comparedBlocks++;
            if (displaced >= MinDisplacedForStrong && displaced * 8 >= count) strongBlocks++;
        }
        if (displaced == 0) return;
        if (orderBlocks.Count < MaxRecordedBlocks) orderBlocks.Add(new OrderBlock(blockSamples[0], count, displaced));
        else orderBlocksOverflow = true;
    }

    private bool CtsLess(int a, int b) => blockCts[a] < blockCts[b] || (blockCts[a] == blockCts[b] && a < b);

    /// <summary>
    /// Sorts the block by picture order count into <c>blockOrder</c> and marks in <c>blockDisplaced</c> the pictures that are not on the longest
    /// run that composition time orders the same way. Returns the number of displaced pictures.
    /// </summary>
    private int EvaluateBlock(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var j = i - 1;
            while (j >= 0 && blockPocs[blockOrder[j]] > blockPocs[i])
            {
                blockOrder[j + 1] = blockOrder[j];
                j--;
            }
            blockOrder[j + 1] = i;
        }

        var length = 0;
        for (var k = 0; k < count; k++)
        {
            var item = blockOrder[k];
            var low = 0;
            var high = length;
            while (low < high)
            {
                var mid = (low + high) >> 1;
                if (CtsLess(lisTail[mid], item)) low = mid + 1;
                else high = mid;
            }
            lisTail[low] = item;
            lisTailPos[low] = k;
            lisPrev[k] = low > 0 ? lisTailPos[low - 1] : -1;
            if (low == length) length++;
        }

        Array.Fill(blockDisplaced, true, 0, count);
        for (var at = lisTailPos[length - 1]; at >= 0; at = lisPrev[at]) blockDisplaced[blockOrder[at]] = false;
        return count - length;
    }

    private void ReportDuplicates(int count)
    {
        for (var k = 1; k < count; k++)
        {
            var earlier = blockOrder[k - 1];
            var later = blockOrder[k];
            if (blockPocs[earlier] != blockPocs[later]) continue;
            var key = SampleKey(blockSamples[later]);
            if (!HitFor(segmentEntry, AvcRules.PocDuplicate, key)) continue;
            ExampleFor(segmentEntry, AvcRules.PocDuplicate, key,
                $"picture order count {blockPocs[later]} was already used by sample {blockSamples[earlier] + 1:N0} of the same coded video sequence",
                index.Offset(blockSamples[later]), null, "nal.slice.pic_order_cnt_lsb");
        }
    }

    /// <summary>Collects again the pictures of a recorded block: the first <paramref name="count"/> usable pictures from <paramref name="first"/>, exactly as the scan gathered them.</summary>
    private bool CollectBlock(int first, int count)
    {
        blockCount = 0;
        for (var sample = first; blockCount < count && sample < index.Count; sample++)
        {
            var head = obs.Head(sample);
            var pic = obs.PicFlags(sample);
            if (!head.Examined || (head.Flags & ObservationFlags.Incomplete) != 0 || (pic & AvcPicFlags.HasPicture) == 0) continue;
            if ((pic & AvcPicFlags.Mmco5) != 0) break;
            if (head.Kind == SampleKind.Idr && blockCount > 0) break;
            blockSamples[blockCount] = sample;
            blockPocs[blockCount] = obs.Poc(sample);
            blockCts[blockCount] = index.Cts(sample);
            blockCount++;
        }
        var complete = blockCount == count;
        blockCount = 0;
        return complete;
    }

    private void ReportOrder()
    {
        var systematic = OrderIsSystematic;
        foreach (var block in orderBlocks)
        {
            if (!CollectBlock(block.First, block.Count)) continue;
            var n = block.Count;
            if (EvaluateBlock(n) == 0) continue;
            for (var i = 0; i < n; i++)
            {
                if (!blockDisplaced[i]) continue;
                var sample = blockSamples[i];
                var rule = systematic && epochs[obs.Head(sample).Epoch].Sps?.PocType != 1 ? AvcRules.PocOrderVsCts : AvcRules.PocOrderVsCtsIsolated;
                var key = SampleKey(sample);
                if (!HitTrackRule(rule, key)) continue;

                var pocRank = 1;
                for (var k = 0; k < n; k++)
                    if (blockOrder[k] == i) pocRank = k + 1;
                var ctsRank = 1;
                for (var k = 0; k < n; k++)
                    if (k != i && CtsLess(k, i)) ctsRank++;
                var suffix = orderBlocksOverflow ? $"; only the first {MaxRecordedBlocks:N0} out-of-order stretches of the track are examined" : "";
                ExampleTrackRule(rule, key,
                    $"by picture order count (POC {blockPocs[i]}) this picture is number {pocRank} of {n} in display order, by composition time it is number {ctsRank}; "
                    + $"{strongBlocks} of {comparedBlocks} compared stretches of the track are out of order" + suffix,
                    index.Offset(sample), null, "nal.slice.pic_order_cnt_lsb");
            }
        }
    }

    // Whole-track rules

    private void RunTrackRules()
    {
        ReportOrder();
        CheckVuiFrameRate();
        CheckLevels();
    }

    /// <summary>The frame rate of a track whose sample durations are all (95 %) the same, with the share of samples that agree.</summary>
    private (double Fps, uint Duration, int Equal, int Total)? ContainerRate()
    {
        if (rateComputed) return containerRate;
        rateComputed = true;
        var total = index.Count;
        if (total < 8 || track.TimeScale == 0) return null;

        var keys = new uint[MaxDistinctDurations];
        var counts = new int[MaxDistinctDurations];
        var used = 0;
        for (var i = 0; i < total; i++)
        {
            if ((i & 4095) == 0) budget.ShouldStop();
            var duration = index.Duration(i);
            var slot = -1;
            for (var k = 0; k < used; k++)
            {
                if (keys[k] != duration) continue;
                slot = k;
                break;
            }
            if (slot < 0)
            {
                if (used == MaxDistinctDurations) continue;
                keys[used] = duration;
                slot = used++;
            }
            counts[slot]++;
        }

        var best = -1;
        for (var k = 0; k < used; k++)
            if (best < 0 || counts[k] > counts[best]) best = k;
        if (best < 0 || keys[best] == 0 || counts[best] * 100L < total * 95L) return null;
        containerRate = ((double)track.TimeScale / keys[best], keys[best], counts[best], total);
        return containerRate;
    }

    private static bool Near(double ratio, double target) => Math.Abs(ratio / target - 1) <= 0.02;

    private void CheckVuiFrameRate()
    {
        foreach (var item in Catalog.Items)
        {
            if (item.Sps.Vui is not { TimingInfoPresent: true } vui || vui.FramesPerSecond <= 0) continue;
            if (ContainerRate() is not { } rate) return;
            var ratio = vui.FramesPerSecond / rate.Fps;
            if (Near(ratio, 1) || Near(ratio, 2) || Near(ratio, 0.5)) return;
            ReportTrackRule(AvcRules.VuiFpsMismatch, TrackKey,
                $"the VUI timing information (time_scale {vui.TimeScale}, num_units_in_tick {vui.NumUnitsInTick}) says {vui.FramesPerSecond:0.###} frames per second, "
                + $"but {rate.Equal:N0} of the track's {rate.Total:N0} samples last {rate.Duration} of {track.TimeScale} ticks per second, which is {rate.Fps:0.###} frames per second",
                item.Sps.Offset, null, item.PathPrefix + "vui.time_scale");
            return;
        }
    }

    private void CheckLevels()
    {
        foreach (var item in Catalog.Items)
        {
            var sps = item.Sps;
            if (AvcLevels.Find(sps.LevelIdc, sps.ProfileIdc, sps.ConstraintSet(3)) is not { } limits) continue;

            var problems = new List<string>(3);
            var macroblocks = sps.FrameSizeInMbs;
            var dpbFrames = limits.MaxDpbFrames(macroblocks);
            if (macroblocks > limits.MaxFrameSizeInMacroblocks)
                problems.Add($"a frame has {macroblocks:N0} macroblocks, level {limits.Name} allows {limits.MaxFrameSizeInMacroblocks:N0}");
            if (sps.MaxNumRefFrames > dpbFrames)
                problems.Add($"max_num_ref_frames is {sps.MaxNumRefFrames}, but the decoded picture buffer of level {limits.Name} holds {dpbFrames} frames of this size");
            if (sps.Vui is { BitstreamRestriction: true } vui && vui.MaxDecFrameBuffering > dpbFrames)
                problems.Add($"max_dec_frame_buffering is {vui.MaxDecFrameBuffering}, but the decoded picture buffer of level {limits.Name} holds {dpbFrames} frames of this size");
            if (ContainerRate() is { } rate && macroblocks * rate.Fps > limits.MaxMacroblocksPerSecond * 1.02)
                problems.Add($"{macroblocks:N0} macroblocks at {rate.Fps:0.###} frames per second is {macroblocks * rate.Fps:N0} macroblocks per second, level {limits.Name} allows {limits.MaxMacroblocksPerSecond:N0}");
            if (problems.Count == 0) continue;

            ReportTrackRule(AvcRules.LevelTooLow, TrackKey,
                $"the {item.Origin} declares level {AvcNames.Level(sps.LevelIdc, sps.ProfileIdc, sps.ConstraintFlags)}, but {string.Join("; ", problems)}",
                sps.Offset, null, item.PathPrefix + "level_idc");
        }
    }

    // Profile

    /// <summary>
    /// Reports each tool the declared profile does not allow once per profile and tool, at the first sample that uses it. Samples parsed
    /// under a hypothesised NAL length size keep their own "already reported" state, so a marked report never stands in for an unmarked one.
    /// </summary>
    private void CheckProfile(int sample, AvcEntryState entry, AvcSampleResult result)
    {
        if (result.Sps is not { } sps || !result.Examined) return;
        var guessed = entry.Framing.IsHypothesised;
        var reported = guessed ? profileSeenGuessed : profileSeen;
        var profile = sps.ProfileIdc;
        var forbidden = AvcProfileLimits.Forbidden(profile, sps.ConstraintSet(1));
        var found = (uint)(forbidden & walker.SampleFeatures);
        if (found != 0)
        {
            reported.TryGetValue(profile, out var seen);
            var fresh = found & ~seen;
            if (fresh != 0)
            {
                reported[profile] = seen | fresh;
                for (var bit = 0; bit < AvcTrackTotals.FeatureSlots; bit++)
                {
                    if ((fresh & (1u << bit)) == 0) continue;
                    ReportProfileTool(sample, entry, sps, AvcProfileLimits.Describe((AvcFeature)(1u << bit)));
                }
            }
        }

        if (profile == 66 && !sps.FrameMbsOnly && !(guessed ? interlaceReportedGuessed : interlaceReported))
        {
            if (guessed) interlaceReportedGuessed = true;
            else interlaceReported = true;
            ReportProfileTool(sample, entry, sps, "interlaced coding (frame_mbs_only_flag is 0)");
        }
    }

    private void ReportProfileTool(int sample, AvcEntryState entry, AvcSps sps, string tool)
    {
        ReportFor(entry, AvcRules.ProfileConstraint, SampleKey(sample),
            $"the stream uses {tool}, which {AvcNames.ProfileName(sps.ProfileIdc, sps.ConstraintFlags)} (profile_idc {sps.ProfileIdc}) does not allow; first seen in sample {sample + 1:N0}",
            index.Offset(sample), null, "nal.slice");
    }

    // Colour

    private BitstreamColorInfo? BuildColor()
    {
        // The catalog and the SEI totals mix every sample entry of the track. Once one of them was parsed under a hypothesised NAL
        // length size, what they hold is not evidence about the file's colour: hand nothing to the colour stage rather than a guess.
        if (anyHypothesis) return null;
        var items = Catalog.Items;
        if (items.Count == 0) return null;

        AvcSps? chosen = null;
        foreach (var item in items)
        {
            if (item.Sps.Vui is null) continue;
            chosen = item.Sps;
            break;
        }
        chosen ??= items[0].Sps;
        var vui = chosen.Vui;

        var changes = false;
        foreach (var item in items)
            if (!SameColour(chosen, item.Sps)) changes = true;

        return new BitstreamColorInfo
        {
            HasVideoSignalType = vui is { VideoSignalTypePresent: true },
            HasColourDescription = vui is { VideoSignalTypePresent: true, ColourDescriptionPresent: true },
            ColourPrimaries = vui?.ColourPrimaries ?? 2,
            TransferCharacteristics = vui?.TransferCharacteristics ?? 2,
            MatrixCoefficients = vui?.MatrixCoefficients ?? 2,
            FullRange = vui is { VideoSignalTypePresent: true, FullRange: true },
            BitDepthLuma = chosen.BitDepthLuma,
            BitDepthChroma = chosen.BitDepthChroma,
            ChromaFormatIdc = (int)chosen.ChromaFormatIdc,
            MasteringDisplay = totals.Mastering,
            ContentLight = totals.ContentLight,
            PreferredTransfer = totals.PreferredTransfer >= 0 ? totals.PreferredTransfer : null,
            ChangesInStream = changes
        };
    }

    private static bool SameColour(AvcSps a, AvcSps b)
    {
        var x = a.Vui;
        var y = b.Vui;
        return a.BitDepthLuma == b.BitDepthLuma && a.BitDepthChroma == b.BitDepthChroma && a.ChromaFormatIdc == b.ChromaFormatIdc
            && (x?.VideoSignalTypePresent ?? false) == (y?.VideoSignalTypePresent ?? false)
            && (x?.ColourPrimaries ?? 2) == (y?.ColourPrimaries ?? 2)
            && (x?.TransferCharacteristics ?? 2) == (y?.TransferCharacteristics ?? 2)
            && (x?.MatrixCoefficients ?? 2) == (y?.MatrixCoefficients ?? 2)
            && (x?.FullRange ?? false) == (y?.FullRange ?? false);
    }
}
