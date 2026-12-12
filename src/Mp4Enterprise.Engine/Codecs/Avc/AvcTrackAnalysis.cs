using System.Globalization;
using System.Text;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// What the scan learned about one H.264 track: a compact observation per sample, the parameter-set generations, facts and the colour description.
/// Immutable once built; <see cref="DescribeSample"/> and <see cref="DescribeEpoch"/> re-read bytes and never touch shared state.
/// </summary>
internal sealed class AvcTrackAnalysis : ITrackAnalysis
{
    /// <summary>Parameter-set changes replayed to rebuild the sets of a sample or a generation; older changes are not applied, and the page says so.</summary>
    public const int DefaultMaxChain = 4096;
    /// <summary>Stretches of samples named in the opening note of a generation.</summary>
    private const int MaxListedRuns = 8;
    private const int SliceWindow = 4096;
    private const int ParameterSetWindow = 16_384;
    private const int SeiWindow = 65_536;

    private readonly TrackInfo track;
    private readonly IReadOnlyList<AvcEntryState> entries;
    private readonly AvcEpochTable epochs;
    private readonly AvcObservationStore obs;
    private readonly bool anyHypothesis;
    private readonly int maxChain;
    private readonly List<AvcHistoryRun<int>> epochRuns;
    private readonly bool epochRunsTruncated;

    public AvcTrackAnalysis(TrackInfo track, IReadOnlyList<AvcEntryState> entries, AvcEpochTable epochs, AvcObservationStore obs,
        AvcTrackTotals totals, IReadOnlyList<AnalysisFact> facts, BitstreamColorEvidence? color, AvcFingerprint fingerprint, AvcHistory history,
        int maxChain = DefaultMaxChain)
    {
        this.track = track;
        this.entries = entries;
        this.epochs = epochs;
        this.obs = obs;
        this.maxChain = Math.Max(maxChain, 1);
        epochRuns = history.Epochs.Runs();
        epochRunsTruncated = history.Epochs.Truncated;
        Totals = totals;
        Facts = facts;
        Color = color;
        Fingerprint = fingerprint;
        foreach (var entry in entries)
            if (entry.Framing.IsHypothesised) anyHypothesis = true;
    }

    /// <summary>How the NAL length size of a sample entry (counted from 1) is known; the default state for an entry the track does not have.</summary>
    public AvcFraming FramingOf(int description) => EntryOf(description)?.Framing ?? default;

    /// <summary>The framing of the sample's entry when its NAL length size is a hypothesis of the tool; null when it is declared or there is none.</summary>
    private AvcFraming? HypothesisAt(int sample)
    {
        if (!anyHypothesis || (uint)sample >= (uint)track.Index.Count) return null;
        var entry = EntryOf(track.Index.DescriptionIndex(sample));
        return entry is not null && entry.Framing.IsHypothesised ? entry.Framing : null;
    }

    public string Codec => "avc";
    public int SamplesAnalyzed => obs.Examined;
    public int EpochCount => epochs.Count;
    public IReadOnlyList<AnalysisFact> Facts { get; }
    public BitstreamColorEvidence? Color { get; }
    public AvcFingerprint Fingerprint { get; }
    public AvcTrackTotals Totals { get; }

    /// <summary>
    /// The picture type of a sample that was parsed under a hypothesised NAL length size is a guess. Whoever builds tags or patterns from the
    /// head would show it as a fact, so the head withholds the type; <see cref="KindLabel"/> gives it with its question mark.
    /// </summary>
    public ObservationHead HeadAt(int sample)
    {
        var head = obs.Head(sample);
        return head.Examined && head.Kind != SampleKind.Unknown && HypothesisAt(sample) is not null ? head with { Kind = SampleKind.Unknown } : head;
    }

