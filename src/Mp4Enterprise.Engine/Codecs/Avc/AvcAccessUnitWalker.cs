using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Coding tools a stream was seen to use, collected from slice headers and parameter sets.</summary>
[Flags]
internal enum AvcFeature : uint
{
    None = 0,
    Cabac = 1u << 0,
    Cavlc = 1u << 1,
    Transform8x8 = 1u << 2,
    WeightedPrediction = 1u << 3,
    WeightedBipredExplicit = 1u << 4,
    WeightedBipredImplicit = 1u << 5,
    SliceGroups = 1u << 6,
    ArbitrarySliceOrder = 1u << 7,
    RedundantSlices = 1u << 8,
    MemoryManagement = 1u << 9,
    LongTermReference = 1u << 10,
    FieldPictures = 1u << 11,
    Mbaff = 1u << 12,
    BSlices = 1u << 13,
    PSlices = 1u << 14,
    SwitchingSlices = 1u << 15,
    DataPartitioning = 1u << 16,
    ConstrainedIntraPrediction = 1u << 17,
    ScalingMatrix = 1u << 18,
    Mmco5 = 1u << 19,
    TemporalDirect = 1u << 20,
    SpatialDirect = 1u << 21
}

/// <summary>Bits of the per-sample picture byte kept in the observation columns.</summary>
internal static class AvcPicFlags
{
    public const byte Field = 0x01;
    public const byte Bottom = 0x02;
    public const byte Mbaff = 0x04;
    public const byte Recovery = 0x08;
    public const byte Mmco5 = 0x10;
    public const byte FieldPair = 0x20;
    /// <summary>frame_num and POC of the sample are valid (a picture started in it).</summary>
    public const byte HasPicture = 0x40;
}

/// <summary>Bits of the per-sample NAL type mask.</summary>
internal static class AvcNalMask
{
    public const ushort Slice = 1 << 0;
    public const ushort Idr = 1 << 1;
    public const ushort Sei = 1 << 2;
    public const ushort Sps = 1 << 3;
    public const ushort Pps = 1 << 4;
    public const ushort Aud = 1 << 5;
    public const ushort EndOfSequence = 1 << 6;
    public const ushort EndOfStream = 1 << 7;
    public const ushort Filler = 1 << 8;
    public const ushort SpsExtension = 1 << 9;
    public const ushort Extension = 1 << 10;
    public const ushort Reserved = 1 << 11;
    public const ushort Partition = 1 << 12;

    public static ushort Of(int type) => type switch
    {
        AvcNal.Slice => Slice,
        AvcNal.IdrSlice => Idr,
        AvcNal.Sei => Sei,
        AvcNal.Sps => Sps,
        AvcNal.Pps => Pps,
        AvcNal.AccessUnitDelimiter => Aud,
        AvcNal.EndOfSequence => EndOfSequence,
        AvcNal.EndOfStream => EndOfStream,
        AvcNal.FillerData => Filler,
        AvcNal.SpsExtension => SpsExtension,
        AvcNal.Prefix or AvcNal.SubsetSps or AvcNal.DepthParameterSet or AvcNal.AuxiliarySlice or AvcNal.SliceExtension or AvcNal.SliceExtensionDepth => Extension,
        AvcNal.PartitionA or AvcNal.PartitionB or AvcNal.PartitionC => Partition,
        _ => Reserved
    };

    public static string Describe(ushort mask)
    {
        if (mask == 0) return "none";
        var parts = new List<string>(8);
        void Add(ushort bit, string name)
        {
            if ((mask & bit) != 0) parts.Add(name);
        }
        Add(Slice, "slice");
        Add(Idr, "IDR slice");
        Add(Partition, "data partition");
        Add(Sei, "SEI");
        Add(Sps, "SPS");
        Add(Pps, "PPS");
        Add(Aud, "AUD");
        Add(EndOfSequence, "end of sequence");
        Add(EndOfStream, "end of stream");
        Add(Filler, "filler");
        Add(SpsExtension, "SPS extension");
        Add(Extension, "SVC/MVC/depth");
        Add(Reserved, "reserved/unspecified");
        return string.Join(", ", parts);
    }
}

/// <summary>A parameter set that arrived inside a sample and changed what the decoder holds. <see cref="AfterPicture"/>: a picture of the same sample had already started.</summary>
internal readonly record struct AvcParamEvent(AvcSps? Sps, AvcPps? Pps, bool AfterPicture);

/// <summary>What the walker found in one sample; one instance is reused for every sample.</summary>
internal sealed class AvcSampleResult
{
    public SampleKind Kind { get; set; }
    public ObservationFlags Flags { get; set; }
    public ushort FrameNum { get; set; }
    public int Poc { get; set; }
    public int NalCount { get; set; }
    /// <summary>Number of VCL NAL units (slices) in the sample, capped at 255.</summary>
    public int SliceCount { get; set; }
    public ushort NalMask { get; set; }
    /// <summary>Low nibble: most active entries of reference list 0; high nibble: list 1 (each capped at 15).</summary>
    public byte Refs { get; set; }
    public byte PicFlags { get; set; }
    public int PictureCount { get; set; }
    /// <summary>The SPS in force for the first picture of the sample; null when no slice of the sample could be decoded.</summary>
    public AvcSps? Sps { get; set; }
    /// <summary>At least one slice names a PPS, or a PPS that names an SPS, that is not known: its header was not decoded.</summary>
    public bool Unresolved { get; set; }
    public bool Examined => (Flags & ObservationFlags.Examined) != 0;

    public void Reset()
    {
        Kind = SampleKind.Unknown;
        Flags = ObservationFlags.None;
        FrameNum = 0;
        Poc = 0;
        NalCount = 0;
        SliceCount = 0;
        NalMask = 0;
        Refs = 0;
        PicFlags = 0;
        PictureCount = 0;
        Sps = null;
        Unresolved = false;
    }
}

