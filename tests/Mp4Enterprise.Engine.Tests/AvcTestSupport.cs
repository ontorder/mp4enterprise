using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>MSB-first bit writer with the Exp-Golomb codes of H.264.</summary>
internal sealed class AvcBitWriter
{
    private readonly List<byte> bytes = [];
    private int partial;
    private int partialBits;

    public AvcBitWriter U(int bits, long value)
    {
        for (var i = bits - 1; i >= 0; i--) Bit((int)((value >> i) & 1));
        return this;
    }

    public AvcBitWriter Flag(bool value) => U(1, value ? 1 : 0);

    public AvcBitWriter Ue(long value)
    {
        var coded = (ulong)value + 1;
        var length = 64 - BitOperations.LeadingZeroCount(coded);
        U(length - 1, 0);
        for (var i = length - 1; i >= 0; i--) Bit((int)((coded >> i) & 1));
        return this;
    }

    public AvcBitWriter Se(long value) => Ue(value > 0 ? 2 * value - 1 : -2 * value);

    /// <summary>rbsp_trailing_bits: a one bit, then zero bits up to the byte boundary.</summary>
    public AvcBitWriter Trailing()
    {
        Bit(1);
        while (partialBits != 0) Bit(0);
        return this;
    }

    /// <summary>Bits written so far; a multiple of 8 when <see cref="ToArray"/> adds no padding bits.</summary>
    public int BitCount => bytes.Count * 8 + partialBits;

    public byte[] ToArray()
    {
        var copy = new List<byte>(bytes);
        if (partialBits != 0) copy.Add((byte)(partial << (8 - partialBits)));
        return [.. copy];
    }

    private void Bit(int bit)
    {
        partial = (partial << 1) | bit;
        if (++partialBits != 8) return;
        bytes.Add((byte)partial);
        partial = 0;
        partialBits = 0;
    }
}

internal sealed record AvcHrdSpec
{
    public int CpbCount { get; init; } = 1;
    public int BitRateScale { get; init; } = 4;
    public int CpbSizeScale { get; init; } = 2;
    public int InitialDelayLength { get; init; } = 24;
    public int RemovalDelayLength { get; init; } = 24;
    public int DpbDelayLength { get; init; } = 24;
    public int TimeOffsetLength { get; init; } = 24;

    public void Write(AvcBitWriter w)
    {
        w.Ue(CpbCount - 1).U(4, BitRateScale).U(4, CpbSizeScale);
        for (var i = 0; i < CpbCount; i++) w.Ue(1000 + i).Ue(2000 + i).Flag(i == 0);
        w.U(5, InitialDelayLength - 1).U(5, RemovalDelayLength - 1).U(5, DpbDelayLength - 1).U(5, TimeOffsetLength);
    }
}

internal sealed record AvcVuiSpec
{
    public int? AspectRatioIdc { get; init; }
    public int SarWidth { get; init; } = 4;
    public int SarHeight { get; init; } = 3;
    public bool? OverscanAppropriate { get; init; }
    public bool VideoSignal { get; init; }
    public int VideoFormat { get; init; } = 5;
    public bool FullRange { get; init; }
    public bool ColourDescription { get; init; }
    public int Primaries { get; init; } = 2;
    public int Transfer { get; init; } = 2;
    public int Matrix { get; init; } = 2;
    public bool ChromaLoc { get; init; }
    public bool Timing { get; init; }
    public uint NumUnitsInTick { get; init; } = 1;
    public uint TimeScale { get; init; } = 50;
    public bool FixedFrameRate { get; init; } = true;
    public AvcHrdSpec? NalHrd { get; init; }
    public AvcHrdSpec? VclHrd { get; init; }
    public bool LowDelay { get; init; }
    public bool PicStruct { get; init; }
    public bool Restriction { get; init; }
    public int MaxNumReorderFrames { get; init; } = 2;
    public int MaxDecFrameBuffering { get; init; } = 4;

    public void Write(AvcBitWriter w)
    {
        w.Flag(AspectRatioIdc.HasValue);
        if (AspectRatioIdc is { } idc)
        {
            w.U(8, idc);
            if (idc == 255) w.U(16, SarWidth).U(16, SarHeight);
        }
        w.Flag(OverscanAppropriate.HasValue);
        if (OverscanAppropriate is { } overscan) w.Flag(overscan);
        w.Flag(VideoSignal);
        if (VideoSignal)
        {
            w.U(3, VideoFormat).Flag(FullRange).Flag(ColourDescription);
            if (ColourDescription) w.U(8, Primaries).U(8, Transfer).U(8, Matrix);
        }
        w.Flag(ChromaLoc);
        if (ChromaLoc) w.Ue(1).Ue(1);
        w.Flag(Timing);
        if (Timing) w.U(32, NumUnitsInTick).U(32, TimeScale).Flag(FixedFrameRate);
        w.Flag(NalHrd is not null);
        NalHrd?.Write(w);
        w.Flag(VclHrd is not null);
        VclHrd?.Write(w);
        if (NalHrd is not null || VclHrd is not null) w.Flag(LowDelay);
        w.Flag(PicStruct);
        w.Flag(Restriction);
        if (Restriction) w.Flag(true).Ue(2).Ue(1).Ue(16).Ue(16).Ue(MaxNumReorderFrames).Ue(MaxDecFrameBuffering);
    }
}