    public string KindLabel(int sample)
    {
        var head = obs.Head(sample);
        if (!head.Examined) return "?";
        var label = head.Kind switch
        {
            SampleKind.Idr => "IDR",
            SampleKind.I => "I",
            SampleKind.P => "P",
            SampleKind.B => "B",
            SampleKind.Other => "other",
            _ => "?"
        };
        return label != "?" && HypothesisAt(sample) is not null ? label + "?" : label;
    }

    public string Summary(int sample)
    {
        if (!obs.Head(sample).Examined) return "";
        var summary = SummaryOf(sample);
        if (HypothesisAt(sample) is null) return summary;
        return summary.Length > 0 ? "assumed framing; " + summary : "assumed framing";
    }

    private string SummaryOf(int sample)
    {
        var pic = obs.PicFlags(sample);
        var text = new StringBuilder(64);

        void Part(string value)
        {
            if (text.Length > 0) text.Append(", ");
            text.Append(value);
        }

        if ((pic & AvcPicFlags.HasPicture) != 0)
        {
            Part("frame_num " + Fmt.Dec(obs.FrameNum(sample)));
            Part("POC " + Fmt.Dec(obs.Poc(sample)));
        }
        var slices = obs.Slices(sample);
        if (slices > 0) Part(slices == 1 ? "1 slice" : Fmt.Dec(slices) + " slices");
        var refs = obs.Refs(sample);
        int l0 = refs & 15, l1 = refs >> 4;
        if (l0 + l1 > 0) Part(l1 > 0 ? $"refs {Fmt.Dec(l0)}+{Fmt.Dec(l1)}" : "refs " + Fmt.Dec(l0));
        if ((pic & AvcPicFlags.Field) != 0)
            Part((pic & AvcPicFlags.FieldPair) != 0 ? "field pair" : (pic & AvcPicFlags.Bottom) != 0 ? "bottom field" : "top field");
        if ((pic & AvcPicFlags.Mbaff) != 0) Part("MBAFF");
        if ((pic & AvcPicFlags.Recovery) != 0) Part("recovery point");
        if ((pic & AvcPicFlags.Mmco5) != 0) Part("MMCO 5");
        return text.ToString();
    }

    // Parameter-set generations

    public void DescribeEpoch(int epoch, FieldRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        if ((uint)epoch >= (uint)epochs.Count)
        {
            recorder.Note($"parameter set generation {Fmt.Dec(epoch + 1L)} does not exist; the track has {Fmt.Dec(epochs.Count)}");
            return;
        }

        var generation = epochs[epoch];
        var entry = EntryOf(generation.Entry);
        recorder.Note($"parameter set generation {Fmt.Dec(epoch + 1L)} of {Fmt.Dec(epochs.Count)}, {UsedBy(epoch, generation)}");
        if (entry is not null && entry.Framing.IsHypothesised)
            recorder.Note($"The samples of this entry were parsed with an undeclared NAL length size of {Fmt.Dec(entry.Framing.LengthSize)} bytes.");

        if (entry?.ConfigPayload is { } payload)
        {
            if (entry.Config is null)
                recorder.Note("the avcC box of this sample entry is too short or its version is not 1, so the analysis took neither a NAL length size nor parameter sets from it; its bytes are shown as a version 1 record would be read");
            recorder.Enter("avcC", "AVC decoder configuration", entry.ConfigOffset, payload.Length, "",
                $"in the {entry.Info.Type} sample entry (description {entry.Info.DescriptionIndex})");
            AvcDecoderConfig.Parse(payload, entry.ConfigOffset, recorder, entry.Info.Type);
            recorder.Leave();
        }
        else
        {
            recorder.Note(entry is null ? "this generation belongs to no known sample entry" : $"the {entry.Info.Type} sample entry has no avcC box");
        }

        DescribeInbandSets(epoch, entry, recorder);
    }