/// <summary>
/// Walks the NAL units of consecutive video samples and follows the decoder state they imply: parameter sets, picture boundaries
/// (7.4.1.2.4), frame_num continuity and picture order count (8.2.1). It judges nothing across samples that it cannot be sure of:
/// <c>certain</c> says whether the parameter sets it holds are known to be the ones the stream meant.
/// Nothing here throws on malformed bytes; every problem becomes an <see cref="AvcIssue"/> or an Incomplete mark.
/// </summary>
internal sealed class AvcAccessUnitWalker
{
    public const int MaxNalsPerSample = 16_384;
    /// <summary>How many bytes of a slice NAL unit (after the header byte) are examined; slice headers are a few dozen bytes.</summary>
    public const int SliceWindow = 4096;
    /// <summary>Parameter sets are a few hundred bytes; only this many bytes of a larger NAL unit are parsed (and kept).</summary>
    public const int MaxParameterSetBytes = 16_384;
    private const int MaxSeiBytes = 65_536;
    private const int MaxIssuesPerSample = 48;

    private struct PicKey
    {
        public uint FrameNum, PpsId, IdrPicId, PocLsb;
        public int DeltaPocBottom, DeltaPoc0, DeltaPoc1;
        public bool Field, Bottom, Reference, Idr;

        public static PicKey From(AvcSliceHeader h) => new()
        {
            FrameNum = h.FrameNum,
            PpsId = h.PpsId,
            IdrPicId = h.IsIdr ? h.IdrPicId : 0,
            PocLsb = h.PocLsb,
            DeltaPocBottom = h.DeltaPocBottom,
            DeltaPoc0 = h.DeltaPoc0,
            DeltaPoc1 = h.DeltaPoc1,
            Field = h.FieldPic,
            Bottom = h.BottomField,
            Reference = h.NalRefIdc != 0,
            Idr = h.IsIdr
        };

        /// <summary>The conditions of 7.4.1.2.4 under which a slice starts a new primary coded picture.</summary>
        public readonly bool Differs(in PicKey other, uint pocType) =>
            FrameNum != other.FrameNum || PpsId != other.PpsId || Field != other.Field || Bottom != other.Bottom
            || Reference != other.Reference || Idr != other.Idr || (Idr && IdrPicId != other.IdrPicId)
            || (pocType == 0 && (PocLsb != other.PocLsb || DeltaPocBottom != other.DeltaPocBottom))
            || (pocType == 1 && (DeltaPoc0 != other.DeltaPoc0 || DeltaPoc1 != other.DeltaPoc1));
    }

    private struct PicState
    {
        public PicKey Key;
        public int Poc;
        public ushort FrameNum;
        public byte Flags;
        public bool SawFirstMbZero;
        public uint LastFirstMb;
    }

    private readonly AvcSliceHeader slice = new();
    private readonly AvcSeiInfo sei = new();
    private readonly AvcSeiInfo sampleSei = new();
    private readonly List<AvcIssue> issues = [];
    private readonly List<AvcParamEvent> paramEvents = [];
    private readonly AvcSampleResult result = new();
    private readonly ulong[] inbandPpsSeen = new ulong[4];
    private ulong inbandSpsSeen;
    private byte[] rbsp = new byte[1024];

    private AvcParameterSets sets = new();
    private AvcSps? activeSps;
    private int lengthSize = 4;
    private bool strict;
    private bool certain;
    private bool reportMissing;
    private bool deep;

    // Decoder state that survives from sample to sample inside one window.
    private bool picActive;
    private PicState cur;
    private bool audSinceVcl;
    private bool prevUnpairedField;
    private bool prevFieldBottom;
    private uint prevFieldFrameNum;
    private bool prevRefKnown;
    private uint prevRefFrameNum;
    private bool pocKnown;
    private long pocPrevMsb;
    private long pocPrevLsb;
    private long curMsb;
    private bool frameNumKnown;
    private long prevFrameNumOffset;
    private long prevFrameNum;
    private bool sizeKnown;
    private long codedWidth, codedHeight, croppedWidth, croppedHeight;

    // State of the sample being walked.
    private long sampleOffset;
    private long sampleSize;
    private int nalCount;
    private int vclCount;
    private ushort nalMask;
    private bool sampleDamaged;
    private bool sampleIncomplete;
    private bool structureError;
    private bool firstVcl;
    private bool stop;
    private bool prefixTaken;
    private int picsInSample;
    private bool pairInSample;
    private bool firstIsField;
    private bool firstPicIdr;
    private bool firstPicRef;
    private int firstRankMax;
    private int firstRankMin;
    private int firstL0, firstL1;
    private ushort firstFrameNum;
    private int firstPoc;
    private byte firstFlags;
    private AvcSps? firstSps;
    private bool sampleMmco5;
    private bool sampleUnresolved;
    private bool seiMalformedReported;

    public IReadOnlyList<AvcIssue> Issues => issues;
    public IReadOnlyList<AvcParamEvent> ParamEvents => paramEvents;
    public AvcParameterSets Sets => sets;
    /// <summary>
    /// What the SEI messages of the sample say about the sample itself: payload types, recovery point, picture structure. Colour, HDR and
    /// producer values are not merged here; each one goes to <see cref="SeiValues"/> as it is parsed.
    /// </summary>
    public AvcSeiInfo SampleSei => sampleSei;
    /// <summary>Gets the colour, HDR and producer values of every SEI message, in bitstream order; null: nobody collects them.</summary>
    public IAvcSeiValues? SeiValues { get; set; }
    /// <summary>An SEI NAL unit of the sample was not available in full (read window, parse limit or end of the file), so messages in it may be missing.</summary>
    public bool SeiCut { get; private set; }
    /// <summary>An SEI NAL unit that was available in full holds a message longer than the unit or shorter than its syntax.</summary>
    public bool SeiMalformed { get; private set; }
    /// <summary>An SEI NAL unit of the sample holds more messages than the parser reads.</summary>
    public bool SeiOverLimit { get; private set; }
    public AvcFeature SampleFeatures { get; private set; }
    public AvcSampleResult Result => result;
    public int LengthSize => lengthSize;
    public bool SetsCertain => certain;
    /// <summary>True once the NAL unit limit of a sample was hit; the caller should stop feeding NAL units.</summary>
    public bool StopSample => stop;

