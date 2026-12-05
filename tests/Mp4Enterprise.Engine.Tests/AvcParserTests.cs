using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs.Avc;

namespace Mp4Enterprise.Engine.Tests;

public sealed class AvcParserTests
{
    // A 1080p High@4.0 SPS as x264 writes it. Decoded independently (a Python Exp-Golomb reader, not this library):
    // profile 100, level 40, 120x68 macroblocks with 4 crop rows, log2_max_frame_num 4, POC type 0 with 6 lsb bits, 4 reference frames,
    // VUI with aspect_ratio_idc 1, timing 1/60 and bitstream restrictions (reorder 2, max_dec_frame_buffering 4, log2 mv length 11).
    private static readonly byte[] Sps1080p = Convert.FromHexString("67640028ACD940780227E5C044000003000400000300F03C60C658");

    private static AvcSps ParseSps(AvcSpsSpec spec) => AvcParameterSetParser.ParseSps(spec.Nal(), 0);

    private static AvcPps ParsePps(AvcPpsSpec spec, int chromaFormat = 1, AvcParameterSets? sets = null) =>
        AvcParameterSetParser.ParsePps(spec.Nal(chromaFormat), 0, sets);

    private static List<AvcIssue> IssuesOf(AvcSps sps)
    {
        var issues = new List<AvcIssue>();
        AvcParameterSetIssues.Collect(sps, "SPS", "avcC.sps.", 0, issues);
        return issues;
    }

    private static List<AvcIssue> IssuesOf(AvcPps pps)
    {
        var issues = new List<AvcIssue>();
        AvcParameterSetIssues.Collect(pps, "PPS", "avcC.pps.", 0, issues);
        return issues;
    }

    private static bool Has(IEnumerable<AvcIssue> issues, RuleInfo rule) => issues.Any(issue => issue.Rule.Id == rule.Id);

    private static AvcIssue Only(IEnumerable<AvcIssue> issues, RuleInfo rule) => Assert.Single(issues, issue => issue.Rule.Id == rule.Id);

    // SPS

    [Fact]
    public void RealWorld1080pSpsParsesToTheValuesOfAnIndependentDecode()
    {
        var sps = AvcParameterSetParser.ParseSps(Sps1080p, 100);

        Assert.True(sps.IsUsable);
        Assert.Equal(100, sps.ProfileIdc);
        Assert.Equal(40, sps.LevelIdc);
        Assert.Equal(1u, sps.ChromaFormatIdc);
        Assert.Equal(8, sps.BitDepthLuma);
        Assert.Equal(4, sps.Log2MaxFrameNum);
        Assert.Equal(0u, sps.PocType);
        Assert.Equal(6, sps.Log2MaxPocLsb);
        Assert.Equal(4u, sps.MaxNumRefFrames);
        Assert.True(sps.FrameMbsOnly);
        Assert.True(sps.Direct8x8Inference);
        Assert.Equal(1920L, sps.Width);
        Assert.Equal(1088L, sps.Height);
        Assert.Equal(1920L, sps.CroppedWidth);
        Assert.Equal(1080L, sps.CroppedHeight);
        Assert.Equal(8160L, sps.FrameSizeInMbs);
        Assert.Equal(100L, sps.Offset);
        Assert.Equal(Sps1080p, sps.Raw);

        var vui = Assert.IsType<AvcVui>(sps.Vui);
        Assert.False(sps.VuiTruncated);
        Assert.Equal(1, vui.AspectRatioIdc);
        Assert.Equal(1u, vui.NumUnitsInTick);
        Assert.Equal(60u, vui.TimeScale);
        Assert.Equal(30.0, vui.FramesPerSecond);
        Assert.False(vui.FixedFrameRate);
        Assert.True(vui.BitstreamRestriction);
        Assert.Equal(2u, vui.MaxNumReorderFrames);
        Assert.Equal(4u, vui.MaxDecFrameBuffering);
        Assert.Equal(11u, vui.Log2MaxMvLengthHorizontal);
        Assert.Empty(IssuesOf(sps));
    }

    [Theory]
    [InlineData(100, 1, 8, 8)]
    [InlineData(110, 1, 10, 10)]
    [InlineData(122, 2, 10, 10)]
    [InlineData(244, 3, 12, 12)]
    [InlineData(244, 0, 8, 8)]
    [InlineData(44, 3, 8, 8)]
    [InlineData(138, 1, 9, 8)]
    [InlineData(144, 3, 8, 8)]
    public void ProfilesWithChromaSyntaxCarryChromaFormatAndBitDepths(int profile, int chroma, int luma, int chromaDepth)
    {
        var sps = ParseSps(new AvcSpsSpec { Profile = profile, ChromaFormat = chroma, BitDepthLuma = luma, BitDepthChroma = chromaDepth });

        Assert.True(sps.IsUsable);
        Assert.Equal((uint)chroma, sps.ChromaFormatIdc);
        Assert.Equal(luma, sps.BitDepthLuma);
        Assert.Equal(chromaDepth, sps.BitDepthChroma);
        Assert.Equal(6L, sps.PicWidthInMbs);
        Assert.Empty(IssuesOf(sps));
    }

