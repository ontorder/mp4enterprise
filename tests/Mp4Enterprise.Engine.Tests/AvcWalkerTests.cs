using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Avc;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>The access-unit walker on hand-built samples; every expected value is derived from H.264 clause 8.2.1 / 7.4.1 by hand.</summary>
public sealed class AvcWalkerTests
{
    private sealed record Seen(SampleKind Kind, ObservationFlags Flags, ushort FrameNum, int Poc, int NalCount, int SliceCount, ushort NalMask, byte Refs, byte PicFlags, int PictureCount)
    {
        public static Seen From(AvcSampleResult r) =>
            new(r.Kind, r.Flags, r.FrameNum, r.Poc, r.NalCount, r.SliceCount, r.NalMask, r.Refs, r.PicFlags, r.PictureCount);
    }

    private sealed class Scene
    {
        public Scene(AvcSpsSpec[] spsList, AvcPpsSpec[] ppsList, bool strict = false, bool certain = true, bool report = true, bool deep = true, int lengthSize = 4)
        {
            var sets = new AvcParameterSets();
            foreach (var spec in spsList) Assert.True(sets.Set(AvcParameterSetParser.ParseSps(spec.Nal(), 0)));
            foreach (var spec in ppsList) Assert.True(sets.Set(AvcParameterSetParser.ParsePps(spec.Nal(), 0, sets)));
            Walker.StartWindow(sets, lengthSize, strict, certain, report, deep);
        }

        public AvcAccessUnitWalker Walker { get; } = new();

        public IReadOnlyList<AvcIssue> Issues => Walker.Issues;

        public AvcFeature Features => Walker.SampleFeatures;

        public Seen Scan(params byte[][] nals) => Seen.From(Walker.ScanSample(AvcTest.Sample(Walker.LengthSize, nals), 0));

        public Seen ScanRaw(byte[] sample) => Seen.From(Walker.ScanSample(sample, 0));
    }

    private static readonly AvcSpsSpec DefaultSps = new();
    private static readonly AvcPpsSpec DefaultPps = new();

    private static Scene Fresh(bool strict = false, bool certain = true, bool report = true, bool deep = true) =>
        new([DefaultSps], [DefaultPps], strict, certain, report, deep);

    private static AvcSliceSpec Idr() => new() { Idr = true, SliceType = 7, RefIdc = 3 };

    private static AvcSliceSpec P(int frameNum, int pocLsb = 0, bool reference = true) =>
        new() { SliceType = 5, FrameNum = frameNum, PocLsb = pocLsb, RefIdc = reference ? 2 : 0 };

    private static AvcSliceSpec B(int frameNum, int pocLsb = 0, bool reference = false) =>
        new() { SliceType = 6, FrameNum = frameNum, PocLsb = pocLsb, RefIdc = reference ? 2 : 0 };

    private static byte[] Nal(AvcSliceSpec slice) => slice.Nal(DefaultSps, DefaultPps);

    private static Severity Level(AvcIssue issue) => issue.Severity ?? issue.Rule.DefaultSeverity;

    private static bool Has(Scene scene, RuleInfo rule) => scene.Issues.Any(issue => issue.Rule.Id == rule.Id);

    private static AvcIssue Only(Scene scene, RuleInfo rule) => Assert.Single(scene.Issues, issue => issue.Rule.Id == rule.Id);

    // Picture order count (8.2.1)

    [Fact]
    public void PocType0AppliesTheMsbWrapRulesInBothDirections()
    {
        var sps = new AvcSpsSpec { Log2MaxPocLsb = 4 };
        var scene = new Scene([sps], [DefaultPps]);
        var pocs = new[]
        {
            scene.Scan(Idr().Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(1, 8).Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(2, 14).Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(3, 2).Nal(sps, DefaultPps)).Poc,
            scene.Scan(B(4, 15).Nal(sps, DefaultPps)).Poc
        };

        // 8 - 0 is not more than MaxLsb/2, so msb stays 0; 14 -> 2 wraps up (+16); the non-reference 15 after reference lsb 2 wraps down (-16).
        Assert.Equal(new[] { 0, 8, 14, 18, 15 }, pocs);
        Assert.Empty(scene.Issues);
    }