    /// <summary>
    /// Starts a stretch of consecutive samples that share one sample entry. Everything the decoder would remember is forgotten, so a
    /// scan that begins in the middle of a stream never judges against state it cannot know.
    /// </summary>
    /// <param name="entrySets">The parameter sets of the sample entry (avcC); copied.</param>
    /// <param name="strictSets">avc1/avc2: the parameter sets must not change inside the stream.</param>
    /// <param name="setsCertain">The parameter sets are known to be the right ones from the first sample on.</param>
    /// <param name="reportMissingSets">A slice naming a parameter set nobody provided is a finding, not an unknown.</param>
    /// <param name="deepChecks">The whole NAL unit is available: also check escaping, trailing zero bytes and the slice header tail.</param>
    public void StartWindow(AvcParameterSets entrySets, int nalLengthSize, bool strictSets, bool setsCertain, bool reportMissingSets, bool deepChecks)
    {
        sets = entrySets.Clone();
        activeSps = null;
        lengthSize = Math.Clamp(nalLengthSize, 1, 4);
        strict = strictSets;
        certain = strictSets || setsCertain;
        reportMissing = reportMissingSets;
        deep = deepChecks;
        picActive = false;
        audSinceVcl = false;
        prevUnpairedField = false;
        prevRefKnown = false;
        pocKnown = false;
        frameNumKnown = false;
        sizeKnown = false;
        inbandSpsSeen = 0;
        Array.Clear(inbandPpsSeen);
    }

    public void StartSample(long offset, long size)
    {
        sampleOffset = offset;
        sampleSize = size;
        issues.Clear();
        paramEvents.Clear();
        sampleSei.Reset();
        SampleFeatures = AvcFeature.None;
        nalCount = 0;
        vclCount = 0;
        nalMask = 0;
        sampleDamaged = false;
        sampleIncomplete = false;
        structureError = false;
        firstVcl = true;
        stop = false;
        prefixTaken = false;
        picsInSample = 0;
        pairInSample = false;
        firstIsField = false;
        firstPicIdr = false;
        firstPicRef = false;
        firstRankMax = 0;
        firstRankMin = 9;
        firstL0 = 0;
        firstL1 = 0;
        firstFrameNum = 0;
        firstPoc = 0;
        firstFlags = 0;
        firstSps = null;
        sampleMmco5 = false;
        sampleUnresolved = false;
        seiMalformedReported = false;
        SeiCut = false;
        SeiMalformed = false;
        SeiOverLimit = false;
        result.Reset();
    }

    /// <summary>Marks the sample as only partly seen (end of file, budget, window): nothing is concluded from what is missing.</summary>
    public void MarkIncomplete() => sampleIncomplete = true;

    private void Add(RuleInfo rule, string message, long? offset, string? path, Severity? severity = null)
    {
        if ((severity ?? rule.DefaultSeverity) >= Severity.Warning) sampleDamaged = true;
        if (issues.Count < MaxIssuesPerSample) issues.Add(new AvcIssue(rule, message, offset, path, severity));
    }

    // Problems of the length-prefixed structure, shared by the in-memory scan and the file reader of the analyzer.

    public void NoteAnnexB(long offset)
    {
        structureError = true;
        Add(AvcRules.AnnexBInMp4, "the sample starts with an Annex B start code (00 00 01 or 00 00 00 01) instead of a NAL length", offset, "nal.length");
    }

    public void NoteOverrun(long offset, long declared, long remaining)
    {
        structureError = true;
        Add(AvcRules.NalLengthOverrun,
            $"NAL length {declared} at offset {offset} is {declared - remaining} byte(s) longer than the {remaining} byte(s) left in the sample", offset, "nal.length");
    }

    public void NoteTail(long offset, long remaining) =>
        Add(AvcRules.NalTiling, $"{remaining} stray byte(s) follow the last NAL unit of the sample, too few for a {lengthSize}-byte length and a NAL header", offset, "nal.length");

    public void NoteZeroLength(long offset) =>
        Add(AvcRules.ZeroLengthNal, $"NAL length of zero at offset {offset}", offset, "nal.length");

    /// <summary>
    /// True when the sample starts with an Annex B start code that cannot be a plausible length-prefixed NAL unit: the "length" is zero or runs past
    /// the sample, the NAL header it points to has the forbidden bit or a reserved type, or it is a one-byte NAL unit that is not an end-of-sequence/stream marker.
    /// </summary>
    /// <param name="start">The first bytes of the sample (at least the length prefix and one more byte).</param>
    public static bool LooksLikeAnnexB(ReadOnlySpan<byte> start, int lengthSize, long sampleSize)
    {
        if (start.Length <= lengthSize || !AvcNal.StartsWithStartCode(start)) return false;
        var declared = AvcNal.ReadLength(start, lengthSize);
        if (declared == 0 || declared > sampleSize - lengthSize) return true;
        var header = start[lengthSize];
        if (AvcNal.ForbiddenBit(header)) return true;
        var type = AvcNal.TypeOf(header);
        if (declared == 1 && type is not (AvcNal.EndOfSequence or AvcNal.EndOfStream)) return true;
        return AvcNal.IsReservedOrUnspecified(type);
    }