    /// <summary>The stretches of samples the generation is in force for, as far as the scan recorded them: the first few, then how many more.</summary>
    private string UsedBy(int epoch, AvcEpoch generation)
    {
        var parts = new List<string>(MaxListedRuns);
        var more = 0;
        foreach (var run in epochRuns)
        {
            if (run.Value != epoch) continue;
            if (parts.Count == MaxListedRuns) more++;
            else parts.Add("used by " + run.Span.Text);
        }
        if (parts.Count == 0)
        {
            return generation.FirstSample >= 0
                ? $"first used by sample {Fmt.Dec(generation.FirstSample + 1L)}"
                : "not used by any sample that was scanned";
        }
        var text = string.Join(", ", parts);
        if (more > 0) text += $" and {Fmt.Dec(more)} more";
        // A list that stopped at its limit says nothing about what came after: the stretches named here need not be all.
        if (epochRunsTruncated) text += "; the list of parameter-set changes stopped at its limit, so later stretches are not named";
        return text;
    }

    private void DescribeInbandSets(int epoch, AvcEntryState? entry, FieldRecorder recorder)
    {
        var chain = epochs.Chain(epoch);
        var from = Math.Max(0, chain.Count - maxChain);
        var context = entry?.Config?.Sets.Clone() ?? new AvcParameterSets();
        var inband = new AvcParameterSets();
        var any = false;
        for (var i = from; i < chain.Count; i++)
        {
            foreach (var set in chain[i].Added)
            {
                if (set.Raw.Length == 0) continue;
                any = true;
                if (set.IsSps)
                {
                    var sps = set.Sps ?? AvcParameterSetParser.ParseSps(set.Raw, set.Offset);
                    context.Set(sps);
                    inband.Set(sps);
                }
                else
                {
                    var pps = AvcParameterSetParser.ParsePps(set.Raw, set.Offset, context);
                    context.Set(pps);
                    inband.Set(pps);
                }
            }
        }

        if (!any)
        {
            recorder.Note("no parameter sets arrived inside the samples");
            return;
        }
        if (from > 0) recorder.Note($"only the {Fmt.Dec(maxChain)} most recent parameter set changes are replayed");
        // With older changes left out, a set that last changed before them is missing here: the list is not called "in force".
        recorder.Note(from > 0
            ? $"parameter sets that arrived inside the samples in the {maxChain.ToString("N0", CultureInfo.InvariantCulture)} most recent changes (older changes are not replayed, so this list may be incomplete)"
            : "parameter sets that arrived inside the samples and are in force in this generation (the latest of each id)");
        foreach (var sps in inband.AllSps()) DescribeStoredSet(recorder, sps.Raw, sps.Offset, true, context);
        foreach (var pps in inband.AllPps()) DescribeStoredSet(recorder, pps.Raw, pps.Offset, false, context);
    }

    private static void DescribeStoredSet(FieldRecorder recorder, byte[]? raw, long offset, bool isSps, AvcParameterSets context)
    {
        if (raw is null || raw.Length == 0) return;
        recorder.Enter("nal", isSps ? "In-band sequence parameter set" : "In-band picture parameter set", offset, raw.Length, "", AvcNal.Name(AvcNal.TypeOf(raw[0])));
        AvcNal.RecordHeader(recorder, raw[0], offset);
        recorder.Enter(isSps ? "sps" : "pps", isSps ? "Sequence parameter set" : "Picture parameter set", offset + 1, raw.Length - 1);
        if (isSps) AvcParameterSetParser.ParseSps(raw, offset, recorder);
        else AvcParameterSetParser.ParsePps(raw, offset, context, recorder);
        recorder.Leave();
        recorder.Leave();
    }

    private AvcEntryState? EntryOf(int description) => description >= 1 && description <= entries.Count ? entries[description - 1] : null;

    // One sample

    public void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(recorder);

        var index = track.Index;
        if ((uint)sample >= (uint)index.Count)
        {
            recorder.Note($"sample {Fmt.Dec(sample + 1L)} does not exist; the track has {Fmt.Dec(index.Count)}");
            return;
        }