internal sealed record AvcSpsSpec
{
    public int Profile { get; init; } = 100;
    /// <summary>The constraint_set flags byte: set0 = 0x80 ... set5 = 0x04.</summary>
    public int Constraints { get; init; }
    public int Level { get; init; } = 40;
    public int Id { get; init; }
    public int ChromaFormat { get; init; } = 1;
    public bool SeparateColourPlane { get; init; }
    public int BitDepthLuma { get; init; } = 8;
    public int BitDepthChroma { get; init; } = 8;
    public bool TransformBypass { get; init; }
    /// <summary>Per list: 0 absent, 1 use default matrix, 2 explicit flat list, 3 explicit list that ends early. Null: no scaling matrix.</summary>
    public int[]? ScalingModes { get; init; }
    public int Log2MaxFrameNum { get; init; } = 8;
    public int PocType { get; init; }
    public int Log2MaxPocLsb { get; init; } = 8;
    public bool DeltaPicOrderAlwaysZero { get; init; }
    public int OffsetForNonRefPic { get; init; }
    public int OffsetForTopToBottom { get; init; }
    public int[] OffsetForRefFrame { get; init; } = [];
    public int MaxRefFrames { get; init; } = 2;
    public bool Gaps { get; init; }
    public int WidthMbs { get; init; } = 6;
    public int HeightMapUnits { get; init; } = 4;
    public bool FrameMbsOnly { get; init; } = true;
    public bool Mbaff { get; init; }
    public bool Direct8x8 { get; init; } = true;
    public (int Left, int Right, int Top, int Bottom)? Crop { get; init; }
    public AvcVuiSpec? Vui { get; init; }

    public int ChromaArrayType => SeparateColourPlane ? 0 : ChromaFormat;
    public int FrameHeightMbs => HeightMapUnits * (FrameMbsOnly ? 1 : 2);
    public int PicSizeInMapUnits => WidthMbs * HeightMapUnits;

    public static bool HasChromaInfo(int profile) =>
        profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135 or 144;

    public byte[] Rbsp()
    {
        var w = new AvcBitWriter();
        w.U(8, Profile).U(8, Constraints).U(8, Level).Ue(Id);
        if (HasChromaInfo(Profile))
        {
            w.Ue(ChromaFormat);
            if (ChromaFormat == 3) w.Flag(SeparateColourPlane);
            w.Ue(BitDepthLuma - 8).Ue(BitDepthChroma - 8).Flag(TransformBypass).Flag(ScalingModes is not null);
            if (ScalingModes is not null)
            {
                var count = ChromaFormat != 3 ? 8 : 12;
                for (var i = 0; i < count; i++) AvcTest.WriteScalingList(w, i < ScalingModes.Length ? ScalingModes[i] : 0, i < 6 ? 16 : 64);
            }
        }
        w.Ue(Log2MaxFrameNum - 4).Ue(PocType);
        if (PocType == 0)
        {
            w.Ue(Log2MaxPocLsb - 4);
        }
        else if (PocType == 1)
        {
            w.Flag(DeltaPicOrderAlwaysZero).Se(OffsetForNonRefPic).Se(OffsetForTopToBottom).Ue(OffsetForRefFrame.Length);
            foreach (var offset in OffsetForRefFrame) w.Se(offset);
        }
        w.Ue(MaxRefFrames).Flag(Gaps).Ue(WidthMbs - 1).Ue(HeightMapUnits - 1).Flag(FrameMbsOnly);
        if (!FrameMbsOnly) w.Flag(Mbaff);
        w.Flag(Direct8x8).Flag(Crop.HasValue);
        if (Crop is { } crop) w.Ue(crop.Left).Ue(crop.Right).Ue(crop.Top).Ue(crop.Bottom);
        w.Flag(Vui is not null);
        Vui?.Write(w);
        return w.Trailing().ToArray();
    }

    public byte[] Nal() => AvcTest.Nal(3, 7, Rbsp());
}

