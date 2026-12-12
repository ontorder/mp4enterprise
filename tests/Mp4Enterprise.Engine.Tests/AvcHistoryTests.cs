using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The scan records where each value applies: runs of the colour declaration, the parameter-set generation, the HDR SEI values and the
/// encoder text, with their limits, the state they cost, what stays "not declared" or "not readable", and what coverage says about every
/// limit and every part that was not read (docs/s10/tasks/02-avc-history.md). The numbers in the test names are the case numbers of that
/// document.
/// </summary>
public sealed class AvcHistoryTests
{
    private const string ScannedMark = "; from the samples scanned";
    private const string FactMark = "; rests on a NAL length size the file does not declare";
    private const string NotReadableMeaning = "the VUI of this SPS ends before this field";
    private const string NotExamined = "This sample was not examined by the scan. It is decoded here with the parameter sets of its sample entry only; "
        + "parameter sets that arrived inside earlier samples are not applied, so slice fields may be wrong or missing.";
    private const string DecoderRule = "video_signal_type_present_flag is 0: the stream declares neither colour description nor range. "
        + "H.264 tells decoders to treat the colour as unspecified and the range as limited; that is a decoder rule, not a statement of this file.";

    private const string History = "avc-history";
    private const string ParameterSets = "avc-parameter-sets";
    private const string Sei = "avc-sei";

    // "Gen A" and "gen B": parameter sets that differ in what the VUI declares about colour.
    private static readonly AvcVuiSpec VuiA = new() { VideoSignal = true, ColourDescription = true, Primaries = 1, Transfer = 1, Matrix = 1 };
    private static readonly AvcVuiSpec VuiB = new() { VideoSignal = true, FullRange = true, ColourDescription = true, Primaries = 9, Transfer = 16, Matrix = 9 };
    private static readonly AvcSpsSpec SpsA = new() { Vui = VuiA };
    private static readonly AvcSpsSpec SpsB = new() { Vui = VuiB };
    private static readonly AvcSpsSpec Plain = new();
    private static readonly AvcPpsSpec Pps = new();
    private static readonly Guid Foreign = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static (int, byte[]) MasteringX => AvcTest.MasteringDisplay([34000, 13250, 7500], [16000, 34500, 3000], 15635, 16450, 10_000_000, 1);
    private static (int, byte[]) MasteringY => AvcTest.MasteringDisplay([34000, 13250, 7500], [16000, 34500, 3000], 15635, 16450, 40_000_000, 50);

    /// <summary>Every sample of these tracks is an IDR picture, so a scan can start anywhere and parameter sets may change at any sample.</summary>
    private static byte[] Idr(int number = 0, AvcPpsSpec? pps = null) =>
        new AvcSliceSpec { Idr = true, SliceType = 7, RefIdc = 3, IdrPicId = number & 1 }.Nal(Plain, pps ?? Pps);

    private static byte[] Sample(params byte[][] nals) => AvcTest.Sample(4, nals);

    /// <summary>An avc3 entry whose avcC declares the NAL length size and no parameter sets: they arrive inside the samples.</summary>
    private static AvcTestTrack Avc3() => new AvcTestTrack().WithEntry(AvcTest.AvcC([], [], extension: false), "avc3");

    /// <summary>An avc1 entry that holds the parameter sets.</summary>
    private static AvcTestTrack Avc1(AvcSpsSpec? sps = null) => new AvcTestTrack().WithEntry(AvcTest.AvcC([(sps ?? SpsA).Nal()], [Pps.Nal()]));

    /// <summary>Six samples of one avc1 entry; <paramref name="sei"/> gives the SEI NAL unit of a sample, or null.</summary>
    private static AvcTestTrack WithSei(Func<int, byte[]?> sei, int count = 6)
    {
        var track = Avc1();
        for (var i = 0; i < count; i++)
            track.Add(sei(i) is { } nal ? Sample(nal, Idr(i)) : Sample(Idr(i)), sync: true);
        return track;
    }

    /// <summary>Case 1: avc3, samples 0-2 use in-band gen A, samples 3-5 gen B (or gen A throughout).</summary>
    private static AvcTestTrack TwoGenerations(bool change = true)
    {
        var track = Avc3();
        for (var i = 0; i < 6; i++)
        {
            var sample = i == 0 ? Sample(SpsA.Nal(), Pps.Nal(), Idr(i))
                : i == 3 && change ? Sample(SpsB.Nal(), Pps.Nal(), Idr(i))
                : Sample(Idr(i));
            track.Add(sample, sync: true);
        }
        return track;
    }

    private static AnalysisBudget StateBudget(long bytes) => new(TimeSpan.FromDays(1), long.MaxValue, bytes, CancellationToken.None);

    private static BitstreamColorEvidence Color(AvcRun run) => run.Analysis.Color ?? throw new InvalidOperationException("no colour evidence was returned");

    private static List<AnalysisFact> Facts(AvcRun run, string group) => [.. run.Analysis.Facts.Where(f => f.Group == group)];

    private static AnalysisFact Fact(AvcRun run, string group, string name) => Assert.Single(run.Analysis.Facts, f => f.Group == group && f.Name == name);

    private static bool HasFact(AvcRun run, string group, string name) => run.Analysis.Facts.Any(f => f.Group == group && f.Name == name);

    private static CoverageEntry Covered(AvcRun run, string scope, string reason) =>
        Assert.Single(run.Outcome.Coverage, c => c.Scope == scope && c.Reason == reason);

    private static bool HasCoverage(AvcRun run, string scope) => run.Outcome.Coverage.Any(c => c.Scope == scope);

    private static void AssertOnlyTheScanIsCovered(AvcRun run) =>
        Assert.DoesNotContain(run.Outcome.Coverage, c => c.Scope is History or ParameterSets or Sei);

    private static List<string> Notes(FieldRecorder recorder) => [.. recorder.Complete().Rows.Where(r => r.Path.Length == 0 || r.Raw.Length == 0).Select(r => r.Name)];

    private static List<string> SampleNotes(AvcRun run, AvcTestTrack track, int sample)
    {
        var recorder = new FieldRecorder("sample");
        using var source = new MemoryMediaSource(track.Bytes());
        run.Analysis.DescribeSample(sample, source, recorder);
        return Notes(recorder);
    }

    private static List<string> EpochNotes(AvcRun run, int epoch)
    {
        var recorder = new FieldRecorder("epoch");
        run.Analysis.DescribeEpoch(epoch, recorder);
        return Notes(recorder);
    }

    // Runs (R1)

    [Fact]
    public void Case01_TwoGenerationsInBand_GiveTwoColourRunsAndTwoParameterSetRuns()
    {
        var run = TwoGenerations().Run();

        var colour = Color(run).Colour;
        Assert.Equal(2, colour.Count);
        Assert.Equal(new SampleSpan(0, 2, 3), colour[0].Span);
        Assert.Equal(new SampleSpan(3, 5, 3), colour[1].Span);
        Assert.Equal(new VuiColour(true, true, 5, false, true, 1, 1, 1), colour[0].Vui);
        Assert.Equal(new VuiColour(true, true, 5, true, true, 9, 16, 9), colour[1].Vui);
        Assert.All(colour, c => Assert.Equal((1, 8, 8, 1), (c.Entry, c.BitDepthLuma, c.BitDepthChroma, c.ChromaFormatIdc)));
        Assert.True(Color(run).ScanComplete);
        Assert.False(Color(run).RunsTruncated);

        // Parameter sets: the generation each stretch of samples uses.
        var history = Facts(run, "history");
        Assert.Equal(["configuration 2", "configuration 3"], history.Select(f => f.Name));
        Assert.Equal(["samples 1-3", "samples 4-6"], history.Select(f => f.Value));
        Assert.All(history, f => Assert.Equal("parameter-set generation in force for these samples; see the configurations below", f.Meaning));

        // Colour: one fact per run, and the other VUI facts say which run they describe.
        var first = Fact(run, "vui", "colour, samples 1-3");
        var second = Fact(run, "vui", "colour, samples 4-6");
        Assert.EndsWith("; limited range", first.Value);
        Assert.EndsWith("; full range", second.Value);
        Assert.Contains("SMPTE ST 2084", second.Value);
        Assert.False(HasFact(run, "vui", "colour description"));
        Assert.False(HasFact(run, "vui", "colour range"));
        Assert.EndsWith("; from the first of 2 colour runs, samples 1-3", Fact(run, "vui", "vui").Meaning);
        AssertOnlyTheScanIsCovered(run);
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
    }

    [Fact]
    public void Case01_OneGeneration_KeepsThePlainFactsAndAddsNoHistory()
    {
        var run = TwoGenerations(change: false).Run();

        var colour = Assert.Single(Color(run).Colour);
        Assert.Equal(new SampleSpan(0, 5, 6), colour.Span);
        Assert.Empty(Facts(run, "history"));
        Assert.Contains("BT.709", Fact(run, "vui", "colour description").Value);
        Assert.Equal("limited", Fact(run, "vui", "colour range").Value);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Name.StartsWith("colour, ", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains("from the first of", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains(ScannedMark, StringComparison.Ordinal));
    }

    [Fact]
    public void Case02_AConfigurationThatReturns_HasARunPerStretchAndItsPageListsThem()
    {
        // Two sample entries, used A, B, A: the generation of entry 1 is in force twice.
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsB.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 6; i++) track.Add(Sample(Idr(i)), sync: true, entry: i is 2 or 3 ? 2 : 1);
        var run = track.Run();

        var colour = Color(run).Colour;
        Assert.Equal([(1, 0, 1), (2, 2, 3), (1, 4, 5)], colour.Select(c => (c.Entry, c.Span.First, c.Span.Last)));
        Assert.Equal([1, 16, 1], colour.Select(c => c.Vui.Transfer));

        Assert.Equal(2, run.Analysis.EpochCount);
        var history = Facts(run, "history");
        Assert.Equal(["configuration 1", "configuration 2", "configuration 1"], history.Select(f => f.Name));
        Assert.Equal(["samples 1-2", "samples 3-4", "samples 5-6"], history.Select(f => f.Value));

        // Before: the page said "first used by sample 1" and nothing about the second stretch.
        Assert.Equal("parameter set generation 1 of 2, used by samples 1-2, used by samples 5-6", EpochNotes(run, 0)[0]);
        Assert.Equal("parameter set generation 2 of 2, used by samples 3-4", EpochNotes(run, 1)[0]);
    }