    /// <summary>Walks a whole sample held in memory.</summary>
    public AvcSampleResult ScanSample(ReadOnlySpan<byte> sample, long offset)
    {
        StartSample(offset, sample.Length);
        var position = 0;
        if (LooksLikeAnnexB(sample, lengthSize, sample.Length))
        {
            NoteAnnexB(offset);
            return EndSample();
        }
        while (!stop)
        {
            var step = AvcNal.Next(sample, lengthSize, ref position, out var start, out var length);
            if (step == AvcNalStep.End) break;
            if (step == AvcNalStep.Tail)
            {
                NoteTail(offset + position, sample.Length - position);
                break;
            }
            if (step == AvcNalStep.ZeroLength)
            {
                NoteZeroLength(offset + start - lengthSize);
                continue;
            }
            if (step == AvcNalStep.Overrun)
            {
                var declared = AvcNal.ReadLength(sample[position..], lengthSize);
                var remaining = sample.Length - position - lengthSize;
                NoteOverrun(offset + position, declared, remaining);
                if (remaining > 0) ProcessNal(sample.Slice(position + lengthSize, remaining), declared, offset + position + lengthSize);
                break;
            }
            ProcessNal(sample.Slice(start, length), length, offset + start);
        }
        return EndSample();
    }

    private static ushort Mask(int type) => AvcNalMask.Of(type);

    /// <param name="nal">The bytes of the NAL unit that are available (header byte first); may be shorter than <paramref name="declaredLength"/>.</param>
    /// <param name="declaredLength">The length the NAL unit declares.</param>
    /// <param name="nalOffset">File offset of the NAL header byte.</param>
    public void ProcessNal(ReadOnlySpan<byte> nal, long declaredLength, long nalOffset)
    {
        if (nal.IsEmpty) return;
        if (++nalCount > MaxNalsPerSample)
        {
            stop = true;
            sampleIncomplete = true;
            return;
        }

        var header = nal[0];
        if (AvcNal.ForbiddenBit(header))
        {
            structureError = true;
            Add(AvcRules.ForbiddenBit, $"the NAL unit at offset {nalOffset} (length {declaredLength}) starts with byte 0x{header:X2}, whose forbidden_zero_bit is 1", nalOffset, "nal.forbidden_zero_bit");
            return;
        }

        var type = AvcNal.TypeOf(header);
        var refIdc = AvcNal.RefIdcOf(header);
        nalMask |= Mask(type);
        var complete = nal.Length >= declaredLength;
        if (deep && complete) CheckBytes(nal, nalOffset, type);

        switch (type)
        {
            case AvcNal.Slice:
            case AvcNal.IdrSlice:
                if (type == AvcNal.IdrSlice && refIdc == 0)
                    Add(AvcRules.NalRefIdcInvalid, "an IDR slice has nal_ref_idc 0, but an IDR picture must be a reference picture", nalOffset, "nal.nal_ref_idc", Severity.Error);
                OnSlice(nal, nalOffset, type, refIdc, complete);
                break;
            case AvcNal.PartitionA:
            case AvcNal.PartitionB:
            case AvcNal.PartitionC:
                vclCount++;
                SampleFeatures |= AvcFeature.DataPartitioning;
                if (firstVcl)
                {
                    firstVcl = false;
                    prefixTaken = true;
                }
                break;
            case AvcNal.Sei:
                NoteRefIdc(type, refIdc, nalOffset);
                OnSei(nal, complete, nalOffset);
                break;
            case AvcNal.Sps:
                if (complete) OnSps(nal, nalOffset);
                else sampleIncomplete = true;
                break;
            case AvcNal.Pps:
                if (complete) OnPps(nal, nalOffset);
                else sampleIncomplete = true;
                break;
            case AvcNal.AccessUnitDelimiter:
                NoteRefIdc(type, refIdc, nalOffset);
                audSinceVcl = true;
                break;
            case AvcNal.EndOfSequence:
            case AvcNal.EndOfStream:
            case AvcNal.FillerData:
                NoteRefIdc(type, refIdc, nalOffset);
                break;
            default:
                if (AvcNal.IsReservedOrUnspecified(type))
                    Add(AvcRules.ReservedNalType, $"NAL unit type {type} at offset {nalOffset} is reserved or unspecified (length {declaredLength})", nalOffset, "nal.nal_unit_type");
                break;
        }
    }

    private void NoteRefIdc(int type, int refIdc, long offset)
    {
        if (refIdc != 0)
            Add(AvcRules.NalRefIdcInvalid, $"a {AvcNal.Name(type)} NAL unit has nal_ref_idc {refIdc}; the standard requires 0", offset, "nal.nal_ref_idc", Severity.Info);
    }

    private void CheckBytes(ReadOnlySpan<byte> nal, long nalOffset, int type)
    {
        var run = AvcNal.FindUnescapedZeroRun(nal);
        if (run >= 0)
            Add(AvcRules.EmulationPreventionIllegal,
                $"NAL unit type {type} ({nal.Length} bytes) contains 00 00 {nal[Math.Min(run + 2, nal.Length - 1)]:X2} at byte {run} without an emulation prevention byte",
                nalOffset + run, "nal");
        var zeros = AvcNal.TrailingZeroBytes(nal);
        if (zeros > 0 && zeros < nal.Length)
            Add(AvcRules.NalTrailingZeroBytes, $"NAL unit type {type} ends with {zeros} zero byte(s)", nalOffset + nal.Length - zeros, "nal");
    }

    private void EnsureBuffer(int length)
    {
        if (rbsp.Length < length) rbsp = new byte[Math.Max(length, rbsp.Length * 2)];
    }

    // Parameter sets and SEI

    private AvcSps? SpsForSei()
    {
        if (activeSps is not null) return activeSps;
        foreach (var item in sets.AllSps()) return item;
        return null;
    }

