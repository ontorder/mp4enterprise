using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// A NAL length size is declared by the avcC record, a hypothesis found by a bounded trial, or unknown. These tests pin the three states,
/// the trial, and that everything computed from samples parsed under a hypothesis says so (docs/s10/tasks/01-avc-framing-declared.md).
/// The numbers in the test names are the case numbers of that document.
/// </summary>
public sealed class AvcTrackFramingTests
{
    private const string FactMark = "; rests on a NAL length size the file does not declare";
    private const string TrackMark = " (some samples were parsed with a NAL length size the file does not declare)";
    private const string SummaryClause = " of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.";

    private static readonly AvcSpsSpec Sps = new();
    private static readonly AvcPpsSpec Pps = new();

    private static string SampleMark(int size) => $" (parsed with a NAL length size of {size} bytes that the file does not declare)";

    private static AvcSliceSpec Idr() => new() { Idr = true, SliceType = 7, RefIdc = 3 };

    private static AvcSliceSpec P(int frameNum) => new() { SliceType = 5, FrameNum = frameNum, PocLsb = 2 * frameNum, RefIdc = 2 };

    /// <summary>An IDR slice that is not a reference picture: avc.nal-ref-idc-invalid, an Error under a declared entry.</summary>
    private static byte[] BadIdr() => (Idr() with { RefIdc = 0 }).Nal(Sps, Pps);

    private static byte[] DeclaredAvcC(int lengthSize = 4) => AvcTest.AvcC([Sps.Nal()], [Pps.Nal()], lengthSize);

    /// <summary>The sample number <paramref name="i"/> of a clean stream: an IDR picture, then P pictures; "in-band" puts the SPS and PPS in front of the IDR.</summary>
    private static byte[] Valid(int lengthSize, int i, bool inband = false)
    {
        var slice = i == 0 ? Idr().Nal(Sps, Pps) : P(i).Nal(Sps, Pps);
        return i == 0 && inband ? AvcTest.Sample(lengthSize, Sps.Nal(), Pps.Nal(), slice) : AvcTest.Sample(lengthSize, slice);
    }

    private static AvcTestTrack AddValid(AvcTestTrack track, int lengthSize, int count, bool inband = false, int entry = 1)
    {
        for (var i = 0; i < count; i++) track.Add(Valid(lengthSize, i, inband), sync: i == 0, entry: entry);
        return track;
    }

    /// <summary>One entry (no avcC unless given) with <paramref name="count"/> valid samples.</summary>
    private static AvcTestTrack Track(byte[]? avcC, int lengthSize, int count, bool inband = false) =>
        AddValid(new AvcTestTrack().WithEntry(avcC), lengthSize, count, inband);

    /// <summary>Samples that each hold the bad IDR picture; the first carries the parameter sets when the entry has none.</summary>
    private static AvcTestTrack AddBad(AvcTestTrack track, int count, bool inband, int entry = 1)
    {
        for (var i = 0; i < count; i++)
            track.Add(i == 0 && inband ? AvcTest.Sample(4, Sps.Nal(), Pps.Nal(), BadIdr()) : AvcTest.Sample(4, BadIdr()), sync: true, entry: entry);
        return track;
    }

    private static AvcFraming Framing(AvcRun run, int entry = 1) => ((AvcTrackAnalysis)run.Analysis).FramingOf(entry);

    private static AnalysisFact Fact(AvcRun run, string group, string name) => Assert.Single(run.Analysis.Facts, f => f.Group == group && f.Name == name);

    private static List<Finding> Listed(AvcRun run, RuleInfo rule) => [.. run.Findings.Items.Where(f => f.RuleId == rule.Id && f.Count == 1)];

    private static Finding Summary(AvcRun run, RuleInfo rule) => Assert.Single(run.Findings.Items, f => f.RuleId == rule.Id && f.Count > 1);

    private static List<string> Notes(FieldRecorder recorder) => [.. recorder.Complete().Rows.Where(r => r.Path.Length == 0 || r.Raw.Length == 0).Select(r => r.Name)];

    private static List<string> SampleNotes(AvcRun run, AvcTestTrack track, int sample)
    {
        var recorder = new FieldRecorder("sample");
        using var source = new MemoryMediaSource(track.Bytes());
        run.Analysis.DescribeSample(sample, source, recorder);
        return Notes(recorder);
    }

    private static bool Exempt(AnalysisFact fact) =>
        fact.Group == "hypothesis" || (fact.Group == "container" && fact.Name is "sample entry" or "nal length size");