    [Fact]
    public void Case02_AGenerationNoSampleUsed_KeepsItsWording()
    {
        // The root generation of an avc3 entry holds no sets; the first sample brings them, so no sample uses the root.
        var run = TwoGenerations().Run();

        Assert.Equal("parameter set generation 1 of 3, not used by any sample that was scanned", EpochNotes(run, 0)[0]);
        Assert.Equal("parameter set generation 2 of 3, used by samples 1-3", EpochNotes(run, 1)[0]);
    }

    [Fact]
    public void Case03_AMasteringDisplayThatChanges_GivesARunPerValueOnTheSamplesThatCarryIt()
    {
        var run = WithSei(i => i == 0 ? AvcTest.Sei(MasteringX) : i == 3 ? AvcTest.Sei(MasteringY) : null).Run();

        // Before: the first value was the value of the track and the second was dropped.
        var mastering = Color(run).Mastering;
        Assert.Equal(2, mastering.Count);
        Assert.Equal(new SampleSpan(0, 0, 1), mastering[0].Span);
        Assert.Equal(new SampleSpan(3, 3, 1), mastering[1].Span);
        Assert.Equal([10_000_000u, 40_000_000u], mastering.Select(m => m.Value.MaxLuminance));
        Assert.Contains("to 1000 cd/m2", Fact(run, "hdr", "mastering display, sample 1").Value);
        Assert.Contains("to 4000 cd/m2", Fact(run, "hdr", "mastering display, sample 4").Value);
        Assert.False(HasFact(run, "hdr", "mastering display"));
        AssertOnlyTheScanIsCovered(run);
    }