    [Fact]
    public void FramePocIsTheSmallerOfTheTopAndBottomFieldOrderCounts()
    {
        var pps = new AvcPpsSpec { BottomFieldPocPresent = true };
        var scene = new Scene([DefaultSps], [pps]);

        Assert.Equal(0, scene.Scan((Idr() with { DeltaPocBottom = 1 }).Nal(DefaultSps, pps)).Poc);
        Assert.Equal(3, scene.Scan((P(1, 4) with { DeltaPocBottom = -1 }).Nal(DefaultSps, pps)).Poc);
    }

    [Fact]
    public void PocType1AddsTheCycleOffsetsAndTheNonReferenceOffset()
    {
        var sps = new AvcSpsSpec { PocType = 1, DeltaPicOrderAlwaysZero = true, OffsetForRefFrame = [2], OffsetForNonRefPic = -1 };
        var scene = new Scene([sps], [DefaultPps]);
        var pocs = new[]
        {
            scene.Scan(Idr().Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(1).Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(2, reference: false).Nal(sps, DefaultPps)).Poc,
            scene.Scan(P(2).Nal(sps, DefaultPps)).Poc
        };

        // frame 2 as a non-reference picture: expected 2 (one ref frame) - 1 (offset_for_non_ref_pic); as a reference picture: 2 cycles of 2... = 4.
        Assert.Equal(new[] { 0, 2, 1, 4 }, pocs);
    }

    [Fact]
    public void PocType2IsTwiceTheFrameNumAndSurvivesTheFrameNumWrap()
    {
        var sps = new AvcSpsSpec { PocType = 2, Log2MaxFrameNum = 4 };
        var scene = new Scene([sps], [DefaultPps]);
        var pocs = new List<int> { scene.Scan(Idr().Nal(sps, DefaultPps)).Poc };
        for (var frame = 1; frame <= 15; frame++) pocs.Add(scene.Scan(P(frame).Nal(sps, DefaultPps)).Poc);
        pocs.Add(scene.Scan(P(0).Nal(sps, DefaultPps)).Poc);

        Assert.Equal(Enumerable.Range(0, 17).Select(i => i * 2), pocs);
        Assert.Empty(scene.Issues);

        var plain = new AvcSpsSpec { PocType = 2 };
        var other = new Scene([plain], [DefaultPps]);
        var odd = new[]
        {
            other.Scan(Idr().Nal(plain, DefaultPps)).Poc,
            other.Scan(P(1).Nal(plain, DefaultPps)).Poc,
            other.Scan(P(2, reference: false).Nal(plain, DefaultPps)).Poc,
            other.Scan(P(2).Nal(plain, DefaultPps)).Poc
        };
        Assert.Equal(new[] { 0, 2, 3, 4 }, odd);
    }