        var entry = EntryOf(index.DescriptionIndex(sample));
        if (entry is null || !entry.Handled)
        {
            recorder.Note("this sample uses a sample entry that is not H.264 (avc1, avc2, avc3 or avc4); its bytes are not decoded here");
            return;
        }

        var offset = index.Offset(sample);
        var size = (long)index.Size(sample);
        if (size == 0)
        {
            recorder.Note("the sample is empty (size 0)");
            return;
        }
        if (offset < 0 || offset >= source.Length)
        {
            recorder.Note("the sample lies beyond the end of the file");
            return;
        }

        var framing = entry.Framing;
        if (!framing.HasSize)
        {
            recorder.Note(framing.IsUnknown
                ? "the sample entry of this sample does not declare a NAL length size, and trying 4, 2 and 1 bytes gave no single size that frames its samples; its NAL units are not listed"
                : "the sample entry of this sample does not declare a NAL length size and the analysis tried none for it; its NAL units are not listed");
            return;
        }
        if (framing.IsHypothesised)
            recorder.Note($"This sample was parsed with a NAL length size of {Fmt.Dec(framing.LengthSize)} bytes that the file does not declare; what follows rests on that guess.");

        var head = obs.Head(sample);
        // The generation of a sample is only known when the scan recorded it. For any other sample nothing but the sample entry is
        // certain, and the page says so before it shows a single field.
        if (!head.Examined)
            recorder.Note("This sample was not examined by the scan. It is decoded here with the parameter sets of its sample entry only; "
                + "parameter sets that arrived inside earlier samples are not applied, so slice fields may be wrong or missing.");
        var epoch = head.Examined ? head.Epoch : entry.BaseEpoch;
        var sets = entry.Config?.Sets.Clone() ?? new AvcParameterSets();
        AvcSps? seiSps = null;
        if ((uint)epoch < (uint)epochs.Count)
        {
            var chain = epochs.Chain(epoch);
            for (var i = Math.Max(0, chain.Count - maxChain); i < chain.Count; i++)
            {
                foreach (var set in chain[i].Added)
                {
                    if (set.Raw.Length == 0) continue;
                    if (set.IsSps) sets.Set(set.Sps ?? AvcParameterSetParser.ParseSps(set.Raw, set.Offset));
                    else sets.Set(AvcParameterSetParser.ParsePps(set.Raw, set.Offset, sets));
                }
            }
            if (chain.Count > maxChain)
                recorder.Note($"only the {Fmt.Dec(maxChain)} most recent parameter set changes are replayed to read this sample"
                    + "; a parameter set that last changed before those is shown as the sample entry has it, or is missing, and may not be the one in force");
            seiSps = epochs[epoch].Sps;
        }
        seiSps ??= FirstSps(sets);