    [Fact]
    public void Case04_TheSameMasteringDisplayTwice_IsOneRunOverTheCarryingSamples()
    {
        var run = WithSei(i => i is 0 or 3 ? AvcTest.Sei(MasteringX) : null).Run();

        // Two different arrays with equal content: compared element by element, they are one value.
        var mastering = Assert.Single(Color(run).Mastering);
        Assert.Equal(new SampleSpan(0, 3, 2), mastering.Span);
        Assert.Contains("to 1000 cd/m2", Fact(run, "hdr", "mastering display").Value);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Name.StartsWith("mastering display, ", StringComparison.Ordinal));
    }

    [Fact]
    public void Case05_TwoDifferentMasteringDisplaysInOneSample_AreBothRecordedInOrder()
    {
        var run = WithSei(i => i == 0 ? AvcTest.Sei(MasteringX, MasteringY) : null).Run();

        // Before: the last one silently won.
        var mastering = Color(run).Mastering;
        Assert.Equal([(0, 0, 1), (0, 0, 1)], mastering.Select(m => (m.Span.First, m.Span.Last, m.Span.Scanned)));
        Assert.Equal([10_000_000u, 40_000_000u], mastering.Select(m => m.Value.MaxLuminance));
        Assert.Equal(2, Facts(run, "hdr").Count(f => f.Name == "mastering display, sample 1"));
    }

    [Fact]
    public void Case05_TheSameValueInTwoNalUnitsOfOneSample_CountsTheSampleOnce()
    {
        var track = Avc1();
        track.Add(Sample(AvcTest.Sei(MasteringX), AvcTest.Sei(MasteringX), Idr()), sync: true);
        var run = track.Run();

        Assert.Equal(new SampleSpan(0, 0, 1), Assert.Single(Color(run).Mastering).Span);
    }

    [Fact]
    public void Case06_ContentLightAndAlternativeTransferChanges_GiveRunsToo()
    {
        var run = WithSei(i => i == 0 ? AvcTest.Sei(AvcTest.ContentLight(1000, 400), AvcTest.AlternativeTransfer(18))
            : i == 3 ? AvcTest.Sei(AvcTest.ContentLight(2000, 500), AvcTest.AlternativeTransfer(16))
            : null).Run();

        var light = Color(run).ContentLight;
        Assert.Equal([new SampleSpan(0, 0, 1), new SampleSpan(3, 3, 1)], light.Select(l => l.Span));
        Assert.Equal([new ContentLightLevel(1000, 400), new ContentLightLevel(2000, 500)], light.Select(l => l.Value));
        var transfer = Color(run).PreferredTransfer;
        Assert.Equal([new SampleSpan(0, 0, 1), new SampleSpan(3, 3, 1)], transfer.Select(t => t.Span));
        Assert.Equal([18, 16], transfer.Select(t => t.Value));

        Assert.StartsWith("MaxCLL 1000 ", Fact(run, "hdr", "content light level, sample 1").Value);
        Assert.StartsWith("MaxCLL 2000 ", Fact(run, "hdr", "content light level, sample 4").Value);
        Assert.EndsWith("(18)", Fact(run, "hdr", "alternative transfer, sample 1").Value);
        Assert.EndsWith("(16)", Fact(run, "hdr", "alternative transfer, sample 4").Value);
    }

    [Fact]
    public void Case07_TheSixtyFifthColourRun_IsNotRecordedAndCoverageSaysSo()
    {
        // The colour declaration alternates with every sample.
        var track = Avc3();
        for (var i = 0; i < 66; i++) track.Add(Sample((i % 2 == 0 ? SpsA : SpsB).Nal(), Pps.Nal(), Idr(i)), sync: true);
        var run = track.Run();

        var colour = Color(run).Colour;
        Assert.Equal(AvcHistory.MaxRuns, colour.Count);
        Assert.True(Color(run).RunsTruncated);
        // The last run is the 64th sample alone: it did not absorb what came after the list stopped.
        Assert.Equal(new SampleSpan(63, 63, 1), colour[^1].Span);
        Assert.Equal(AvcHistory.MaxRuns, run.Analysis.Facts.Count(f => f.Name.StartsWith("colour, ", StringComparison.Ordinal)));
        // The list holds fewer runs than the samples have, and the fact that counts them says so.
        Assert.EndsWith("; from the first of more than 64 colour runs, sample 1", Fact(run, "vui", "vui").Meaning);

        var coverage = Covered(run, History, "history-limit");
        Assert.Equal(CoverageState.Partial, coverage.State);
        Assert.True(coverage.Degrades);
        Assert.Equal("More than 64 changes of colour, parameter sets were found in the samples scanned; changes after sample 65 are not listed.", coverage.Detail);
        // The scan itself went on: every sample was examined.
        Assert.Equal(66, run.Analysis.SamplesAnalyzed);
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        Assert.True(Color(run).ScanComplete);
    }

    // SEI data that was not read (R5, R6)

    /// <summary>A complete SEI NAL unit whose message (type 137) says it has 64 bytes; five follow.</summary>
    private static byte[] OverlongSei() => AvcTest.RawNal(0, 6, 0x89, 0x40, 1, 2, 3, 4, 0x80);

    [Fact]
    public void Case08_AMessageLongerThanItsNalUnit_IsAFindingAndUnreadSeiData()
    {
        var run = WithSei(i => i == 2 ? OverlongSei() : null).Run();

        Assert.Equal(1, run.Count(AvcRules.SeiMalformed));
        var finding = Assert.Single(run.Findings.Items, f => f.RuleId == AvcRules.SeiMalformed.Id);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(EntityKey.Sample(1, 3), finding.Subject);
        Assert.StartsWith("an SEI message of payload type 137 declares 64 byte(s), more than are left in its NAL unit", finding.Message);

        var coverage = Covered(run, Sei, "sei-unparsed");
        Assert.Equal(CoverageState.Partial, coverage.State);
        Assert.Equal("1 sample(s) carry SEI data that was not read completely (0 cut by the read window, 1 malformed, 0 with more than 64 messages); "
            + "colour, HDR and encoder messages in them may be missing.", coverage.Detail);
        Assert.Equal(1, Color(run).SeiUnparsedSamples);
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
    }

    [Fact]
    public void Case09_AMasteringDisplayOfTenBytes_IsMalformedAndGivesNoRun()
    {
        var run = WithSei(i => i == 0 ? AvcTest.Sei((137, new byte[10])) : null).Run();

        // Before: the message was skipped like an unknown type and nothing said that its values were not read.
        Assert.Equal(1, run.Count(AvcRules.SeiMalformed));
        Assert.Contains("payload of 10 byte(s), shorter than the fields its type requires", Assert.Single(run.Findings.Items, f => f.RuleId == AvcRules.SeiMalformed.Id).Message);
        Assert.Contains("1 malformed", Covered(run, Sei, "sei-unparsed").Detail);
        Assert.Empty(Color(run).Mastering);
        Assert.Equal(1, Color(run).SeiUnparsedSamples);
        Assert.Empty(Facts(run, "hdr"));
    }

    [Fact]
    public void Case08_TwoMalformedNalUnitsInOneSample_AreOneFindingAndOneSample()
    {
        var track = Avc1();
        track.Add(Sample(OverlongSei(), OverlongSei(), Idr()), sync: true);
        var run = track.Run();

        Assert.Equal(1, run.Count(AvcRules.SeiMalformed));
        Assert.Contains("1 sample(s)", Covered(run, Sei, "sei-unparsed").Detail);
    }

    [Fact]
    public void Case10_AnSeiNalUnitLargerThanTheLightReadWindow_IsCutByTheToolNotMalformed()
    {
        // 9,000 bytes of foreign user data; light mode reads the first 8,192 bytes of an SEI NAL unit.
        var big = AvcTest.Sei(AvcTest.UserData(Foreign, new string('z', 9000)));
        var track = WithSei(i => i == 1 ? big : null);

        var light = track.Run(BitstreamMode.Light);
        Assert.False(light.Has(AvcRules.SeiMalformed));
        Assert.Equal("1 sample(s) carry SEI data that was not read completely (1 cut by the read window, 0 malformed, 0 with more than 64 messages); "
            + "colour, HDR and encoder messages in them may be missing.", Covered(light, Sei, "sei-unparsed").Detail);
        Assert.Equal(1, Color(light).SeiUnparsedSamples);

        // The pair: a full scan reads the whole unit, and nothing is left unread.
        var full = track.Run();
        Assert.False(HasCoverage(full, Sei));
        Assert.False(full.Has(AvcRules.SeiMalformed));
        Assert.Equal(Foreign.ToString("D"), Fact(full, "container", "user data").Value);
    }

    [Fact]
    public void Case10_AnSeiNalUnitTheFileEndsIn_IsCutToo()
    {
        var track = Avc1();
        track.Add(Sample(Idr()), sync: true);
        // The last sample is one SEI NAL unit; the file ends 20 bytes before it does.
        track.Add(Sample(AvcTest.Sei(AvcTest.UserData(Foreign, new string('z', 100)))), sync: true);
        var bytes = track.Bytes();
        var run = track.Run(overrideBytes: bytes[..^20]);

        Assert.False(run.Has(AvcRules.SeiMalformed));
        Assert.Contains("(1 cut by the read window, 0 malformed", Covered(run, Sei, "sei-unparsed").Detail);
    }

    [Fact]
    public void Case11_SixtyFiveMessagesInOneNalUnit_AreALimitOfTheTool()
    {
        var many = AvcTest.Sei([.. Enumerable.Range(0, 65).Select(_ => (3, new byte[] { 0x11 }))]);
        var run = WithSei(i => i == 0 ? many : null).Run();

        Assert.False(run.Has(AvcRules.SeiMalformed));
        Assert.Equal("1 sample(s) carry SEI data that was not read completely (0 cut by the read window, 0 malformed, 1 with more than 64 messages); "
            + "colour, HDR and encoder messages in them may be missing.", Covered(run, Sei, "sei-unparsed").Detail);
    }

    // Not declared (R3)

    [Fact]
    public void Case12_AnSpsWithoutVui_DeclaresNothingAboutColour()
    {
        var track = Avc1(Plain);
        for (var i = 0; i < 3; i++) track.Add(Sample(Idr(i)), sync: true);
        var run = track.Run();

        var colour = Assert.Single(Color(run).Colour);
        Assert.Equal(new VuiColour(false, false, null, null, false, null, null, null), colour.Vui);
        Assert.False(colour.Vui.Cut);
        Assert.Equal("absent", Fact(run, "vui", "vui").Value);
        Assert.False(HasFact(run, "vui", "colour description"));
    }

    [Fact]
    public void Case13_ASignalTypeWithoutColourDescription_DeclaresTheRangeOnly()
    {
        var track = Avc1(new AvcSpsSpec { Vui = new AvcVuiSpec { VideoSignal = true, FullRange = true } });
        for (var i = 0; i < 3; i++) track.Add(Sample(Idr(i)), sync: true);
        var run = track.Run();

        // Before: primaries, transfer and matrix were stored as the number 2, which the stream does not declare.
        var vui = Assert.Single(Color(run).Colour).Vui;
        Assert.Equal(new VuiColour(true, true, 5, true, false, null, null, null), vui);
        var fact = Fact(run, "vui", "colour description");
        Assert.Equal("not declared", fact.Value);
        Assert.StartsWith("video_signal_type_present_flag is 1 but colour_description_present_flag is 0; ", fact.Meaning);
        Assert.Equal("full", Fact(run, "vui", "colour range").Value);
    }

    [Fact]
    public void Case14_AVuiWithoutSignalType_DeclaresNeitherColourNorRange()
    {
        var track = Avc1(new AvcSpsSpec { Vui = new AvcVuiSpec { Timing = true } });
        for (var i = 0; i < 3; i++) track.Add(Sample(Idr(i)), sync: true);
        var run = track.Run();

        // Before: the range read as "limited" and the format as 5, the initial values of the parser.
        var vui = Assert.Single(Color(run).Colour).Vui;
        Assert.Equal(new VuiColour(true, false, null, null, false, null, null, null), vui);
        var fact = Fact(run, "vui", "colour description");
        Assert.Equal("not declared", fact.Value);
        Assert.Equal(DecoderRule, fact.Meaning);
        Assert.False(HasFact(run, "vui", "colour range"));
    }

    [Fact]
    public void Case14_SeveralRuns_SayNotDeclaredForEachPartTheStreamLeavesOut()
    {
        var rangeOnly = new AvcSpsSpec { Vui = new AvcVuiSpec { VideoSignal = true } };
        var noSignal = new AvcSpsSpec { Vui = new AvcVuiSpec { Timing = true } };
        var track = Avc3();
        AvcSpsSpec[] order = [SpsA, rangeOnly, noSignal, Plain];
        for (var i = 0; i < 4; i++) track.Add(Sample(order[i].Nal(), Pps.Nal(), Idr(i)), sync: true);
        var run = track.Run();

        Assert.EndsWith("; limited range", Fact(run, "vui", "colour, sample 1").Value);
        Assert.Equal("not declared; not declared; not declared; limited range", Fact(run, "vui", "colour, sample 2").Value);
        Assert.Equal("not declared", Fact(run, "vui", "colour, sample 3").Value);
        Assert.Equal(DecoderRule, Fact(run, "vui", "colour, sample 3").Meaning);
        Assert.Equal("not declared", Fact(run, "vui", "colour, sample 4").Value);
        Assert.Contains("has no VUI", Fact(run, "vui", "colour, sample 4").Meaning);
    }

    // Parameter sets that are not known (R1, R5)

    [Fact]
    public void Case15_ASliceWhoseSpsWasNeverSent_IsInNoColourRun()
    {
        // PPS 1 names SPS 5, which nobody sent.
        var orphan = new AvcPpsSpec { Id = 1, SpsId = 5 };
        var track = Avc3();
        track.Add(Sample(SpsA.Nal(), Pps.Nal(), Idr(0)), sync: true);
        track.Add(Sample(Idr(1)), sync: true);
        track.Add(Sample(orphan.Nal(), Idr(2, orphan)), sync: true);
        track.Add(Sample(Idr(3)), sync: true);
        var run = track.Run();

        Assert.Equal(1, Color(run).UnresolvedSamples);
        var colour = Assert.Single(Color(run).Colour);
        Assert.Equal(new SampleSpan(0, 3, 3), colour.Span);
        Assert.Equal("3 scanned sample(s) between sample 1 and sample 4", colour.Span.Text);
        Assert.Equal("1 scanned sample(s) use parameter sets that are neither in the sample entry nor in the samples read before them; their slices were not decoded.",
            Covered(run, ParameterSets, "parameter-sets-unresolved").Detail);
    }

    [Fact]
    public void Case31_ASliceWhosePpsNobodySent_IsCountedAndCovered()
    {
        var missing = new AvcPpsSpec { Id = 3 };
        var track = Avc3();
        track.Add(Sample(SpsA.Nal(), Pps.Nal(), Idr(0)), sync: true);
        track.Add(Sample(Idr(1)), sync: true);
        track.Add(Sample(Idr(2, missing)), sync: true);
        track.Add(Sample(Idr(3)), sync: true);
        var run = track.Run();

        // Before: the sample counted as examined and the scan was Complete, with nothing said about the slice that was not decoded.
        Assert.Equal(1, Color(run).UnresolvedSamples);
        var coverage = Covered(run, ParameterSets, "parameter-sets-unresolved");
        Assert.Equal(CoverageState.Partial, coverage.State);
        Assert.StartsWith("1 scanned sample(s) use parameter sets", coverage.Detail);
        // The scan entry itself does not change: every sample was read.
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        Assert.Equal(4, run.Analysis.SamplesAnalyzed);
        Assert.True(Color(run).ScanComplete);
    }

    [Fact]
    public void Case32_ASampleWithoutASlice_JoinsNoRunAndSplitsNone()
    {
        var track = Avc1();
        track.Add(Sample(Idr(0)), sync: true);
        track.Add(Sample(AvcTest.Sei(AvcTest.RecoveryPoint())), sync: false);
        track.Add(Sample(Idr(2)), sync: true);
        var run = track.Run();

        var colour = Assert.Single(Color(run).Colour);
        Assert.Equal(new SampleSpan(0, 2, 2), colour.Span);
        Assert.Equal(0, Color(run).UnresolvedSamples);
        Assert.False(HasCoverage(run, ParameterSets));
    }

    // Sampled scans (R1, R7)

    /// <summary>1,500 small samples of one avc1 entry and a byte budget that covers the first and the last 512 of them.</summary>
    private static (AvcTestTrack Track, long ByteBudget) Long()
    {
        var track = Avc1();
        for (var i = 0; i < 1500; i++) track.Add(i == 0 ? Sample(AvcTest.Sei(AvcTest.X264Banner()), Idr(i)) : Sample(Idr(i)), sync: true);
        long tail = 0;
        var index = track.Build().Index;
        for (var i = 0; i < 1500; i++) tail += index.Size(i);
        return (track, tail * 3 / 4);
    }

    [Fact]
    public void Case16_ASampledScan_SaysHowManySamplesOfTheRunWereScanned()
    {
        var (track, byteBudget) = Long();
        var run = track.Run(BitstreamMode.Light, byteBudget: byteBudget);

        Assert.Equal(1024, run.Analysis.SamplesAnalyzed);
        Assert.Equal("sampled", run.Coverage.Reason);
        Assert.False(Color(run).ScanComplete);
        // The first and the last window hold the same declaration: one run, and nothing is claimed about the samples in between.
        var colour = Assert.Single(Color(run).Colour);
        Assert.Equal(new SampleSpan(0, 1499, 1024), colour.Span);
        Assert.Equal("1024 scanned sample(s) between sample 1 and sample 1500", colour.Span.Text);
        Assert.Empty(Facts(run, "history"));

        Assert.All(Facts(run, "vui"), f => Assert.EndsWith(ScannedMark, f.Meaning));
        Assert.All(Facts(run, "producer"), f => Assert.EndsWith(ScannedMark, f.Meaning));
        Assert.All(Facts(run, "x264"), f => Assert.EndsWith(ScannedMark, f.Meaning));
        Assert.NotEmpty(Facts(run, "x264"));
        AssertOnlyTheScanIsCovered(run);
    }

    [Fact]
    public void Case16_AMiddleWindowWithAnotherDeclaration_SplitsTheRunAroundIt()
    {
        // 2,048 samples; the scan visits the start, then the end, then the middle. The middle uses the second sample entry.
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsB.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 2048; i++) track.Add(Sample(Idr(i)), sync: true, entry: i is >= 512 and < 1536 ? 2 : 1);
        long total = 0;
        var index = track.Build().Index;
        for (var i = 0; i < 2048; i++) total += index.Size(i);
        // Room for three of the four windows of 512 samples.
        var run = track.Run(BitstreamMode.Light, byteBudget: total * 7 / 8);

        Assert.Equal(1536, run.Analysis.SamplesAnalyzed);
        var colour = Color(run).Colour;
        Assert.Equal([(1, 0, 511, 512), (2, 512, 1023, 512), (1, 1536, 2047, 512)], colour.Select(c => (c.Entry, c.Span.First, c.Span.Last, c.Span.Scanned)));
        Assert.Equal(["samples 1-512", "samples 513-1024", "samples 1537-2048"], Facts(run, "history").Select(f => f.Value));
        Assert.All(Facts(run, "history"), f => Assert.EndsWith(ScannedMark, f.Meaning));
    }

    [Fact]
    public void Case16_AnEntryChangeTheScanDidNotWalk_StillEndsTheRun()
    {
        // The same track with room for the first and the last window only: the samples of the second entry are never scanned.
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsB.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 2048; i++) track.Add(Sample(Idr(i)), sync: true, entry: i is >= 512 and < 1536 ? 2 : 1);
        long total = 0;
        var index = track.Build().Index;
        for (var i = 0; i < 2048; i++) total += index.Size(i);
        var run = track.Run(BitstreamMode.Light, byteBudget: total * 5 / 8);

        Assert.Equal(1024, run.Analysis.SamplesAnalyzed);
        // Before: one run of entry 1 from sample 1 to sample 2048, across the samples the sample table gives to entry 2.
        Assert.Equal([(1, 0, 511, 512), (1, 1536, 2047, 512)], Color(run).Colour.Select(c => (c.Entry, c.Span.First, c.Span.Last, c.Span.Scanned)));
        Assert.Equal(["samples 1-512", "samples 1537-2048"], Facts(run, "history").Select(f => f.Value));
    }

    [Fact]
    public void Case20_SamplesOfAnEntryThatIsNotH264_EndTheRunsAroundThem()
    {
        var track = new AvcTestTrack().WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()])).WithEntry(null, "mp4v");
        for (var i = 0; i < 6; i++) track.Add(i is 2 or 3 ? [1, 2, 3, 4, 5, 6, 7, 8] : Sample(Idr(i)), sync: true, entry: i is 2 or 3 ? 2 : 1);
        var run = track.Run();

        // Before: one run "4 scanned sample(s) between sample 1 and sample 6", over samples that belong to another sample entry.
        Assert.Equal([(1, 0, 1, 2), (1, 4, 5, 2)], Color(run).Colour.Select(c => (c.Entry, c.Span.First, c.Span.Last, c.Span.Scanned)));
        Assert.Equal(["samples 1-2", "samples 5-6"], Facts(run, "history").Select(f => f.Value));
        Assert.Equal("unsupported-entry", run.Coverage.Reason);
    }

    [Fact]
    public void Case07_AnEntryThatAlternatesWithASkippedOne_ReachesTheLimitInsteadOfGrowingWithoutBound()
    {
        // Every other sample belongs to an entry the analyzer skips. Each stretch of the H.264 entry is a run of its own.
        var track = new AvcTestTrack().WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()])).WithEntry(null, "mp4v");
        for (var i = 0; i < 400; i++) track.Add(i % 2 == 1 ? [1, 2, 3, 4, 5, 6, 7, 8] : Sample(Idr(i)), sync: true, entry: i % 2 == 1 ? 2 : 1);
        var run = track.Run();

        // Before: one run, kept as one piece per sample, with nothing to stop the list from growing with the track.
        Assert.Equal(200, run.Analysis.SamplesAnalyzed);
        Assert.Equal(AvcHistory.MaxRuns, Color(run).Colour.Count);
        Assert.True(Color(run).RunsTruncated);
        Assert.Equal(new SampleSpan(126, 126, 1), Color(run).Colour[^1].Span);
        Assert.Equal("More than 64 changes of colour, parameter sets were found in the samples scanned; changes after sample 129 are not listed.",
            Covered(run, History, "history-limit").Detail);
    }

    [Fact]
    public void Case37_OnlyTheSamplePageOfASampleThatWasNotExamined_SaysSo()
    {
        var (track, byteBudget) = Long();

        var full = track.Run();
        Assert.DoesNotContain(NotExamined, SampleNotes(full, track, 700));

        // Before: the page of a sample outside the scanned windows showed its fields as if the parameter sets in force were known.
        var light = track.Run(BitstreamMode.Light, byteBudget: byteBudget);
        Assert.False(light.Analysis.HeadAt(700).Examined);
        Assert.Equal(NotExamined, SampleNotes(light, track, 700)[0]);
        Assert.DoesNotContain(NotExamined, SampleNotes(light, track, 0));
        Assert.DoesNotContain(NotExamined, SampleNotes(light, track, 1499));
    }

    // No stand-in generation (R10) and what the pages say (R11)

    /// <summary>Case 17: ten samples of an avc3 entry, each with an SPS that differs from all before it.</summary>
    private static AvcTestTrack NewSetsEverySample()
    {
        var track = Avc3();
        for (var i = 0; i < 10; i++) track.Add(Sample(new AvcSpsSpec { Level = 30 + i }.Nal(), Pps.Nal(), Idr(i)), sync: true);
        return track;
    }

    [Fact]
    public void Case17_AFullGenerationTable_StopsTheScanAndNothingStandsInForTheMissingGeneration()
    {
        // Room for four generations: the root of the entry and those of samples 0, 1 and 2. Sample 3 needs a fifth.
        const int Stop = 3;
        var track = NewSetsEverySample();
        var run = track.Run(settings: new AvcScanSettings { MaxEpochs = 4 });

        // Before: the samples after the limit were recorded with the last generation that could be created, and shown with its sets.
        Assert.Equal(Stop, run.Analysis.SamplesAnalyzed);
        Assert.Equal(CoverageState.Partial, run.Coverage.State);
        Assert.Equal("parameter-set-limit", run.Coverage.Reason);
        Assert.Contains("; the scan stopped at sample 4 because more than 4 parameter-set configurations were found in this track", run.Coverage.Detail);

        for (var sample = Stop; sample < 10; sample++)
        {
            Assert.False(run.Analysis.HeadAt(sample).Examined);
            Assert.Equal("?", run.Analysis.KindLabel(sample));
            Assert.Equal("", run.Analysis.Summary(sample));
        }

        // Every recorded sample has a generation of its own; none is shared by samples that brought different sets.
        Assert.Equal([1, 2, 3], Enumerable.Range(0, Stop).Select(s => (int)run.Analysis.HeadAt(s).Epoch));
        Assert.Equal(4, run.Analysis.EpochCount);

        // No run and no fact reaches the stop.
        Assert.Equal(["sample 1", "sample 2", "sample 3"], Facts(run, "history").Select(f => f.Value));
        Assert.Equal(new SampleSpan(0, Stop - 1, Stop), Assert.Single(Color(run).Colour).Span);
        Assert.False(Color(run).ScanComplete);
        Assert.False(HasCoverage(run, ParameterSets));
        Assert.False(HasCoverage(run, History));
        // Nothing is reported for the sample that was not recorded.
        Assert.DoesNotContain(run.Findings.Items, f => f.Subject.Kind == EntityKind.Sample && f.Subject.B > Stop);
    }

    [Fact]
    public void Case17_WithTheProductionLimit_TheSameSamplesAreAllScanned()
    {
        var run = NewSetsEverySample().Run();

        Assert.Equal(10, run.Analysis.SamplesAnalyzed);
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        Assert.Equal(11, run.Analysis.EpochCount);
    }

    [Fact]
    public void Case17b_TheSamplePageAfterTheStop_OpensWithTheNotExaminedNote()
    {
        var track = NewSetsEverySample();
        var run = track.Run(settings: new AvcScanSettings { MaxEpochs = 4 });

        Assert.Equal(NotExamined, SampleNotes(run, track, 4)[0]);
        Assert.DoesNotContain(NotExamined, SampleNotes(run, track, 2));
    }

    [Fact]
    public void Case17_TheGenerationTable_NeverHandsOutAnExistingNumberForOneItCouldNotCreate()
    {
        var table = new AvcEpochTable(AnalysisBudget.Unlimited(), maxEpochs: 2);
        var root = table.AddRoot(1, null);
        var first = table.Derive(root, [new AvcStoredSet([0x67, 1], 0)], null);
        Assert.Equal((0, 1), (root, first));

        // Before: Derive returned the parent and AddRoot the last generation of whatever entry came before.
        Assert.Equal(AvcEpochTable.Full, table.Derive(first, [new AvcStoredSet([0x67, 2], 0)], null));
        Assert.Equal(AvcEpochTable.Full, table.AddRoot(2, null));
        // An equal earlier derivation is still found: nothing new is needed for it.
        Assert.Equal(first, table.Derive(root, [new AvcStoredSet([0x67, 1], 0)], null));
        Assert.Equal(2, table.Count);

        var refusing = new AvcEpochTable(StateBudget(300));
        Assert.Equal(0, refusing.AddRoot(1, null));
        Assert.Equal(AvcEpochTable.Refused, refusing.Derive(0, [new AvcStoredSet([0x67, 1], 0)], null));
        Assert.Equal(AvcEpochTable.Refused, refusing.AddRoot(2, null));
        Assert.Equal(1, refusing.Count);
    }

    [Fact]
    public void Case17_AGenerationCreatedForASampleThatCouldNotBeRecorded_IsWithdrawn()
    {
        // The budget holds what the scan has after sample 2 and exactly the generation sample 3 needs. The generation is created;
        // the parameter-set run it starts does not fit, so the sample is not recorded.
        const int Stop = 3;
        var track = NewSetsEverySample();
        var sps = new AvcSpsSpec { Level = 30 + Stop }.Nal();
        var generation = 256 + sps.Length * 2L + 64;
        var run = track.Run(budget: StateBudget(track.StateAfter(Stop - 1) + generation));

        Assert.Equal((CoverageState.Partial, "state-budget"), (run.Coverage.State, run.Coverage.Reason));
        Assert.Equal(Stop, run.Analysis.SamplesAnalyzed);
        // Before: the generation stayed in the table and its SPS in the catalog, "first seen in sample 1", for a sample that was not examined.
        Assert.Equal(Stop + 1, run.Analysis.EpochCount);
        Assert.Equal("3", Fact(run, "stream", "different SPS").Value);
        Assert.Equal(["sample 1", "sample 2", "sample 3"], Facts(run, "history").Select(f => f.Value));
    }

    [Fact]
    public void Case17_TheGenerationTable_WithdrawsOnlyTheLastUnusedDerivedGeneration()
    {
        var budget = AnalysisBudget.Unlimited();
        var table = new AvcEpochTable(budget);
        var root = table.AddRoot(1, null);
        var used = table.Derive(root, [new AvcStoredSet([0x67, 1], 0)], null);
        table[used].FirstSample = 0;
        var before = budget.StateBytes;
        var unused = table.Derive(used, [new AvcStoredSet([0x67, 2], 0)], null);
        Assert.True(budget.StateBytes > before);

        Assert.False(table.Withdraw(root));
        Assert.False(table.Withdraw(used));
        Assert.True(table.Withdraw(unused));
        Assert.Equal(2, table.Count);
        Assert.Equal(before, budget.StateBytes);
        // The same sets make a new generation again; the withdrawn one is not found as an earlier derivation.
        Assert.Equal(2, table.Derive(used, [new AvcStoredSet([0x67, 2], 0)], null));
        Assert.False(table.Withdraw(used));
    }

    [Fact]
    public void Case17c_ARootGenerationTheBudgetRefuses_StopsTheScanBeforeTheEntryIsTouched()
    {
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsB.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 4; i++) track.Add(Sample(Idr(i)), sync: true, entry: i < 2 ? 1 : 2);

        // Exactly what the scan holds when the last sample of entry 1 is recorded: the root generation of entry 2 does not fit.
        var run = track.Run(budget: StateBudget(track.StateAfter(1)));

        // Before: the samples of entry 2 were recorded with the generation of entry 1 and shown with its parameter sets.
        Assert.Equal("state-budget", run.Coverage.Reason);
        Assert.Equal(2, run.Analysis.SamplesAnalyzed);
        Assert.Equal(1, run.Analysis.EpochCount);
        Assert.False(run.Analysis.HeadAt(2).Examined);
        Assert.False(run.Analysis.HeadAt(3).Examined);
        Assert.Equal(new SampleSpan(0, 1, 2), Assert.Single(Color(run).Colour).Span);
        Assert.False(Color(run).ScanComplete);
    }

    [Fact]
    public void Case38_AReplayCutAtItsLimit_SaysThatTheSetsShownMayNotBeTheOnesInForce()
    {
        // Each sample replaces the SPS: the chain to the last sample is the root and four changes; two are replayed.
        var track = Avc3();
        for (var i = 0; i < 4; i++) track.Add(Sample(new AvcSpsSpec { Level = 30 + i }.Nal(), Pps.Nal(), Idr(i)), sync: true);
        var cut = track.Run(settings: new AvcScanSettings { MaxChain = 2 });

        Assert.Contains("only the 2 most recent parameter set changes are replayed to read this sample; a parameter set that last changed before those is shown "
            + "as the sample entry has it, or is missing, and may not be the one in force", SampleNotes(cut, track, 3));
        var epoch = EpochNotes(cut, 4);
        Assert.Contains("parameter sets that arrived inside the samples in the 2 most recent changes (older changes are not replayed, so this list may be incomplete)", epoch);
        // Before: the list was called "in force in this generation" although older changes were left out.
        Assert.DoesNotContain(epoch, note => note.Contains("in force in this generation", StringComparison.Ordinal));

        // The pair: with the production limit nothing is cut and the wording is the one of a complete replay.
        var whole = track.Run();
        Assert.DoesNotContain(SampleNotes(whole, track, 3), note => note.Contains("may not be the one in force", StringComparison.Ordinal));
        Assert.Contains("parameter sets that arrived inside the samples and are in force in this generation (the latest of each id)", EpochNotes(whole, 4));
    }

    // Encoder text and user data (R1, R7)

    private static (int, byte[]) Banner(int core, int length = 0)
    {
        var text = $"x264 - core {core} r3223 0480cb0 - H.264/MPEG-4 AVC codec - options: cabac=1 ref=3 keyint=250";
        if (length > text.Length) text += " " + new string('q', length - text.Length - 1);
        return AvcTest.UserData(AvcTest.X264Uuid, text);
    }

    [Fact]
    public void Case18_ASecondEncoderText_GetsAFactOfItsOwn()
    {
        var run = WithSei(i => i == 0 ? AvcTest.Sei(Banner(165)) : i == 3 ? AvcTest.Sei(Banner(164)) : null).Run();

        // Before: the first text was the text of the track and the second was dropped.
        Assert.Equal("x264 core 165", Fact(run, "producer", "producer").Value);
        var further = Fact(run, "producer", "producer, sample 4");
        Assert.Equal("x264 core 164", further.Value);
        Assert.DoesNotContain("from the first of", further.Meaning);
    }

    [Fact]
    public void Case42_FactsOfTheFirstOfSeveralEncoderTexts_SayThatTheyDescribeTheFirst()
    {
        const string First = "; from the first of 2 encoder texts, sample 1";
        var two = WithSei(i => i == 0 ? AvcTest.Sei(Banner(165)) : i == 3 ? AvcTest.Sei(Banner(164)) : null).Run();

        // Before: every setting read as valid for the whole track.
        Assert.EndsWith(First, Fact(two, "producer", "producer").Meaning);
        Assert.EndsWith(First, Fact(two, "producer", "revision").Meaning);
        Assert.EndsWith(First, Fact(two, "producer", "options").Meaning);
        Assert.NotEmpty(Facts(two, "x264"));
        Assert.All(Facts(two, "x264"), f => Assert.EndsWith(First, f.Meaning));

        var one = WithSei(i => i is 0 or 3 ? AvcTest.Sei(Banner(165)) : null).Run();
        Assert.NotEmpty(Facts(one, "x264"));
        Assert.DoesNotContain(one.Analysis.Facts, f => (f.Meaning ?? "").Contains("from the first of", StringComparison.Ordinal));
        Assert.DoesNotContain(one.Analysis.Facts, f => f.Name.StartsWith("producer, ", StringComparison.Ordinal));
    }

    [Fact]
    public void Case36_AnEncoderTextThatWasCut_SaysSoInEveryFactBuiltFromIt()
    {
        const string Cut = "; the text is longer than 4,096 characters and was cut";
        var run = WithSei(i => i == 0 ? AvcTest.Sei(Banner(165, 5000)) : null).Run();

        // Before: the text was cut without a trace.
        Assert.EndsWith(Cut, Fact(run, "producer", "producer").Meaning);
        Assert.EndsWith(Cut, Fact(run, "producer", "options").Meaning);
        Assert.NotEmpty(Facts(run, "x264"));
        Assert.All(Facts(run, "x264"), f => Assert.EndsWith(Cut, f.Meaning));

        var whole = WithSei(i => i == 0 ? AvcTest.Sei(Banner(165, 4000)) : null).Run();
        Assert.DoesNotContain(whole.Analysis.Facts, f => (f.Meaning ?? "").Contains("was cut", StringComparison.Ordinal));
    }

    [Fact]
    public void Case19_TheNinthForeignIdentifier_IsNotListedAndCoverageSaysSo()
    {
        var ids = Enumerable.Range(1, 9).Select(n => Guid.Parse($"0000000{n}-2222-3333-4444-555555555555")).ToArray();
        var run = WithSei(i => i < 3 ? AvcTest.Sei([.. ids.Skip(i * 3).Take(3).Select(id => AvcTest.UserData(id, "other"))]) : null).Run();

        // Before: only the first identifier was kept.
        Assert.Equal(string.Join(", ", ids.Take(8).Select(id => id.ToString("D"))) + " and more", Fact(run, "container", "user data").Value);
        Assert.Equal("More than 64 changes of user data identifiers (8 identifiers) were found in the samples scanned; changes after sample 3 are not listed.",
            Covered(run, History, "history-limit").Detail);
        // The colour lists are complete.
        Assert.False(Color(run).RunsTruncated);
    }

    [Fact]
    public void Case19_EightForeignIdentifiers_AreAllListedAndNothingIsCovered()
    {
        var ids = Enumerable.Range(1, 8).Select(n => Guid.Parse($"0000000{n}-2222-3333-4444-555555555555")).ToArray();
        var run = WithSei(i => i == 0 ? AvcTest.Sei([.. ids.Select(id => AvcTest.UserData(id, "other"))]) : i == 2 ? AvcTest.Sei(AvcTest.UserData(ids[0], "other")) : null).Run();

        Assert.Equal(string.Join(", ", ids.Select(id => id.ToString("D"))), Fact(run, "container", "user data").Value);
        Assert.False(HasCoverage(run, History));
    }

    [Fact]
    public void Case20_TwoSampleEntriesWithDifferentVui_GiveOneColourRunEach()
    {
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsB.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 6; i++) track.Add(Sample(Idr(i)), sync: true, entry: i < 3 ? 1 : 2);
        var run = track.Run();

        var colour = Color(run).Colour;
        Assert.Equal([(1, 1), (2, 16)], colour.Select(c => (c.Entry, c.Vui.Transfer ?? -1)));
        Assert.Equal([new SampleSpan(0, 2, 3), new SampleSpan(3, 5, 3)], colour.Select(c => c.Span));
    }

    [Fact]
    public void Case20_TheSameDeclarationInTwoSampleEntries_IsStillTwoRuns()
    {
        var track = new AvcTestTrack()
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]))
            .WithEntry(AvcTest.AvcC([SpsA.Nal()], [Pps.Nal()]));
        for (var i = 0; i < 4; i++) track.Add(Sample(Idr(i)), sync: true, entry: i < 2 ? 1 : 2);

        Assert.Equal([1, 2], Color(track.Run()).Colour.Select(c => c.Entry));
    }

    // Healthy fixtures (cases 21, 22)

    public static TheoryData<string, BitstreamMode> HealthyFixtures()
    {
        var data = new TheoryData<string, BitstreamMode>();
        foreach (var name in AvcFixture.HealthyNames)
        {
            data.Add(name, BitstreamMode.Full);
            data.Add(name, BitstreamMode.Light);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(HealthyFixtures))]
    public void Case22_HealthyFixtures_GetNoNewCoverageAndNoSeiFinding(string name, BitstreamMode mode)
    {
        using var fixture = AvcFixture.Load(name);
        var run = fixture.Run(mode);

        AssertOnlyTheScanIsCovered(run);
        Assert.False(run.Has(AvcRules.SeiMalformed));
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
        var color = Color(run);
        Assert.True(color.ScanComplete);
        Assert.False(color.RunsTruncated);
        Assert.Equal((0, 0), (color.UnresolvedSamples, color.SeiUnparsedSamples));
        Assert.Empty(color.HypothesisedEntries);
        Assert.NotEmpty(color.Colour);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Value == "not readable");
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains(ScannedMark, StringComparison.Ordinal));
    }

    // Entries parsed under a hypothesised NAL length size (R9)

    /// <summary>Case 24: an entry without avcC; the samples are framed by four-byte lengths only, and the first brings parameter sets with a VUI.</summary>
    private static AvcTestTrack Hypothesised(Func<int, byte[]?>? sei = null)
    {
        var track = new AvcTestTrack().WithEntry(null);
        for (var i = 0; i < 3; i++)
        {
            var nals = new List<byte[]>();
            if (i == 0) nals.AddRange([SpsA.Nal(), Pps.Nal()]);
            if (sei?.Invoke(i) is { } nal) nals.Add(nal);
            nals.Add(Idr(i));
            track.Add(Sample([.. nals]), sync: true);
        }
        return track;
    }

    [Fact]
    public void Case24_AHypothesisedEntry_HandsItsEvidenceOutWithTheEntryNamed()
    {
        var run = Hypothesised().Run();

        Assert.Equal(AvcFraming.Hypothesised(4, 3), ((AvcTrackAnalysis)run.Analysis).FramingOf(1));
        // Before: no evidence at all was returned for such a track.
        var color = Color(run);
        Assert.Equal([1], color.HypothesisedEntries);
        Assert.False(color.ScanComplete);
        // The run is recorded like any other; only the entry number says that it rests on the guess.
        var colour = Assert.Single(color.Colour);
        Assert.Equal((1, 1, new SampleSpan(0, 2, 3)), (colour.Entry, colour.Vui.Transfer ?? -1, colour.Span));

        Assert.NotEmpty(Facts(run, "vui"));
        Assert.All(Facts(run, "vui"), f => Assert.EndsWith(FactMark, f.Meaning));
        // Every sample was scanned, so the facts do not say "from the samples scanned".
        Assert.DoesNotContain(run.Analysis.Facts, f => (f.Meaning ?? "").Contains(ScannedMark, StringComparison.Ordinal));
    }

    [Fact]
    public void Case25_AMalformedSeiInAHypothesisedEntry_IsMarkedLikeEveryFindingOfItsSamples()
    {
        var run = Hypothesised(i => i == 1 ? OverlongSei() : null).Run();

        var finding = Assert.Single(run.Findings.Items, f => f.RuleId == AvcRules.SeiMalformed.Id);
        Assert.EndsWith(" (parsed with a NAL length size of 4 bytes that the file does not declare)", finding.Message);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(1, Color(run).SeiUnparsedSamples);
    }

    // Through the pipeline (R8, cases 26 and 33)

    private static MediaSnapshot Open(Mp4AvcEntry entry, params byte[][] samples)
    {
        var track = new Mp4TrackSpec { Handler = "vide", Timescale = 25 };
        track.Entries.Add(entry);
        foreach (var sample in samples) track.Samples.Add(new Mp4SampleSpec { Data = sample, Duration = 1, IsSync = true });
        var spec = new Mp4Spec();
        spec.Tracks.Add(track);
        return Snapshots.Open(Mp4Builder.Build(spec).Bytes, new AnalysisOptions { Bitstream = BitstreamMode.Full }, AnalyzerRegistry.Default);
    }

    private static CoverageEntry ColourCoverage(MediaSnapshot snapshot) => Assert.Single(snapshot.Coverage, c => c.Stage == ColorChecks.Stage && c.Scope == "metadata");

    [Fact]
    public void Case26_ThroughThePipeline_AHypothesisedTrackIsComparedWithTheGuessVisible()
    {
        // The colr box says BT.2020 and PQ, the VUI says BT.709. S10 task 05 compares the two also when the samples were parsed with a
        // NAL length size the file does not declare, and says so in every finding and in the coverage (task 02 made no comparison then).
        var entry = new Mp4AvcEntry { RawAvcC = [0x01, 0x64, 0x00, 0x1F], Colr = Mp4Colr.Hdr10 };
        var snapshot = Open(entry, Sample(SpsA.Nal(), Pps.Nal(), Idr(0)), Sample(Idr(1)), Sample(Idr(2)));

        var coverage = ColourCoverage(snapshot);
        Assert.Equal((CoverageState.Partial, "nal-length-size-hypothesised"), (coverage.State, coverage.Reason));
        var conflicts = snapshot.Listed.Where(f => f.RuleId == ColorRules.MetadataConflict.Id).ToList();
        Assert.Equal(3, conflicts.Count);
        Assert.All(conflicts, f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.All(conflicts, f => Assert.EndsWith(" (the bitstream side was found by parsing with a NAL length size the file does not declare)", f.Message));
        // PQ is declared and no mastering display was seen, but under a guess the evidence is never complete.
        Assert.DoesNotContain(snapshot.Listed, f => f.RuleId == ColorRules.HdrIncomplete.Id);
    }

    [Fact]
    public void Case26_TheSameSamplesUnderADeclaredEntry_AreComparedAndConflict()
    {
        // The pair to cases 26 and 33: the comparison is made, and finds the conflict, when the entry declares its framing.
        var entry = new Mp4AvcEntry { Sps = SpsA.Nal(), Pps = Pps.Nal(), Colr = Mp4Colr.Hdr10 };
        var snapshot = Open(entry, Sample(Idr(0)), Sample(Idr(1)), Sample(Idr(2)));

        Assert.Equal(CoverageState.Complete, ColourCoverage(snapshot).State);
        Assert.Contains(snapshot.Listed, f => f.RuleId == ColorRules.MetadataConflict.Id && f.FieldPath == "colr.transfer_characteristics");
    }

    // A VUI that ends early (R3)

    /// <summary>Case 33: the bits of the SPS end after colour_primaries.</summary>
    private static byte[] CutInColourDescription() => AvcTest.CutSps(Plain, w =>
        w.Flag(false).Flag(false).Flag(true).U(3, 5).Flag(false).Flag(true).U(8, 9));

    /// <summary>Case 34: the colour description is complete; the bits end inside the bitstream restriction, before max_num_reorder_frames.</summary>
    private static byte[] CutInRestriction() => AvcTest.CutSps(Plain, w =>
        w.Flag(false).Flag(false).Flag(true).U(3, 5).Flag(false).Flag(true).U(8, 1).U(8, 1).U(8, 1)
            .Flag(false).Flag(false).Flag(false).Flag(false).Flag(false).Flag(true).Flag(true).Ue(2).Ue(1));

    /// <summary>Case 39: timing says 25 frames per second; the bits end inside the NAL HRD parameters.</summary>
    private static byte[] CutInHrd() => AvcTest.CutSps(Plain, w =>
        w.Flag(false).Flag(false).Flag(false).Flag(false).Flag(true).U(32, 1).U(32, 50).Flag(true).Flag(true).Ue(0).U(4, 4).U(4, 2).Ue(1000));

    private static AvcTestTrack WithSps(byte[] spsNal, int samples = 3)
    {
        var track = new AvcTestTrack().WithEntry(AvcTest.AvcC([spsNal], [Pps.Nal()]));
        for (var i = 0; i < samples; i++) track.Add(Sample(Idr(i)), sync: true);
        return track;
    }

    [Fact]
    public void Case33_AVuiCutInsideItsColourDescription_DeclaresNothingThatCouldBeRead()
    {
        var run = WithSps(CutInColourDescription()).Run();

        // Before: the primaries that were read (9) and zeros for the fields that were not were used as the declaration of the stream.
        var vui = Assert.Single(Color(run).Colour).Vui;
        Assert.Equal(new VuiColour(true, false, null, null, false, null, null, null) { Cut = true }, vui);

        Assert.Equal("not readable", Fact(run, "vui", "colour description").Value);
        Assert.Equal(NotReadableMeaning, Fact(run, "vui", "colour description").Meaning);
        Assert.Equal("not readable", Fact(run, "vui", "colour range").Value);
        Assert.Equal("The VUI of 1 SPS ends before its last field. The fields after the cut were not read, and the checks that use them were not made.",
            Covered(run, ParameterSets, "vui-cut").Detail);
        // Every sample was read: the scan entry stays as it is.
        Assert.Equal(CoverageState.Complete, run.Coverage.State);
    }

    [Fact]
    public void Case33_AnSpsNoSampleUses_IsCoveredTooWhenItsChecksWereSkipped()
    {
        // The entry holds two SPS. The samples use the complete one; the other ends inside its timing, so the frame-rate check skipped it.
        var unused = AvcTest.CutSps(new AvcSpsSpec { Id = 1 }, w => w.Flag(false).Flag(false).Flag(false).Flag(false).Flag(true).U(32, 1).U(32, 200));
        var track = new AvcTestTrack().WithEntry(AvcTest.AvcC([SpsA.Nal(), unused], [Pps.Nal()]));
        for (var i = 0; i < 3; i++) track.Add(Sample(Idr(i)), sync: true);
        var run = track.Run();

        Assert.StartsWith("The VUI of 1 SPS ends before its last field.", Covered(run, ParameterSets, "vui-cut").Detail);
        // What the samples use was read whole.
        Assert.False(Assert.Single(Color(run).Colour).Vui.Cut);
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Value == "not readable");
    }

    [Fact]
    public void Case33_ThroughThePipeline_ACutVuiIsNotComparedWithTheContainer()
    {
        var entry = new Mp4AvcEntry { Sps = CutInColourDescription(), Pps = Pps.Nal(), Colr = Mp4Colr.Bt709 };
        var snapshot = Open(entry, Sample(Idr(0)), Sample(Idr(1)), Sample(Idr(2)));

        // Before: "colr declares 1, AVC VUI declares 9" for the primaries, and 0 for the transfer and the matrix that were never read.
        Assert.NotEqual(CoverageState.Complete, ColourCoverage(snapshot).State);
        Assert.DoesNotContain(snapshot.Listed, f => f.RuleId == ColorRules.MetadataConflict.Id);
    }

    // A truncated SPS still ends with its stop bit and alignment zeros. Read as fields they would say "present" or 0.

    [Theory]
    [InlineData(0, (int)AvcVuiPart.None)]
    [InlineData(1, (int)AvcVuiPart.AspectRatio)]
    [InlineData(2, (int)AvcVuiPart.Overscan)]
    [InlineData(3, (int)AvcVuiPart.SignalType)]
    [InlineData(4, (int)AvcVuiPart.ChromaLocation)]
    [InlineData(5, (int)AvcVuiPart.Timing)]
    [InlineData(6, (int)AvcVuiPart.Timing)]
    [InlineData(7, (int)AvcVuiPart.Hrd)]
    [InlineData(8, (int)AvcVuiPart.PicStruct)]
    public void Case41_AVuiThatEndsWithTheStopBit_IsReadUpToThePartBeforeIt(int flags, int readThrough)
    {
        // The presence flags of a VUI that declares nothing, in the order of the syntax (the HRD part has two), then the trailing bits.
        var sps = AvcParameterSetParser.ParseSps(AvcTest.CutSps(Plain, w =>
        {
            for (var i = 0; i < flags; i++) w.Flag(false);
        }), 0);

        // Before: the stop bit read as the next flag and the zeros behind it as the fields after it, so a VUI cut before
        // pic_struct_present_flag came out as complete, with the flag set.
        Assert.True(sps.IsUsable);
        Assert.True(sps.VuiTruncated);
        var vui = sps.Vui!;
        Assert.Equal((AvcVuiPart)readThrough, vui.ReadThrough);
        Assert.False(vui.AspectRatioInfoPresent || vui.OverscanInfoPresent || vui.VideoSignalTypePresent || vui.ChromaLocInfoPresent);
        Assert.False(vui.TimingInfoPresent || vui.HrdPresent || vui.PicStructPresent || vui.BitstreamRestriction);
    }

    [Fact]
    public void Case41_TheCompleteVuiThatDeclaresNothing_IsReadToItsEnd()
    {
        var sps = AvcParameterSetParser.ParseSps(AvcTest.CutSps(Plain, w =>
        {
            for (var i = 0; i < 9; i++) w.Flag(false);
        }), 0);

        Assert.False(sps.VuiTruncated);
        Assert.Equal(AvcVuiPart.Restriction, sps.Vui!.ReadThrough);
    }

    [Fact]
    public void Case33_AVuiCutRightAfterASetPresenceFlag_DoesNotReadTheStopBitAsItsFields()
    {
        // video_signal_type_present_flag is 1, then the SPS ends: the stop bit and two zeros would read as video_format 4.
        var sps = AvcParameterSetParser.ParseSps(AvcTest.CutSps(Plain, w => w.Flag(false).Flag(false).Flag(true)), 0);

        Assert.True(sps.VuiTruncated);
        Assert.Equal(AvcVuiPart.Overscan, sps.Vui!.ReadThrough);
        Assert.Equal(new VuiColour(true, false, null, null, false, null, null, null) { Cut = true }, AvcColourKey.ColourOf(sps));
    }

    [Fact]
    public void Case41_AnSpsThatRunsOutOfBytes_IsReadNoFurtherThanItsLastOneBit()
    {
        // No trailing bits at all: seven zero flags and then nothing. Zeros at the end of the bytes cannot be told from alignment,
        // so they are not taken for fields: the data ends at the last one bit, here vui_parameters_present_flag itself.
        var sps = AvcParameterSetParser.ParseSps(AvcTest.CutSps(Plain, w =>
        {
            for (var i = 0; i < 7; i++) w.Flag(false);
        }, stopBit: false), 0);

        Assert.True(sps.VuiTruncated);
        Assert.Equal(AvcVuiPart.None, sps.Vui!.ReadThrough);
    }

    [Fact]
    public void Case33_ThroughThePipeline_AStopBitIsNotARangeDeclaration()
    {
        // The VUI ends before video_signal_type_present_flag. Before: the stop bit read as that flag and the zeros behind it as
        // "limited range", which conflicted with a colr box that says full range.
        // The SPS is chosen so that seven alignment zeros follow the stop bit: enough to be read as a whole signal type.
        byte[]? cut = null;
        int[] profiles = [100, 77];
        foreach (var profile in profiles)
        {
            for (var pad = 0; pad < 64 && cut is null; pad++)
            {
                var nal = AvcTest.CutSps(Plain with { Profile = profile, Crop = (pad % 8, pad / 8, 0, 0) }, w => w.Flag(false).Flag(false));
                if (nal[^1] == 0x80) cut = nal;
            }
        }
        Assert.NotNull(cut);
        var entry = new Mp4AvcEntry { Sps = cut, Pps = Pps.Nal(), Colr = new Mp4Colr("nclx", 1, 1, 1, true) };
        var snapshot = Open(entry, Sample(Idr(0)), Sample(Idr(1)), Sample(Idr(2)));

        Assert.NotEqual(CoverageState.Complete, ColourCoverage(snapshot).State);
        Assert.DoesNotContain(snapshot.Listed, f => f.RuleId == ColorRules.MetadataConflict.Id);
    }

    /// <summary>IDR, then three P pictures whose picture order counts are 8, 6 and 2: two earlier pictures are shown after the last one.</summary>
    private static AvcTestTrack Reordered(byte[] spsNal)
    {
        var track = new AvcTestTrack().WithEntry(AvcTest.AvcC([spsNal], [Pps.Nal()]));
        track.Add(Sample(Idr()), sync: true);
        (int FrameNum, int Poc)[] pictures = [(1, 8), (2, 6), (3, 2)];
        foreach (var (frameNum, poc) in pictures)
            track.Add(Sample(new AvcSliceSpec { SliceType = 5, FrameNum = frameNum, PocLsb = poc, RefIdc = 2 }.Nal(Plain, Pps)));
        return track;
    }

    [Fact]
    public void Case34_AVuiCutInsideItsBitstreamRestriction_IsNotComparedWithTheReorderDepth()
    {
        var run = Reordered(CutInRestriction()).Run();

        // Before: max_num_reorder_frames read as 0, the initial value, and the rule fired on a number that was never read.
        Assert.False(run.Has(AvcRules.ReorderExceedsVui));
        Assert.StartsWith("The VUI of 1 SPS ends before its last field.", Covered(run, ParameterSets, "vui-cut").Detail);
        Assert.Equal("not readable", Fact(run, "vui", "bitstream restriction").Value);
        Assert.Equal("2 (what the VUI declares is not readable)", Fact(run, "gop", "reorder depth").Value);
        Assert.EndsWith("; " + NotReadableMeaning, Fact(run, "gop", "reorder depth").Meaning);

        // Colour comes before the cut and is read as declared.
        var vui = Assert.Single(Color(run).Colour).Vui;
        Assert.False(vui.Cut);
        Assert.Equal(new VuiColour(true, true, 5, false, true, 1, 1, 1), vui);
        Assert.Contains("BT.709", Fact(run, "vui", "colour description").Value);
        // The parts between the colour and the cut were read: they are absent, which is not "not readable".
        Assert.Equal("absent", Fact(run, "vui", "hrd parameters").Value);
        Assert.False(HasFact(run, "vui", "pic_struct"));
    }

    [Fact]
    public void Case35_TheCompleteSpsDeclaringNoReordering_RaisesTheRule()
    {
        var complete = new AvcSpsSpec { Vui = new AvcVuiSpec { Restriction = true, MaxNumReorderFrames = 0 } };
        var run = Reordered(complete.Nal()).Run();

        Assert.True(run.Has(AvcRules.ReorderExceedsVui));
        Assert.False(HasCoverage(run, ParameterSets));
        Assert.Equal("2 (the VUI declares 0)", Fact(run, "gop", "reorder depth").Value);
    }

    [Fact]
    public void Case39_AVuiCutInsideItsHrd_ShowsTheTimingAndCallsTheRestNotReadable()
    {
        var run = WithSps(CutInHrd()).Run();

        Assert.Equal("25 fps", Fact(run, "vui", "frame rate").Value);
        // Before: the HRD read as "absent" and the fingerprint as "none", "no" and "no".
        Assert.Equal("not readable", Fact(run, "vui", "hrd parameters").Value);
        Assert.Equal(NotReadableMeaning, Fact(run, "vui", "hrd parameters").Meaning);
        Assert.Equal("not readable", Fact(run, "vui", "pic_struct").Value);
        Assert.Equal("not readable", Fact(run, "vui", "bitstream restriction").Value);
        // What comes before the cut is read: the stream declares no signal type, and that is said as before.
        Assert.Equal("not declared", Fact(run, "vui", "colour description").Value);

        var fingerprint = ((AvcTrackAnalysis)run.Analysis).Fingerprint.Summary;
        Assert.Contains("vui timing yes;", fingerprint);
        Assert.Contains("vui colour no;", fingerprint);
        Assert.Contains("vui hrd not readable;", fingerprint);
        Assert.Contains("vui restriction not readable;", fingerprint);
        Assert.Contains("vui pic_struct not readable;", fingerprint);
        Assert.StartsWith("The VUI of 1 SPS ends before its last field.", Covered(run, ParameterSets, "vui-cut").Detail);
    }

    [Fact]
    public void Case40_TheCompleteSpsWithoutHrd_ReadsAsBefore()
    {
        var complete = new AvcSpsSpec { Vui = new AvcVuiSpec { Timing = true, NumUnitsInTick = 1, TimeScale = 50 } };
        var run = WithSps(complete.Nal()).Run();

        Assert.Equal("25 fps", Fact(run, "vui", "frame rate").Value);
        Assert.Equal("absent", Fact(run, "vui", "hrd parameters").Value);
        Assert.Equal("absent", Fact(run, "vui", "bitstream restriction").Value);
        Assert.False(HasFact(run, "vui", "pic_struct"));
        var fingerprint = ((AvcTrackAnalysis)run.Analysis).Fingerprint.Summary;
        Assert.Contains("vui hrd none;", fingerprint);
        Assert.Contains("vui restriction no;", fingerprint);
        Assert.Contains("vui pic_struct no", fingerprint);
        Assert.False(HasCoverage(run, ParameterSets));
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Value.Contains("not readable", StringComparison.Ordinal));
    }

    [Fact]
    public void Case39_TimingThatWasNotRead_IsNotComparedWithTheSampleDurations()
    {
        // 12 samples of one tick at 25 ticks per second. The complete SPS says 100 frames per second; the cut one ends inside its timing,
        // after time_scale and before fixed_frame_rate_flag. Before: its two numbers were compared as if the timing had been read.
        var mismatch = new AvcSpsSpec { Vui = new AvcVuiSpec { Timing = true, NumUnitsInTick = 1, TimeScale = 200 } };
        Assert.True(WithSps(mismatch.Nal(), 12).Run().Has(AvcRules.VuiFpsMismatch));

        var cut = AvcTest.CutSps(Plain, w => w.Flag(false).Flag(false).Flag(false).Flag(false).Flag(true).U(32, 1).U(32, 200));
        var run = WithSps(cut, 12).Run();
        Assert.False(run.Has(AvcRules.VuiFpsMismatch));
        Assert.Equal("not readable", Fact(run, "vui", "frame rate").Value);
        Assert.True(HasCoverage(run, ParameterSets));
    }

    // The state budget (R2)

    [Fact]
    public void Case27_EveryRunThatStarts_IsReservedAgainstTheStateBudget()
    {
        long StateOf(AvcTestTrack track)
        {
            var budget = AnalysisBudget.Unlimited();
            track.Run(budget: budget);
            return budget.StateBytes;
        }

        // The colour list and the parameter-set list each get a second run; before, only the generation itself was charged (a few hundred bytes).
        var more = StateOf(TwoGenerations()) - StateOf(TwoGenerations(change: false));
        Assert.True(more >= 2 * AvcHistory.RunStateBytes, $"only {more} bytes more were reserved");
    }

    [Fact]
    public void Case27_WhatTheScanHoldsForOneSampleAtATime_IsGivenBackWhenItEnds()
    {
        var budget = AnalysisBudget.Unlimited();
        long during = 0;
        TwoGenerations().Run(budget: budget, settings: new AvcScanSettings { SampleRecorded = _ => during = budget.StateBytes });

        Assert.True(during - budget.StateBytes >= AvcHistory.SeiTransientBytes, $"{during - budget.StateBytes} bytes were released");
        Assert.Equal(524_288, AvcHistory.SeiTransientBytes);
    }

    [Fact]
    public void Case28_ARunTheBudgetRefuses_StopsTheScanAndKeepsWhatWasRecorded()
    {
        var track = WithSei(i => i == 0 ? AvcTest.Sei(MasteringX) : i == 3 ? AvcTest.Sei(MasteringY) : null);

        // Exactly what the scan holds once sample 2 is recorded: the run that sample 3 would start does not fit.
        var run = track.Run(budget: StateBudget(track.StateAfter(2)));

        Assert.Equal((CoverageState.Partial, "state-budget"), (run.Coverage.State, run.Coverage.Reason));
        Assert.Contains("; the memory budget for observations ran out", run.Coverage.Detail);
        Assert.Equal(3, run.Analysis.SamplesAnalyzed);
        Assert.False(run.Analysis.HeadAt(3).Examined);
        // What was recorded is true for its samples and stays.
        Assert.Equal(new SampleSpan(0, 0, 1), Assert.Single(Color(run).Mastering).Span);
        Assert.Equal(new SampleSpan(0, 2, 3), Assert.Single(Color(run).Colour).Span);
        Assert.False(Color(run).ScanComplete);
        // No list reached its limit: this is the budget, and coverage of the scan says so.
        Assert.False(Color(run).RunsTruncated);
        Assert.False(HasCoverage(run, History));

        // One byte more is not enough either; with the cost of the run it is.
        var needed = AvcHistory.PieceStateBytes + AvcHistory.RunStateBytes;
        Assert.Equal(3, track.Run(budget: StateBudget(track.StateAfter(2) + needed - 1)).Analysis.SamplesAnalyzed);
        Assert.Equal(6, track.Run(budget: StateBudget(track.StateAfter(2) + needed)).Analysis.SamplesAnalyzed);
    }

    [Fact]
    public void Case29_AnEncoderText_IsReservedByItsLength()
    {
        long StateOf(AvcTestTrack track)
        {
            var budget = AnalysisBudget.Unlimited();
            track.Run(budget: budget);
            return budget.StateBytes;
        }

        var texts = StateOf(WithSei(i => i == 0 ? AvcTest.Sei(Banner(165, 3000)) : i == 3 ? AvcTest.Sei(Banner(164, 3000)) : null));
        var none = StateOf(WithSei(_ => null));

        // Before: a text cost nothing, however many a file had.
        var more = texts - none;
        Assert.True(more >= 2 * (AvcHistory.RunStateBytes + AvcHistory.TextStateBytesPerCharacter * 3000), $"only {more} bytes more were reserved");
    }

    [Fact]
    public void Case29_TheSameTextAgain_CostsNoSecondCopy()
    {
        long StateOf(AvcTestTrack track)
        {
            var budget = AnalysisBudget.Unlimited();
            track.Run(budget: budget);
            return budget.StateBytes;
        }

        var once = StateOf(WithSei(i => i == 0 ? AvcTest.Sei(Banner(165, 3000)) : null));
        var everySample = StateOf(WithSei(_ => AvcTest.Sei(Banner(165, 3000))));

        Assert.Equal(once, everySample);
    }

    [Fact]
    public void Case30_AStateBudgetOfOneByte_GivesAPartialResultAndNoRun()
    {
        var run = TwoGenerations().Run(budget: StateBudget(1));

        Assert.Equal((CoverageState.Partial, "state-budget"), (run.Coverage.State, run.Coverage.Reason));
        Assert.Equal(0, run.Analysis.SamplesAnalyzed);
        // The evidence is handed out empty and marked incomplete: the scan could not look, which is not "nothing to see".
        var color = Color(run);
        Assert.False(color.ScanComplete);
        Assert.Empty(color.Colour);
        Assert.Empty(color.Mastering);
        Assert.Empty(Facts(run, "history"));
        Assert.DoesNotContain(run.Analysis.Facts, f => f.Name.StartsWith("colour, ", StringComparison.Ordinal));
        AssertOnlyTheScanIsCovered(run);
    }

    [Theory]
    [InlineData((long)AvcHistory.SeiTransientBytes - 1, false)]
    [InlineData((long)AvcHistory.SeiTransientBytes, false)]
    [InlineData(4L << 20, true)]
    public void Case43_WithoutTheStateForTheSeiValuesOfOneSample_TheScanDoesNotStart(long stateBytes, bool scanned)
    {
        var run = TwoGenerations().Run(budget: StateBudget(stateBytes));

        Assert.Equal(scanned ? 6 : 0, run.Analysis.SamplesAnalyzed);
        Assert.Equal(scanned ? CoverageState.Complete : CoverageState.Partial, run.Coverage.State);
        if (!scanned) Assert.Equal("state-budget", run.Coverage.Reason);
    }

    // Span text (R1)

    [Theory]
    [InlineData(0, 47, 48, "samples 1-48")]
    [InlineData(4, 4, 1, "sample 5")]
    [InlineData(0, 8999, 48, "48 scanned sample(s) between sample 1 and sample 9000")]
    [InlineData(2, 3, 1, "1 scanned sample(s) between sample 3 and sample 4")]
    public void SpanText_SaysHowManySamplesWereScannedWhenNotAllWere(int first, int last, int scanned, string expected) =>
        Assert.Equal(expected, new SampleSpan(first, last, scanned).Text);

    // The run list itself: samples arrive window by window, not in decode order.

    private static AvcRunList<int> List() => new("test", static (a, b) => a == b);

    private static void Add(AvcRunList<int> list, int sample, int segment, int value, int stretch = 0)
    {
        list.Offer(stretch, sample, segment, value);
        list.Commit(1, stretch, sample, segment);
    }

    [Fact]
    public void RunList_AWindowBetweenTwoStretchesOfOneValue_JoinsThemOrSplitsThem()
    {
        var joined = List();
        Add(joined, 0, 1, 7);
        Add(joined, 1, 1, 7);
        Add(joined, 90, 2, 7);
        Assert.Equal(1, joined.RunCount);
        Add(joined, 40, 3, 7);
        Assert.Equal(1, joined.RunCount);
        Assert.Equal(new SampleSpan(0, 90, 4), Assert.Single(joined.Runs()).Span);

        var split = List();
        Add(split, 0, 1, 7);
        Add(split, 90, 2, 7);
        Add(split, 40, 3, 8);
        Add(split, 41, 3, 8);
        // One run became three: the value in between is not the one around it.
        Assert.Equal(3, split.RunCount);
        Assert.Equal([(7, 0, 0, 1), (8, 40, 41, 2), (7, 90, 90, 1)], split.Runs().Select(r => (r.Value, r.Span.First, r.Span.Last, r.Span.Scanned)));
    }

    [Fact]
    public void RunList_TheSameValueInAnotherStretch_IsAnotherRun()
    {
        // Samples 0 and 90 hold the same value, but the sample table changes the sample entry in between: stretches 0 and 50.
        var list = List();
        Add(list, 0, 1, 7, stretch: 0);
        Add(list, 90, 2, 7, stretch: 50);
        Assert.Equal(2, list.RunCount);
        // A later window inside the second stretch joins it, not the first.
        Add(list, 60, 3, 7, stretch: 50);
        Assert.Equal(2, list.RunCount);
        Assert.Equal([new SampleSpan(0, 0, 1), new SampleSpan(60, 90, 2)], list.Runs().Select(r => r.Span));
    }

    [Fact]
    public void RunList_TheLimitIsOnRunsNotOnWindows()
    {
        // 200 windows that all hold the same value are one run.
        var list = List();
        for (var window = 0; window < 200; window++) Add(list, window * 10, window + 1, 7);
        Assert.Equal(1, list.RunCount);
        Assert.False(list.Truncated);
        Assert.Equal(new SampleSpan(0, 1990, 200), Assert.Single(list.Runs()).Span);

        // A value that would make 65 runs is not recorded, and nothing after it is.
        var full = List();
        for (var sample = 0; sample < 64; sample++) Add(full, sample, 1, sample);
        Assert.Equal((64, false), (full.RunCount, full.Truncated));
        Add(full, 64, 1, 64);
        Assert.Equal((64, true, 64), (full.RunCount, full.Truncated, full.StopSample));
        Add(full, 65, 1, 63);
        Assert.Equal(new SampleSpan(63, 63, 1), full.Runs()[^1].Span);
    }

    [Fact]
    public void RunList_WhatASampleStaged_IsOnlyKeptWhenItIsCommitted()
    {
        var list = List();
        Add(list, 0, 1, 7);
        list.Offer(0, 1, 1, 8);
        Assert.Equal(AvcHistory.PieceStateBytes + AvcHistory.RunStateBytes, list.StagedCost);
        list.Discard();
        Assert.Equal(0, list.StagedCost);
        Assert.Equal(new SampleSpan(0, 0, 1), Assert.Single(list.Runs()).Span);

        // A value that continues the run of the stretch costs nothing.
        list.Offer(0, 1, 1, 7);
        Assert.Equal(0, list.StagedCost);
        list.Commit(1, 0, 1, 1);
        Assert.Equal(new SampleSpan(0, 1, 2), Assert.Single(list.Runs()).Span);
    }
}
