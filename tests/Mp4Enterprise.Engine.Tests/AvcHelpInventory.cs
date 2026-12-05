using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Collects every field row the AVC describers can produce: all fixtures plus one synthetic stream that uses the exotic syntax the fixtures lack.</summary>
internal static class AvcInventory
{
    public static SortedDictionary<string, FieldRow> Collect()
    {
        var rows = new SortedDictionary<string, FieldRow>(StringComparer.Ordinal);
        foreach (var name in AvcFixture.HealthyNames)
        {
            using var fixture = AvcFixture.Load(name);
            Describe(fixture.Run(), fixture.Source, rows);
        }

        var track = ExoticTrack();
        using var source = new MemoryMediaSource(track.Bytes());
        var run = AvcRunner.Run(track.Build(), source);
        Describe(run, source, rows);
        return rows;
    }

    public static void Describe(AvcRun run, IMediaSource source, SortedDictionary<string, FieldRow> rows)
    {
        for (var epoch = 0; epoch < run.Analysis.EpochCount; epoch++)
        {
            var recorder = new FieldRecorder("epoch");
            run.Analysis.DescribeEpoch(epoch, recorder);
            Add(recorder.Complete(), rows);
        }
        for (var sample = 0; sample < run.Analysis.SamplesAnalyzed; sample++)
        {
            var recorder = new FieldRecorder("sample", 20_000);
            run.Analysis.DescribeSample(sample, source, recorder);
            Add(recorder.Complete(), rows);
        }
    }

    private static void Add(FieldDocument document, SortedDictionary<string, FieldRow> rows)
    {
        foreach (var row in document.Rows)
            if (row.Path.Length > 0) rows.TryAdd(row.Path, row);
    }

    public static AvcVuiSpec FullVui { get; } = new()
    {
        AspectRatioIdc = 255, OverscanAppropriate = true, VideoSignal = true, VideoFormat = 5, FullRange = true, ColourDescription = true,
        Primaries = 9, Transfer = 16, Matrix = 9, ChromaLoc = true, Timing = true, NalHrd = new AvcHrdSpec { CpbCount = 2 }, VclHrd = new AvcHrdSpec(),
        LowDelay = true, PicStruct = true, Restriction = true,
    };

    public static AvcSpsSpec ExoticSps { get; } = new()
    {
        Profile = 244, Level = 51, Id = 0, ChromaFormat = 3, BitDepthLuma = 10, BitDepthChroma = 9, TransformBypass = true,
        ScalingModes = [1, 2, 3, 0, 2, 1, 2, 3, 0, 0, 0, 0], Log2MaxFrameNum = 5, PocType = 1, OffsetForNonRefPic = -1, OffsetForTopToBottom = 1,
        OffsetForRefFrame = [2, 3], MaxRefFrames = 4, Gaps = true, WidthMbs = 6, HeightMapUnits = 2, FrameMbsOnly = false, Mbaff = true,
        Crop = (1, 1, 1, 1), Vui = FullVui,
    };

    public static AvcSpsSpec SeparatePlaneSps { get; } = new()
    {
        Profile = 244, Level = 40, Id = 1, ChromaFormat = 3, SeparateColourPlane = true, Log2MaxFrameNum = 4, PocType = 0, Log2MaxPocLsb = 6,
        MaxRefFrames = 2, WidthMbs = 6, HeightMapUnits = 4,
    };

    public static AvcPpsSpec[] FmoPps { get; } = Enumerable.Range(0, 7).Select(t => new AvcPpsSpec
    {
        Id = t, SpsId = 0, SliceGroups = t is >= 3 and <= 5 ? 2 : 3, MapType = t, MapUnitsMinus1 = 11, ChangeDirection = true, ChangeRateMinus1 = 3,
        BottomFieldPocPresent = true, WeightedPred = true, WeightedBipredIdc = 1, DeblockingControl = true, ConstrainedIntra = true, RedundantPicCnt = true,
        NumRefIdxL0Minus1 = 1, NumRefIdxL1Minus1 = 1, InitQpMinus26 = -3, InitQsMinus26 = 2, ChromaQpOffset = -1,
        Tail = true, Transform8x8 = true, ScalingModes = [2, 3, 1, 0, 0, 0, 2, 0, 0, 0, 0, 0], SecondChromaQpOffset = -2,
    }).ToArray();

    public static AvcPpsSpec PlanePps { get; } = new() { Id = 7, SpsId = 1, Cabac = false };