    [Theory]
    [InlineData(66)]
    [InlineData(77)]
    [InlineData(88)]
    public void ProfilesWithoutChromaSyntaxAreFourTwoZeroEightBit(int profile)
    {
        var sps = ParseSps(new AvcSpsSpec { Profile = profile, Level = 30, MaxRefFrames = 1 });

        Assert.True(sps.IsUsable);
        Assert.Equal(1u, sps.ChromaFormatIdc);
        Assert.Equal(8, sps.BitDepthLuma);
        Assert.Equal(8, sps.BitDepthChroma);
        Assert.Equal(30, sps.LevelIdc);
        Assert.Equal(1u, sps.MaxNumRefFrames);
        Assert.Empty(IssuesOf(sps));
    }

    [Theory]
    [InlineData(1, false, true, 2, 2)]
    [InlineData(1, false, false, 2, 4)]
    [InlineData(2, false, true, 2, 1)]
    [InlineData(2, false, false, 2, 2)]
    [InlineData(3, false, true, 1, 1)]
    [InlineData(3, false, false, 1, 2)]
    [InlineData(0, false, true, 1, 1)]
    [InlineData(0, false, false, 1, 2)]
    [InlineData(3, true, true, 1, 1)]
    [InlineData(3, true, false, 1, 2)]
    public void CropUnitsFollowChromaFormatAndFieldCoding(int chroma, bool separatePlanes, bool frameMbsOnly, int unitX, int unitY)
    {
        var sps = ParseSps(new AvcSpsSpec
        {
            Profile = 244, ChromaFormat = chroma, SeparateColourPlane = separatePlanes, FrameMbsOnly = frameMbsOnly, HeightMapUnits = 4,
            Crop = (1, 2, 3, 4)
        });

        Assert.True(sps.IsUsable);
        Assert.Equal(unitX, sps.CropUnitX);
        Assert.Equal(unitY, sps.CropUnitY);
        Assert.Equal(96 - unitX * 3, sps.CroppedWidth);
        Assert.Equal(sps.Height - unitY * 7, sps.CroppedHeight);
    }

    [Fact]
    public void InterlacedStreamsCropToTheSameVisibleHeightAsProgressiveOnes()
    {
        var progressive = ParseSps(new AvcSpsSpec { WidthMbs = 120, HeightMapUnits = 68, Crop = (0, 0, 0, 4) });
        var interlaced = ParseSps(new AvcSpsSpec { WidthMbs = 120, HeightMapUnits = 34, FrameMbsOnly = false, Mbaff = true, Crop = (0, 0, 0, 2) });

        Assert.Equal(1080L, progressive.CroppedHeight);
        Assert.Equal(1080L, interlaced.CroppedHeight);
        Assert.Equal(1088L, interlaced.Height);
        Assert.True(interlaced.MbaffPossible);
        Assert.False(progressive.MbaffPossible);
    }

    [Theory]
    [InlineData(new[] { 1, 1, 1, 1, 1, 1, 1, 1 }, 244, 1, 8)]
    [InlineData(new[] { 2, 0, 3, 0, 2, 0, 1, 2 }, 100, 1, 5)]
    [InlineData(new[] { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 }, 244, 3, 12)]
    [InlineData(new[] { 0, 0, 0, 0, 0, 0, 0, 0 }, 100, 1, 0)]
    public void ScalingMatricesCountTheListsThatArePresent(int[] modes, int profile, int chroma, int expected)
    {
        var sps = ParseSps(new AvcSpsSpec { Profile = profile, ChromaFormat = chroma, ScalingModes = modes });

        Assert.True(sps.IsUsable);
        Assert.True(sps.ScalingMatrixPresent);
        Assert.Equal(expected, sps.ScalingListsParsed);
        Assert.Equal(2u, sps.MaxNumRefFrames);
        Assert.Equal(96L, sps.Width);
    }