internal sealed record AvcPpsSpec
{
    public int Id { get; init; }
    public int SpsId { get; init; }
    public bool Cabac { get; init; } = true;
    public bool BottomFieldPocPresent { get; init; }
    public int SliceGroups { get; init; } = 1;
    public int MapType { get; init; }
    public bool ChangeDirection { get; init; }
    public int ChangeRateMinus1 { get; init; } = 1;
    public int MapUnitsMinus1 { get; init; } = 7;
    public int NumRefIdxL0Minus1 { get; init; }
    public int NumRefIdxL1Minus1 { get; init; }
    public bool WeightedPred { get; init; }
    public int WeightedBipredIdc { get; init; }
    public int InitQpMinus26 { get; init; }
    public int InitQsMinus26 { get; init; }
    public int ChromaQpOffset { get; init; }
    public bool DeblockingControl { get; init; }
    public bool ConstrainedIntra { get; init; }
    public bool RedundantPicCnt { get; init; }
    /// <summary>Writes the High-profile tail (transform_8x8_mode_flag, scaling matrix, second chroma offset).</summary>
    public bool Tail { get; init; }
    public bool Transform8x8 { get; init; }
    public int[]? ScalingModes { get; init; }
    public int SecondChromaQpOffset { get; init; }

    public byte[] Rbsp(int chromaFormat = 1)
    {
        var w = new AvcBitWriter();
        w.Ue(Id).Ue(SpsId).Flag(Cabac).Flag(BottomFieldPocPresent).Ue(SliceGroups - 1);
        if (SliceGroups > 1)
        {
            w.Ue(MapType);
            switch (MapType)
            {
                case 0:
                    for (var i = 0; i < SliceGroups; i++) w.Ue(i + 1);
                    break;
                case 2:
                    for (var i = 0; i < SliceGroups - 1; i++) w.Ue(i).Ue(i + 3);
                    break;
                case 3 or 4 or 5:
                    w.Flag(ChangeDirection).Ue(ChangeRateMinus1);
                    break;
                case 6:
                    w.Ue(MapUnitsMinus1);
                    var bits = BitOperations.Log2((uint)(SliceGroups - 1) * 2 + 1);
                    for (var i = 0; i <= MapUnitsMinus1; i++) w.U(bits, i % SliceGroups);
                    break;
            }
        }
        w.Ue(NumRefIdxL0Minus1).Ue(NumRefIdxL1Minus1).Flag(WeightedPred).U(2, WeightedBipredIdc)
            .Se(InitQpMinus26).Se(InitQsMinus26).Se(ChromaQpOffset)
            .Flag(DeblockingControl).Flag(ConstrainedIntra).Flag(RedundantPicCnt);
        if (Tail)
        {
            w.Flag(Transform8x8).Flag(ScalingModes is not null);
            if (ScalingModes is not null)
            {
                var count = 6 + (chromaFormat != 3 ? 2 : 6) * (Transform8x8 ? 1 : 0);
                for (var i = 0; i < count; i++) AvcTest.WriteScalingList(w, i < ScalingModes.Length ? ScalingModes[i] : 0, i < 6 ? 16 : 64);
            }
            w.Se(SecondChromaQpOffset);
        }
        return w.Trailing().ToArray();
    }

    public byte[] Nal(int chromaFormat = 1) => AvcTest.Nal(3, 8, Rbsp(chromaFormat));
}

internal sealed record AvcSliceSpec
{
    public int FirstMb { get; init; }
    /// <summary>0 P, 1 B, 2 I, 3 SP, 4 SI (add 5 for "all slices of the picture have this type").</summary>
    public int SliceType { get; init; } = 2;
    public int FrameNum { get; init; }
    public bool FieldPic { get; init; }
    public bool Bottom { get; init; }
    public bool Idr { get; init; }
    public int IdrPicId { get; init; }
    public int PocLsb { get; init; }
    public int DeltaPocBottom { get; init; }
    public int DeltaPoc0 { get; init; }
    public int DeltaPoc1 { get; init; }
    public int RedundantPicCnt { get; init; }
    public bool DirectSpatial { get; init; } = true;
    public int? NumRefL0Minus1 { get; init; }
    public int? NumRefL1Minus1 { get; init; }
    public bool Modification { get; init; }
    public bool PredWeights { get; init; }
    public int RefIdc { get; init; } = 2;
    public bool NoOutputOfPriorPics { get; init; }
    public bool LongTermReference { get; init; }
    /// <summary>Memory management operations: (operation, first parameter, second parameter).</summary>
    public (int Op, int A, int B)[]? Mmco { get; init; }
    public int CabacInitIdc { get; init; }
    public int QpDelta { get; init; }
    public bool SpForSwitch { get; init; }
    public int QsDelta { get; init; }
    public int DisableDeblocking { get; init; }
    public int ChangeCycle { get; init; }
    public int ColourPlane { get; init; }
    public int DataBytes { get; init; } = 6;

