using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>The encoder settings string x264 writes into its SEI user-data message, split into version, revision and settings.</summary>
internal sealed record AvcX264Info(int Core, string Revision, string Options, IReadOnlyList<KeyValuePair<string, string>> Settings)
{
    private const int MaxSettings = 128;

    /// <summary>Reads "x264 - core 165 r3222 b35605a - H.264/MPEG-4 AVC codec - ... - options: cabac=1 ref=3 ...". Returns null for any other text.</summary>
    public static AvcX264Info? Parse(string? banner)
    {
        const string Lead = "x264 - core ";
        if (string.IsNullOrEmpty(banner)) return null;
        var start = banner.IndexOf(Lead, StringComparison.Ordinal);
        if (start < 0) return null;

        var at = start + Lead.Length;
        var core = 0;
        var digits = 0;
        while (at + digits < banner.Length && char.IsAsciiDigit(banner[at + digits]) && digits < 9)
        {
            core = core * 10 + (banner[at + digits] - '0');
            digits++;
        }
        if (digits == 0) return null;
        at += digits;

        var dash = banner.IndexOf(" - ", at, StringComparison.Ordinal);
        var revision = (dash < 0 ? banner[at..] : banner[at..dash]).Trim();

        var marker = banner.IndexOf("options:", at, StringComparison.Ordinal);
        var options = marker < 0 ? "" : banner[(marker + "options:".Length)..].Trim().TrimEnd('\0', ' ');

        var settings = new List<KeyValuePair<string, string>>();
        foreach (var token in options.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (settings.Count == MaxSettings) break;
            var equals = token.IndexOf('=');
            if (equals <= 0) continue;
            settings.Add(new KeyValuePair<string, string>(token[..equals], token[(equals + 1)..]));
        }
        return new AvcX264Info(core, revision, options, settings);
    }
}