    private static void AssertNoMarkAnywhere(AvcRun run)
    {
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Group == "hypothesis");
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains("does not declare", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Findings.Items, f => f.Message.Contains("does not declare", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Findings.Items, f => f.Message.Contains("hypothesis", StringComparison.Ordinal));
    }

    // The trial

    [Fact]
    public void Case01_NoAvcC_FourByteSamples_AreAHypothesisOfFourBytes()
    {
        var run = Track(null, 4, 3).Run();

        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run));
        var fact = Fact(run, "hypothesis", "nal length size, sample entry 1");
        Assert.Equal("4 bytes", fact.Value);
        Assert.Contains("only 4 frames all 3 sample(s) tried", fact.Meaning);
        Assert.Equal("Not declared by the file. Of 4, 2 and 1 bytes, only 4 frames all 3 sample(s) tried without leftover bytes. "
            + "Everything reported for the samples of this entry rests on this guess.", fact.Meaning);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void Case02_NoAvcC_TwoAndOneByteSamples_AreFoundToo(int lengthSize)
    {
        var run = Track(null, lengthSize, 3).Run();

        Assert.Equal(AvcFraming.Hypothesised(lengthSize, 3), Framing(run));
        Assert.Equal($"{lengthSize} bytes", Fact(run, "hypothesis", "nal length size, sample entry 1").Value);
    }

    [Fact]
    public void Case03_AnAvcCOfFourBytes_DeclaresNoLengthSize()
    {
        var run = Track([0x01, 0x64, 0x00, 0x1F], 4, 3).Run();

        // Before: the missing byte read as lengthSizeMinusOne 0 and the samples were walked with 1-byte lengths.
        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run));
        Assert.Equal("not declared", Fact(run, "container", "nal length size").Value);
        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case04_AnAvcCOfAnUnknownVersion_DeclaresNoLengthSize()
    {
        var run = Track(AvcTest.AvcC([Sps.Nal()], [Pps.Nal()], lengthSize: 2, version: 2), 4, 3).Run();

        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run));
        Assert.Equal("not declared", Fact(run, "container", "nal length size").Value);
        // The 2 of the record is used nowhere: not as a fact, not in the fingerprint, not in a finding.
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Value.Contains("2 bytes", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains("nal length 2", StringComparison.Ordinal));
        Assert.False(run.Has(AvcRules.LengthSizeReserved));
        Assert.Equal(1, run.Count(AvcRules.ConfigInvalid));
    }

    [Fact]
    public void Case05_OneTrialSampleThatNoSizeFrames_MakesTheEntryUnknown()
    {
        var track = new AvcTestTrack().WithEntry(null);
        for (var i = 0; i < 40; i++)
            track.Add(i == 10 ? [.. Valid(4, i), 0xAA, 0xBB] : Valid(4, i), sync: i == 0);
        var run = track.Run();

        Assert.Equal(AvcFraming.Unknown(32, "no size"), Framing(run));
    }

    [Fact]
    public void Case06_DamageBeyondTheTrialSamples_IsFoundUnderTheHypothesisAndMarked()
    {
        var track = new AvcTestTrack().WithEntry(null);
        for (var i = 0; i < 40; i++)
        {
            var sample = Valid(4, i);
            track.Add(i == 35 ? sample[..^2] : sample, sync: i == 0);
        }
        var run = track.Run();

        Assert.Equal(AvcFraming.Hypothesised(4, 32), Framing(run));
        // avc.nal-length-overrun is an Error and only an Error under a declared entry; under a hypothesis it is a marked Warning.
        var finding = Assert.Single(Listed(run, AvcRules.NalLengthOverrun));
        Assert.Equal(36, finding.Subject.B);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.EndsWith(SampleMark(4), finding.Message);
        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("nal-length-size-hypothesised", run.Coverage.Reason);
    }

    [Fact]
    public void Case07_ASampleThatTwoSizesFrame_MakesTheEntryUnknown()
    {
        // Read with 2-byte lengths: one NAL unit of 0x0101 = 257 bytes whose header is 0x41 (a slice).
        // Read with 1-byte lengths: 01 | 01 (a slice of one byte), 41 | 65 bytes (header 01), BE | 190 bytes (header 01). 2 + 66 + 191 = 259.
        var sample = new byte[259];
        sample[0] = 0x01;
        sample[1] = 0x01;
        sample[2] = 0x41;
        sample[3] = 0x01;
        sample[68] = 0xBE;
        sample[69] = 0x01;

        using (var source = new MemoryMediaSource(sample))
        {
            var pages = new PageReader(source);
            Assert.False(AvcFramingTrial.FramesCleanly(pages, 0, sample.Length, 4));
            Assert.True(AvcFramingTrial.FramesCleanly(pages, 0, sample.Length, 2));
            Assert.True(AvcFramingTrial.FramesCleanly(pages, 0, sample.Length, 1));
        }

        var run = new AvcTestTrack().WithEntry(null).Add(sample, sync: true).Run();

        Assert.Equal(AvcFraming.Unknown(1, "more than one size"), Framing(run));
        Assert.Contains("trying 4, 2 and 1 bytes on 1 sample(s) found more than one size that frames them, so the samples of sample entry 1 were not parsed",
            Fact(run, "container", "nal length size").Meaning);
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case08_AnnexBSamples_AreUnknown()
    {
        var track = new AvcTestTrack().WithEntry(null);
        for (var i = 0; i < 3; i++) track.Add(AvcTest.AnnexB(Sps.Nal(), Pps.Nal(), Idr().Nal(Sps, Pps)), sync: true);
        var run = track.Run();

        Assert.Equal(AvcFraming.Unknown(3, "no size"), Framing(run));
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case09_NoSampleToTry_IsUnknownAndSaysSo()
    {
        var track = new AvcTestTrack().WithEntry(null).Add([], sync: true).Add(Valid(4, 0), sync: true).Add(Valid(4, 1));
        // The source ends where the samples would start: one sample is empty, the others lie beyond the end.
        var run = track.Run(overrideBytes: new byte[4096]);

        Assert.Equal(AvcFraming.Unknown(0, "no sample to try"), Framing(run));
        var meaning = Fact(run, "container", "nal length size").Meaning;
        Assert.Contains("sample entry 1 has no sample that could be read to try 4, 2 and 1 bytes, so its samples were not parsed", meaning);
        Assert.DoesNotContain("found no size", meaning);
        Assert.Equal("nal-length-size-undeclared", run.Coverage.Reason);
    }

    [Fact]
    public void Case10_SamplesWithoutASlice_AreUnknown()
    {
        var sei = AvcTest.Sei(AvcTest.RecoveryPoint());
        var run = new AvcTestTrack().WithEntry(null).Add(AvcTest.Sample(4, sei), sync: true).Add(AvcTest.Sample(4, sei)).Run();

        Assert.Equal(AvcFraming.Unknown(2, "no size"), Framing(run));
    }

    [Fact]
    public void Case11_ABudgetThatRunsOutDuringTheTrial_LeavesTheEntryUntried()
    {
        var budget = new AnalysisBudget(TimeSpan.FromMinutes(5), 1, long.MaxValue, CancellationToken.None);
        var run = Track(null, 4, 5).Run(budget: budget);

        Assert.Equal(AvcFramingKind.Untried, Framing(run).Kind);
        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("read-budget", run.Coverage.Reason);
        Assert.Contains("the trial for sample entry 1 did not finish because the analysis budget ran out, so its samples were not parsed",
            Fact(run, "container", "nal length size").Meaning);
        Assert.DoesNotContain("the trial gave no single size", run.Coverage.Detail);
        Assert.DoesNotContain("were not parsed because", run.Coverage.Detail);
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Group == "hypothesis");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Case11_ABudgetThatRunsOutOnTheLastReadOfTheTrial_GivesNoHypothesis(int samples)
    {
        // The first page read of the trial exhausts the read budget. With one sample there is no next sample whose poll would notice it,
        // so the trial has to look at the budget once more before it accepts a size: a result reached on an exhausted budget is no result.
        var budget = new AnalysisBudget(TimeSpan.FromMinutes(5), 1, long.MaxValue, CancellationToken.None);
        var run = Track(null, 4, samples).Run(budget: budget);

        Assert.True(budget.ReadExhausted);
        Assert.Equal(AvcFraming.Untried, Framing(run));
        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("read-budget", run.Coverage.Reason);
        Assert.Contains("the trial for sample entry 1 did not finish because the analysis budget ran out, so its samples were not parsed",
            Fact(run, "container", "nal length size").Meaning);
        Assert.DoesNotContain("NAL length size", run.Coverage.Detail);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Group == "hypothesis");
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains("rests on a NAL length size", StringComparison.Ordinal));
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case11_ABudgetThatRunsOutOnTheLastReadOfTheTrial_GivesNoUnknownEither()
    {
        // The same for a trial that would end without a size: the budget stopped it, so the samples are not counted as undeclared.
        var budget = new AnalysisBudget(TimeSpan.FromMinutes(5), 1, long.MaxValue, CancellationToken.None);
        var run = new AvcTestTrack().WithEntry(null).Add(AvcTest.AnnexB(Idr().Nal(Sps, Pps)), sync: true).Run(budget: budget);

        Assert.Equal(AvcFraming.Untried, Framing(run));
        Assert.Equal("read-budget", run.Coverage.Reason);
        Assert.DoesNotContain("the trial gave no single size", run.Coverage.Detail);
        Assert.DoesNotContain("found no size", Fact(run, "container", "nal length size").Meaning);
    }

    // Analysis under the hypothesis

    [Fact]
    public void Case12_EverythingComputedFromHypothesisedSamples_CarriesTheMark()
    {
        var track = Track(null, 4, 3, inband: true);
        var run = track.Run();

        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
        Assert.Equal("IDR?", run.Analysis.KindLabel(0));
        Assert.Equal("P?", run.Analysis.KindLabel(1));
        Assert.StartsWith("assumed framing; frame_num ", run.Analysis.Summary(0));
        Assert.StartsWith("assumed framing; ", run.Analysis.Summary(2));

        Assert.Equal("This sample was parsed with a NAL length size of 4 bytes that the file does not declare; what follows rests on that guess.",
            SampleNotes(run, track, 0)[0]);

        Assert.All(run.Analysis.Facts.Where(f => !Exempt(f)), f => Assert.EndsWith(FactMark, f.Meaning));
        Assert.All(run.Analysis.Facts.Where(Exempt), f => Assert.DoesNotContain("rests on a NAL length size", f.Meaning));
        Assert.Contains(run.Analysis.Facts, f => f.Group == "stream" && f.Name == "profile");
        Assert.Contains(run.Analysis.Facts, f => f.Group == "fingerprint");
        // S10 task 02 hands the colour evidence out with the entry named as hypothesised (task 01 returned none for such a track).
        var color = run.Analysis.Color;
        Assert.NotNull(color);
        Assert.Equal([1], color.HypothesisedEntries);
        Assert.False(color.ScanComplete);
    }

    [Fact]
    public void Case12_TheHeadOfAHypothesisedSample_WithholdsThePictureType()
    {
        // Navigation builds row tags and picture-type patterns ("IPPP") from the head without a mark, so the head does not hand the guess out.
        var hypothesised = Track(null, 4, 3, inband: true).Run();
        var declared = Track(DeclaredAvcC(), 4, 3).Run();

        for (var i = 0; i < 3; i++)
        {
            Assert.True(hypothesised.Analysis.HeadAt(i).Examined);
            Assert.Equal(SampleKind.Unknown, hypothesised.Analysis.HeadAt(i).Kind);
        }
        Assert.Equal(SampleKind.Idr, declared.Analysis.HeadAt(0).Kind);
        Assert.Equal(SampleKind.P, declared.Analysis.HeadAt(1).Kind);
        Assert.Equal("IDR", declared.Analysis.KindLabel(0));
        Assert.StartsWith("frame_num ", declared.Analysis.Summary(0));
    }

    [Fact]
    public void Case13_APerSampleError_IsAMarkedWarningUnderTheHypothesis()
    {
        var run = AddValid(AddBad(new AvcTestTrack().WithEntry(null), 1, inband: true), 4, 3).Run();

        Assert.Equal(AvcFramingKind.Hypothesised, Framing(run).Kind);
        var finding = Assert.Single(Listed(run, AvcRules.NalRefIdcInvalid));
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.EndsWith(SampleMark(4), finding.Message);
    }

    [Fact]
    public void Case14_TheSameSamplesUnderADeclaredEntry_KeepTheErrorAndGetNoMark()
    {
        var run = AddValid(AddBad(new AvcTestTrack().WithEntry(DeclaredAvcC()), 1, inband: true), 4, 3).Run();

        Assert.Equal(AvcFraming.Declared(4), Framing(run));
        var finding = Assert.Single(Listed(run, AvcRules.NalRefIdcInvalid));
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.DoesNotContain("does not declare", finding.Message);
        AssertNoMarkAnywhere(run);
    }

    /// <summary>Level 1 allows 99 macroblocks per frame; 120 x 68 are 8,160: avc.level-too-low, a rule about the whole track.</summary>
    private static AvcTestTrack LevelTrack(bool declared)
    {
        var sps = new AvcSpsSpec { Level = 10, WidthMbs = 120, HeightMapUnits = 68 };
        var track = new AvcTestTrack().WithEntry(declared ? AvcTest.AvcC([sps.Nal()], [Pps.Nal()]) : null, width: 1920, height: 1088);
        track.Add(AvcTest.Sample(4, sps.Nal(), Pps.Nal(), Idr().Nal(sps, Pps)), sync: true);
        for (var i = 1; i < 3; i++) track.Add(AvcTest.Sample(4, P(i).Nal(sps, Pps)));
        return track;
    }

    [Fact]
    public void Case15_ATrackRule_IsMarkedWhenTheTrackHasAHypothesisedEntry()
    {
        var hypothesised = LevelTrack(declared: false).Run();
        var finding = Assert.Single(Listed(hypothesised, AvcRules.LevelTooLow));
        Assert.EndsWith(TrackMark, finding.Message);
        Assert.True(finding.Severity <= Severity.Warning);

        var declared = LevelTrack(declared: true).Run();
        var plain = Assert.Single(Listed(declared, AvcRules.LevelTooLow));
        Assert.DoesNotContain("does not declare", plain.Message);
        Assert.Equal(finding.Message[..^TrackMark.Length].Replace("in-band SPS first seen in sample 1", "SPS in the avcC of sample entry 1", StringComparison.Ordinal),
            plain.Message);
    }

    [Fact]
    public void Case15b_TheSummaryOfALongList_SaysHowManyOccurrencesRestOnTheHypothesis()
    {
        var run = AddBad(new AvcTestTrack().WithEntry(null), 25, inband: true).Run(examplesPerRule: 10);

        Assert.Equal(AvcFraming.Hypothesised(4, 25), Framing(run));
        var listed = Listed(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(10, listed.Count);
        Assert.All(listed, f => Assert.EndsWith(SampleMark(4), f.Message));

        var summary = Summary(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(Severity.Warning, summary.Severity);
        Assert.Equal(25, summary.Count);
        Assert.EndsWith(". 25" + SummaryClause, summary.Message);
        Assert.Equal("25", Assert.Single(summary.Evidence!, e => e.Name == "under-hypothesis").Value);
    }

    [Fact]
    public void Case15c_ASummaryOverDeclaredAndHypothesisedSamples_KeepsTheWorstSeverityAndCountsTheHypothesised()
    {
        var track = new AvcTestTrack().WithEntry(DeclaredAvcC()).WithEntry(null);
        AddBad(track, 12, inband: false, entry: 1);
        AddBad(track, 5, inband: true, entry: 2);
        var run = track.Run(examplesPerRule: 10);

        Assert.Equal(AvcFraming.Declared(4), Framing(run, 1));
        Assert.Equal(AvcFraming.Hypothesised(4, 5), Framing(run, 2));
        var summary = Summary(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(Severity.Error, summary.Severity);
        Assert.Equal(17, summary.Count);
        Assert.EndsWith(". 5" + SummaryClause, summary.Message);
        Assert.Equal("5", Assert.Single(summary.Evidence!, e => e.Name == "under-hypothesis").Value);
    }

    [Fact]
    public void Case15d_ASummaryOverDeclaredSamplesOnly_DoesNotMentionAHypothesis()
    {
        var run = AddBad(new AvcTestTrack().WithEntry(DeclaredAvcC()), 25, inband: false).Run(examplesPerRule: 10);

        var summary = Summary(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(Severity.Error, summary.Severity);
        Assert.DoesNotContain("hypothesis", summary.Message);
        Assert.EndsWith("last sample 25.", summary.Message);
        Assert.DoesNotContain(summary.Evidence!, e => e.Name == "under-hypothesis");
    }

    [Fact]
    public void Case16_WithoutAnyParameterSets_TheSamplesAreExaminedAtNalLevelAndNothingIsMissed()
    {
        var run = Track(null, 4, 3).Run();

        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
        Assert.False(run.Has(AvcRules.PpsMissing));
        Assert.False(run.Has(AvcRules.SpsMissing));
        Assert.Equal("no usable SPS", Fact(run, "stream", "parameter sets").Value);
        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("nal-length-size-hypothesised", run.Coverage.Reason);
    }

    [Fact]
    public void Case17_TheParameterSetsOfAnUnknownVersionRecord_AreNotUsed()
    {
        var without = Track(null, 4, 3).Run();
        var run = Track(AvcTest.AvcC([Sps.Nal()], [Pps.Nal()], version: 2), 4, 3).Run();

        // Same outcome as without any avcC: the slices are not decoded, because the sets of the record are not taken.
        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run));
        Assert.Equal("no usable SPS", Fact(run, "stream", "parameter sets").Value);
        Assert.StartsWith("avcC: 0 SPS, 0 PPS; ", Fact(run, "container", "parameter sets").Value);
        Assert.Contains("the avcC of 1 sample entry is not counted", Fact(run, "container", "parameter sets").Meaning);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(without.Analysis.KindLabel(i), run.Analysis.KindLabel(i));
            Assert.Equal(without.Analysis.Summary(i), run.Analysis.Summary(i));
        }
        Assert.DoesNotContain("frame_num", run.Analysis.Summary(1));
        Assert.False(run.Has(AvcRules.PpsMissing));
        Assert.False(run.Has(AvcRules.SpsMissing));
    }

    [Fact]
    public void Case18_TheGenerationPageOfAHypothesisedEntry_SaysSo()
    {
        var run = Track(null, 4, 3, inband: true).Run();

        var recorder = new FieldRecorder("epoch");
        run.Analysis.DescribeEpoch(0, recorder);
        var notes = Notes(recorder);
        Assert.Equal("The samples of this entry were parsed with an undeclared NAL length size of 4 bytes.", notes[1]);
    }

    // Coverage and facts

    [Fact]
    public void Case19_AHypothesis_IsPartialCoverageAndTheConfigFindingStaysAsItWas()
    {
        var run = Track(null, 4, 3).Run();

        var config = Assert.Single(run.Findings.Items, f => f.RuleId == AvcRules.ConfigInvalid.Id);
        Assert.Equal(Severity.Error, config.Severity);
        Assert.Equal("the avc1 sample entry (description 1) has no avcC box, so the decoder gets neither NAL length size nor parameter sets", config.Message);
        Assert.Equal(1, run.Count(AvcRules.ConfigInvalid));

        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("nal-length-size-hypothesised", run.Coverage.Reason);
        Assert.Contains("; 3 sample(s) were parsed with a NAL length size of 4 bytes that the file does not declare (it frames all 3 sample(s) tried); "
            + "everything reported for them rests on that hypothesis", run.Coverage.Detail);
        Assert.Equal("not declared", Fact(run, "container", "nal length size").Value);
    }

    [Fact]
    public void Case20_AnUnknownSize_MeansTheSamplesAreNotParsedAtAll()
    {
        var track = new AvcTestTrack().WithEntry(null);
        for (var i = 0; i < 40; i++)
            track.Add(i == 10 ? [.. Valid(4, i), 0xAA, 0xBB] : Valid(4, i), sync: i == 0);
        var run = track.Run();

        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("nal-length-size-undeclared", run.Coverage.Reason);
        Assert.Contains("; 40 sample(s) were not parsed because their sample entry does not declare a NAL length size and the trial gave no single size for them",
            run.Coverage.Detail);
        Assert.Equal([AvcRules.ConfigInvalid.Id], run.Rules);
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
        Assert.Equal(0, run.Analysis.EpochCount);
        Assert.Equal("?", run.Analysis.KindLabel(0));
        var fact = Fact(run, "container", "nal length size");
        Assert.Equal("not declared", fact.Value);
        Assert.Contains("trying 4, 2 and 1 bytes on 32 sample(s) found no size that frames them, so the samples of sample entry 1 were not parsed", fact.Meaning);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Group == "hypothesis");
        Assert.Contains("does not declare a NAL length size, and trying 4, 2 and 1 bytes gave no single size", SampleNotes(run, track, 0)[0]);
    }

    private static AvcTestTrack DeclaredThenHypothesised()
    {
        var track = new AvcTestTrack().WithEntry(DeclaredAvcC()).WithEntry(null);
        AddBad(track, 2, inband: false, entry: 1);
        AddBad(track, 3, inband: true, entry: 2);
        return track;
    }

    [Fact]
    public void Case21_OnlyTheSamplesOfTheHypothesisedEntry_AreMarked()
    {
        var run = DeclaredThenHypothesised().Run();

        Assert.Equal(AvcFraming.Declared(4), Framing(run, 1));
        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run, 2));
        Assert.Equal("nal-length-size-hypothesised", run.Coverage.Reason);
        Assert.Equal("4 bytes, not declared", Fact(run, "container", "nal length size").Value);
        Assert.Single(run.Analysis.Facts, f => f.Group == "hypothesis" && f.Name == "nal length size, sample entry 2");

        var findings = Listed(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(5, findings.Count);
        foreach (var finding in findings)
        {
            if (finding.Subject.B <= 2)
            {
                Assert.Equal(Severity.Error, finding.Severity);
                Assert.DoesNotContain("does not declare", finding.Message);
            }
            else
            {
                Assert.Equal(Severity.Warning, finding.Severity);
                Assert.EndsWith(SampleMark(4), finding.Message);
            }
        }
        Assert.Equal("IDR", run.Analysis.KindLabel(0));
        Assert.Equal("IDR?", run.Analysis.KindLabel(2));
    }

    [Fact]
    public void Case22_AnUnknownAndAHypothesisedEntry_ReportTheUndeclaredOneFirst()
    {
        var track = new AvcTestTrack().WithEntry(null).WithEntry(null);
        track.Add(AvcTest.AnnexB(Idr().Nal(Sps, Pps)), sync: true, entry: 1).Add(AvcTest.AnnexB(P(1).Nal(Sps, Pps)), entry: 1);
        AddValid(track, 4, 3, inband: true, entry: 2);
        var run = track.Run();

        Assert.Equal(AvcFramingKind.Unknown, Framing(run, 1).Kind);
        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run, 2));
        Assert.Equal("nal-length-size-undeclared", run.Coverage.Reason);
        Assert.Contains("; 2 sample(s) were not parsed because their sample entry does not declare a NAL length size and the trial gave no single size for them"
            + "; 3 sample(s) were parsed with a NAL length size of 4 bytes that the file does not declare (it frames all 3 sample(s) tried)", run.Coverage.Detail);
        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case23_UnreadableSamples_ComeBeforeTheHypothesisInTheReasonAndAllClausesAreThere()
    {
        var track = DeclaredThenHypothesised();
        var last = AvcTest.Sample(4, BadIdr());
        track.Add(last, sync: true, entry: 1);
        var run = track.Run(overrideBytes: track.Bytes()[..^last.Length]);

        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("samples-unreadable", run.Coverage.Reason);
        Assert.Contains("; 1 sample(s) lie beyond the end of the file, wholly or in part"
            + "; 3 sample(s) were parsed with a NAL length size of 4 bytes that the file does not declare (it frames all 3 sample(s) tried)", run.Coverage.Detail);
    }

    [Fact]
    public void Case24_TheHypothesis_ComesBeforeAnUnsupportedEntryInTheReason()
    {
        var track = new AvcTestTrack().WithEntry(DeclaredAvcC()).WithEntry(null, "hvc1").WithEntry(null);
        AddValid(track, 4, 2, entry: 1);
        track.Add([0, 0, 0, 2, 0x40, 0x01], sync: true, entry: 2);
        AddValid(track, 4, 3, inband: true, entry: 3);
        var run = track.Run();

        Assert.Equal(AvcFraming.Hypothesised(4, 3), Framing(run, 3));
        Assert.Equal("nal-length-size-hypothesised", run.Coverage.Reason);
        Assert.Contains("rests on that hypothesis; 1 sample(s) belong to a sample entry that is not H.264", run.Coverage.Detail);
    }

    [Fact]
    public void Case24b_ManyHypothesisedEntries_AreListedUpToFourButEveryFindingIsMarked()
    {
        var track = new AvcTestTrack();
        for (var entry = 1; entry <= 6; entry++) track.WithEntry(null);
        for (var entry = 1; entry <= 6; entry++) AddBad(track, 1, inband: true, entry: entry);
        var run = track.Run();

        var facts = run.Analysis.Facts.Where(f => f.Group == "hypothesis").ToList();
        Assert.Equal(
            ["nal length size, sample entry 1", "nal length size, sample entry 2", "nal length size, sample entry 3", "nal length size, sample entry 4",
                "nal length size, further sample entries"],
            facts.Select(f => f.Name));
        Assert.Equal("2 more", facts[4].Value);
        Assert.Equal("These sample entries do not declare a NAL length size either; their samples were parsed with a size found by trial and are not listed one by one.",
            facts[4].Meaning);

        var detail = run.Coverage.Detail!;
        const string Clause = "; 1 sample(s) were parsed with a NAL length size of 4 bytes that the file does not declare (it frames all 1 sample(s) tried)";
        Assert.Equal(4, detail.Split(Clause).Length - 1);
        Assert.EndsWith("; 2 more sample entries with 2 sample(s) were parsed under a hypothesised NAL length size too", detail);

        var findings = Listed(run, AvcRules.NalRefIdcInvalid);
        Assert.Equal(6, findings.Count);
        Assert.All(findings, f => Assert.EndsWith(SampleMark(4), f.Message));
        Assert.All(findings, f => Assert.Equal(Severity.Warning, f.Severity));
    }

    [Fact]
    public void Case24c_ManyUnknownEntries_AreNamedUpToFour()
    {
        var track = new AvcTestTrack();
        for (var entry = 1; entry <= 6; entry++) track.WithEntry(null);
        for (var entry = 1; entry <= 6; entry++) track.Add(AvcTest.AnnexB(Idr().Nal(Sps, Pps)), sync: true, entry: entry);
        var run = track.Run();

        var fact = Fact(run, "container", "nal length size");
        Assert.Equal("not declared", fact.Value);
        for (var entry = 1; entry <= 4; entry++) Assert.Contains($"so the samples of sample entry {entry} were not parsed", fact.Meaning);
        Assert.DoesNotContain("sample entry 5", fact.Meaning);
        Assert.EndsWith("; and 2 more sample entries whose samples were not parsed for the same reason", fact.Meaning);
        Assert.Contains("; 6 sample(s) were not parsed because", run.Coverage.Detail);
    }

    // Unchanged behaviour

    [Fact]
    public void Case25_ARecordCutAfterItsLengthSizeByte_StillDeclaresTheSize()
    {
        var run = Track([0x01, 0x64, 0x00, 0x1F, 0xFF], 4, 3).Run();

        Assert.Equal(AvcFraming.Declared(4), Framing(run));
        Assert.Equal("4 bytes", Fact(run, "container", "nal length size").Value);
        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        AssertNoMarkAnywhere(run);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Case26_DeclaredSizesOfOneAndTwoBytes_AreWalkedAsDeclared(int lengthSize)
    {
        var run = Track(DeclaredAvcC(lengthSize), lengthSize, 3).Run();

        Assert.Equal(AvcFraming.Declared(lengthSize), Framing(run));
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        Assert.Equal($"{lengthSize} bytes", Fact(run, "container", "nal length size").Value);
        Assert.Equal("lengthSizeMinusOne + 1 of the avcC record: bytes of the length field in front of each NAL unit", Fact(run, "container", "nal length size").Meaning);
        Assert.Equal("P", run.Analysis.KindLabel(1));
        AssertNoMarkAnywhere(run);
    }

    [Fact]
    public void Case27_ADeclaredSizeOfThreeBytes_IsReportedAndWalked()
    {
        var run = Track(DeclaredAvcC(3), 3, 3).Run();

        Assert.Equal(AvcFraming.Declared(3), Framing(run));
        Assert.True(run.Has(AvcRules.LengthSizeReserved));
        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
        Assert.Equal("P", run.Analysis.KindLabel(2));
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        AssertNoMarkAnywhere(run);
    }

    [Fact]
    public void Case28_ADeclaredEntryWithASampleBeyondTheEnd_IsUnreadableAsBefore()
    {
        var track = Track(DeclaredAvcC(), 4, 3);
        var run = track.Run(overrideBytes: track.Bytes()[..^Valid(4, 2).Length]);

        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("samples-unreadable", run.Coverage.Reason);
        Assert.DoesNotContain("NAL length size", run.Coverage.Detail);
        AssertNoMarkAnywhere(run);
    }

    public static IEnumerable<object[]> HealthyByMode() =>
        AvcFixture.HealthyNames.SelectMany(n => new[] { BitstreamMode.Full, BitstreamMode.Light }.Select(m => new object[] { n, m }));

    [Theory]
    [MemberData(nameof(HealthyByMode))]
    public void Case29_HealthyFixtures_AreDeclaredAndCarryNoMark(string name, BitstreamMode mode)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run(mode);

        Assert.Equal(AvcFramingKind.Declared, Framing(run).Kind);
        Assert.Equal($"{Framing(run).LengthSize} bytes", Fact(run, "container", "nal length size").Value);
        Assert.NotEqual("nal-length-size-hypothesised", run.Coverage.Reason);
        Assert.NotEqual("nal-length-size-undeclared", run.Coverage.Reason);
        Assert.DoesNotContain("NAL length size", run.Coverage.Detail ?? "");
        AssertNoMarkAnywhere(run);
        Assert.NotEqual("?", run.Analysis.KindLabel(0));
        Assert.DoesNotContain("?", run.Analysis.KindLabel(0));
        Assert.NotEqual(SampleKind.Unknown, run.Analysis.HeadAt(0).Kind);
    }
}