    public byte[] Rbsp(AvcSpsSpec sps, AvcPpsSpec pps)
    {
        var w = new AvcBitWriter();
        var type = SliceType % 5;
        w.Ue(FirstMb).Ue(SliceType).Ue(pps.Id);
        if (sps.SeparateColourPlane) w.U(2, ColourPlane);
        w.U(sps.Log2MaxFrameNum, FrameNum);
        if (!sps.FrameMbsOnly)
        {
            w.Flag(FieldPic);
            if (FieldPic) w.Flag(Bottom);
        }
        if (Idr) w.Ue(IdrPicId);
        if (sps.PocType == 0)
        {
            w.U(sps.Log2MaxPocLsb, PocLsb);
            if (pps.BottomFieldPocPresent && !FieldPic) w.Se(DeltaPocBottom);
        }
        else if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            w.Se(DeltaPoc0);
            if (pps.BottomFieldPocPresent && !FieldPic) w.Se(DeltaPoc1);
        }
        if (pps.RedundantPicCnt) w.Ue(RedundantPicCnt);
        if (type == 1) w.Flag(DirectSpatial);
        var l0 = NumRefL0Minus1 ?? pps.NumRefIdxL0Minus1;
        var l1 = NumRefL1Minus1 ?? pps.NumRefIdxL1Minus1;
        if (type is 0 or 1 or 3)
        {
            var overrideCounts = NumRefL0Minus1.HasValue || NumRefL1Minus1.HasValue;
            w.Flag(overrideCounts);
            if (overrideCounts)
            {
                w.Ue(l0);
                if (type == 1) w.Ue(l1);
            }
        }
        if (type is not (2 or 4))
        {
            w.Flag(Modification);
            if (Modification) w.Ue(0).Ue(0).Ue(1).Ue(0).Ue(2).Ue(0).Ue(3);
        }
        if (type == 1)
        {
            w.Flag(Modification);
            if (Modification) w.Ue(1).Ue(0).Ue(3);
        }
        if ((pps.WeightedPred && type is 0 or 3) || (pps.WeightedBipredIdc == 1 && type == 1))
        {
            w.Ue(5);
            if (sps.ChromaArrayType != 0) w.Ue(4);
            WriteWeights(w, sps, l0);
            if (type == 1) WriteWeights(w, sps, l1);
        }
        if (RefIdc != 0) WriteMarking(w);
        if (pps.Cabac && type is not (2 or 4)) w.Ue(CabacInitIdc);
        w.Se(QpDelta);
        if (type is 3 or 4)
        {
            if (type == 3) w.Flag(SpForSwitch);
            w.Se(QsDelta);
        }
        if (pps.DeblockingControl)
        {
            w.Ue(DisableDeblocking);
            if (DisableDeblocking != 1) w.Se(1).Se(-1);
        }
        if (pps.SliceGroups > 1 && pps.MapType is >= 3 and <= 5)
        {
            var rate = pps.ChangeRateMinus1 + 1;
            var units = (sps.PicSizeInMapUnits + rate - 1) / rate + 1;
            w.U(BitOperations.Log2((uint)units - 1) + 1, ChangeCycle);
        }
        for (var i = 0; i < DataBytes; i++) w.U(8, 0x5A);
        return w.Trailing().ToArray();
    }

    private void WriteWeights(AvcBitWriter w, AvcSpsSpec sps, int lastIndex)
    {
        for (var i = 0; i <= lastIndex; i++)
        {
            w.Flag(PredWeights);
            if (PredWeights) w.Se(30 + i).Se(2);
            if (sps.ChromaArrayType == 0) continue;
            w.Flag(PredWeights);
            if (PredWeights) w.Se(31).Se(-1).Se(29).Se(1);
        }
    }

    private void WriteMarking(AvcBitWriter w)
    {
        if (Idr)
        {
            w.Flag(NoOutputOfPriorPics).Flag(LongTermReference);
            return;
        }
        w.Flag(Mmco is not null);
        if (Mmco is null) return;
        foreach (var (op, a, b) in Mmco)
        {
            w.Ue(op);
            switch (op)
            {
                case 1 or 2 or 4 or 6:
                    w.Ue(a);
                    break;
                case 3:
                    w.Ue(a).Ue(b);
                    break;
            }
        }
        w.Ue(0);
    }

    public byte[] Nal(AvcSpsSpec sps, AvcPpsSpec pps) => AvcTest.Nal(RefIdc, Idr ? 5 : 1, Rbsp(sps, pps));
}

/// <summary>Builders for NAL units, SEI messages, samples and avcC payloads.</summary>
internal static class AvcTest
{
    public static byte[] Escape(ReadOnlySpan<byte> rbsp)
    {
        var output = new List<byte>(rbsp.Length + 8);
        var zeros = 0;
        foreach (var b in rbsp)
        {
            if (zeros >= 2 && b <= 3)
            {
                output.Add(3);
                zeros = 0;
            }
            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. output];
    }