    private void OnSei(ReadOnlySpan<byte> nal, bool complete, long nalOffset)
    {
        if (nal.Length < 2)
        {
            // Only the header byte is here. When the unit declares more, its messages were not seen.
            if (!complete) SeiCut = true;
            return;
        }
        var whole = complete && nal.Length - 1 <= MaxSeiBytes;
        var payload = nal[1..Math.Min(nal.Length, 1 + MaxSeiBytes)];
        EnsureBuffer(payload.Length);
        var length = AvcNal.Unescape(payload, rbsp, default, out _);
        AvcSeiParser.Parse(sei, rbsp.AsSpan(0, length), SpsForSei(), values: SeiValues);
        sampleSei.MessageCount += sei.MessageCount;
        sampleSei.TypeMask |= sei.TypeMask;
        sampleSei.HdrTypeMask |= sei.HdrTypeMask;
        sampleSei.OtherTypes |= sei.OtherTypes;
        if (sei.RecoveryPoint)
        {
            sampleSei.RecoveryPoint = true;
            sampleSei.RecoveryFrameCnt = sei.RecoveryFrameCnt;
            sampleSei.ExactMatch = sei.ExactMatch;
            sampleSei.BrokenLink = sei.BrokenLink;
        }
        sampleSei.Atsc1Captions |= sei.Atsc1Captions;
        if (sei.PicStruct >= 0) sampleSei.PicStruct = sei.PicStruct;
        NoteSeiStop(whole, nalOffset);
    }

    /// <summary>
    /// Says why SEI data of the sample was not read to its end. A unit that was not here in full was cut by a window of the tool or by the
    /// end of the file, whatever the parser stopped at: only a unit that was read whole can be called malformed.
    /// </summary>
    private void NoteSeiStop(bool whole, long nalOffset)
    {
        if (!whole) SeiCut = true;
        switch (sei.Stop)
        {
            case AvcSeiStop.MessageLimit:
                SeiOverLimit = true;
                break;
            case AvcSeiStop.SizeBeyondData or AvcSeiStop.PayloadShort when whole:
                SeiMalformed = true;
                if (seiMalformedReported) break;
                seiMalformedReported = true;
                var message = sei.StopType < 0
                    ? "the type or size field of an SEI message runs past the end of its NAL unit"
                    : sei.Stop == AvcSeiStop.SizeBeyondData
                        ? $"an SEI message of payload type {sei.StopType} declares {sei.StopSize} byte(s), more than are left in its NAL unit"
                        : $"an SEI message of payload type {sei.StopType} has a payload of {sei.StopSize} byte(s), shorter than the fields its type requires";
                Add(AvcRules.SeiMalformed, message + "; the messages after it in this NAL unit were not read", nalOffset, "nal.sei");
                break;
        }
    }

    private bool InbandIdSeen(bool isSps, uint id)
    {
        if (isSps) return id < 64 && (inbandSpsSeen & (1UL << (int)id)) != 0;
        return id < 256 && (inbandPpsSeen[id >> 6] & (1UL << (int)(id & 63))) != 0;
    }

    private void MarkInbandId(bool isSps, uint id)
    {
        if (isSps)
        {
            if (id < 64) inbandSpsSeen |= 1UL << (int)id;
        }
        else if (id < 256)
        {
            inbandPpsSeen[id >> 6] |= 1UL << (int)(id & 63);
        }
    }

    private bool AnyInbandPps() => (inbandPpsSeen[0] | inbandPpsSeen[1] | inbandPpsSeen[2] | inbandPpsSeen[3]) != 0;

    private void OnSps(ReadOnlySpan<byte> nal, long nalOffset)
    {
        nal = nal[..Math.Min(nal.Length, MaxParameterSetBytes)];
        var same = sets.FindSame(nal, isSps: true);
        if (same >= 0)
        {
            MarkInbandId(true, (uint)same);
            if (AnyInbandPps()) certain = true;
            return;
        }

        var parsed = AvcParameterSetParser.ParseSps(nal, nalOffset);
        var scratch = new List<AvcIssue>();
        AvcParameterSetIssues.Collect(parsed, "in-band SPS", "nal.sps.", nalOffset, scratch);
        foreach (var issue in scratch) Add(issue.Rule, issue.Message, issue.Offset, issue.FieldPath, issue.Severity);
        if (!parsed.IsUsable) return;

        var previous = sets.Sps(parsed.Id);
        var seenBefore = InbandIdSeen(true, parsed.Id);
        var wasCertain = certain;
        var changed = sets.Set(parsed);
        MarkInbandId(true, parsed.Id);
        if (AnyInbandPps()) certain = true;
        if (!changed) return;
        paramEvents.Add(new AvcParamEvent(parsed, null, picsInSample > 0));
        ReportParameterSetChange("SPS", parsed.Id, previous is null, seenBefore || wasCertain,
            $"profile {parsed.ProfileIdc}, level {parsed.LevelIdc}, {parsed.Width}x{parsed.Height}", nalOffset, "nal.sps.seq_parameter_set_id");
    }

    private void OnPps(ReadOnlySpan<byte> nal, long nalOffset)
    {
        nal = nal[..Math.Min(nal.Length, MaxParameterSetBytes)];
        var same = sets.FindSame(nal, isSps: false);
        if (same >= 0)
        {
            MarkInbandId(false, (uint)same);
            if (inbandSpsSeen != 0) certain = true;
            return;
        }

        var parsed = AvcParameterSetParser.ParsePps(nal, nalOffset, sets);
        var scratch = new List<AvcIssue>();
        AvcParameterSetIssues.Collect(parsed, "in-band PPS", "nal.pps.", nalOffset, scratch);
        foreach (var issue in scratch) Add(issue.Rule, issue.Message, issue.Offset, issue.FieldPath, issue.Severity);
        if (!parsed.IsUsable) return;

        var previous = sets.Pps(parsed.Id);
        var seenBefore = InbandIdSeen(false, parsed.Id);
        var wasCertain = certain;
        var changed = sets.Set(parsed);
        MarkInbandId(false, parsed.Id);
        if (inbandSpsSeen != 0) certain = true;
        if (!changed) return;
        paramEvents.Add(new AvcParamEvent(null, parsed, picsInSample > 0));
        ReportParameterSetChange("PPS", parsed.Id, previous is null, seenBefore || wasCertain,
            $"SPS {parsed.SpsId}, {(parsed.Cabac ? "CABAC" : "CAVLC")}", nalOffset, "nal.pps.pic_parameter_set_id");
    }