    [Fact]
    public void ScalingListDeltaOutsideTheLegalRangeMakesTheSpsInvalid()
    {
        var rbsp = new AvcBitWriter().U(8, 100).U(8, 0).U(8, 40).Ue(0).Ue(1).Ue(0).Ue(0).Flag(false).Flag(true).Flag(true).Se(200).Trailing().ToArray();

        var sps = AvcParameterSetParser.ParseSps(AvcTest.Nal(3, 7, rbsp), 0);

        Assert.Equal(AvcParseStatus.Invalid, sps.Status);
        Assert.Equal("scaling_list", Assert.Single(sps.Problems).FieldPath);
    }

    [Fact]
    public void PictureOrderCountTypeOneKeepsItsOffsetCycle()
    {
        var sps = ParseSps(new AvcSpsSpec
        {
            Profile = 77, PocType = 1, DeltaPicOrderAlwaysZero = true, OffsetForNonRefPic = -1, OffsetForTopToBottom = 1, OffsetForRefFrame = [2, 3, -1]
        });

        Assert.True(sps.IsUsable);
        Assert.Equal(1u, sps.PocType);
        Assert.True(sps.DeltaPicOrderAlwaysZero);
        Assert.Equal(-1, sps.OffsetForNonRefPic);
        Assert.Equal(1, sps.OffsetForTopToBottomField);
        Assert.Equal([2, 3, -1], sps.OffsetForRefFrame);
        Assert.Equal(4L, sps.ExpectedDeltaPerPocCycle);
        Assert.Equal(96L, sps.Width);
    }

    [Fact]
    public void PictureOrderCountTypeTwoNeedsNoFurtherFields()
    {
        var sps = ParseSps(new AvcSpsSpec { Profile = 66, PocType = 2, MaxRefFrames = 1, Gaps = true });

        Assert.True(sps.IsUsable);
        Assert.Equal(2u, sps.PocType);
        Assert.True(sps.GapsInFrameNumAllowed);
        Assert.Equal(1u, sps.MaxNumRefFrames);
        Assert.Equal(96L, sps.Width);
    }

    [Fact]
    public void VuiFieldsAreDecodedIncludingBothHrdStructures()
    {
        var vui = new AvcVuiSpec
        {
            AspectRatioIdc = 255, SarWidth = 4, SarHeight = 3, OverscanAppropriate = true, VideoSignal = true, VideoFormat = 5, FullRange = true,
            ColourDescription = true, Primaries = 9, Transfer = 16, Matrix = 9, ChromaLoc = true, Timing = true, NumUnitsInTick = 1001, TimeScale = 60000,
            FixedFrameRate = true, NalHrd = new AvcHrdSpec { CpbCount = 2 }, VclHrd = new AvcHrdSpec { InitialDelayLength = 20 }, LowDelay = true,
            PicStruct = true, Restriction = true, MaxNumReorderFrames = 3, MaxDecFrameBuffering = 5
        };

        var sps = ParseSps(new AvcSpsSpec { Vui = vui });

        Assert.True(sps.IsUsable);
        Assert.False(sps.VuiTruncated);
        var parsed = Assert.IsType<AvcVui>(sps.Vui);
        Assert.Equal(255, parsed.AspectRatioIdc);
        Assert.Equal(4, parsed.SarWidth);
        Assert.Equal(3, parsed.SarHeight);
        Assert.True(parsed.OverscanAppropriate);
        Assert.True(parsed.FullRange);
        Assert.Equal(9, parsed.ColourPrimaries);
        Assert.Equal(16, parsed.TransferCharacteristics);
        Assert.Equal(9, parsed.MatrixCoefficients);
        Assert.True(parsed.ChromaLocInfoPresent);
        Assert.Equal(1001u, parsed.NumUnitsInTick);
        Assert.Equal(60000u, parsed.TimeScale);
        Assert.Equal(60000 / 2002.0, parsed.FramesPerSecond, 6);
        Assert.True(parsed.FixedFrameRate);
        Assert.True(parsed.HrdPresent);
        var nal = Assert.IsType<AvcHrd>(parsed.NalHrd);
        Assert.Equal(2u, nal.CpbCount);
        Assert.Equal(1001L << 10, nal.BitRate);
        Assert.Equal(2001L << 6, nal.CpbSize);
        Assert.True(nal.Cbr);
        Assert.Equal(24, nal.CpbRemovalDelayLength);
        Assert.Equal(20, Assert.IsType<AvcHrd>(parsed.VclHrd).InitialCpbRemovalDelayLength);
        Assert.True(parsed.LowDelayHrd);
        Assert.True(parsed.PicStructPresent);
        Assert.Equal(3u, parsed.MaxNumReorderFrames);
        Assert.Equal(5u, parsed.MaxDecFrameBuffering);
        Assert.Empty(IssuesOf(sps));
    }