    public static byte[] Nal(int refIdc, int type, byte[] rbsp) => [(byte)((refIdc << 5) | type), .. Escape(rbsp)];

    /// <summary>
    /// An SPS NAL unit that ends inside its VUI, the way a real one does: <paramref name="vuiStart"/> writes the VUI from
    /// aspect_ratio_info_present_flag on, and the stop bit and the alignment zeros of the RBSP follow its last bit. Slices and picture
    /// parameter sets built for <paramref name="spec"/> fit the result.
    /// </summary>
    /// <param name="stopBit">
    /// False builds an SPS that simply runs out of bytes after the last bit written, without trailing bits. The cut has to fall on a byte
    /// boundary then, so the profile and the cropping of <paramref name="spec"/> are varied until it does.
    /// </param>
    public static byte[] CutSps(AvcSpsSpec spec, Action<AvcBitWriter> vuiStart, bool stopBit = true)
    {
        int[] profiles = stopBit ? [spec.Profile] : [spec.Profile, spec.Profile == 77 ? 100 : 77];
        foreach (var profile in profiles)
        {
            for (var pad = -1; pad < (stopBit ? 0 : 64); pad++)
            {
                (int, int, int, int)? crop = pad < 0 ? spec.Crop : (pad % 8, pad / 8, 0, 0);
                var rbsp = (spec with { Profile = profile, Crop = crop, Vui = null }).Rbsp();
                // The last one bit is the stop bit of the trailing bits; the bit before it is vui_parameters_present_flag (0).
                var stop = rbsp.Length * 8 - 1;
                while ((rbsp[stop >> 3] >> (7 - (stop & 7)) & 1) == 0) stop--;
                var w = new AvcBitWriter();
                for (var i = 0; i < stop - 1; i++) w.U(1, rbsp[i >> 3] >> (7 - (i & 7)) & 1);
                w.Flag(true);
                vuiStart(w);
                if (stopBit) return Nal(3, 7, w.Trailing().ToArray());
                if (w.BitCount % 8 == 0) return Nal(3, 7, w.ToArray());
            }
        }
        throw new InvalidOperationException("no variant of the SPS ends on a byte boundary");
    }

    /// <summary>A NAL unit made of a header byte and raw bytes that are not escaped.</summary>
    public static byte[] RawNal(int refIdc, int type, params byte[] payload) => [(byte)((refIdc << 5) | type), .. payload];

    public static byte[] Sample(int lengthSize, params byte[][] nals)
    {
        var output = new List<byte>();
        foreach (var nal in nals)
        {
            for (var i = lengthSize - 1; i >= 0; i--) output.Add((byte)(nal.Length >> (8 * i)));
            output.AddRange(nal);
        }
        return [.. output];
    }

    public static byte[] AnnexB(params byte[][] nals)
    {
        var output = new List<byte>();
        foreach (var nal in nals)
        {
            output.AddRange([0, 0, 0, 1]);
            output.AddRange(nal);
        }
        return [.. output];
    }

    public static byte[] AvcC(IReadOnlyList<byte[]> sps, IReadOnlyList<byte[]> pps, int lengthSize = 4, int version = 1, bool extension = true)
    {
        var profile = sps.Count > 0 && sps[0].Length > 3 ? sps[0][1] : 100;
        var output = new List<byte>
        {
            (byte)version, (byte)profile, sps.Count > 0 && sps[0].Length > 3 ? sps[0][2] : (byte)0,
            sps.Count > 0 && sps[0].Length > 3 ? sps[0][3] : (byte)40, (byte)(0xFC | (lengthSize - 1)), (byte)(0xE0 | sps.Count)
        };
        foreach (var nal in sps)
        {
            output.AddRange([(byte)(nal.Length >> 8), (byte)nal.Length]);
            output.AddRange(nal);
        }
        output.Add((byte)pps.Count);
        foreach (var nal in pps)
        {
            output.AddRange([(byte)(nal.Length >> 8), (byte)nal.Length]);
            output.AddRange(nal);
        }
        if (extension && AvcSpsSpec.HasChromaInfo(profile)) output.AddRange([0xFD, 0xF8, 0xF8, 0]);
        return [.. output];
    }

    public static void WriteScalingList(AvcBitWriter w, int mode, int size)
    {
        w.Flag(mode != 0);
        switch (mode)
        {
            case 1:
                w.Se(-8);
                break;
            case 2:
                w.Se(8);
                for (var j = 1; j < size; j++) w.Se(0);
                break;
            case 3:
                w.Se(8);
                for (var j = 1; j < 4; j++) w.Se(0);
                w.Se(-16);
                break;
        }
    }

    // SEI