    public static AvcTestTrack ExoticTrack()
    {
        var sps = ExoticSps;
        var pps = FmoPps;
        var baselineSps = new AvcSpsSpec { Profile = 66, Constraints = 0xC0, Level = 30, Id = 2, PocType = 2, MaxRefFrames = 1, WidthMbs = 2, HeightMapUnits = 2 };
        var spsNals = new[] { sps.Nal(), SeparatePlaneSps.Nal(), baselineSps.Nal() };
        var ppsNals = pps.Select(p => p.Nal(3)).Append(PlanePps.Nal(3)).ToArray();

        var spsExtension = AvcTest.Nal(0, 13, new AvcBitWriter().Ue(0).Ue(1).Ue(0).Flag(false).U(9, 255).U(9, 0).Flag(false).Trailing().ToArray());
        var avcC = AvcTest.AvcC(spsNals, ppsNals, extension: false).Concat(new byte[] { 0xFF, 0xFA, 0xF9, 1, (byte)(spsExtension.Length >> 8), (byte)spsExtension.Length })
            .Concat(spsExtension).ToArray();

        var track = new AvcTestTrack().WithEntry(avcC).WithEntry(AvcTest.AvcC([], [], extension: false), "avc3");
        byte[] Slice(AvcSliceSpec spec, AvcSpsSpec s, AvcPpsSpec p) => spec.Nal(s, p);

        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { Idr = true, IdrPicId = 3, SliceType = 7, LongTermReference = true, NoOutputOfPriorPics = true }, sps, pps[0])), sync: true);
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec
        {
            SliceType = 5, FrameNum = 1, FieldPic = true, Bottom = true, DeltaPoc0 = -2, NumRefL0Minus1 = 3, Modification = true, PredWeights = true,
            Mmco = [(1, 2, 0), (2, 3, 0), (3, 1, 2), (4, 5, 0), (5, 0, 0), (6, 1, 0)], CabacInitIdc = 2, QpDelta = -3, DisableDeblocking = 2, RedundantPicCnt = 1,
        }, sps, pps[1])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec
        {
            SliceType = 6, FrameNum = 2, DirectSpatial = false, NumRefL0Minus1 = 2, NumRefL1Minus1 = 1, Modification = true, PredWeights = true,
            DeltaPoc0 = -2, DeltaPoc1 = 1, RedundantPicCnt = 1, RefIdc = 0, DisableDeblocking = 1,
        }, sps, pps[2])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { SliceType = 3, FrameNum = 3, SpForSwitch = true, QsDelta = 2, ChangeCycle = 2, NumRefL0Minus1 = 1 }, sps, pps[3])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { SliceType = 4, FrameNum = 4, QsDelta = -2, ChangeCycle = 1 }, sps, pps[4])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { SliceType = 2, FrameNum = 5, ChangeCycle = 1, FirstMb = 4 }, sps, pps[5])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { SliceType = 2, FrameNum = 6 }, sps, pps[6])));
        track.Add(AvcTest.Sample(4, Slice(new AvcSliceSpec { SliceType = 5, FrameNum = 7, ColourPlane = 2, PocLsb = 5, NumRefL0Minus1 = 1 }, SeparatePlaneSps, PlanePps)));

        var timingHrd = FullVui.NalHrd;
        track.Add(AvcTest.Sample(4,
            AvcTest.Aud(2),
            AvcTest.Sei(AvcTest.PicTiming(3, timingHrd), AvcTest.X264Banner(), AvcTest.RecoveryPoint(2, exact: false, broken: true), AvcTest.AtscCaptions(),
                AvcTest.MasteringDisplay([34000, 13250, 7500], [16000, 34500, 3000], 15635, 16450, 10000000, 1), AvcTest.ContentLight(1000, 400),
                AvcTest.AlternativeTransfer(18), AvcTest.UserData(Guid.Parse("11111111-2222-3333-4444-555555555555"), "other producer"),
                (0, [1, 2, 3]), (3, [0xFF, 0xFF]), (200, [9, 9, 9, 9]), (500, [7])),
            AvcTest.Filler(5),
            Slice(new AvcSliceSpec { Idr = true, IdrPicId = 4, SliceType = 7 }, sps, pps[0]),
            AvcTest.RawNal(3, 10), AvcTest.RawNal(3, 11)), sync: true);

        track.Add(AvcTest.Sample(4, sps.Nal(), pps[0].Nal(3), Slice(new AvcSliceSpec { Idr = true, IdrPicId = 5, SliceType = 7 }, sps, pps[0])), sync: true, entry: 2);
        return track;
    }
}