    [Theory]
    [InlineData("sps_id", "seq_parameter_set_id")]
    [InlineData("chroma_format", "chroma_format_idc")]
    [InlineData("bit_depth_luma", "bit_depth_luma_minus8")]
    [InlineData("bit_depth_chroma", "bit_depth_chroma_minus8")]
    [InlineData("log2_frame_num", "log2_max_frame_num_minus4")]
    [InlineData("poc_type", "pic_order_cnt_type")]
    [InlineData("log2_poc_lsb", "log2_max_pic_order_cnt_lsb_minus4")]
    [InlineData("poc_cycle", "num_ref_frames_in_pic_order_cnt_cycle")]
    [InlineData("ref_frames", "max_num_ref_frames")]
    [InlineData("huge_picture", "pic_width_in_mbs_minus1")]
    [InlineData("crop_everything", "frame_cropping_flag")]
    public void ValuesNoDecoderCanWorkWithMakeTheSpsInvalid(string name, string path)
    {
        var spec = name switch
        {
            "sps_id" => new AvcSpsSpec { Id = 32 },
            "chroma_format" => new AvcSpsSpec { ChromaFormat = 4 },
            "bit_depth_luma" => new AvcSpsSpec { BitDepthLuma = 15 },
            "bit_depth_chroma" => new AvcSpsSpec { BitDepthChroma = 15 },
            "log2_frame_num" => new AvcSpsSpec { Log2MaxFrameNum = 17 },
            "poc_type" => new AvcSpsSpec { PocType = 3 },
            "log2_poc_lsb" => new AvcSpsSpec { Log2MaxPocLsb = 17 },
            "poc_cycle" => new AvcSpsSpec { PocType = 1, OffsetForRefFrame = new int[256] },
            "ref_frames" => new AvcSpsSpec { MaxRefFrames = 17 },
            "huge_picture" => new AvcSpsSpec { WidthMbs = 5000 },
            "crop_everything" => new AvcSpsSpec { Crop = (50, 50, 0, 0) },
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        var sps = ParseSps(spec);

        Assert.Equal(AvcParseStatus.Invalid, sps.Status);
        Assert.False(sps.IsUsable);
        var problem = Assert.Single(sps.Problems);
        Assert.Equal(path, problem.FieldPath);
        Assert.Equal(Severity.Error, problem.Severity);
        var issue = Only(IssuesOf(sps), AvcRules.SpsValueInvalid);
        Assert.Equal("avcC.sps." + path, issue.FieldPath);
        Assert.Equal(Severity.Error, issue.Severity);
    }

    [Fact]
    public void AnUndefinedProfileOrLevelZeroIsOnlyAWarning()
    {
        var unknownProfile = ParseSps(new AvcSpsSpec { Profile = 42 });
        var levelZero = ParseSps(new AvcSpsSpec { Level = 0 });

        Assert.True(unknownProfile.IsUsable);
        Assert.True(levelZero.IsUsable);
        var first = Only(IssuesOf(unknownProfile), AvcRules.SpsValueInvalid);
        Assert.Equal(Severity.Warning, first.Severity);
        Assert.EndsWith("profile_idc", first.FieldPath, StringComparison.Ordinal);
        var second = Only(IssuesOf(levelZero), AvcRules.SpsValueInvalid);
        Assert.Equal(Severity.Warning, second.Severity);
        Assert.EndsWith("level_idc", second.FieldPath, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("reserved_aspect")]
    [InlineData("zero_sar")]
    [InlineData("zero_timing")]
    [InlineData("reorder_17")]
    [InlineData("cpb_cnt_33")]
    public void SuspiciousVuiValuesAreReportedAndTheSpsStaysUsable(string name)
    {
        var vui = name switch
        {
            "reserved_aspect" => new AvcVuiSpec { AspectRatioIdc = 40 },
            "zero_sar" => new AvcVuiSpec { AspectRatioIdc = 255, SarWidth = 0, SarHeight = 3 },
            "zero_timing" => new AvcVuiSpec { Timing = true, NumUnitsInTick = 0 },
            "reorder_17" => new AvcVuiSpec { Restriction = true, MaxNumReorderFrames = 17, MaxDecFrameBuffering = 17 },
            "cpb_cnt_33" => new AvcVuiSpec { NalHrd = new AvcHrdSpec { CpbCount = 33 } },
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        var sps = ParseSps(new AvcSpsSpec { Vui = vui });

        Assert.True(sps.IsUsable);
        var issue = Only(IssuesOf(sps), AvcRules.VuiInvalid);
        Assert.StartsWith("avcC.sps.vui.", issue.FieldPath, StringComparison.Ordinal);
        Assert.Equal(name == "cpb_cnt_33", sps.VuiTruncated);
    }

    [Fact]
    public void EveryPrefixOfAnSpsIsIncompleteOrToleratedButNeverInvalid()
    {
        var full = new AvcSpsSpec { Vui = new AvcVuiSpec { AspectRatioIdc = 1, Timing = true, NalHrd = new AvcHrdSpec(), Restriction = true } }.Nal();

        for (var length = 1; length <= full.Length; length++)
        {
            var sps = AvcParameterSetParser.ParseSps(full.AsSpan(0, length), 0);

            Assert.NotEqual(AvcParseStatus.Invalid, sps.Status);
            if (length <= 6) Assert.Equal(AvcParseStatus.Incomplete, sps.Status);
        }

        var complete = AvcParameterSetParser.ParseSps(full, 0);
        Assert.True(complete.IsUsable);
        Assert.False(complete.VuiTruncated);
    }

    [Fact]
    public void ATruncatedVuiKeepsWhatWasReadAndMarksTheSpsAsTolerated()
    {
        var full = new AvcSpsSpec { Vui = new AvcVuiSpec { AspectRatioIdc = 1, Timing = true, NumUnitsInTick = 1, TimeScale = 50, Restriction = true } }.Nal();
        var cut = full.AsSpan(0, full.Length - 3);

        var sps = AvcParameterSetParser.ParseSps(cut, 0);

        Assert.True(sps.IsUsable);
        Assert.True(sps.VuiTruncated);
        Assert.Equal(25.0, Assert.IsType<AvcVui>(sps.Vui).FramesPerSecond);
    }

    // PPS

    [Fact]
    public void PpsFieldsAreDecoded()
    {
        var pps = ParsePps(new AvcPpsSpec
        {
            Id = 3, SpsId = 1, Cabac = false, BottomFieldPocPresent = true, NumRefIdxL0Minus1 = 2, NumRefIdxL1Minus1 = 1, WeightedPred = true,
            WeightedBipredIdc = 2, InitQpMinus26 = -3, InitQsMinus26 = 2, ChromaQpOffset = -2, DeblockingControl = true, ConstrainedIntra = true,
            RedundantPicCnt = true
        });

        Assert.True(pps.IsUsable);
        Assert.Equal(3u, pps.Id);
        Assert.Equal(1u, pps.SpsId);
        Assert.False(pps.Cabac);
        Assert.True(pps.BottomFieldPicOrderInFramePresent);
        Assert.Equal(0u, pps.NumSliceGroupsMinus1);
        Assert.Equal(2u, pps.NumRefIdxL0DefaultActiveMinus1);
        Assert.Equal(1u, pps.NumRefIdxL1DefaultActiveMinus1);
        Assert.True(pps.WeightedPred);
        Assert.Equal(2u, pps.WeightedBipredIdc);
        Assert.Equal(-3, pps.PicInitQpMinus26);
        Assert.Equal(2, pps.PicInitQsMinus26);
        Assert.Equal(-2, pps.ChromaQpIndexOffset);
        Assert.True(pps.DeblockingFilterControlPresent);
        Assert.True(pps.ConstrainedIntraPred);
        Assert.True(pps.RedundantPicCntPresent);
        Assert.False(pps.HasTail);
        Assert.Empty(IssuesOf(pps));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 4)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 3)]
    [InlineData(6, 8)]
    public void SliceGroupMapsOfEveryTypeLeaveTheFollowingFieldsAligned(int mapType, int groups)
    {
        var pps = ParsePps(new AvcPpsSpec { SliceGroups = groups, MapType = mapType, MapUnitsMinus1 = 11, NumRefIdxL0Minus1 = 4, InitQpMinus26 = -5 });

        Assert.True(pps.IsUsable);
        Assert.Equal((uint)(groups - 1), pps.NumSliceGroupsMinus1);
        Assert.Equal((uint)mapType, pps.SliceGroupMapType);
        Assert.True(pps.UsesSliceGroups);
        Assert.Equal(4u, pps.NumRefIdxL0DefaultActiveMinus1);
        Assert.Equal(-5, pps.PicInitQpMinus26);
    }

    [Fact]
    public void ThePpsTailNeedsTheSpsOnlyForItsScalingListCount()
    {
        var spsNal = new AvcSpsSpec { Profile = 100 }.Nal();
        var sets = new AvcParameterSets();
        sets.Set(AvcParameterSetParser.ParseSps(spsNal, 0));
        var withLists = new AvcPpsSpec { Tail = true, Transform8x8 = true, ScalingModes = [2, 2, 2, 2, 2, 2, 2, 2], SecondChromaQpOffset = -3 };

        var known = ParsePps(withLists, sets: sets);
        var unknown = ParsePps(withLists);
        var plainTail = ParsePps(new AvcPpsSpec { Tail = true, Transform8x8 = true, SecondChromaQpOffset = 4 });

        Assert.True(known.IsUsable);
        Assert.True(known.HasTail);
        Assert.True(known.Transform8x8Mode);
        Assert.True(known.PicScalingMatrixPresent);
        Assert.Equal(-3, known.SecondChromaQpIndexOffset);
        Assert.False(known.TailIncomplete);

        Assert.True(unknown.IsUsable);
        Assert.True(unknown.TailIncomplete);

        Assert.True(plainTail.IsUsable);
        Assert.False(plainTail.TailIncomplete);
        Assert.Equal(4, plainTail.SecondChromaQpIndexOffset);
    }

    [Fact]
    public void ScalingListsOfAFourFourFourSpsAreSixPlusSixInThePpsTail()
    {
        var sets = new AvcParameterSets();
        sets.Set(AvcParameterSetParser.ParseSps(new AvcSpsSpec { Profile = 244, ChromaFormat = 3 }.Nal(), 0));
        var spec = new AvcPpsSpec { Tail = true, Transform8x8 = true, ScalingModes = [.. Enumerable.Repeat(2, 12)], SecondChromaQpOffset = 5 };

        var pps = ParsePps(spec, chromaFormat: 3, sets: sets);

        Assert.True(pps.IsUsable);
        Assert.False(pps.TailIncomplete);
        Assert.Equal(5, pps.SecondChromaQpIndexOffset);
    }

    [Theory]
    [InlineData("pps_id", "pic_parameter_set_id")]
    [InlineData("sps_id", "seq_parameter_set_id")]
    [InlineData("groups", "num_slice_groups_minus1")]
    [InlineData("map_type", "slice_group_map_type")]
    [InlineData("l0_default", "num_ref_idx_l0_default_active_minus1")]
    [InlineData("l1_default", "num_ref_idx_l1_default_active_minus1")]
    [InlineData("bipred", "weighted_bipred_idc")]
    [InlineData("chroma_offset", "chroma_qp_index_offset")]
    [InlineData("second_chroma_offset", "second_chroma_qp_index_offset")]
    public void PpsValuesOutsideTheirRangeMakeItInvalid(string name, string path)
    {
        var spec = name switch
        {
            "pps_id" => new AvcPpsSpec { Id = 256 },
            "sps_id" => new AvcPpsSpec { SpsId = 32 },
            "groups" => new AvcPpsSpec { SliceGroups = 9 },
            "map_type" => new AvcPpsSpec { SliceGroups = 2, MapType = 7 },
            "l0_default" => new AvcPpsSpec { NumRefIdxL0Minus1 = 32 },
            "l1_default" => new AvcPpsSpec { NumRefIdxL1Minus1 = 32 },
            "bipred" => new AvcPpsSpec { WeightedBipredIdc = 3 },
            "chroma_offset" => new AvcPpsSpec { ChromaQpOffset = 13 },
            "second_chroma_offset" => new AvcPpsSpec { Tail = true, SecondChromaQpOffset = 13 },
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        var pps = ParsePps(spec);

        Assert.Equal(AvcParseStatus.Invalid, pps.Status);
        Assert.False(pps.IsUsable);
        Assert.Equal(path, Assert.Single(pps.Problems).FieldPath);
        Assert.Equal("avcC.pps." + path, Only(IssuesOf(pps), AvcRules.PpsParseFailed).FieldPath);
    }

    [Fact]
    public void EveryPrefixOfAPpsIsIncompleteOrToleratedButNeverInvalid()
    {
        var full = new AvcPpsSpec { SliceGroups = 3, MapType = 6, MapUnitsMinus1 = 20, Tail = true, Transform8x8 = true, SecondChromaQpOffset = 2 }.Nal();

        for (var length = 1; length <= full.Length; length++)
            Assert.NotEqual(AvcParseStatus.Invalid, AvcParameterSetParser.ParsePps(full.AsSpan(0, length), 0, null).Status);

        Assert.True(AvcParameterSetParser.ParsePps(full, 0, null).IsUsable);
        Assert.Equal(AvcParseStatus.Incomplete, AvcParameterSetParser.ParsePps(full.AsSpan(0, 2), 0, null).Status);
    }

    // Parameter set store

    [Fact]
    public void AParameterSetReplacesTheOneWithTheSameIdAndReportsWhetherItChangedAnything()
    {
        var sets = new AvcParameterSets();
        var first = AvcParameterSetParser.ParseSps(new AvcSpsSpec().Nal(), 0);
        var sameBytesWithStuffing = AvcParameterSetParser.ParseSps([.. new AvcSpsSpec().Nal(), 0, 0], 0);
        var different = AvcParameterSetParser.ParseSps(new AvcSpsSpec { Level = 41 }.Nal(), 0);
        var otherId = AvcParameterSetParser.ParseSps(new AvcSpsSpec { Id = 5 }.Nal(), 0);

        Assert.True(sets.Set(first));
        Assert.False(sets.Set(sameBytesWithStuffing));
        Assert.True(sets.Set(different));
        Assert.Equal(41, sets.Sps(0)!.LevelIdc);
        Assert.True(sets.Set(otherId));
        Assert.Equal(2, sets.SpsCount);
        Assert.Null(sets.Sps(7));
        Assert.Null(sets.Sps(uint.MaxValue));
        Assert.Equal(0, sets.FindSame(new AvcSpsSpec { Level = 41 }.Nal(), isSps: true));
        Assert.Equal(-1, sets.FindSame(new AvcSpsSpec { Level = 42 }.Nal(), isSps: true));
    }

    [Fact]
    public void ParameterSetsThatAreNotUsableAreNeverStored()
    {
        var sets = new AvcParameterSets();
        var broken = AvcParameterSetParser.ParseSps(new AvcSpsSpec { MaxRefFrames = 99 }.Nal(), 0);
        var cut = AvcParameterSetParser.ParsePps(new AvcPpsSpec().Nal().AsSpan(0, 2), 0, sets);

        Assert.False(sets.Set(broken));
        Assert.False(sets.Set(cut));
        Assert.Equal(0, sets.SpsCount);
        Assert.Equal(0, sets.PpsCount);
    }

    // avcC

    private static byte[] Sps() => new AvcSpsSpec { Profile = 100, Level = 40, Constraints = 0 }.Nal();

    private static byte[] Pps() => new AvcPpsSpec().Nal();

    private static AvcDecoderConfig ParseConfig(byte[] payload, string? entry = "avc1") => AvcDecoderConfig.Parse(payload, 1000, sampleEntryType: entry);

    [Fact]
    public void AValidRecordParsesCleanlyAndHandsOutItsParameterSets()
    {
        var config = ParseConfig(AvcTest.AvcC([Sps()], [Pps()]));

        Assert.Empty(config.Issues);
        Assert.Equal(1, config.ConfigurationVersion);
        Assert.Equal(100, config.ProfileIndication);
        Assert.Equal(40, config.LevelIndication);
        Assert.Equal(4, config.LengthSize);
        Assert.Single(config.SpsList);
        Assert.Single(config.PpsList);
        Assert.True(config.HasExtension);
        Assert.Equal(1, config.ExtensionChromaFormat);
        Assert.NotNull(config.Sets.Sps(0));
        Assert.NotNull(config.Sets.Pps(0));
        Assert.NotNull(config.FirstSps);
        Assert.False(config.SetsUnreliable);
        Assert.Equal(1000 + 8, config.SpsList[0].Offset);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void LengthSizesOneTwoAndFourAreAccepted(int lengthSize)
    {
        var config = ParseConfig(AvcTest.AvcC([Sps()], [Pps()], lengthSize));

        Assert.Equal(lengthSize, config.LengthSize);
        Assert.Empty(config.Issues);
    }

    [Fact]
    public void ALengthSizeOfThreeBytesIsReserved()
    {
        var config = ParseConfig(AvcTest.AvcC([Sps()], [Pps()], lengthSize: 3));

        var issue = Only(config.Issues, AvcRules.LengthSizeReserved);
        Assert.Equal("avcC.lengthSizeMinusOne", issue.FieldPath);
        Assert.Equal(1000L + 4, issue.Offset);
    }

    [Fact]
    public void ARecordShorterThanItsFixedPartIsTruncated()
    {
        foreach (var length in new[] { 0, 1, 3, 6 })
        {
            var config = ParseConfig(AvcTest.AvcC([Sps()], [Pps()]).AsSpan(0, length).ToArray());

            Assert.True(config.Truncated);
            Assert.True(config.SetsUnreliable);
            Assert.Single(config.Issues, issue => issue.Rule.Id == AvcRules.ConfigInvalid.Id);
        }
    }

    [Fact]
    public void AnUnknownConfigurationVersionIsInvalidButTheParameterSetsAreStillRead()
    {
        var config = ParseConfig(AvcTest.AvcC([Sps()], [Pps()], version: 2));

        Assert.Equal("avcC.configurationVersion", Only(config.Issues, AvcRules.ConfigInvalid).FieldPath);
        Assert.True(config.SetsUnreliable);
        Assert.NotNull(config.Sets.Sps(0));
    }

    [Fact]
    public void AParameterSetLongerThanTheRecordIsAnOverrun()
    {
        var record = AvcTest.AvcC([Sps()], [Pps()]);
        record[7] += 50;

        var config = ParseConfig(record);

        Assert.True(config.Truncated);
        Assert.Equal("avcC.sps.sequenceParameterSetLength", Only(config.Issues, AvcRules.ConfigInvalid).FieldPath);
        Assert.Null(config.FirstSps);
    }

    [Fact]
    public void AParameterSetOfZeroBytesIsInvalid()
    {
        var config = ParseConfig([1, 100, 0, 40, 0xFF, 0xE1, 0, 0, 0]);

        Assert.Contains("length 0", Only(config.Issues, AvcRules.ConfigInvalid).Message, StringComparison.Ordinal);
        Assert.Single(config.SpsList);
        Assert.Empty(config.SpsList[0].Nal);
    }

    [Theory]
    [InlineData("avc1", Severity.Warning)]
    [InlineData("avc2", Severity.Warning)]
    [InlineData("avc3", Severity.Info)]
    [InlineData("avc4", Severity.Info)]
    public void MissingParameterSetsAreAWarningOnlyWhereTheyAreRequiredInTheRecord(string entry, Severity expected)
    {
        var config = ParseConfig(AvcTest.AvcC([], []), entry);

        Assert.Equal(expected, Only(config.Issues, AvcRules.ConfigNoSps).Severity);
        Assert.Equal(expected, Only(config.Issues, AvcRules.ConfigNoPps).Severity);
    }

    [Fact]
    public void ANalUnitOfTheWrongTypeInTheListsIsNotAParameterSet()
    {
        var config = ParseConfig(AvcTest.AvcC([Pps()], [Sps()]));

        Assert.Equal("avcC.sps.nal_unit_type", Only(config.Issues, AvcRules.SpsParseFailed).FieldPath);
        Assert.Equal("avcC.pps.nal_unit_type", Only(config.Issues, AvcRules.PpsParseFailed).FieldPath);
        Assert.True(config.SetsUnreliable);
    }

    [Fact]
    public void ARecordThatDisagreesWithItsSpsIsReportedAtTheRightSeverity()
    {
        var profile = AvcTest.AvcC([Sps()], [Pps()]);
        profile[1] = 77;
        var compatibility = AvcTest.AvcC([Sps()], [Pps()]);
        compatibility[2] = 0x40;
        var level = AvcTest.AvcC([Sps()], [Pps()]);
        level[3] = 41;
        var extension = AvcTest.AvcC([Sps()], [Pps()]);
        extension[^3] = 0xFE;

        Assert.Equal(Severity.Warning, Only(ParseConfig(profile).Issues, AvcRules.ConfigSpsMismatch).Severity);
        Assert.Equal(Severity.Info, Only(ParseConfig(compatibility).Issues, AvcRules.ConfigSpsMismatch).Severity);
        Assert.Equal(Severity.Info, Only(ParseConfig(level).Issues, AvcRules.ConfigSpsMismatch).Severity);
        var chroma = Only(ParseConfig(extension).Issues, AvcRules.ConfigSpsMismatch);
        Assert.Equal(Severity.Info, chroma.Severity);
        Assert.Equal("avcC.chroma_format", chroma.FieldPath);
    }

    [Fact]
    public void TheHighProfileExtensionIsOptionalAndNotReadForOtherProfiles()
    {
        var without = ParseConfig(AvcTest.AvcC([Sps()], [Pps()], extension: false));
        var baseline = new AvcSpsSpec { Profile = 66, Constraints = 0xC0, Level = 30 }.Nal();
        var plain = ParseConfig(AvcTest.AvcC([baseline], [Pps()]));

        Assert.False(without.HasExtension);
        Assert.Empty(without.Issues);
        Assert.False(plain.HasExtension);
        Assert.Empty(plain.Issues);
    }

    [Fact]
    public void ASecondSpsInTheRecordIsAcceptedAndTheHighestLevelNeedsNoMatchWithTheFirst()
    {
        var other = new AvcSpsSpec { Id = 1, Level = 41, WidthMbs = 8 }.Nal();

        var config = ParseConfig(AvcTest.AvcC([Sps(), other], [Pps()]));

        Assert.Equal(2, config.SpsList.Count);
        Assert.Equal(2, config.Sets.SpsCount);
        Assert.Empty(config.Issues);
    }

    [Fact]
    public void EveryPrefixOfARecordParsesWithoutThrowing()
    {
        var full = AvcTest.AvcC([Sps()], [Pps()]);

        for (var length = 0; length <= full.Length; length++)
            Assert.NotNull(ParseConfig(full.AsSpan(0, length).ToArray()));
    }
}