    private void ReportParameterSetChange(string what, uint id, bool isNew, bool known, string detail, long offset, string path)
    {
        if (strict)
        {
            if (isNew)
                Add(AvcRules.ParamSetChangeInband, $"in-band {what} {id} ({detail}) is not in the avcC of this avc1/avc2 sample entry", offset, path);
            else
                Add(AvcRules.ParamSetInbandDiffers, $"in-band {what} {id} ({detail}) differs from the {what} with the same id in the avcC of this avc1/avc2 sample entry", offset, path);
        }
        else if (!isNew && known)
        {
            Add(AvcRules.ParamSetChangeInband, $"in-band {what} {id} ({detail}) replaces a different {what} with the same id", offset, path);
        }
    }

    // Slices

    private void OnSlice(ReadOnlySpan<byte> nal, long nalOffset, int type, int refIdc, bool complete)
    {
        vclCount++;
        var payloadLength = Math.Min(nal.Length - 1, SliceWindow);
        EnsureBuffer(Math.Max(payloadLength, 1));
        var length = AvcNal.Unescape(nal.Slice(1, payloadLength), rbsp, default, out _);
        var status = AvcSliceParser.Parse(slice, rbsp.AsSpan(0, length), type, refIdc, sets, parseTail: deep);
        var windowCovers = complete && nal.Length - 1 <= SliceWindow;

        if (status != AvcSliceStatus.Ok)
        {
            HandleSliceFailure(status, nalOffset, windowCovers, nal.Length);
            return;
        }

        var sps = slice.Sps!;
        var pps = slice.Pps!;
        activeSps = sps;
        NoteFeatures(sps, pps);
        if (slice.RedundantPicCnt > 0)
        {
            SampleFeatures |= AvcFeature.RedundantSlices;
            firstVcl = false;
            return;
        }

        var wasFirst = firstVcl;
        firstVcl = false;
        var key = PicKey.From(slice);
        var startsPicture = !picActive || audSinceVcl || cur.Key.Differs(in key, sps.PocType)
            || (slice.FirstMbInSlice == 0 && cur.SawFirstMbZero);
        audSinceVcl = false;

        if (startsPicture)
        {
            StartPicture(sps, nalOffset);
        }
        else
        {
            if (wasFirst && picsInSample == 0)
            {
                Add(AvcRules.PictureSplitAcrossSamples,
                    $"the slices at the start of this sample belong to the picture (frame_num {cur.FrameNum}) that began in the previous sample", nalOffset, "nal.slice.frame_num");
                picsInSample = 1;
                firstFrameNum = cur.FrameNum;
                firstPoc = cur.Poc;
                firstFlags = cur.Flags;
                firstIsField = (cur.Flags & AvcPicFlags.Field) != 0;
                firstPicIdr = cur.Key.Idr;
                firstPicRef = cur.Key.Reference;
                firstSps = sps;
            }
            ContinuePicture();
        }
    }

    private void HandleSliceFailure(AvcSliceStatus status, long nalOffset, bool windowCovers, int available)
    {
        sampleIncomplete = true;
        if (status is AvcSliceStatus.MissingPps or AvcSliceStatus.MissingSps) sampleUnresolved = true;
        if (status == AvcSliceStatus.Incomplete)
        {
            if (windowCovers && certain)
                Add(AvcRules.SliceHeaderInvalid, $"the slice header runs past the end of its NAL unit ({available} bytes)", nalOffset, "nal.slice");
        }
        else if (status == AvcSliceStatus.Invalid)
        {
            if (certain || !slice.PrefixValid)
                Add(AvcRules.SliceHeaderInvalid, slice.Problem ?? "the slice header holds a value out of range", nalOffset, "nal.slice");
        }
        else if (reportMissing && certain)
        {
            if (status == AvcSliceStatus.MissingPps)
                Add(AvcRules.PpsMissing, $"the slice uses PPS {slice.PpsId}, which is neither in the avcC nor sent before it in the stream", nalOffset, "nal.slice.pic_parameter_set_id");
            else
            {
                var spsId = sets.Pps(slice.PpsId)?.SpsId;
                Add(AvcRules.SpsMissing, $"PPS {slice.PpsId} refers to SPS {spsId}, which is neither in the avcC nor sent before it in the stream", nalOffset, "nal.slice.pic_parameter_set_id");
            }
        }

        if (!slice.PrefixValid || prefixTaken || picsInSample > 0) return;
        prefixTaken = true;
        if (slice.IsIdr) firstPicIdr = true;
        AccumulateRank();
        firstFlags = 0;
        firstVcl = false;
    }

    private void AccumulateRank()
    {
        var rank = slice.SliceType switch { 2 or 4 => 1, 0 or 3 => 2, _ => 3 };
        firstRankMax = Math.Max(firstRankMax, rank);
        firstRankMin = Math.Min(firstRankMin, rank);
        firstL0 = Math.Max(firstL0, slice.NumRefIdxL0Active);
        firstL1 = Math.Max(firstL1, slice.NumRefIdxL1Active);
    }

    private void NoteFeatures(AvcSps sps, AvcPps pps)
    {
        var f = pps.Cabac ? AvcFeature.Cabac : AvcFeature.Cavlc;
        if (pps.Transform8x8Mode) f |= AvcFeature.Transform8x8;
        if (pps.NumSliceGroupsMinus1 > 0) f |= AvcFeature.SliceGroups;
        if (pps.ConstrainedIntraPred) f |= AvcFeature.ConstrainedIntraPrediction;
        if (sps.ScalingMatrixPresent || pps.PicScalingMatrixPresent) f |= AvcFeature.ScalingMatrix;
        if (slice.FieldPic) f |= AvcFeature.FieldPictures;
        if (slice.IsMbaff) f |= AvcFeature.Mbaff;
        if (slice.AdaptiveRefPicMarking) f |= AvcFeature.MemoryManagement;
        if (slice.HasMmco5) f |= AvcFeature.Mmco5;
        if (slice.LongTermReference) f |= AvcFeature.LongTermReference;
        switch (slice.SliceType)
        {
            case 0:
                f |= AvcFeature.PSlices;
                if (pps.WeightedPred) f |= AvcFeature.WeightedPrediction;
                break;
            case 1:
                f |= AvcFeature.BSlices;
                if (pps.WeightedBipredIdc == 1) f |= AvcFeature.WeightedBipredExplicit;
                else if (pps.WeightedBipredIdc == 2) f |= AvcFeature.WeightedBipredImplicit;
                f |= slice.DirectSpatialMvPred ? AvcFeature.SpatialDirect : AvcFeature.TemporalDirect;
                break;
            case 3:
            case 4:
                f |= AvcFeature.SwitchingSlices;
                break;
        }
        SampleFeatures |= f;
    }