/// <summary>Turns what the scan collected into the facts shown next to the track. Every fact says in its meaning where it comes from.</summary>
internal static class AvcFactBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private const int MaxOptionsText = 600;

    /// <summary>Group of the facts that state a hypothesis of the tool. A track with a hypothesised sample entry always has one: other stages rely on it.</summary>
    public const string HypothesisGroup = "hypothesis";
    private const string HypothesisMark = "; rests on a NAL length size the file does not declare";

    /// <summary>Group of the facts that say which samples each parameter-set generation is in force for.</summary>
    public const string HistoryGroup = "history";
    /// <summary>Value of a fact about a VUI field that lies after the point where the VUI ends.</summary>
    public const string NotReadable = "not readable";
    private const string NotReadableMeaning = "the VUI of this SPS ends before this field";
    private const string NotDeclared = "not declared";
    private const string ScannedMark = "; from the samples scanned";
    private const string CutTextMark = "; the text is longer than 4,096 characters and was cut";
    private const string NoSignalTypeMeaning = "video_signal_type_present_flag is 0: the stream declares neither colour description nor range. "
        + "H.264 tells decoders to treat the colour as unspecified and the range as limited; that is a decoder rule, not a statement of this file.";

    private static readonly Dictionary<string, string> X264Settings = new(StringComparer.Ordinal)
    {
        ["cabac"] = "1 = CABAC entropy coding, 0 = CAVLC",
        ["ref"] = "number of reference frames",
        ["deblock"] = "deblocking filter: enabled:alpha:beta",
        ["analyse"] = "macroblock partition types analysed (bit masks)",
        ["me"] = "motion estimation method",
        ["subme"] = "sub-pixel motion estimation quality",
        ["psy"] = "psychovisual optimisations",
        ["psy_rd"] = "psychovisual rate-distortion strength:trellis strength",
        ["mixed_ref"] = "different reference frames per partition",
        ["me_range"] = "motion search range",
        ["chroma_me"] = "chroma used in motion estimation",
        ["trellis"] = "trellis quantisation (0 off, 1 last macroblock, 2 always)",
        ["8x8dct"] = "8x8 transform",
        ["cqm"] = "custom quantisation matrices (0 = flat)",
        ["deadzone"] = "dead zone inter:intra",
        ["fast_pskip"] = "early skip detection in P frames",
        ["chroma_qp_offset"] = "chroma quantiser offset",
        ["threads"] = "encoding threads",
        ["lookahead_threads"] = "threads of the lookahead",
        ["sliced_threads"] = "slice-based threading (low latency)",
        ["slices"] = "slices per frame",
        ["nr"] = "noise reduction",
        ["decimate"] = "coefficient decimation",
        ["interlaced"] = "interlaced coding (0 = progressive)",
        ["bluray_compat"] = "Blu-ray compatibility restrictions",
        ["constrained_intra"] = "constrained intra prediction",
        ["bframes"] = "maximum number of consecutive B-frames",
        ["b_pyramid"] = "B-frames used as references (0 none, 1 strict, 2 normal)",
        ["b_adapt"] = "adaptive B-frame placement (0 off, 1 fast, 2 optimal)",
        ["b_bias"] = "bias towards B-frames",
        ["direct"] = "direct motion vector prediction (0 none, 1 spatial, 2 temporal, 3 auto)",
        ["weightb"] = "weighted prediction in B-frames",
        ["open_gop"] = "open GOP (0 closed, 1 normal, 2 Blu-ray)",
        ["weightp"] = "weighted prediction in P-frames (0 off, 1 simple, 2 smart)",
        ["keyint"] = "maximum keyframe interval",
        ["keyint_min"] = "minimum keyframe interval",
        ["scenecut"] = "scene-cut detection threshold",
        ["intra_refresh"] = "periodic intra refresh instead of keyframes",
        ["rc_lookahead"] = "frames of rate-control lookahead",
        ["rc"] = "rate control mode",
        ["mbtree"] = "macroblock-tree rate control",
        ["crf"] = "constant rate factor (quality target)",
        ["bitrate"] = "target bit rate in kbit/s",
        ["qcomp"] = "quantiser curve compression",
        ["qpmin"] = "lowest quantiser",
        ["qpmax"] = "highest quantiser",
        ["qpstep"] = "largest quantiser change between frames",
        ["vbv_maxrate"] = "VBV maximum rate in kbit/s",
        ["vbv_bufsize"] = "VBV buffer size in kbit",
        ["crf_max"] = "highest allowed constant rate factor",
        ["ip_ratio"] = "quantiser ratio between I and P frames",
        ["pb_ratio"] = "quantiser ratio between P and B frames",
        ["aq"] = "adaptive quantisation mode:strength",
        ["nal_hrd"] = "NAL HRD signalling",
        ["filler"] = "filler data for constant bit rate"
    };

    /// <param name="history">Where the colour, HDR, encoder and parameter-set values apply; the facts about them are built from its runs.</param>
    /// <param name="sampled">Samples are left that the scan did not examine: every fact built from a run says that it comes from the samples scanned.</param>
    public static IReadOnlyList<AnalysisFact> Build(IReadOnlyList<AvcEntryState> entries, AvcCatalog catalog, AvcTrackTotals totals,
        AvcObservationStore obs, int examined, AvcFingerprint fingerprint, AvcHistory history, bool sampled)
    {
        var facts = new List<AnalysisFact>(64);
        var scanned = sampled ? ScannedMark : "";
        var guessed = AddHypotheses(facts, entries);
        AddScan(facts, obs.Count, examined);
        AddStream(facts, catalog, totals, examined);
        AddCoding(facts, entries, totals, examined);
        AddStructure(facts, catalog, totals, examined);
        AddContainer(facts, entries, catalog, totals, history, scanned);
        AddVui(facts, catalog, history, scanned);
        AddHdr(facts, history, scanned);
        AddHistory(facts, history, scanned);
        AddProducer(facts, history, scanned);
        if (examined > 0) facts.Add(new AnalysisFact("fingerprint", "structure", fingerprint.Hash, fingerprint.Summary));
        if (guessed) MarkHypothesis(facts);
        return facts;
    }

    /// <summary>One fact per sample entry whose NAL length size is a hypothesis, for the first few; the rest are counted. Returns true when there is one.</summary>
    private static bool AddHypotheses(List<AnalysisFact> facts, IReadOnlyList<AvcEntryState> entries)
    {
        var listed = 0;
        var more = 0;
        foreach (var entry in entries)
        {
            var framing = entry.Framing;
            if (!framing.IsHypothesised) continue;
            if (listed == AvcTrackScanner.MaxListedEntries)
            {
                more++;
                continue;
            }
            listed++;
            facts.Add(new AnalysisFact(HypothesisGroup, $"nal length size, sample entry {entry.Info.DescriptionIndex}", $"{framing.LengthSize} bytes",
                $"Not declared by the file. Of 4, 2 and 1 bytes, only {framing.LengthSize} frames all {framing.Tried} sample(s) tried without leftover bytes. "
                + "Everything reported for the samples of this entry rests on this guess."));
        }
        if (more > 0)
        {
            facts.Add(new AnalysisFact(HypothesisGroup, "nal length size, further sample entries", $"{more} more",
                "These sample entries do not declare a NAL length size either; their samples were parsed with a size found by trial and are not listed one by one."));
        }
        return listed > 0;
    }

    /// <summary>
    /// The totals, the catalog and the fingerprint mix every sample entry of the track, so once one entry was parsed under a hypothesis
    /// every fact computed from samples says so. Only what the sample entries themselves declare stays unmarked.
    /// </summary>
    private static void MarkHypothesis(List<AnalysisFact> facts)
    {
        for (var i = 0; i < facts.Count; i++)
        {
            var fact = facts[i];
            if (fact.Group == HypothesisGroup) continue;
            if (fact.Group == "container" && fact.Name is "sample entry" or "nal length size") continue;
            facts[i] = fact with { Meaning = fact.Meaning + HypothesisMark };
        }
    }

    /// <summary>Says for the sample entries without a usable NAL length size why their samples were not parsed: the first few one by one, the rest counted.</summary>
    private static string UnparsedClauses(IReadOnlyList<AvcEntryState> entries)
    {
        var text = "";
        var listed = 0;
        var more = 0;
        foreach (var entry in entries)
        {
            if (!entry.Handled) continue;
            var framing = entry.Framing;
            if (framing.Kind is not (AvcFramingKind.Unknown or AvcFramingKind.Untried)) continue;
            if (listed == AvcTrackScanner.MaxListedEntries)
            {
                more++;
                continue;
            }
            listed++;
            var number = entry.Info.DescriptionIndex;
            text += framing.Kind == AvcFramingKind.Untried
                ? $"; the trial for sample entry {number} did not finish because the analysis budget ran out, so its samples were not parsed"
                : framing.Tried == 0
                    ? $"; sample entry {number} has no sample that could be read to try 4, 2 and 1 bytes, so its samples were not parsed"
                    : $"; trying 4, 2 and 1 bytes on {framing.Tried} sample(s) found {framing.Why} that frames them, so the samples of sample entry {number} were not parsed";
        }
        if (more > 0) text += $"; and {more} more sample {(more == 1 ? "entry" : "entries")} whose samples were not parsed for the same reason";
        return text;
    }

    private static string N(long value) => value.ToString("N0", Inv);

    private static string Num(double value) => value.ToString("0.###", Inv);

    private static void AddScan(List<AnalysisFact> facts, int count, int examined) =>
        facts.Add(new AnalysisFact("scan", "samples examined", $"{N(examined)} of {N(count)}",
            "samples whose NAL units were read and parsed; the others were not scanned (analysis budget) or could not be read"));

    // SPS

    private static void AddStream(List<AnalysisFact> facts, AvcCatalog catalog, AvcTrackTotals totals, int examined)
    {
        if (catalog.Items.Count == 0)
        {
            facts.Add(new AnalysisFact("stream", "parameter sets", "no usable SPS",
                "neither the sample entry nor the samples contain a sequence parameter set that could be parsed"));
            return;
        }

        var item = catalog.Items[0];
        var sps = item.Sps;
        var basis = item.InBand ? $"from the SPS that first appears in sample {N(item.FirstSample + 1L)}" : "from the SPS in the avcC box";

        facts.Add(new AnalysisFact("stream", "profile", AvcNames.ProfileName(sps.ProfileIdc, sps.ConstraintFlags), $"profile_idc {sps.ProfileIdc}, {basis}"));
        facts.Add(new AnalysisFact("stream", "level", AvcNames.Level(sps.LevelIdc, sps.ProfileIdc, sps.ConstraintFlags), $"level_idc {sps.LevelIdc}, {basis}"));

        var flags = new List<string>(6);
        for (var i = 0; i < 6; i++)
            if (sps.ConstraintSet(i)) flags.Add($"constraint_set{i}_flag");
        facts.Add(new AnalysisFact("stream", "constraint flags", flags.Count == 0 ? "none set" : string.Join(", ", flags), $"flag byte 0x{sps.ConstraintFlags:X2}, {basis}"));

        facts.Add(new AnalysisFact("stream", "chroma format", AvcNames.ChromaFormat(sps.ChromaFormatIdc) ?? "unknown",
            AvcNames.HasChromaSyntax(sps.ProfileIdc) ? $"chroma_format_idc {sps.ChromaFormatIdc}, {basis}" : "implied 4:2:0: this profile has no chroma_format_idc in the SPS"));
        facts.Add(new AnalysisFact("stream", "bit depth",
            sps.BitDepthLuma == sps.BitDepthChroma ? $"{sps.BitDepthLuma} bits" : $"luma {sps.BitDepthLuma} bits, chroma {sps.BitDepthChroma} bits",
            AvcNames.HasChromaSyntax(sps.ProfileIdc) ? basis : "8 bits: this profile has no bit-depth syntax in the SPS"));

        facts.Add(new AnalysisFact("stream", "coded size", $"{sps.Width}x{sps.Height}",
            $"{sps.PicWidthInMbs} x {sps.FrameHeightInMbs} macroblocks of 16x16, {basis}"));
        var crop = sps.FrameCropping
            ? $"cropping left {sps.CropLeft}, right {sps.CropRight}, top {sps.CropTop}, bottom {sps.CropBottom} (in units of {sps.CropUnitX}x{sps.CropUnitY} pixels), {basis}"
            : $"no cropping, {basis}";
        facts.Add(new AnalysisFact("stream", "display size", $"{sps.CroppedWidth}x{sps.CroppedHeight}", crop));

        facts.Add(new AnalysisFact("stream", "max_num_ref_frames", Fmt.Dec(sps.MaxNumRefFrames), $"reference frames the decoder has to keep, {basis}"));
        facts.Add(new AnalysisFact("stream", "poc type", Fmt.Dec(sps.PocType), $"{AvcNames.PocType(sps.PocType)}; {basis}"));
        facts.Add(new AnalysisFact("stream", "scan type",
            sps.FrameMbsOnly ? "progressive" : sps.MbAdaptiveFrameField ? "interlaced-capable (MBAFF)" : "interlaced-capable (field or frame pictures)",
            $"frame_mbs_only_flag {(sps.FrameMbsOnly ? 1 : 0)}, mb_adaptive_frame_field_flag {(sps.MbAdaptiveFrameField ? 1 : 0)}, {basis}"));
        if (sps.GapsInFrameNumAllowed)
            facts.Add(new AnalysisFact("stream", "gaps in frame_num", "allowed", $"gaps_in_frame_num_value_allowed_flag is 1, {basis}"));

        if (examined > 0)
        {
            facts.Add(new AnalysisFact("stream", "field pictures", Fmt.Dec(totals.FieldSamples + (long)totals.FieldPairSamples),
                $"samples that hold field pictures ({N(totals.FieldPairSamples)} with both fields, {N(totals.FieldSamples)} with a single field); measured over the samples scanned"));
            if (sps.MbaffPossible || totals.MbaffSamples > 0)
                facts.Add(new AnalysisFact("stream", "mbaff pictures", Fmt.Dec(totals.MbaffSamples), "frame pictures coded with macroblock-adaptive frame/field; measured over the samples scanned"));
        }

        if (catalog.Items.Count > 1)
        {
            facts.Add(new AnalysisFact("stream", "different SPS", $"{catalog.Items.Count}{(catalog.Truncated ? " or more" : "")}",
                "the stream uses several different sequence parameter sets; the facts above describe the first"));
        }
    }

    // Coding tools

    private static void AddCoding(List<AnalysisFact> facts, IReadOnlyList<AvcEntryState> entries, AvcTrackTotals totals, int examined)
    {
        var features = totals.Features;
        var basis = "from the PPS and slice headers of the samples scanned";

        if (examined > 0)
        {
            var cabac = (features & AvcFeature.Cabac) != 0;
            var cavlc = (features & AvcFeature.Cavlc) != 0;
            if (cabac || cavlc)
            {
                facts.Add(new AnalysisFact("coding", "entropy coding", cabac && cavlc ? "CABAC and CAVLC" : cabac ? "CABAC" : "CAVLC", $"entropy_coding_mode_flag, {basis}"));
            }
        }
        else if (FirstConfigPps(entries) is { } pps)
        {
            facts.Add(new AnalysisFact("coding", "entropy coding", pps.Cabac ? "CABAC" : "CAVLC", "entropy_coding_mode_flag of the PPS in the avcC box; no sample was examined"));
        }
        if (examined == 0) return;

        facts.Add(new AnalysisFact("coding", "8x8 transform", AvcNames.YesNo((features & AvcFeature.Transform8x8) != 0), $"transform_8x8_mode_flag, {basis}"));

        var weighting = new List<string>(3);
        if ((features & AvcFeature.WeightedPrediction) != 0) weighting.Add("P slices (weighted_pred_flag)");
        if ((features & AvcFeature.WeightedBipredExplicit) != 0) weighting.Add("B slices, explicit (weighted_bipred_idc 1)");
        if ((features & AvcFeature.WeightedBipredImplicit) != 0) weighting.Add("B slices, implicit (weighted_bipred_idc 2)");
        facts.Add(new AnalysisFact("coding", "weighted prediction", weighting.Count == 0 ? "none" : string.Join(", ", weighting), basis));

        var types = new List<string>(6);
        if (totals.Idr > 0) types.Add($"IDR {N(totals.Idr)}");
        if (totals.I > 0) types.Add($"I {N(totals.I)}");
        if (totals.P > 0) types.Add($"P {N(totals.P)}");
        if (totals.B > 0) types.Add($"B {N(totals.B)}");
        if (totals.Other > 0) types.Add($"other {N(totals.Other)}");
        if (totals.Unknown > 0) types.Add($"without a picture {N(totals.Unknown)}");
        facts.Add(new AnalysisFact("coding", "picture types", types.Count == 0 ? "none" : string.Join(", ", types),
            "samples by the type of their first picture, counted in decoding order over the samples scanned"));

        if (SliceSummary(totals) is { } slices)
            facts.Add(new AnalysisFact("coding", "slices per picture", slices, "slice NAL units per sample, counted over the samples scanned"));

        var marking = (features & AvcFeature.LongTermReference) != 0 ? "adaptive (memory management operations), long-term references"
            : (features & AvcFeature.MemoryManagement) != 0 ? "adaptive (memory management operations)"
            : "sliding window";
        facts.Add(new AnalysisFact("coding", "reference marking", marking, "dec_ref_pic_marking of the slice headers scanned"));

        if ((features & AvcFeature.BSlices) != 0)
        {
            var spatial = (features & AvcFeature.SpatialDirect) != 0;
            var temporal = (features & AvcFeature.TemporalDirect) != 0;
            if (spatial || temporal)
                facts.Add(new AnalysisFact("coding", "direct prediction", spatial && temporal ? "spatial and temporal" : spatial ? "spatial" : "temporal", "direct_spatial_mv_pred_flag of the B slices scanned"));
        }

        var tools = new List<string>(8);
        if ((features & AvcFeature.SliceGroups) != 0) tools.Add("slice groups (FMO)");
        if ((features & AvcFeature.ArbitrarySliceOrder) != 0) tools.Add("arbitrary slice order");
        if ((features & AvcFeature.RedundantSlices) != 0) tools.Add("redundant slices");
        if ((features & AvcFeature.DataPartitioning) != 0) tools.Add("data partitioning");
        if ((features & AvcFeature.SwitchingSlices) != 0) tools.Add("SP/SI slices");
        if ((features & AvcFeature.ScalingMatrix) != 0) tools.Add("custom scaling matrices");
        if ((features & AvcFeature.ConstrainedIntraPrediction) != 0) tools.Add("constrained intra prediction");
        if (tools.Count > 0) facts.Add(new AnalysisFact("coding", "other tools", string.Join(", ", tools), basis));
    }

    private static AvcPps? FirstConfigPps(IReadOnlyList<AvcEntryState> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Config is not { } config) continue;
            foreach (var item in config.PpsList)
                if (item.Pps is { IsUsable: true } pps) return pps;
        }
        return null;
    }

    /// <summary>"1", or "typical 4 (1 to 8)" when the count varies; null when no sample had a slice.</summary>
    internal static string? SliceSummary(AvcTrackTotals totals)
    {
        int min = -1, max = -1, typical = -1;
        var best = 0;
        for (var i = 1; i < totals.SliceHistogram.Length; i++)
        {
            var count = totals.SliceHistogram[i];
            if (count == 0) continue;
            if (min < 0) min = i;
            max = i;
            if (count > best)
            {
                best = count;
                typical = i;
            }
        }
        if (min < 0) return null;
        var top = max == totals.SliceHistogram.Length - 1 ? $"{max} or more" : Fmt.Dec(max);
        return min == max ? top : $"typical {typical}, from {min} to {top}";
    }

    internal static int TypicalSliceCount(AvcTrackTotals totals)
    {
        var typical = 0;
        var best = 0;
        for (var i = 1; i < totals.SliceHistogram.Length; i++)
        {
            if (totals.SliceHistogram[i] <= best) continue;
            best = totals.SliceHistogram[i];
            typical = i;
        }
        return typical;
    }

    // GOP structure

    internal static (int Typical, int Min, int Max)? KeyInterval(AvcTrackTotals totals)
    {
        if (totals.KeyIntervals.Count == 0) return null;
        int typical = 0, min = int.MaxValue, max = 0, best = 0;
        foreach (var pair in totals.KeyIntervals)
        {
            min = Math.Min(min, pair.Key);
            max = Math.Max(max, pair.Key);
            if (pair.Value > best || (pair.Value == best && pair.Key < typical))
            {
                best = pair.Value;
                typical = pair.Key;
            }
        }
        return (typical, min, max);
    }

    private static void AddStructure(List<AnalysisFact> facts, AvcCatalog catalog, AvcTrackTotals totals, int examined)
    {
        if (examined == 0) return;
        const string Basis = "measured over the samples scanned";

        var interval = KeyInterval(totals);
        if (interval is { } span)
        {
            facts.Add(new AnalysisFact("gop", "keyframe interval", span.Min == span.Max ? $"{span.Typical} samples" : $"typical {span.Typical}, from {span.Min} to {span.Max} samples",
                $"distance between consecutive IDR pictures and recovery-point I pictures in decoding order; {Basis}"));
        }
        else
        {
            facts.Add(new AnalysisFact("gop", "keyframe interval", "no second keyframe in the samples scanned", Basis));
        }

        if (totals.B > 0)
        {
            facts.Add(new AnalysisFact("gop", "max consecutive B-frames", Fmt.Dec(totals.MaxBRun), $"longest run of B pictures in decoding order; {Basis}"));
            facts.Add(new AnalysisFact("gop", "B-pyramid", AvcNames.YesNo(totals.PyramidSeen), $"a B picture is itself used as a reference (nal_ref_idc is not 0); {Basis}"));
        }

        var reorder = $"{totals.MaxReorderDepth}";
        var reorderMeaning = "most pictures decoded earlier but shown later than one picture, from the picture order counts; measured over the samples scanned";
        if (catalog.First?.Vui is { } vui)
        {
            // The declared limit is shown only when the bitstream restriction of the VUI was read.
            if (!vui.Has(AvcVuiPart.Restriction))
            {
                reorder += $" (what the VUI declares is {NotReadable})";
                reorderMeaning += "; " + NotReadableMeaning;
            }
            else if (vui.BitstreamRestriction)
            {
                reorder += $" (the VUI declares {vui.MaxNumReorderFrames})";
            }
        }
        facts.Add(new AnalysisFact("gop", "reorder depth", reorder, reorderMeaning));

        if (totals.RecoverySamples > 0)
            facts.Add(new AnalysisFact("gop", "recovery points", Fmt.Dec(totals.RecoverySamples), "samples with a recovery-point SEI: random access points that are not IDR pictures (open GOP or gradual refresh)"));
        if (totals.Mmco5Samples > 0)
            facts.Add(new AnalysisFact("gop", "mmco 5", Fmt.Dec(totals.Mmco5Samples), "pictures that reset the reference marking and the picture order count with memory management operation 5"));
    }

    // Container level

    private static void AddContainer(List<AnalysisFact> facts, IReadOnlyList<AvcEntryState> entries, AvcCatalog catalog, AvcTrackTotals totals,
        AvcHistory history, string scanned)
    {
        var types = new List<string>(2);
        var lengths = new List<string>(2);
        var spsCount = 0;
        var ppsCount = 0;
        var unusable = 0;
        foreach (var entry in entries)
        {
            if (!entry.Handled) continue;
            if (!types.Contains(entry.Info.Type)) types.Add(entry.Info.Type);
            // Only a declared size is a size of the file. A hypothesis has its own facts and is never listed here.
            var length = entry.Framing.IsDeclared ? $"{entry.Framing.LengthSize} bytes" : "not declared";
            if (!lengths.Contains(length)) lengths.Add(length);
            if (entry.Config is not { } config)
            {
                if (entry.ConfigPayload is not null) unusable++;
                continue;
            }
            spsCount += config.SpsList.Count;
            ppsCount += config.PpsList.Count;
        }

        if (types.Count > 0)
            facts.Add(new AnalysisFact("container", "sample entry", string.Join(", ", types), "four-character code of the sample entry; avc3/avc4 allow parameter sets inside the samples, avc1/avc2 do not"));
        if (lengths.Count > 0)
            facts.Add(new AnalysisFact("container", "nal length size", string.Join(", ", lengths),
                "lengthSizeMinusOne + 1 of the avcC record: bytes of the length field in front of each NAL unit" + UnparsedClauses(entries)));

        var inband = totals.InbandSetSamples;
        facts.Add(new AnalysisFact("container", "parameter sets",
            $"avcC: {spsCount} SPS, {ppsCount} PPS; " + (inband > 0 ? $"also inside {N(inband)} sample(s)" : "none inside the samples"),
            "where the decoder gets its parameter sets from; counted over the samples scanned"
            + (unusable > 0 ? $"; the avcC of {unusable} sample {(unusable == 1 ? "entry" : "entries")} is not counted: it is too short or its version is not 1, so nothing is taken from it" : "")));

        facts.Add(new AnalysisFact("container", "access unit delimiters", totals.AudSamples > 0 ? $"in {N(totals.AudSamples)} sample(s)" : "none",
            "NAL type 9; optional in MP4, normally absent"));
        facts.Add(new AnalysisFact("container", "nal unit types", AvcNalMask.Describe(totals.NalUnion), "kinds of NAL unit seen in the samples scanned"));

        var sei = new List<string>(8);
        for (var type = 0; type < 64; type++)
        {
            if ((totals.SeiTypes & (1UL << type)) == 0) continue;
            sei.Add($"{AvcNames.SeiPayloadType(type) ?? "payload type"} ({type})");
        }
        if ((totals.SeiHdrTypes & 1) != 0) sei.Add($"{AvcNames.SeiPayloadType(AvcSeiParser.MasteringDisplayColourVolume)} ({AvcSeiParser.MasteringDisplayColourVolume})");
        if ((totals.SeiHdrTypes & 2) != 0) sei.Add($"{AvcNames.SeiPayloadType(AvcSeiParser.ContentLightLevelInfo)} ({AvcSeiParser.ContentLightLevelInfo})");
        if ((totals.SeiHdrTypes & 4) != 0) sei.Add($"{AvcNames.SeiPayloadType(AvcSeiParser.AlternativeTransfer)} ({AvcSeiParser.AlternativeTransfer})");
        if (totals.SeiOther) sei.Add("other types");
        if (sei.Count > 0)
            facts.Add(new AnalysisFact("container", "sei messages", string.Join(", ", sei), "payload types of the SEI messages seen in the samples scanned"));
        if (totals.Atsc1Captions)
            facts.Add(new AnalysisFact("container", "closed captions", "ATSC A/53 caption data (GA94)", "ITU-T T.35 SEI message with the ATSC GA94 identifier"));
        var ids = history.UserData;
        if (ids.Count > 0)
        {
            var several = ids.Count > 1 || history.UserDataTruncated;
            facts.Add(new AnalysisFact("container", "user data", string.Join(", ", ids.Select(static id => id.Uuid)) + (history.UserDataTruncated ? " and more" : ""),
                (several ? "UUIDs of user_data_unregistered SEI messages that are not x264's" : "UUID of a user_data_unregistered SEI message that is not x264's") + scanned));
        }
    }

    // VUI

    /// <summary>
    /// The VUI facts describe the SPS of the first colour run: the SPS the samples use, not merely the first one the track holds. With
    /// several runs they say which one they describe, and colour gets one fact per run. When no sample said which SPS is in force
    /// (none was scanned, or none could be decoded) the first SPS the track holds is described, as a declaration of where it stands.
    /// A field the VUI ends before is "not readable": it is neither shown nor called absent.
    /// </summary>
    private static void AddVui(List<AnalysisFact> facts, AvcCatalog catalog, AvcHistory history, string scanned)
    {
        var runs = history.Colour.Runs();
        AvcSps sps;
        string basis;
        string tail;
        if (runs.Count > 0)
        {
            sps = runs[0].Value.Sps;
            basis = VuiBasis(catalog, sps);
            tail = (runs.Count > 1 ? $"; from the first of {HowMany(runs.Count, history.Colour.Truncated)} colour runs, {runs[0].Span.Text}" : "") + scanned;
        }
        else
        {
            if (catalog.Items.Count == 0) return;
            var item = catalog.Items[0];
            sps = item.Sps;
            basis = item.InBand ? "from the VUI of the first in-band SPS" : "from the VUI of the SPS in the avcC box";
            tail = item.InBand ? scanned : "";
        }

        if (sps.Vui is not { } vui)
        {
            facts.Add(new AnalysisFact("vui", "vui", "absent", "vui_parameters_present_flag is 0 or the VUI could not be read" + tail));
            if (runs.Count > 1) AddColourRuns(facts, runs, scanned);
            return;
        }

        void Unreadable(string name) => facts.Add(new AnalysisFact("vui", name, NotReadable, NotReadableMeaning + tail));

        facts.Add(new AnalysisFact("vui", "vui", "present", basis + tail));
        if (!vui.Has(AvcVuiPart.Timing))
        {
            Unreadable("frame rate");
        }
        else if (vui.TimingInfoPresent && vui.FramesPerSecond > 0)
        {
            facts.Add(new AnalysisFact("vui", "frame rate", $"{Num(vui.FramesPerSecond)} fps",
                $"time_scale {vui.TimeScale} / (2 x num_units_in_tick {vui.NumUnitsInTick}), fixed_frame_rate_flag {(vui.FixedFrameRate ? 1 : 0)}; {basis}{tail}"));
        }
        if (!vui.Has(AvcVuiPart.AspectRatio))
        {
            Unreadable("sample aspect ratio");
        }
        else if (vui.AspectRatioInfoPresent)
        {
            var ratio = vui.AspectRatioIdc == 255 ? $"{vui.SarWidth}:{vui.SarHeight}"
                : AvcNames.SampleAspectRatio(vui.AspectRatioIdc) is { } sar ? $"{sar.Width}:{sar.Height}" : $"reserved ({vui.AspectRatioIdc})";
            facts.Add(new AnalysisFact("vui", "sample aspect ratio", ratio, $"aspect_ratio_idc {vui.AspectRatioIdc}; {basis}{tail}"));
        }

        if (runs.Count > 1)
        {
            AddColourRuns(facts, runs, scanned);
        }
        else if (!vui.Has(AvcVuiPart.SignalType))
        {
            Unreadable("colour description");
            Unreadable("colour range");
        }
        else if (vui.VideoSignalTypePresent)
        {
            if (vui.ColourDescriptionPresent)
            {
                facts.Add(new AnalysisFact("vui", "colour description",
                    $"{ColorCodes.PrimariesName(vui.ColourPrimaries)}; {ColorCodes.TransferName(vui.TransferCharacteristics)}; {ColorCodes.MatrixName(vui.MatrixCoefficients)}",
                    $"colour_primaries {vui.ColourPrimaries}, transfer_characteristics {vui.TransferCharacteristics}, matrix_coefficients {vui.MatrixCoefficients} (ITU-T H.273); {basis}{tail}"));
            }
            else
            {
                facts.Add(new AnalysisFact("vui", "colour description", NotDeclared, $"video_signal_type_present_flag is 1 but colour_description_present_flag is 0; {basis}{tail}"));
            }
            facts.Add(new AnalysisFact("vui", "colour range", vui.FullRange ? "full" : "limited", $"video_full_range_flag {(vui.FullRange ? 1 : 0)}; {basis}{tail}"));
        }
        else
        {
            facts.Add(new AnalysisFact("vui", "colour description", NotDeclared, NoSignalTypeMeaning + tail));
        }

        if (!vui.Has(AvcVuiPart.ChromaLocation))
            Unreadable("chroma sample location");
        else if (vui.ChromaLocInfoPresent)
            facts.Add(new AnalysisFact("vui", "chroma sample location", $"top field {vui.ChromaSampleLocTop}, bottom field {vui.ChromaSampleLocBottom}", basis + tail));

        if (!vui.Has(AvcVuiPart.Restriction))
        {
            Unreadable("bitstream restriction");
        }
        else
        {
            facts.Add(new AnalysisFact("vui", "bitstream restriction",
                vui.BitstreamRestriction ? $"max_num_reorder_frames {vui.MaxNumReorderFrames}, max_dec_frame_buffering {vui.MaxDecFrameBuffering}" : "absent",
                (vui.BitstreamRestriction ? basis : "bitstream_restriction_flag is 0: a decoder has to assume the worst case for output delay") + tail));
        }

        if (!vui.Has(AvcVuiPart.Hrd))
        {
            Unreadable("hrd parameters");
        }
        else
        {
            var hrd = vui.NalHrd is not null && vui.VclHrd is not null ? "NAL and VCL" : vui.NalHrd is not null ? "NAL" : vui.VclHrd is not null ? "VCL" : "absent";
            facts.Add(new AnalysisFact("vui", "hrd parameters", hrd, basis + tail));
        }

        if (!vui.Has(AvcVuiPart.PicStruct))
            Unreadable("pic_struct");
        else if (vui.PicStructPresent)
            facts.Add(new AnalysisFact("vui", "pic_struct", "present in picture timing SEI", $"pic_struct_present_flag is 1; {basis}{tail}"));
    }

    /// <summary>Where the SPS the facts describe comes from. The wording for the first SPS of the track is the one these facts always had.</summary>
    private static string VuiBasis(AvcCatalog catalog, AvcSps sps)
    {
        var items = catalog.Items;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!ReferenceEquals(item.Sps, sps) && !(item.Sps.Raw ?? []).AsSpan().SequenceEqual(sps.Raw ?? [])) continue;
            if (i == 0) return item.InBand ? "from the VUI of the first in-band SPS" : "from the VUI of the SPS in the avcC box";
            return $"from the VUI of the {item.Origin}";
        }
        return "from the VUI of the SPS these samples use";
    }

    /// <summary>One fact per colour run. A part the stream does not declare reads "not declared"; a default a decoder would use is never shown as a value.</summary>
    private static void AddColourRuns(List<AnalysisFact> facts, List<AvcHistoryRun<AvcColourKey>> runs, string scanned)
    {
        const string Basis = "from the VUI of the SPS in force for these samples";
        foreach (var run in runs)
        {
            var colour = run.Value.Vui;
            string value;
            string meaning;
            if (colour.Cut)
            {
                value = NotReadable;
                meaning = NotReadableMeaning;
            }
            else if (!colour.VuiPresent)
            {
                value = NotDeclared;
                meaning = "the SPS in force for these samples has no VUI: the stream declares neither colour description nor range";
            }
            else if (!colour.SignalTypePresent)
            {
                value = NotDeclared;
                meaning = NoSignalTypeMeaning;
            }
            else
            {
                var full = colour.FullRange == true;
                var range = full ? "full range" : "limited range";
                if (colour.DescriptionPresent && colour.Primaries is { } primaries && colour.Transfer is { } transfer && colour.Matrix is { } matrix)
                {
                    value = $"{ColorCodes.PrimariesName(primaries)}; {ColorCodes.TransferName(transfer)}; {ColorCodes.MatrixName(matrix)}; {range}";
                    meaning = $"colour_primaries {primaries}, transfer_characteristics {transfer}, matrix_coefficients {matrix} (ITU-T H.273), video_full_range_flag {(full ? 1 : 0)}; {Basis}";
                }
                else
                {
                    value = $"{NotDeclared}; {NotDeclared}; {NotDeclared}; {range}";
                    meaning = $"video_signal_type_present_flag is 1 but colour_description_present_flag is 0, video_full_range_flag {(full ? 1 : 0)}; {Basis}";
                }
            }
            facts.Add(new AnalysisFact("vui", $"colour, {run.Span.Text}", value, meaning + scanned));
        }
    }

    // Colour and HDR SEI

    /// <summary>The HDR SEI values with the samples that carry them. A list with one run keeps the plain fact name; with more, each run is named by its samples.</summary>
    private static void AddHdr(List<AnalysisFact> facts, AvcHistory history, string scanned)
    {
        var mastering = history.Mastering.Runs();
        foreach (var run in mastering)
        {
            var value = run.Value;
            var parts = new List<string>(3);
            string[] names = ["G", "B", "R"];
            for (var i = 0; i < value.PrimariesX.Length && i < 3; i++)
                parts.Add($"{names[i]} ({Num(value.PrimariesX[i] * 0.00002)}, {Num(value.PrimariesY[i] * 0.00002)})");
            facts.Add(new AnalysisFact("hdr", RunName("mastering display", run.Span, mastering.Count),
                $"{Num(value.MinNits)} to {Num(value.MaxNits)} cd/m2; primaries {string.Join(" ", parts)}; white point ({Num(value.WhiteX * 0.00002)}, {Num(value.WhiteY * 0.00002)})",
                "mastering display colour volume SEI (payload 137); the primaries are listed in the order of the SEI syntax: green, blue, red" + scanned));
        }
        var light = history.ContentLight.Runs();
        foreach (var run in light)
        {
            facts.Add(new AnalysisFact("hdr", RunName("content light level", run.Span, light.Count),
                $"MaxCLL {run.Value.MaxContentLightLevel} cd/m2, MaxFALL {run.Value.MaxFrameAverageLightLevel} cd/m2",
                "content light level information SEI (payload 144)" + scanned));
        }
        var transfer = history.PreferredTransfer.Runs();
        foreach (var run in transfer)
        {
            facts.Add(new AnalysisFact("hdr", RunName("alternative transfer", run.Span, transfer.Count), $"{ColorCodes.TransferName(run.Value)} ({run.Value})",
                "preferred_transfer_characteristics of the alternative transfer characteristics SEI (payload 147)" + scanned));
        }
    }

    private static string RunName(string name, SampleSpan span, int runs) => runs == 1 ? name : $"{name}, {span.Text}";

    /// <summary>The number of runs of a list; a list that stopped at its limit holds fewer than the samples have, and the number says so.</summary>
    private static string HowMany(int runs, bool truncated) => truncated ? $"more than {Fmt.Dec(runs)}" : Fmt.Dec(runs);

    // Parameter-set history

    /// <summary>Which samples each parameter-set generation is in force for. Only said when there is more than one stretch: a single one is the whole scan.</summary>
    private static void AddHistory(List<AnalysisFact> facts, AvcHistory history, string scanned)
    {
        var runs = history.Epochs.Runs();
        if (runs.Count <= 1) return;
        foreach (var run in runs)
        {
            facts.Add(new AnalysisFact(HistoryGroup, $"configuration {Fmt.Dec(run.Value + 1L)}", run.Span.Text,
                "parameter-set generation in force for these samples; see the configurations below" + scanned));
        }
    }

    // Producer

    /// <summary>
    /// The x264 settings text. The facts describe the first text; when the stream carries several, each of them says so and every
    /// further text gets a fact of its own, so that no setting reads as valid for the whole track.
    /// </summary>
    private static void AddProducer(List<AnalysisFact> facts, AvcHistory history, string scanned)
    {
        var texts = history.EncoderTexts.Runs();
        if (texts.Count == 0) return;
        const string Basis = "from the encoder settings string in an SEI user_data_unregistered message (x264 UUID dc45e9bd-e6d9-48b7-962c-d820d923eeef)";
        const string Unread = "; the text could not be read in detail";

        var first = texts[0];
        var tail = (texts.Count > 1 ? $"; from the first of {HowMany(texts.Count, history.EncoderTexts.Truncated)} encoder texts, {first.Span.Text}" : "")
            + (first.Value.Cut ? CutTextMark : "") + scanned;
        if (AvcX264Info.Parse(first.Value.Text) is { } info)
        {
            facts.Add(new AnalysisFact("producer", "producer", $"x264 core {info.Core}", Basis + tail));
            if (info.Revision.Length > 0) facts.Add(new AnalysisFact("producer", "revision", info.Revision, Basis + tail));
            if (info.Options.Length > 0)
                facts.Add(new AnalysisFact("producer", "options", info.Options.Length <= MaxOptionsText ? info.Options : info.Options[..MaxOptionsText] + "...", Basis + tail));
            foreach (var pair in info.Settings)
            {
                if (!X264Settings.TryGetValue(pair.Key, out var description)) continue;
                facts.Add(new AnalysisFact("x264", pair.Key, pair.Value, $"{description}; from the encoder settings string in the SEI user data{tail}"));
            }
        }
        else
        {
            facts.Add(new AnalysisFact("producer", "producer", "x264", Basis + Unread + tail));
        }

        for (var i = 1; i < texts.Count; i++)
        {
            var run = texts[i];
            var further = AvcX264Info.Parse(run.Value.Text);
            facts.Add(new AnalysisFact("producer", $"producer, {run.Span.Text}", further is null ? "x264" : $"x264 core {further.Core}",
                Basis + (further is null ? Unread : "") + (run.Value.Cut ? CutTextMark : "") + scanned));
        }
    }
}