    [Fact]
    public void Mmco5ComparisonBoundaryIsReportedAsPartialCoverage()
    {
        var sps = new AvcSpsSpec { Log2MaxPocLsb = 4 };
        var pps = DefaultPps;
        var run = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([sps.Nal()], [pps.Nal()]))
            .Add(AvcTest.Sample(4, Idr().Nal(sps, pps)), sync: true)
            .Add(AvcTest.Sample(4, (P(1, 6) with { Mmco = [(5, 0, 0)] }).Nal(sps, pps)))
            .Run();

        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        var coverage = Assert.Single(run.Outcome.Coverage, c => c.Scope == "avc-picture-order");
        Assert.Equal(CoverageState.Partial, coverage.State);
        Assert.Equal("mmco5-boundary", coverage.Reason);
        Assert.True(coverage.Degrades);
    }

    [Fact]
    public void Mmco5ResetsThePocStateOfTheFollowingPictures()
    {
        var sps = new AvcSpsSpec { Log2MaxPocLsb = 4 };
        var scene = new Scene([sps], [DefaultPps]);
        scene.Scan(Idr().Nal(sps, DefaultPps));
        Assert.Equal(6, scene.Scan(P(1, 6).Nal(sps, DefaultPps)).Poc);

        var reset = scene.Scan((P(2, 10) with { Mmco = [(5, 0, 0)] }).Nal(sps, DefaultPps));
        Assert.Equal(0, reset.Poc);
        Assert.True((reset.PicFlags & AvcPicFlags.Mmco5) != 0);
        Assert.True(scene.Features.HasFlag(AvcFeature.Mmco5 | AvcFeature.MemoryManagement));

        // After MMCO5 prevPicOrderCntLsb is 0 and frame_num restarts at 0: lsb 12 is more than MaxLsb/2 above it, so msb becomes -16.
        var next = scene.Scan(P(1, 12).Nal(sps, DefaultPps));
        Assert.Equal(-4, next.Poc);
        Assert.Empty(scene.Issues);
    }

    [Fact]
    public void AWindowStartsWithoutAnyKnowledgeOfEarlierPictures()
    {
        var scene = Fresh();
        var seen = scene.Scan(Nal(P(9, 4)));

        Assert.Equal(4, seen.Poc);
        Assert.Equal(9, seen.FrameNum);
        Assert.Empty(scene.Issues);
    }

    // Fields

    [Fact]
    public void BothFieldsInOneSampleAreOnePairAndSeparateSamplesKeepTheirOwnField()
    {
        var sps = new AvcSpsSpec { FrameMbsOnly = false };
        var top = new AvcSliceSpec { Idr = true, SliceType = 7, RefIdc = 3, FieldPic = true };
        var bottom = new AvcSliceSpec { SliceType = 5, RefIdc = 2, FieldPic = true, Bottom = true, PocLsb = 1 };

        var pair = new Scene([sps], [DefaultPps]);
        var seen = pair.Scan(top.Nal(sps, DefaultPps), bottom.Nal(sps, DefaultPps));
        Assert.Equal(SampleKind.Idr, seen.Kind);
        Assert.Equal(2, seen.PictureCount);
        Assert.Equal(0, seen.Poc);
        Assert.Equal(AvcPicFlags.Field | AvcPicFlags.HasPicture | AvcPicFlags.FieldPair, seen.PicFlags);
        Assert.True(pair.Features.HasFlag(AvcFeature.FieldPictures));
        var issue = Only(pair, AvcRules.SampleMultiplePictures);
        Assert.Equal(Severity.Info, Level(issue));
        Assert.Contains("both fields", issue.Message);

        var split = new Scene([sps], [DefaultPps]);
        var first = split.Scan(top.Nal(sps, DefaultPps));
        var second = split.Scan(bottom.Nal(sps, DefaultPps));
        Assert.Equal(AvcPicFlags.Field | AvcPicFlags.HasPicture, first.PicFlags);
        Assert.Equal(AvcPicFlags.Field | AvcPicFlags.Bottom | AvcPicFlags.HasPicture, second.PicFlags);
        Assert.Equal(1, second.Poc);
        Assert.Empty(split.Issues);
    }

    // frame_num gaps

    [Theory]
    [InlineData(false, true, "Warning")]
    [InlineData(false, false, "Info")]
    [InlineData(true, true, "Info")]
    [InlineData(true, false, "Info")]
    public void FrameNumGapIsAWarningOnlyWhenGapsAreForbiddenAndTheSetsAreCertain(bool gapsAllowed, bool certain, string expected)
    {
        var sps = new AvcSpsSpec { Gaps = gapsAllowed };
        var scene = new Scene([sps], [DefaultPps], certain: certain);
        scene.Scan(Idr().Nal(sps, DefaultPps));
        scene.Scan(P(1, 1).Nal(sps, DefaultPps));
        scene.Scan(P(5, 2).Nal(sps, DefaultPps));

        Assert.Equal(expected, Level(Only(scene, AvcRules.FrameNumGap)).ToString());
    }

    [Fact]
    public void NonReferencePicturesSharingAFrameNumAreNotAGap()
    {
        var scene = Fresh();
        scene.Scan(Nal(Idr()));
        scene.Scan(Nal(P(1, 1)));
        scene.Scan(Nal(P(2, 2, reference: false)));
        scene.Scan(Nal(P(2, 3, reference: false)));
        scene.Scan(Nal(P(2, 4)));

        Assert.Empty(scene.Issues);
    }

    // Per-sample structure

    [Fact]
    public void ForbiddenBitIsAnErrorAndTheSampleIsNotAlsoReportedAsHavingNoSlice()
    {
        var scene = Fresh();
        var seen = scene.Scan(new byte[] { 0x81, 0x01, 0x02, 0x03 });

        Assert.Equal(AvcRules.ForbiddenBit.Id, Assert.Single(scene.Issues).Rule.Id);
        Assert.Equal(Severity.Error, Level(scene.Issues[0]));
        Assert.True(seen.Flags.HasFlag(ObservationFlags.Damaged));
    }

    [Fact]
    public void AnIdrSliceWithRefIdcZeroIsAnError()
    {
        var scene = Fresh();
        var seen = scene.Scan(Nal(Idr() with { RefIdc = 0 }));

        Assert.Equal(Severity.Error, Level(Only(scene, AvcRules.NalRefIdcInvalid)));
        Assert.Equal(SampleKind.Idr, seen.Kind);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void NonVclNalUnitsWithANonZeroRefIdcAreOnlyInformational(int type)
    {
        var scene = Fresh();
        scene.Scan(Nal(Idr()), AvcTest.RawNal(1, type, 0x80));

        Assert.Equal(Severity.Info, Level(Only(scene, AvcRules.NalRefIdcInvalid)));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(17, true)]
    [InlineData(18, true)]
    [InlineData(22, true)]
    [InlineData(23, true)]
    [InlineData(24, true)]
    [InlineData(31, true)]
    [InlineData(13, false)]
    [InlineData(14, false)]
    [InlineData(15, false)]
    [InlineData(16, false)]
    [InlineData(19, false)]
    [InlineData(20, false)]
    [InlineData(21, false)]
    public void OnlyReservedAndUnspecifiedNalTypesAreReported(int type, bool reserved)
    {
        var scene = Fresh();
        scene.Scan(Nal(Idr()), AvcTest.RawNal(0, type, 0x11, 0x22));

        Assert.Equal(reserved, Has(scene, AvcRules.ReservedNalType));
    }

    [Fact]
    public void UnescapedZeroRunsAndTrailingZeroBytesAreFoundOnlyByTheDeepChecks()
    {
        // Filler payload messages (type 3): any size is well-formed, so the bytes are judged and not the SEI syntax.
        var unescaped = AvcTest.RawNal(0, 6, 0x03, 0x00, 0x00, 0x01, 0x80);
        var escaped = AvcTest.Nal(0, 6, [0x03, 0x00, 0x00, 0x01, 0x80]);
        var trailing = AvcTest.RawNal(0, 6, 0x03, 0x01, 0x80, 0x00);

        var deep = Fresh();
        deep.Scan(Nal(Idr()), escaped);
        Assert.Empty(deep.Issues);
        deep.Scan(Nal(Idr()), unescaped, trailing);
        Assert.Equal(Severity.Error, Level(Only(deep, AvcRules.EmulationPreventionIllegal)));
        Assert.Equal(Severity.Info, Level(Only(deep, AvcRules.NalTrailingZeroBytes)));

        var light = Fresh(deep: false);
        light.Scan(Nal(Idr()), unescaped, trailing);
        Assert.Empty(light.Issues);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(3)]
    public void AnnexBSamplesAreReportedOnceAndNotAsMissingSlices(int startCodeLength)
    {
        var scene = Fresh();
        var nal = Nal(Idr());
        var seen = scene.ScanRaw(startCodeLength == 4 ? AvcTest.AnnexB(nal) : [0, 0, 1, .. nal]);

        Assert.Equal(AvcRules.AnnexBInMp4.Id, Assert.Single(scene.Issues).Rule.Id);
        Assert.Equal(SampleKind.Unknown, seen.Kind);
    }

    [Fact]
    public void AnnexBDetectionDistinguishesStartCodesFromTinyLengthPrefixedNalUnits()
    {
        Assert.True(AvcAccessUnitWalker.LooksLikeAnnexB([0, 0, 0, 1, 0x65, 0x88], 4, 6));
        Assert.True(AvcAccessUnitWalker.LooksLikeAnnexB([0, 0, 1, 0x65, 0x88, 0x80, 0x01], 4, 7));
        Assert.False(AvcAccessUnitWalker.LooksLikeAnnexB([0, 0, 0, 1, 0x0A], 4, 5));
        Assert.False(AvcAccessUnitWalker.LooksLikeAnnexB([0, 0, 0, 2, 0x06, 0x80], 4, 6));
    }

    [Fact]
    public void LengthPrefixProblemsAreReportedWithTheirOwnRules()
    {
        var slice = AvcTest.Sample(4, Nal(Idr()));

        var overrun = Fresh();
        overrun.ScanRaw([0, 0, 0x10, 0x00, 0x65, 0x88, 0x80]);
        Assert.Equal(Severity.Error, Level(Only(overrun, AvcRules.NalLengthOverrun)));
        Assert.False(Has(overrun, AvcRules.SampleNoVcl));

        var tail = Fresh();
        tail.ScanRaw([.. slice, 0xAA, 0xBB, 0xCC]);
        Assert.Equal(Severity.Warning, Level(Only(tail, AvcRules.NalTiling)));

        var zero = Fresh();
        zero.ScanRaw([.. slice, 0, 0, 0, 0, .. AvcTest.Sample(4, AvcTest.Sei(AvcTest.RecoveryPoint()))]);
        Assert.Equal(Severity.Info, Level(Only(zero, AvcRules.ZeroLengthNal)));
        Assert.True(zero.Walker.SampleSei.RecoveryPoint);
    }

    [Fact]
    public void SamplesWithoutASliceAreReportedUnlessTheyAreOnlyPartlySeen()
    {
        var empty = Fresh();
        var none = empty.ScanRaw([]);
        Assert.Equal(Severity.Warning, Level(Only(empty, AvcRules.SampleNoVcl)));
        Assert.Equal(SampleKind.Unknown, none.Kind);

        var onlyAux = Fresh();
        onlyAux.Scan(AvcTest.Aud(), AvcTest.Sei(AvcTest.RecoveryPoint()));
        Assert.Contains("AUD", Only(onlyAux, AvcRules.SampleNoVcl).Message);

        var flood = Fresh();
        var sample = new List<byte>();
        for (var i = 0; i < AvcAccessUnitWalker.MaxNalsPerSample + 100; i++) sample.AddRange([0, 0, 0, 2, 9, 0x10]);
        var seen = flood.ScanRaw([.. sample]);
        Assert.True(seen.Flags.HasFlag(ObservationFlags.Incomplete));
        Assert.False(Has(flood, AvcRules.SampleNoVcl));
        Assert.True(seen.NalCount <= AvcAccessUnitWalker.MaxNalsPerSample + 1);
    }

    [Fact]
    public void RedundantSlicesAreCountedButAreNotPictures()
    {
        var pps = new AvcPpsSpec { RedundantPicCnt = true };
        var primary = Idr();
        var redundant = primary with { RedundantPicCnt = 1 };

        var both = new Scene([DefaultSps], [pps]);
        var seen = both.Scan(primary.Nal(DefaultSps, pps), redundant.Nal(DefaultSps, pps));
        Assert.Equal(2, seen.SliceCount);
        Assert.Equal(1, seen.PictureCount);
        Assert.Equal(SampleKind.Idr, seen.Kind);
        Assert.True(both.Features.HasFlag(AvcFeature.RedundantSlices));

        var alone = new Scene([DefaultSps], [pps]);
        var only = alone.Scan(redundant.Nal(DefaultSps, pps));
        Assert.Equal(SampleKind.Other, only.Kind);
        Assert.Equal(0, only.PictureCount);
        Assert.Empty(alone.Issues);
    }

    [Fact]
    public void TwoPicturesInOneSampleAreAWarningAndDescribeTheFirstOne()
    {
        var scene = Fresh();
        var seen = scene.Scan(Nal(Idr()), Nal(P(1, 2)));

        Assert.Equal(2, seen.PictureCount);
        Assert.Equal(SampleKind.Idr, seen.Kind);
        Assert.Equal(0, seen.Poc);
        Assert.Equal(Severity.Warning, Level(Only(scene, AvcRules.SampleMultiplePictures)));
    }

    // Slice headers and parameter sets

    [Theory]
    [InlineData("idr-p-slice", true, true)]
    [InlineData("idr-p-slice", false, false)]
    [InlineData("slice-type-10", true, true)]
    [InlineData("slice-type-10", false, true)]
    [InlineData("first-mb-out-of-range", true, true)]
    [InlineData("first-mb-out-of-range", false, false)]
    public void InvalidSliceHeadersAreReportedAsCertainlyAsTheWalkerKnowsTheSets(string kind, bool certain, bool reported)
    {
        var slice = kind switch
        {
            "idr-p-slice" => Idr() with { SliceType = 5 },
            "slice-type-10" => P(1) with { SliceType = 10 },
            _ => Idr() with { FirstMb = 24 }
        };
        var scene = Fresh(certain: certain);
        scene.Scan(Nal(slice));

        Assert.Equal(reported, Has(scene, AvcRules.SliceHeaderInvalid));
        if (reported) Assert.Equal(Severity.Error, Level(Only(scene, AvcRules.SliceHeaderInvalid)));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void AMissingPpsOrSpsIsReportedOnlyWhenTheSetsAreCertainAndReportingIsOn(bool report, bool certain, bool reported)
    {
        var noPps = new Scene([DefaultSps], [], certain: certain, report: report);
        noPps.Scan(Nal(Idr()));
        Assert.Equal(reported, Has(noPps, AvcRules.PpsMissing));

        var orphanPps = new AvcPpsSpec { SpsId = 7 };
        var noSps = new Scene([], [orphanPps], certain: certain, report: report);
        noSps.Scan((Idr() with { RefIdc = 3 }).Nal(new AvcSpsSpec { Id = 7 }, orphanPps));
        Assert.Equal(reported, Has(noSps, AvcRules.SpsMissing));
        if (reported) Assert.Equal(Severity.Warning, Level(Only(noSps, AvcRules.SpsMissing)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void AResolutionChangeInsideOneWindowIsReportedWhenTheSetsAreCertain(bool certain, bool reported)
    {
        var sps0 = new AvcSpsSpec();
        var sps1 = new AvcSpsSpec { Id = 1, WidthMbs = 8 };
        var pps0 = new AvcPpsSpec();
        var pps1 = new AvcPpsSpec { Id = 1, SpsId = 1 };
        var scene = new Scene([sps0, sps1], [pps0, pps1], certain: certain);

        scene.Scan(Idr().Nal(sps0, pps0));
        Assert.Empty(scene.Issues);
        scene.Scan(Idr().Nal(sps1, pps1));

        Assert.Equal(reported, Has(scene, AvcRules.ResolutionChange));
    }

    [Fact]
    public void StrictEntriesJudgeInBandParameterSetsAgainstTheAvcC()
    {
        var sps = new AvcSpsSpec();
        var changed = sps with { MaxRefFrames = 3 };
        var another = sps with { Id = 1 };

        var same = Fresh(strict: true);
        same.Scan(sps.Nal(), DefaultPps.Nal(), Nal(Idr()));
        Assert.Empty(same.Issues);
        Assert.Empty(same.Walker.ParamEvents);

        var differs = Fresh(strict: true);
        differs.Scan(changed.Nal(), Nal(Idr()));
        Assert.Equal(Severity.Warning, Level(Only(differs, AvcRules.ParamSetInbandDiffers)));
        Assert.Single(differs.Walker.ParamEvents);

        var added = Fresh(strict: true);
        added.Scan(another.Nal(), Nal(Idr()));
        Assert.Equal(Severity.Info, Level(Only(added, AvcRules.ParamSetChangeInband)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void NonStrictEntriesReportOnlyAReplacementTheyKnowAbout(bool certain, bool reported)
    {
        var changed = new AvcSpsSpec { MaxRefFrames = 3 };

        var replaced = Fresh(certain: certain);
        replaced.Scan(changed.Nal(), Nal(Idr()));
        Assert.Equal(reported, Has(replaced, AvcRules.ParamSetChangeInband));

        var added = Fresh(certain: certain);
        added.Scan((changed with { Id = 1 }).Nal(), Nal(Idr()));
        Assert.Empty(added.Issues);
    }

    [Fact]
    public void ParameterSetEventsRememberWhetherTheyFollowedAPicture()
    {
        var other = new AvcSpsSpec { Id = 1, WidthMbs = 8 };
        var scene = Fresh();

        scene.Scan(other.Nal(), Nal(Idr()));
        var before = Assert.Single(scene.Walker.ParamEvents);
        Assert.False(before.AfterPicture);
        Assert.Equal(1u, before.Sps!.Id);

        scene.Scan(Nal(Idr()), (other with { MaxRefFrames = 3 }).Nal());
        var after = Assert.Single(scene.Walker.ParamEvents);
        Assert.True(after.AfterPicture);
    }

    // Pictures across samples

    [Fact]
    public void LateSlicesOfAPictureAtTheStartOfASampleAreReportedAsASplitUnlessAnAudStartsANewPicture()
    {
        var first = Idr();
        var rest = first with { FirstMb = 12 };

        var split = Fresh();
        split.Scan(Nal(first));
        Assert.Empty(split.Issues);
        var seen = split.Scan(Nal(rest));
        Assert.Equal(Severity.Warning, Level(Only(split, AvcRules.PictureSplitAcrossSamples)));
        Assert.Equal(1, seen.PictureCount);

        var aud = Fresh();
        aud.Scan(Nal(first));
        aud.Scan(AvcTest.Aud(), Nal(rest));
        Assert.Empty(aud.Issues);
    }

    // Kind, flags, reference counts, features

    [Fact]
    public void KindReferenceFlagAndReferenceCountsDescribeTheFirstPicture()
    {
        var pps = new AvcPpsSpec { NumRefIdxL0Minus1 = 2 };
        var scene = new Scene([DefaultSps], [pps]);

        var idr = scene.Scan(Idr().Nal(DefaultSps, pps));
        Assert.Equal(SampleKind.Idr, idr.Kind);
        Assert.Equal(ObservationFlags.Examined | ObservationFlags.Reference, idr.Flags);

        var p = scene.Scan(P(1, 1).Nal(DefaultSps, pps));
        Assert.Equal(SampleKind.P, p.Kind);
        Assert.Equal(ObservationFlags.Examined | ObservationFlags.Reference, p.Flags);
        Assert.Equal(3, p.Refs);

        var b = scene.Scan((B(2, 2) with { NumRefL0Minus1 = 1, NumRefL1Minus1 = 0 }).Nal(DefaultSps, pps));
        Assert.Equal(SampleKind.B, b.Kind);
        Assert.Equal(ObservationFlags.Examined, b.Flags);
        Assert.Equal(0x12, b.Refs);
        Assert.Empty(scene.Issues);
    }

    [Fact]
    public void SlicesOfDifferentTypesInOnePictureAreMixedAndTheHighestRankWins()
    {
        var scene = Fresh();
        scene.Scan(Nal(Idr()));
        var seen = scene.Scan(Nal(new AvcSliceSpec { SliceType = 2, FrameNum = 1, PocLsb = 2 }), Nal(new AvcSliceSpec { SliceType = 0, FrameNum = 1, PocLsb = 2, FirstMb = 12 }));

        Assert.Equal(SampleKind.P, seen.Kind);
        Assert.Equal(2, seen.SliceCount);
        Assert.Equal(1, seen.PictureCount);
        Assert.True(seen.Flags.HasFlag(ObservationFlags.MixedSlices));
        Assert.Empty(scene.Issues);
    }

    [Fact]
    public void FeaturesReflectTheParameterSetsAndSliceHeaders()
    {
        var sps = new AvcSpsSpec { FrameMbsOnly = false, Mbaff = true };
        var pps = new AvcPpsSpec { Tail = true, Transform8x8 = true, ConstrainedIntra = true, WeightedPred = true, WeightedBipredIdc = 2, SliceGroups = 2 };
        var scene = new Scene([sps], [pps]);

        var idr = scene.Scan(Idr().Nal(sps, pps));
        Assert.Equal(AvcFeature.Cabac | AvcFeature.Transform8x8 | AvcFeature.ConstrainedIntraPrediction | AvcFeature.SliceGroups | AvcFeature.Mbaff, scene.Features);
        Assert.True((idr.PicFlags & AvcPicFlags.Mbaff) != 0);

        scene.Scan(P(1, 1).Nal(sps, pps));
        Assert.True(scene.Features.HasFlag(AvcFeature.PSlices | AvcFeature.WeightedPrediction));

        scene.Scan((B(2, 2) with { DirectSpatial = false }).Nal(sps, pps));
        Assert.True(scene.Features.HasFlag(AvcFeature.BSlices | AvcFeature.WeightedBipredImplicit | AvcFeature.TemporalDirect));
        Assert.False(scene.Features.HasFlag(AvcFeature.SpatialDirect));

        scene.Scan((P(2, 3) with { Mmco = [(1, 0, 0)] }).Nal(sps, pps));
        Assert.True(scene.Features.HasFlag(AvcFeature.MemoryManagement));

        scene.Scan((Idr() with { LongTermReference = true }).Nal(sps, pps));
        Assert.True(scene.Features.HasFlag(AvcFeature.LongTermReference));
        Assert.Empty(scene.Issues);

        var cavlc = new AvcPpsSpec { Cabac = false };
        var plain = new Scene([DefaultSps], [cavlc]);
        plain.Scan(Idr().Nal(DefaultSps, cavlc));
        Assert.Equal(AvcFeature.Cavlc, plain.Features);
    }

    [Fact]
    public void ArbitrarySliceOrderAndDataPartitionsAreRecognised()
    {
        var order = Fresh();
        order.Scan(Nal(Idr() with { FirstMb = 12 }), Nal(Idr()));
        Assert.True(order.Features.HasFlag(AvcFeature.ArbitrarySliceOrder));

        var partitions = Fresh();
        var seen = partitions.Scan(AvcTest.RawNal(2, 2, 0x88, 0x84), AvcTest.RawNal(2, 3, 0x01), AvcTest.RawNal(2, 4, 0x01));
        Assert.True(partitions.Features.HasFlag(AvcFeature.DataPartitioning));
        Assert.Equal(SampleKind.Other, seen.Kind);
        Assert.True((seen.NalMask & AvcNalMask.Partition) != 0);
        Assert.False(Has(partitions, AvcRules.SampleNoVcl));
    }

    [Fact]
    public void RecoveryPointSeiIsKeptInThePictureFlags()
    {
        var scene = Fresh();
        scene.Scan(Nal(Idr()));
        var seen = scene.Scan(AvcTest.Sei(AvcTest.RecoveryPoint(3)), Nal(P(1, 1)));

        Assert.True((seen.PicFlags & AvcPicFlags.Recovery) != 0);
        Assert.True(scene.Walker.SampleSei.RecoveryPoint);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EveryLengthSizeGivesTheSameResult(int lengthSize)
    {
        var scene = new Scene([DefaultSps], [DefaultPps], lengthSize: lengthSize);
        var seen = scene.Scan(Nal(Idr()), AvcTest.Aud());

        Assert.Empty(scene.Issues);
        Assert.Equal(SampleKind.Idr, seen.Kind);
        Assert.Equal(2, seen.NalCount);
    }

    // Hostile input

    private static string Signature(byte[] sample)
    {
        var scene = Fresh();
        var seen = scene.ScanRaw(sample);
        return $"{seen} | {string.Join(',', scene.Issues.Select(issue => issue.Rule.Id))}";
    }

    [Fact]
    public void TruncatedAndBitFlippedSamplesNeverThrowAndAreDeterministic()
    {
        var sample = AvcTest.Sample(4,
            AvcTest.Sei(AvcTest.RecoveryPoint()), DefaultSps.Nal(), DefaultPps.Nal(), Nal(Idr()), Nal(P(1, 2) with { FirstMb = 3 }), AvcTest.Aud());

        for (var length = 0; length <= sample.Length; length++) Assert.NotNull(Signature(sample[..length]));

        for (var bit = 0; bit < sample.Length * 8; bit++)
        {
            var copy = sample.ToArray();
            copy[bit >> 3] ^= (byte)(1 << (bit & 7));
            Assert.Equal(Signature(copy), Signature(copy));
        }
    }
}