    private void ContinuePicture()
    {
        if (slice.FirstMbInSlice < cur.LastFirstMb) SampleFeatures |= AvcFeature.ArbitrarySliceOrder;
        cur.LastFirstMb = slice.FirstMbInSlice;
        if (slice.FirstMbInSlice == 0) cur.SawFirstMbZero = true;
        if (picsInSample == 1) AccumulateRank();
    }

    private void StartPicture(AvcSps sps, long nalOffset)
    {
        var isIdr = slice.IsIdr;
        var isRef = slice.NalRefIdc != 0;
        var field = slice.FieldPic;
        var bottom = slice.BottomField;
        var frameNum = slice.FrameNum;
        var maxFrameNum = sps.MaxFrameNum;
        var second = field && prevUnpairedField && prevFieldBottom != bottom && prevFieldFrameNum == frameNum && !isIdr;

        var gap = false;
        if (!isIdr && !second && prevRefKnown)
        {
            var next = (prevRefFrameNum + 1) % maxFrameNum;
            if (frameNum != prevRefFrameNum % maxFrameNum && frameNum != next)
            {
                gap = true;
                var missing = (frameNum + maxFrameNum - next) % maxFrameNum;
                var allowed = sps.GapsInFrameNumAllowed;
                Add(AvcRules.FrameNumGap,
                    $"frame_num is {frameNum} after reference frame_num {prevRefFrameNum}; {next} was expected, so {missing} frame(s) are missing" +
                    (allowed ? " (the SPS allows gaps in frame_num)" : " (the SPS does not allow gaps in frame_num)"),
                    nalOffset, "nal.slice.frame_num", !allowed && certain ? Severity.Warning : Severity.Info);
            }
        }

        ComputePoc(sps, out var top, out var bottomPoc, out var frameNumOffset);
        var poc = field ? (bottom ? bottomPoc : top) : Math.Min(top, bottomPoc);
        var mmco5 = slice.HasMmco5;
        long lsbAfter = slice.PocLsb;
        if (mmco5)
        {
            lsbAfter = field ? 0 : top - Math.Min(top, bottomPoc);
            poc = 0;
        }

        // State carried to the next picture.
        if (sps.PocType == 0)
        {
            if (isRef || isIdr)
            {
                pocPrevMsb = mmco5 ? 0 : curMsb;
                pocPrevLsb = mmco5 ? lsbAfter : slice.PocLsb;
                pocKnown = true;
            }
        }
        else
        {
            prevFrameNumOffset = mmco5 ? 0 : frameNumOffset;
            prevFrameNum = mmco5 ? 0 : frameNum;
            frameNumKnown = true;
        }

        if (isIdr || mmco5)
        {
            prevRefFrameNum = 0;
            prevRefKnown = true;
        }
        else if (isRef)
        {
            prevRefFrameNum = frameNum;
            prevRefKnown = true;
        }
        else if (gap || !prevRefKnown)
        {
            prevRefFrameNum = (uint)((frameNum + maxFrameNum - 1) % maxFrameNum);
            prevRefKnown = true;
        }

        CheckPictureSize(sps, isIdr, nalOffset);

        var flags = (byte)((field ? AvcPicFlags.Field : 0) | (bottom ? AvcPicFlags.Bottom : 0) | (slice.IsMbaff ? AvcPicFlags.Mbaff : 0)
            | (mmco5 ? AvcPicFlags.Mmco5 : 0) | AvcPicFlags.HasPicture);
        var pocValue = (int)Math.Clamp(poc, int.MinValue, int.MaxValue);

        picsInSample++;
        if (picsInSample == 1)
        {
            firstFrameNum = (ushort)frameNum;
            firstPoc = pocValue;
            firstFlags = flags;
            firstIsField = field;
            firstPicIdr = isIdr;
            firstPicRef = isRef;
            firstSps = sps;
            if (prefixTaken)
            {
                firstRankMax = 0;
                firstRankMin = 9;
                firstL0 = 0;
                firstL1 = 0;
            }
            AccumulateRank();
        }
        else if (picsInSample == 2 && second && firstIsField)
        {
            pairInSample = true;
            firstPoc = Math.Min(firstPoc, pocValue);
        }
        else
        {
            pairInSample = false;
        }
        sampleMmco5 |= mmco5;

        prevUnpairedField = field && !second;
        prevFieldBottom = bottom;
        prevFieldFrameNum = frameNum;
        picActive = true;
        cur = new PicState
        {
            Key = PicKey.From(slice),
            Poc = pocValue,
            FrameNum = (ushort)frameNum,
            Flags = flags,
            SawFirstMbZero = slice.FirstMbInSlice == 0,
            LastFirstMb = slice.FirstMbInSlice
        };
    }

    private void CheckPictureSize(AvcSps sps, bool isIdr, long nalOffset)
    {
        var width = sps.Width;
        var height = sps.Height;
        var cropWidth = sps.CroppedWidth;
        var cropHeight = sps.CroppedHeight;
        if (sizeKnown && (width != codedWidth || height != codedHeight || cropWidth != croppedWidth || cropHeight != croppedHeight) && certain)
        {
            Add(AvcRules.ResolutionChange,
                $"the picture size changes from {croppedWidth}x{croppedHeight} (coded {codedWidth}x{codedHeight}) to {cropWidth}x{cropHeight} (coded {width}x{height}) at " +
                (isIdr ? "an IDR picture" : "a picture that is not an IDR picture") + " inside one sample entry", nalOffset, "nal.slice.pic_parameter_set_id");
        }
        sizeKnown = true;
        codedWidth = width;
        codedHeight = height;
        croppedWidth = cropWidth;
        croppedHeight = cropHeight;
    }