    public static byte[] Sei(params (int Type, byte[] Payload)[] messages)
    {
        var rbsp = new List<byte>();
        foreach (var (type, payload) in messages)
        {
            Variable(rbsp, type);
            Variable(rbsp, payload.Length);
            rbsp.AddRange(payload);
        }
        rbsp.Add(0x80);
        return Nal(0, 6, [.. rbsp]);
    }

    private static void Variable(List<byte> output, int value)
    {
        while (value >= 255)
        {
            output.Add(0xFF);
            value -= 255;
        }
        output.Add((byte)value);
    }

    public static (int, byte[]) RecoveryPoint(int frameCount = 0, bool exact = true, bool broken = false) =>
        (6, new AvcBitWriter().Ue(frameCount).Flag(exact).Flag(broken).U(2, 0).Trailing().ToArray());

    public static (int, byte[]) UserData(Guid uuid, string text)
    {
        var raw = uuid.ToByteArray();
        var big = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(big, BinaryPrimitives.ReadUInt32LittleEndian(raw));
        BinaryPrimitives.WriteUInt16BigEndian(big.AsSpan(4), BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4)));
        BinaryPrimitives.WriteUInt16BigEndian(big.AsSpan(6), BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(6)));
        raw.AsSpan(8).CopyTo(big.AsSpan(8));
        return (5, [.. big, .. Encoding.ASCII.GetBytes(text), 0]);
    }

    public static readonly Guid X264Uuid = new("dc45e9bd-e6d9-48b7-962c-d820d923eeef");

    public static (int, byte[]) X264Banner(int core = 165, string options = "cabac=1 ref=3 bframes=2 b_pyramid=2 open_gop=0 keyint=250") =>
        UserData(X264Uuid, $"x264 - core {core} r3223 0480cb0 - H.264/MPEG-4 AVC codec - Copyleft 2003-2025 - http://www.videolan.org/x264.html - options: {options}");

    public static (int, byte[]) MasteringDisplay(int[] x, int[] y, int whiteX, int whiteY, uint max, uint min)
    {
        var w = new AvcBitWriter();
        for (var i = 0; i < 3; i++) w.U(16, x[i]).U(16, y[i]);
        return (137, w.U(16, whiteX).U(16, whiteY).U(32, max).U(32, min).ToArray());
    }

    public static (int, byte[]) ContentLight(int maxCll, int maxFall) => (144, new AvcBitWriter().U(16, maxCll).U(16, maxFall).ToArray());

    public static (int, byte[]) AlternativeTransfer(int transfer) => (147, [(byte)transfer]);

    public static (int, byte[]) AtscCaptions() => (4, [0xB5, 0x00, 0x31, (byte)'G', (byte)'A', (byte)'9', (byte)'4', 3, 0xC1, 0xFF]);

    public static (int, byte[]) PicTiming(int pictureStructure, AvcHrdSpec? hrd = null)
    {
        var w = new AvcBitWriter();
        if (hrd is not null) w.U(hrd.RemovalDelayLength, 3).U(hrd.DpbDelayLength, 4);
        return (1, w.U(4, pictureStructure).Trailing().ToArray());
    }

    // Whole streams

    public static byte[] Aud(int primaryPicType = 7) => RawNal(0, 9, (byte)((primaryPicType << 5) | 0x10));

    public static byte[] Filler(int bytes) => RawNal(0, 12, [.. Enumerable.Repeat((byte)0xFF, bytes), 0x80]);
}

internal sealed record AvcRun(TrackAnalysisOutcome Outcome, FrozenFindings Findings, TrackInfo Track)
{
    public ITrackAnalysis Analysis => Outcome.Analysis ?? throw new InvalidOperationException("no analysis was returned");

    public long Count(RuleInfo rule) => Findings.Hits.Where(h => h.Rule.Id == rule.Id).Sum(h => h.Total);

    public bool Has(RuleInfo rule) => Count(rule) > 0;

    public IEnumerable<string> Rules => Findings.Hits.Select(h => h.Rule.Id).Distinct();

    public CoverageEntry Coverage => Outcome.Coverage.Single(c => c.Scope == AvcTrackScanner.Scope);

    public string Dump() => string.Join("; ", Findings.Hits.Select(h => $"{h.Rule.Id} x{h.Total}")) + " | "
        + string.Join("; ", Findings.Items.Take(6).Select(i => $"{i.RuleId}: {i.Message}"));
}

/// <summary>A synthetic track: samples concatenated into one in-memory "file", described through a real <see cref="TrackIndex"/>.</summary>
internal sealed class AvcTestTrack
{
    private readonly List<byte> file = [];
    private readonly List<(long Offset, uint Size, long Dts, int Cto, uint Duration, bool Sync, ushort Entry)> samples = [];
    private readonly List<(string Type, byte[]? AvcC, int Width, int Height)> entries = [];
    private long nextDts;