        new SampleReader(recorder, new PageReader(source), source.Length, sets, seiSps).Run(offset, size, framing.LengthSize);
    }

    private static AvcSps? FirstSps(AvcParameterSets sets)
    {
        foreach (var sps in sets.AllSps()) return sps;
        return null;
    }

    /// <summary>Walks the length-prefixed NAL units of one sample and records them, reading no more than a bounded window of each.</summary>
    private sealed class SampleReader(FieldRecorder recorder, PageReader pages, long fileLength, AvcParameterSets sets, AvcSps? seiSps)
    {
        private readonly AvcSliceHeader slice = new();
        private readonly AvcSeiInfo sei = new();
        private byte[] raw = [];
        private byte[] rbsp = [];
        private int[] removals = [];

        public void Run(long offset, long size, int lengthSize)
        {
            Span<byte> head = stackalloc byte[16];
            Span<byte> prefix = stackalloc byte[4];
            Span<byte> first = stackalloc byte[1];

            var headLength = pages.Read(offset, head[..(int)Math.Min(head.Length, size)]);
            if (AvcAccessUnitWalker.LooksLikeAnnexB(head[..headLength], lengthSize, size))
            {
                recorder.Note("the sample starts with an Annex B start code (00 00 01) instead of a NAL length: it is not a valid MP4 sample, so its NAL units are not listed");
                return;
            }

            long position = 0;
            var number = 0;
            while (position < size && !recorder.IsFull)
            {
                if (number == AvcAccessUnitWalker.MaxNalsPerSample)
                {
                    recorder.Note($"the sample holds more than {Fmt.Dec(number)} NAL units; the rest are not shown");
                    return;
                }

                var remaining = size - position;
                if (remaining < lengthSize)
                {
                    recorder.Note($"{Fmt.Dec(remaining)} stray byte(s) end the sample: too few for a {Fmt.Dec(lengthSize)}-byte NAL length");
                    return;
                }
                var lengthOffset = offset + position;
                if (pages.Read(lengthOffset, prefix[..lengthSize]) < lengthSize)
                {
                    recorder.Note("the file ends inside this sample; the rest of it cannot be shown");
                    return;
                }

                number++;
                var declared = (long)AvcNal.ReadLength(prefix, lengthSize);
                var body = remaining - lengthSize;
                var nalOffset = lengthOffset + lengthSize;
                var title = "NAL unit " + Fmt.Dec(number);

                if (declared == 0)
                {
                    recorder.Enter("nal", title, lengthOffset, lengthSize, "", "zero length");
                    recorder.Number("length", "length", 0, lengthOffset, lengthSize, "zero: a NAL unit needs at least its header byte");
                    recorder.Leave();
                    position += lengthSize;
                    continue;
                }

                var inSample = Math.Min(declared, body);
                if (Math.Min(inSample, fileLength - nalOffset) <= 0 || pages.Read(nalOffset, first) < 1)
                {
                    recorder.Enter("nal", title, lengthOffset, lengthSize, "", "beyond the end of the file");
                    recorder.Number("length", "length", (ulong)declared, lengthOffset, lengthSize);
                    recorder.Leave();
                    recorder.Note("the file ends before this NAL unit starts");
                    return;
                }

                var type = AvcNal.TypeOf(first[0]);
                var wanted = (int)Math.Min(Math.Min(inSample, fileLength - nalOffset), WindowFor(type));
                Reserve(wanted);
                var got = pages.Read(nalOffset, raw.AsSpan(0, wanted));
                if (got < 1)
                {
                    recorder.Note("the file ends before this NAL unit starts");
                    return;
                }

                recorder.Enter("nal", title, lengthOffset, (int)Math.Min(lengthSize + inSample, int.MaxValue), "", AvcNal.Name(type));
                recorder.Number("length", "length", (ulong)declared, lengthOffset, lengthSize,
                    declared > body ? $"runs {Fmt.Dec(declared - body)} byte(s) past the end of the sample" : null);
                AvcNal.RecordHeader(recorder, raw[0], nalOffset);
                Content(type, AvcNal.RefIdcOf(raw[0]), got, declared, nalOffset);
                recorder.Leave();

                if (declared > body)
                {
                    recorder.Note($"this NAL unit declares {Fmt.Dec(declared)} bytes but only {Fmt.Dec(body)} are left in the sample; the sample ends here");
                    return;
                }
                position += lengthSize + declared;
            }
        }

        private static int WindowFor(int type) => type switch
        {
            AvcNal.Slice or AvcNal.IdrSlice => SliceWindow,
            AvcNal.Sps or AvcNal.Pps or AvcNal.SpsExtension or AvcNal.SubsetSps => ParameterSetWindow,
            AvcNal.Sei => SeiWindow,
            AvcNal.AccessUnitDelimiter => 2,
            _ => 1
        };

        private void Reserve(int wanted)
        {
            if (raw.Length >= wanted) return;
            var size = Math.Max(wanted, SliceWindow);
            raw = new byte[size];
            rbsp = new byte[size];
            removals = new int[size / 2 + 1];
        }

        private void Content(int type, int refIdc, int got, long declared, long nalOffset)
        {
            switch (type)
            {
                case AvcNal.Slice:
                case AvcNal.IdrSlice:
                    Slice(type, refIdc, got, nalOffset);
                    break;
                case AvcNal.Sps:
                case AvcNal.Pps:
                    ParameterSet(type == AvcNal.Sps, got, declared, nalOffset);
                    break;
                case AvcNal.Sei:
                    Sei(got, declared, nalOffset);
                    break;
                case AvcNal.AccessUnitDelimiter when got >= 2:
                    recorder.Enter("aud", "Access unit delimiter", nalOffset + 1, 1);
                    var primary = raw[1] >> 5;
                    recorder.Bits("primary_pic_type", "primary_pic_type", (ulong)primary, nalOffset + 1, 0, 3, AvcNames.PrimaryPicType(primary));
                    recorder.Leave();
                    break;
            }
        }

        private void Slice(int type, int refIdc, int got, long nalOffset)
        {
            var payload = Math.Max(got - 1, 0);
            recorder.Enter("slice", "Slice header", nalOffset + 1, payload);
            var length = AvcNal.Unescape(raw.AsSpan(1, payload), rbsp, removals, out var removed);
            var status = AvcSliceParser.Parse(slice, rbsp.AsSpan(0, length), type, refIdc, sets, parseTail: true, recorder: recorder,
                baseOffset: nalOffset + 1, removals: removals.AsSpan(0, removed));
            switch (status)
            {
                case AvcSliceStatus.Incomplete:
                    recorder.Note("the slice header is cut short: the bytes read here end before the header does");
                    break;
                case AvcSliceStatus.Invalid:
                    recorder.Note(slice.Problem ?? "the slice header holds a value out of range");
                    break;
                case AvcSliceStatus.MissingPps:
                    recorder.Note($"the slice uses picture parameter set {Fmt.Dec(slice.PpsId)}, which is not known at this point, so the rest of its header cannot be read");
                    break;
                case AvcSliceStatus.MissingSps:
                    recorder.Note($"picture parameter set {Fmt.Dec(slice.PpsId)} refers to a sequence parameter set that is not known at this point, so the rest of the header cannot be read");
                    break;
            }
            recorder.Leave();
        }

        private void ParameterSet(bool isSps, int got, long declared, long nalOffset)
        {
            var nal = raw.AsSpan(0, got);
            var complete = got >= declared;
            recorder.Enter(isSps ? "sps" : "pps", isSps ? "Sequence parameter set" : "Picture parameter set", nalOffset + 1, Math.Max(got - 1, 0));
            if (isSps)
            {
                var parsed = AvcParameterSetParser.ParseSps(nal, nalOffset, recorder);
                if (complete) sets.Set(parsed);
            }
            else
            {
                var parsed = AvcParameterSetParser.ParsePps(nal, nalOffset, sets, recorder);
                if (complete) sets.Set(parsed);
            }
            if (!complete) recorder.Note($"only the first {Fmt.Dec(got)} of {Fmt.Dec(declared)} bytes of this NAL unit are read here");
            recorder.Leave();
        }

        private void Sei(int got, long declared, long nalOffset)
        {
            var payload = Math.Max(got - 1, 0);
            recorder.Enter("sei", "Supplemental enhancement information", nalOffset + 1, payload);
            var length = AvcNal.Unescape(raw.AsSpan(1, payload), rbsp, removals, out var removed);
            AvcSeiParser.Parse(sei, rbsp.AsSpan(0, length), seiSps, recorder, nalOffset + 1, removals.AsSpan(0, removed));
            if (got < declared) recorder.Note($"only the first {Fmt.Dec(got)} of {Fmt.Dec(declared)} bytes of this NAL unit are read here");
            recorder.Leave();
        }
    }
}