    /// <summary>Picture order count per 8.2.1, for the picture whose first slice header is in <see cref="slice"/>.</summary>
    private void ComputePoc(AvcSps sps, out long top, out long bottom, out long frameNumOffset)
    {
        var isRef = slice.NalRefIdc != 0;
        long frameNum = slice.FrameNum;
        frameNumOffset = 0;
        curMsb = 0;
        if (sps.PocType != 0)
        {
            if (slice.IsIdr) frameNumOffset = 0;
            else if (frameNumKnown) frameNumOffset = prevFrameNum > frameNum ? prevFrameNumOffset + sps.MaxFrameNum : prevFrameNumOffset;
        }

        switch (sps.PocType)
        {
            case 0:
            {
                long prevMsb, prevLsb;
                if (slice.IsIdr) { prevMsb = 0; prevLsb = 0; }
                else if (pocKnown) { prevMsb = pocPrevMsb; prevLsb = pocPrevLsb; }
                else { prevMsb = 0; prevLsb = slice.PocLsb; }
                var max = sps.MaxPocLsb;
                long lsb = slice.PocLsb;
                long msb;
                if (lsb < prevLsb && prevLsb - lsb >= max / 2) msb = prevMsb + max;
                else if (lsb > prevLsb && lsb - prevLsb > max / 2) msb = prevMsb - max;
                else msb = prevMsb;
                curMsb = msb;
                if (!slice.FieldPic)
                {
                    top = msb + lsb;
                    bottom = top + slice.DeltaPocBottom;
                }
                else
                {
                    top = bottom = msb + lsb;
                }
                break;
            }
            case 1:
            {
                var cycleLength = sps.OffsetForRefFrame.Length;
                long absFrameNum = cycleLength != 0 ? frameNumOffset + frameNum : 0;
                if (!isRef && absFrameNum > 0) absFrameNum--;
                long expected = 0;
                if (absFrameNum > 0)
                {
                    var cycles = (absFrameNum - 1) / cycleLength;
                    var inCycle = (int)((absFrameNum - 1) % cycleLength);
                    expected = cycles * sps.ExpectedDeltaPerPocCycle;
                    for (var i = 0; i <= inCycle; i++) expected += sps.OffsetForRefFrame[i];
                }
                if (!isRef) expected += sps.OffsetForNonRefPic;
                if (!slice.FieldPic)
                {
                    top = expected + slice.DeltaPoc0;
                    bottom = top + sps.OffsetForTopToBottomField + slice.DeltaPoc1;
                }
                else if (!slice.BottomField)
                {
                    top = bottom = expected + slice.DeltaPoc0;
                }
                else
                {
                    top = bottom = expected + sps.OffsetForTopToBottomField + slice.DeltaPoc0;
                }
                break;
            }
            default:
            {
                var value = slice.IsIdr ? 0 : isRef ? 2 * (frameNumOffset + frameNum) : 2 * (frameNumOffset + frameNum) - 1;
                top = bottom = value;
                break;
            }
        }
    }

    /// <summary>Closes the sample: derives its kind and summary values and reports what only the whole sample can show.</summary>
    public AvcSampleResult EndSample()
    {
        if (sampleSize == 0)
            Add(AvcRules.SampleNoVcl, "the sample has 0 bytes", sampleOffset, null);
        else if (vclCount == 0 && !sampleIncomplete && !structureError)
            Add(AvcRules.SampleNoVcl, $"the sample ({sampleSize} bytes) has no slice (NAL type 1 to 5); it holds: {AvcNalMask.Describe(nalMask)}", sampleOffset, "nal.nal_unit_type");

        if (picsInSample >= 2)
        {
            if (picsInSample == 2 && pairInSample)
                Add(AvcRules.SampleMultiplePictures, "the sample holds both fields of one frame", sampleOffset, "nal.slice.field_pic_flag", Severity.Info);
            else
                Add(AvcRules.SampleMultiplePictures, $"the sample holds {picsInSample} pictures; an MP4 sample should hold one", sampleOffset, "nal.slice.frame_num");
        }

        var r = result;
        r.NalCount = nalCount;
        r.NalMask = nalMask;
        r.SliceCount = Math.Min(vclCount, 255);
        r.PictureCount = picsInSample;
        r.Sps = firstSps;
        r.Unresolved = sampleUnresolved;
        r.FrameNum = firstFrameNum;
        r.Poc = firstPoc;
        var recovery = sampleSei.RecoveryPoint ? AvcPicFlags.Recovery : (byte)0;
        r.PicFlags = (byte)(firstFlags | recovery | (pairInSample ? AvcPicFlags.FieldPair : 0));
        r.Refs = (byte)(Math.Min(firstL0, 15) | (Math.Min(firstL1, 15) << 4));
        r.Kind = firstPicIdr ? SampleKind.Idr
            : firstRankMax == 3 ? SampleKind.B
            : firstRankMax == 2 ? SampleKind.P
            : firstRankMax == 1 ? SampleKind.I
            : vclCount > 0 ? SampleKind.Other : SampleKind.Unknown;

        var flags = ObservationFlags.Examined;
        if (sampleIncomplete) flags |= ObservationFlags.Incomplete;
        if (sampleDamaged) flags |= ObservationFlags.Damaged;
        if (firstPicRef) flags |= ObservationFlags.Reference;
        if (firstRankMax != 0 && firstRankMax != firstRankMin) flags |= ObservationFlags.MixedSlices;
        r.Flags = flags;
        return r;
    }
}