    public uint TimeScale { get; init; } = 25;

    public AvcTestTrack WithEntry(byte[]? avcC, string type = "avc1", int width = 96, int height = 64)
    {
        entries.Add((type, avcC, width, height));
        return this;
    }

    public AvcTestTrack Add(byte[] sample, bool sync = false, int cto = 0, uint duration = 1, int entry = 1)
    {
        samples.Add((file.Count + 4096, (uint)sample.Length, nextDts, cto, duration, sync, (ushort)entry));
        file.AddRange(sample);
        nextDts += duration;
        return this;
    }

    public int Count => samples.Count;

    public byte[] Bytes() => [.. new byte[4096], .. file];

    public TrackInfo Build()
    {
        var index = new TrackIndex(TimeScale, samples.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            index.TryAppend(s.Offset, s.Size, s.Dts, s.Cto, s.Duration, s.Sync, 0, s.Entry);
        }
        var infos = new List<SampleEntryInfo>();
        for (var i = 0; i < entries.Count; i++)
        {
            var (type, avcC, width, height) = entries[i];
            var children = new List<ChildBoxInfo>();
            if (avcC is not null) children.Add(new ChildBoxInfo("avcC", 100 + i * 1000, 108 + i * 1000, avcC.Length, avcC));
            infos.Add(new SampleEntryInfo(i + 1, type, 90 + i * 1000, 130 + (avcC?.Length ?? 0), width, height, 0, 0, 0, children));
        }
        return new TrackInfo(1, 1, "vide", TimeScale, index, infos);
    }

    public AvcRun Run(BitstreamMode mode = BitstreamMode.Full, AnalysisBudget? budget = null, long byteBudget = long.MaxValue, byte[]? overrideBytes = null,
        int examplesPerRule = 50, AvcScanSettings? settings = null)
    {
        var track = Build();
        using var source = new MemoryMediaSource(overrideBytes ?? Bytes());
        return AvcRunner.Run(track, source, mode, budget, byteBudget, examplesPerRule, settings);
    }

    /// <summary>
    /// The state the scan holds once sample <paramref name="sample"/> (zero-based) is recorded, measured with an unlimited budget. A budget of
    /// exactly that many bytes lets the same scan get that far and refuses the next thing it wants to keep.
    /// </summary>
    public long StateAfter(int sample, BitstreamMode mode = BitstreamMode.Full)
    {
        var budget = AnalysisBudget.Unlimited();
        long state = -1;
        Run(mode, budget, settings: new AvcScanSettings { SampleRecorded = recorded => { if (recorded == sample) state = budget.StateBytes; } });
        return state >= 0 ? state : throw new InvalidOperationException($"sample {sample} was not recorded");
    }
}

internal static class AvcRunner
{
    public static AvcRun Run(TrackInfo track, IMediaSource source, BitstreamMode mode = BitstreamMode.Full, AnalysisBudget? budget = null, long byteBudget = long.MaxValue,
        int examplesPerRule = 50, AvcScanSettings? settings = null)
    {
        var sink = new FindingSink(examplesPerRule: examplesPerRule);
        var context = new TrackAnalysisContext(track, source, sink, budget ?? AnalysisBudget.Unlimited(), mode, byteBudget);
        var outcome = new AvcAnalyzer(settings).Analyze(context);
        return new AvcRun(outcome, sink.Freeze(), track);
    }
}

internal sealed record AvcPacket(long Pts, long Dts, long Duration, uint Size, long Position, string Flags)
{
    public bool IsKey => Flags.Length > 0 && Flags[0] == 'K';
}

internal sealed record AvcFrame(long Pts, bool Key, char PictureType, bool Interlaced, uint Size);

/// <summary>A real fixture from tests\Fixtures, turned into a track the way the sample-table stage would, with the ffprobe oracles next to it.</summary>
internal sealed class AvcFixture : IDisposable
{
    private AvcFixture(string name, TrackInfo track, IMediaSource source, IReadOnlyList<AvcPacket> packets, IReadOnlyList<AvcFrame> frames, JsonElement video)
    {
        Name = name;
        Track = track;
        Source = source;
        Packets = packets;
        Frames = frames;
        Video = video;
    }

    public string Name { get; }
    public TrackInfo Track { get; }
    public IMediaSource Source { get; }
    public IReadOnlyList<AvcPacket> Packets { get; }
    public IReadOnlyList<AvcFrame> Frames { get; }
    /// <summary>The ffprobe stream object of the video stream.</summary>
    public JsonElement Video { get; }

    public static readonly string[] HealthyNames =
    [
        "avc_aac_bframes.mp4", "avc_aac_faststart.mp4", "avc_aac_quicktime.mov", "avc_pyramid_multislice.mp4", "avc_open_gop.mp4",
        "avc_baseline_poc2.mp4", "avc_cavlc_main.mp4", "avc_interlaced_mbaff.mp4", "avc_10bit_hdr10.mp4", "avc_vfr_gaps.mp4"
    ];

    public AvcRun Run(BitstreamMode mode = BitstreamMode.Full, AnalysisBudget? budget = null, long byteBudget = long.MaxValue) =>
        AvcRunner.Run(Track, Source, mode, budget, byteBudget);

    public static AvcFixture Load(string name)
    {
        var path = Mp4Enterprise.TestSupport.TestFiles.Fixture(name);
        var stem = path[..path.LastIndexOf('.')];
        var bytes = File.ReadAllBytes(path);
        using var json = JsonDocument.Parse(File.ReadAllText(stem + ".streams.json"));
        var video = json.RootElement.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video").Clone();
        var streamIndex = video.GetProperty("index").GetInt32();
        var timeBase = video.GetProperty("time_base").GetString()!.Split('/');
        var timeScale = uint.Parse(timeBase[1], CultureInfo.InvariantCulture);

        var packets = new List<AvcPacket>();
        foreach (var line in File.ReadLines(stem + ".packets.csv"))
        {
            var parts = line.Split(',');
            if (parts.Length < 7 || int.Parse(parts[0], CultureInfo.InvariantCulture) != streamIndex) continue;
            packets.Add(new AvcPacket(long.Parse(parts[1], CultureInfo.InvariantCulture), long.Parse(parts[2], CultureInfo.InvariantCulture),
                long.Parse(parts[3], CultureInfo.InvariantCulture), uint.Parse(parts[4], CultureInfo.InvariantCulture),
                long.Parse(parts[5], CultureInfo.InvariantCulture), parts[6]));
        }

        var frames = new List<AvcFrame>();
        foreach (var line in File.ReadLines(stem + ".frames.csv"))
        {
            var parts = line.Split(',');
            if (parts.Length < 7 || int.Parse(parts[0], CultureInfo.InvariantCulture) != streamIndex) continue;
            frames.Add(new AvcFrame(long.Parse(parts[2], CultureInfo.InvariantCulture), parts[1] == "1", parts[5][0], parts[6] == "1",
                uint.Parse(parts[4], CultureInfo.InvariantCulture)));
        }

        var entry = ReadEntry(bytes);
        var first = packets[0].Dts;
        var index = new TrackIndex(timeScale, packets.Count);
        foreach (var packet in packets)
            index.TryAppend(packet.Position, packet.Size, packet.Dts - first, (int)(packet.Pts - packet.Dts), (uint)packet.Duration, packet.IsKey, 0, 1);
        var track = new TrackInfo(1, 1, "vide", timeScale, index, [entry]);
        return new AvcFixture(name, track, new FileMediaSource(path), packets, frames, video);
    }

    private static SampleEntryInfo ReadEntry(byte[] file)
    {
        foreach (var moov in Boxes(file, 0, file.Length).Where(b => b.Type == "moov"))
        {
            foreach (var trak in Boxes(file, moov.Payload, moov.End).Where(b => b.Type == "trak"))
            {
                var stbl = Find(file, Find(file, Find(file, trak, "mdia"), "minf"), "stbl");
                var stsd = Find(file, stbl, "stsd");
                foreach (var entry in Boxes(file, stsd.Payload + 8, stsd.End))
                {
                    if (entry.Type is not ("avc1" or "avc2" or "avc3" or "avc4")) continue;
                    var width = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(entry.Payload + 24));
                    var height = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(entry.Payload + 26));
                    var children = Boxes(file, entry.Payload + 78, entry.End)
                        .Select(c => new ChildBoxInfo(c.Type, c.Payload - 8, c.Payload, c.End - c.Payload, file[c.Payload..c.End]))
                        .ToList();
                    return new SampleEntryInfo(1, entry.Type, entry.Payload - 8, entry.End - entry.Payload + 8, width, height, 0, 0, 0, children);
                }
            }
        }
        throw new InvalidDataException("no AVC sample entry found");
    }

    private static (string Type, int Payload, int End) Find(byte[] file, (string Type, int Payload, int End) parent, string type) =>
        Boxes(file, parent.Payload, parent.End).First(b => b.Type == type);

    private static IEnumerable<(string Type, int Payload, int End)> Boxes(byte[] file, int start, int end)
    {
        var position = start;
        while (position + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position));
            var type = Encoding.Latin1.GetString(file, position + 4, 4);
            var header = 8;
            if (size == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(position + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }
            if (size < header || position + size > end) yield break;
            yield return (type, position + header, (int)(position + size));
            position += (int)size;
        }
    }

    public void Dispose() => Source.Dispose();
}
