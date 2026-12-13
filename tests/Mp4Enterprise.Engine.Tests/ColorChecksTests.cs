using System.Text;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The colour stage compares the colr, mdcv and clli boxes of every sample entry with every run of bitstream evidence of that entry,
/// keeps both sides of a conflict, and says in coverage what it could not compare (docs/s10/tasks/05-color-evidence-checks.md). The
/// numbers in the test names are the case numbers of that document.
/// <para>
/// The container side is a real file (tests/Fixtures/avc_10bit_hdr10.mp4, bytes changed where a case needs it) or a movie built for
/// the case; the bitstream side is the evidence a stub analyzer hands out, unless the case says "real analyzer".
/// </para>
/// </summary>
public sealed class ColorChecksTests
{
    private const string HypothesisNote = " (the bitstream side was found by parsing with a NAL length size the file does not declare)";
    private const string HdrCheckNote = "The check for missing HDR metadata (color.hdr-incomplete) did not use these colr boxes either.";
    private const string ScanSentence = "The bitstream scan of this track is not complete; colour was compared for the samples scanned only.";
    private const string HdrScanSentence = "The bitstream scan of this track is not complete; HDR SEI messages outside the scanned samples were not seen.";

    // The bitstream side: a stub

    private sealed class StubAnalysis(BitstreamColorEvidence? color) : ITrackAnalysis
    {
        public string Codec => "stub";
        public int SamplesAnalyzed => 0;
        public ObservationHead HeadAt(int sample) => default;
        public string KindLabel(int sample) => "?";
        public string Summary(int sample) => "";
        public void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder) { }
        public int EpochCount => 0;
        public void DescribeEpoch(int epoch, FieldRecorder recorder) { }
        public IReadOnlyList<AnalysisFact> Facts { get; } = [];
        public BitstreamColorEvidence? Color => color;
    }

    private sealed class StubAnalyzer(BitstreamColorEvidence? color) : ICodecAnalyzer
    {
        public string Name => "stub";
        public bool Handles(string sampleEntryType) => true;
        public TrackAnalysisOutcome Analyze(TrackAnalysisContext context) =>
            new(new StubAnalysis(context.Track.HandlerType == "vide" ? color : null),
                [CoverageEntry.Complete(OpenMediaPipeline.BitstreamStage, context.Track.Ordinal, "stub")]);
    }

    private static readonly AnalysisOptions Full = new() { Bitstream = BitstreamMode.Full };

    private static MediaSnapshot Open(byte[] file, BitstreamColorEvidence? evidence) =>
        Snapshots.Open(file, Full, new AnalyzerRegistry([new StubAnalyzer(evidence)]));

    private static VuiColour Vui(int primaries, int transfer, int matrix, bool full = false) => new(true, true, 5, full, true, primaries, transfer, matrix);

    private static ColourRun Colour(int entry, int first, int last, VuiColour vui) => new(entry, new SampleSpan(first, last, last - first + 1), vui, 10, 10, 1);

    private static SeiRun<T> Sei<T>(int entry, int first, int last, T value) => new(entry, new SampleSpan(first, last, last - first + 1), value);

    private static MasteringDisplay Display(uint max, uint min = 1) => new([13250, 7500, 34000], [34500, 3000, 16000], 15635, 16450, max, min);

    // What the stage reported

    private static readonly HashSet<string> ColourRules = [.. ColorRules.All.Select(rule => rule.Id)];

    /// <summary>The findings of the colour stage. Box rules that share the "color." prefix belong to the structure pass and are left out.</summary>
    private static List<Finding> Findings(MediaSnapshot snapshot) => [.. snapshot.Listed.Where(f => ColourRules.Contains(f.RuleId))];

    private static List<Finding> Findings(MediaSnapshot snapshot, RuleInfo rule) => [.. snapshot.Listed.Where(f => f.RuleId == rule.Id)];

    private static CoverageEntry Coverage(MediaSnapshot snapshot, string scope) =>
        Assert.Single(snapshot.Coverage, c => c.Stage == ColorChecks.Stage && c.Scope == scope);

    private static bool HasCoverage(MediaSnapshot snapshot, string scope) => snapshot.Coverage.Any(c => c.Stage == ColorChecks.Stage && c.Scope == scope);

    private static void AssertMetadata(MediaSnapshot snapshot, CoverageState state, string reason)
    {
        var entry = Coverage(snapshot, "metadata");
        Assert.Equal((state, reason), (entry.State, entry.Reason));
    }

    private static void AssertComplete(MediaSnapshot snapshot) => Assert.Equal(CoverageState.Complete, Coverage(snapshot, "metadata").State);

    // The container side: the HDR10 fixture

    /// <summary>tests/Fixtures/avc_10bit_hdr10.mp4 with what its one avc1 entry declares, read from the boxes and not written down here.</summary>
    private sealed class Hdr10
    {
        public Hdr10()
        {
            Bytes = TestFiles.FixtureBytes("avc_10bit_hdr10.mp4");
            var entry = Assert.Single(Snapshots.Open(Bytes).Movie.Tracks.First(t => t.IsVideo).Entries);
            EntryOffset = entry.Offset;
            ColrBox = Assert.Single(entry.Children, c => c.Type == "colr");
            MdcvBox = Assert.Single(entry.Children, c => c.Type == "mdcv");
            ClliBox = Assert.Single(entry.Children, c => c.Type == "clli");
            var context = new BoxContext(0, EntityKey.Track(1), null, null);
            Colr = Formats.IsoBmff.Boxes.ColrBox.Parse(ColrBox.Payload, context)!;
            Mdcv = Formats.IsoBmff.Boxes.MdcvBox.Parse(MdcvBox.Payload, context)!.Display;
            Clli = Formats.IsoBmff.Boxes.ClliBox.Parse(ClliBox.Payload, context)!.Level;
        }

        public byte[] Bytes { get; }
        public long EntryOffset { get; }
        public ChildBoxInfo ColrBox { get; }
        public ChildBoxInfo MdcvBox { get; }
        public ChildBoxInfo ClliBox { get; }
        public ColrInfo Colr { get; }
        public MasteringDisplay Mdcv { get; }
        public ContentLightLevel Clli { get; }

        /// <summary>The VUI that says what the colr box says.</summary>
        public VuiColour SameVui => Vui(Colr.Primaries, Colr.Transfer, Colr.Matrix, Colr.FullRange);

        /// <summary>"Agreeing evidence": one colour run, one mastering run and one content-light run equal to the boxes, in a complete scan.</summary>
        public BitstreamColorEvidence Agreeing => new()
        {
            Colour = [Colour(1, 0, 59, SameVui)],
            Mastering = [Sei(1, 0, 0, Mdcv)],
            ContentLight = [Sei(1, 0, 0, Clli)],
            ScanComplete = true
        };

        /// <summary>Case 14: PQ declared by the colour run, no SEI run, a complete scan.</summary>
        public BitstreamColorEvidence ColourOnly => new() { Colour = [Colour(1, 0, 59, SameVui)], ScanComplete = true };

        public Hdr10 FlipRange()
        {
            Bytes[ColrBox.PayloadOffset + 10] ^= 0x80;
            return this;
        }

        /// <summary>The sample entry says it is 256 bytes longer than the stsd that holds it: it is cut, and children may lie beyond the cut.</summary>
        public Hdr10 CutEntry()
        {
            Bytes[EntryOffset + 2]++;
            Assert.True(Assert.Single(Snapshots.Open(Bytes).Movie.Tracks.First(t => t.IsVideo).Entries).Incomplete);
            return this;
        }

        /// <summary>Overwrites the type of a child box with "free": the box is no longer there for anyone.</summary>
        public Hdr10 Free(params ChildBoxInfo[] boxes)
        {
            foreach (var box in boxes) Encoding.ASCII.GetBytes("free").CopyTo(Bytes, box.Offset + 4);
            return this;
        }
    }

    // The container side: a movie built for the case

    private static Mp4Atom Colr(int primaries, int transfer, int matrix, bool full = false, string type = "nclx") => new("colr",
        [.. Encoding.ASCII.GetBytes(type), (byte)(primaries >> 8), (byte)primaries, (byte)(transfer >> 8), (byte)transfer, (byte)(matrix >> 8), (byte)matrix, (byte)(full ? 0x80 : 0)]);

    /// <summary>A colr box whose payload ends inside its colour codes.</summary>
    private static Mp4Atom CutColr() => new("colr", [.. Encoding.ASCII.GetBytes("nclx"), 0, 9]);

    private static Mp4Atom Mdcv(MasteringDisplay display)
    {
        var bytes = new List<byte>(24);
        void U16(int value) => bytes.AddRange([(byte)(value >> 8), (byte)value]);
        void U32(uint value) => bytes.AddRange([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
        for (var i = 0; i < 3; i++)
        {
            U16(display.PrimariesX[i]);
            U16(display.PrimariesY[i]);
        }
        U16(display.WhiteX);
        U16(display.WhiteY);
        U32(display.MaxLuminance);
        U32(display.MinLuminance);
        return new Mp4Atom("mdcv", [.. bytes]);
    }

    private static Mp4Atom Clli(ushort maxCll, ushort maxFall) => new("clli", [(byte)(maxCll >> 8), (byte)maxCll, (byte)(maxFall >> 8), (byte)maxFall]);

    private static Mp4AvcEntry Entry(params Mp4Atom[] children)
    {
        var entry = new Mp4AvcEntry();
        entry.ExtraChildren.AddRange(children);
        return entry;
    }

    /// <summary>One video track with the given sample entries and one sample for each.</summary>
    private static byte[] Movie(params Mp4AvcEntry[] entries)
    {
        var track = new Mp4TrackSpec { Handler = "vide", Timescale = 25 };
        for (var i = 0; i < entries.Length; i++)
        {
            track.Entries.Add(entries[i]);
            track.Samples.Add(new Mp4SampleSpec { Data = [0, 0, 0, 1, 0x65], Duration = 1, IsSync = true, EntryIndex = i + 1 });
        }
        var spec = new Mp4Spec();
        spec.Tracks.Add(track);
        return Mp4Builder.Build(spec).Bytes;
    }

    private static readonly MasteringDisplay BoxDisplay = Display(10_000_000);

    /// <summary>Case 31: colr says PQ, the mdcv box holds 10 of its 24 bytes, the clli box is whole.</summary>
    private static byte[] ShortMdcv() => Movie(Entry(Colr(9, 16, 9), new Mp4Atom("mdcv", new byte[10]), Clli(1000, 400)));

    private static BitstreamColorEvidence Pq(params SeiRun<MasteringDisplay>[] mastering) => new()
    {
        Colour = [Colour(1, 0, 0, Vui(9, 16, 9))],
        Mastering = mastering,
        ContentLight = [Sei(1, 0, 0, new ContentLightLevel(1000, 400))],
        ScanComplete = true
    };

    // R2: colr against the VUI

    [Fact]
    public void Case01_AgreeingEvidence_GivesNoFindingAndCompleteCoverage()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.Agreeing);

        Assert.Empty(Findings(snapshot));
        AssertComplete(snapshot);
        var pixels = Coverage(snapshot, "decoded-pixels");
        Assert.Equal((CoverageState.Skipped, "decoder-not-implemented", false), (pixels.State, pixels.Reason, pixels.Degrades));
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
    }

    [Fact]
    public void Case02_TheRealAnalyzer_AgreesWithTheBoxesOfTheFixture()
    {
        // Guards the units and the order of the mdcv values against SEI message 137, and of clli against 144.
        var snapshot = Snapshots.Open(new Hdr10().Bytes, Full, AnalyzerRegistry.Default);

        Assert.Empty(Findings(snapshot));
        AssertComplete(snapshot);
        Assert.True(HasCoverage(snapshot, "decoded-pixels"));
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
        // The comparison had something to compare: the scan found one run of each kind.
        var color = snapshot.Bitstreams.First(b => b.Analysis?.Color is not null).Analysis!.Color!;
        Assert.Equal((1, 1, 1), (color.Colour.Count, color.Mastering.Count, color.ContentLight.Count));
    }

    [Fact]
    public void Case03_ASecondRunThatDiffers_ConflictsAndNamesItsSamples()
    {
        var file = new Hdr10();
        var evidence = file.Agreeing with { Colour = [Colour(1, 0, 29, file.SameVui), Colour(1, 30, 59, Vui(1, 1, 1, file.Colr.FullRange))] };
        var snapshot = Open(file.Bytes, evidence);

        // Before: a track with more than one run was not compared at all ("changing-configuration").
        var conflicts = Findings(snapshot, ColorRules.MetadataConflict);
        Assert.Equal(["colr.colour_primaries", "colr.transfer_characteristics", "colr.matrix_coefficients"], conflicts.Select(f => f.FieldPath));
        Assert.All(conflicts, f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.Equal("Transfer characteristics: the colr box of sample entry 1 declares 16; the SPS VUI declares 1 in samples 31-60; decoded pixel values were not checked.",
            conflicts[1].Message);
        Assert.All(conflicts, f => Assert.Contains("in samples 31-60;", f.Message));
        Assert.Equal(file.ColrBox.PayloadOffset + 6, conflicts[1].Offset);
        Assert.All(conflicts, f => Assert.Equal(EntityKey.Track(1), f.Subject));
        AssertComplete(snapshot);
        Assert.DoesNotContain(snapshot.Coverage, c => c.Reason == "changing-configuration");
    }

    [Fact]
    public void Case04_RunsThatDeclareTheSameValue_ShareOneFinding()
    {
        var file = new Hdr10();
        var other = Vui(1, 1, 1, file.Colr.FullRange);
        var evidence = file.Agreeing with
        {
            Colour = [Colour(1, 0, 14, file.SameVui), Colour(1, 15, 29, other), Colour(1, 30, 44, file.SameVui), Colour(1, 45, 59, other)]
        };
        var snapshot = Open(file.Bytes, evidence);

        var conflicts = Findings(snapshot, ColorRules.MetadataConflict);
        Assert.Equal(3, conflicts.Count);
        Assert.All(conflicts, f => Assert.Contains("in samples 16-30 and 1 more range(s);", f.Message));
    }

    [Fact]
    public void Case04_RunsThatDeclareDifferentValues_GetAFindingEach()
    {
        var file = new Hdr10();
        var evidence = file.Agreeing with
        {
            Colour = [Colour(1, 0, 19, Vui(1, 16, 9, file.Colr.FullRange)), Colour(1, 20, 39, Vui(5, 16, 9, file.Colr.FullRange)), Colour(1, 40, 59, Vui(1, 16, 9, file.Colr.FullRange))]
        };
        var snapshot = Open(file.Bytes, evidence);

        var conflicts = Findings(snapshot, ColorRules.MetadataConflict);
        Assert.Equal(2, conflicts.Count);
        Assert.Contains("the SPS VUI declares 1 in samples 1-20 and 1 more range(s);", conflicts[0].Message);
        Assert.Contains("the SPS VUI declares 5 in samples 21-40;", conflicts[1].Message);
    }

    [Fact]
    public void Case03_EachSampleEntryIsComparedWithItsOwnRuns()
    {
        var movie = Movie(Entry(Colr(1, 1, 1)), Entry(Colr(9, 16, 9)));

        var matching = new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1)), Colour(2, 1, 1, Vui(9, 16, 9))], Mastering = [Sei(2, 1, 1, BoxDisplay)], ScanComplete = true };
        var agreed = Open(movie, matching);
        Assert.Empty(Findings(agreed, ColorRules.MetadataConflict));
        AssertComplete(agreed);

        // The same two declarations on the other entries: each entry conflicts with the run of its own samples.
        var swapped = matching with { Colour = [Colour(1, 0, 0, Vui(9, 16, 9)), Colour(2, 1, 1, Vui(1, 1, 1))] };
        var conflicts = Findings(Open(movie, swapped), ColorRules.MetadataConflict);
        Assert.Equal(6, conflicts.Count);
        Assert.StartsWith("Colour primaries: the colr box of sample entry 1 declares 1; the SPS VUI declares 9 in sample 1;", conflicts[0].Message);
        Assert.StartsWith("Colour primaries: the colr box of sample entry 2 declares 9; the SPS VUI declares 1 in sample 2;", conflicts[3].Message);
    }

    [Fact]
    public void Case05_AVuiThatSaysUnspecified_IsNotAConflict()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, Vui(2, 2, 2, file.Colr.FullRange))] });

        Assert.Empty(Findings(snapshot, ColorRules.MetadataConflict));
        AssertComplete(snapshot);
    }

    [Fact]
    public void Case06_AColrThatSaysUnspecified_IsNotAConflict()
    {
        var file = new Hdr10();
        // colour_primaries, transfer_characteristics and matrix_coefficients of the box become 2.
        foreach (var field in new[] { 4, 6, 8 })
        {
            file.Bytes[file.ColrBox.PayloadOffset + field] = 0;
            file.Bytes[file.ColrBox.PayloadOffset + field + 1] = 2;
        }
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, Vui(1, 1, 1, file.Colr.FullRange))] });

        Assert.Empty(Findings(snapshot, ColorRules.MetadataConflict));
    }

    [Fact]
    public void Case07_AVuiWithoutColourDescription_IsNotComparedForTheCodes()
    {
        var file = new Hdr10();
        var rangeOnly = new VuiColour(true, true, 5, file.Colr.FullRange, false, null, null, null);
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, rangeOnly)] });

        Assert.Empty(Findings(snapshot, ColorRules.MetadataConflict));
        AssertComplete(snapshot);
    }

    [Fact]
    public void Case07_WithoutTheDescriptionFlag_CodesAreNotComparedWhateverTheyHold()
    {
        // The contract says the codes are null then. The stage does not lean on that.
        var file = new Hdr10();
        var flagOff = new VuiColour(true, true, 5, file.Colr.FullRange, false, 1, 1, 1);
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, flagOff)] });

        Assert.Empty(Findings(snapshot));
    }

    [Fact]
    public void Case08_ARangeFlagThatDiffers_IsOneConflict()
    {
        var file = new Hdr10();
        var evidence = file.Agreeing;
        var snapshot = Open(file.FlipRange().Bytes, evidence);

        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal((ColorRules.MetadataConflict.Id, "colr.full_range_flag"), (conflict.RuleId, conflict.FieldPath));
        Assert.Equal(file.ColrBox.PayloadOffset + 10, conflict.Offset);
        Assert.StartsWith("Full range flag: the colr box of sample entry 1 declares ", conflict.Message);
    }

    [Fact]
    public void Case09_AVuiWithoutSignalType_DeclaresNoRangeToCompare()
    {
        var file = new Hdr10();
        var nothing = new VuiColour(true, false, null, null, false, null, null, null);
        var snapshot = Open(file.FlipRange().Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, nothing)] });

        Assert.Empty(Findings(snapshot, ColorRules.MetadataConflict));
    }

    [Fact]
    public void Case09_WithoutTheSignalTypeFlag_TheRangeIsNotComparedWhateverItHolds()
    {
        var file = new Hdr10();
        var flagOff = new VuiColour(true, false, null, !file.Colr.FullRange, false, null, null, null);
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, flagOff)] });

        Assert.Empty(Findings(snapshot));
    }

    [Fact]
    public void Case09_AnNclcBox_HasNoRangeFlagToCompare()
    {
        // QuickTime nclc: the codes are compared, the range is implicit and takes part in nothing.
        var movie = Movie(Entry(new Mp4Atom("colr", [.. Encoding.ASCII.GetBytes("nclc"), 0, 1, 0, 1, 0, 1])));
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 6, full: true))], ScanComplete = true });

        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal("colr.matrix_coefficients", conflict.FieldPath);
    }

    // R3: mdcv and clli against the SEI messages

    [Fact]
    public void Case10_AMasteringDisplayThatDiffers_IsAnHdrConflictWithBothValues()
    {
        var file = new Hdr10();
        var other = file.Mdcv with { MaxLuminance = file.Mdcv.MaxLuminance + 5 };
        var snapshot = Open(file.Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 59, other)] });

        // Before: the mdcv box was never compared with SEI message 137.
        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal((ColorRules.HdrMetadataConflict.Id, Severity.Warning, "mdcv"), (conflict.RuleId, conflict.Severity, conflict.FieldPath));
        Assert.Equal(file.MdcvBox.PayloadOffset, conflict.Offset);
        Assert.StartsWith("Mastering display: the mdcv box of sample entry 1 declares luminance ", conflict.Message);
        Assert.Contains($"luminance {file.Mdcv.MinLuminance}-{file.Mdcv.MaxLuminance}, primaries (", conflict.Message);
        Assert.Contains($"; SEI message 137 declares luminance {other.MinLuminance}-{other.MaxLuminance}, primaries (", conflict.Message);
        Assert.EndsWith(" in samples 1-60.", conflict.Message);
        // The comparison was made: nothing is missing from the coverage.
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Case10_EveryValueOfTheMasteringDisplay_IsCompared(int which)
    {
        var file = new Hdr10();
        var x = (int[])file.Mdcv.PrimariesX.Clone();
        var y = (int[])file.Mdcv.PrimariesY.Clone();
        var other = which switch
        {
            0 => file.Mdcv with { PrimariesX = [x[0], x[1], x[2] + 1] },
            1 => file.Mdcv with { PrimariesY = [y[0] + 1, y[1], y[2]] },
            2 => file.Mdcv with { WhiteX = file.Mdcv.WhiteX + 1 },
            3 => file.Mdcv with { WhiteY = file.Mdcv.WhiteY + 1 },
            4 => file.Mdcv with { MinLuminance = file.Mdcv.MinLuminance + 1 },
            _ => file.Mdcv with { MaxLuminance = file.Mdcv.MaxLuminance - 1 }
        };
        var snapshot = Open(file.Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 0, other)] });

        Assert.Single(Findings(snapshot, ColorRules.HdrMetadataConflict));
    }

    [Fact]
    public void Case10_EqualValuesInAnotherArray_AreNotAConflict()
    {
        var file = new Hdr10();
        var copy = new MasteringDisplay([.. file.Mdcv.PrimariesX], [.. file.Mdcv.PrimariesY], file.Mdcv.WhiteX, file.Mdcv.WhiteY, file.Mdcv.MaxLuminance, file.Mdcv.MinLuminance);
        var snapshot = Open(file.Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 0, copy)] });

        Assert.Empty(Findings(snapshot));
    }

    [Fact]
    public void Case11_OnlyTheMasteringRunThatDiffers_IsNamed()
    {
        var file = new Hdr10();
        var other = file.Mdcv with { MaxLuminance = 40_000_000 };
        var snapshot = Open(file.Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 29, file.Mdcv), Sei(1, 30, 59, other)] });

        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal("mdcv", conflict.FieldPath);
        Assert.EndsWith(" in samples 31-60.", conflict.Message);
    }

    [Fact]
    public void Case12_AContentLightLevelThatDiffers_IsAnHdrConflict()
    {
        var file = new Hdr10();
        var other = new ContentLightLevel((ushort)(file.Clli.MaxContentLightLevel + 1), file.Clli.MaxFrameAverageLightLevel);
        var snapshot = Open(file.Bytes, file.Agreeing with { ContentLight = [Sei(1, 0, 0, file.Clli), Sei(1, 30, 30, other), Sei(1, 45, 45, other)] });

        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal((ColorRules.HdrMetadataConflict.Id, "clli"), (conflict.RuleId, conflict.FieldPath));
        Assert.Equal(file.ClliBox.PayloadOffset, conflict.Offset);
        Assert.Equal($"Content light level: the clli box of sample entry 1 declares MaxCLL {file.Clli.MaxContentLightLevel}, MaxFALL {file.Clli.MaxFrameAverageLightLevel}; "
            + $"SEI message 144 declares MaxCLL {other.MaxContentLightLevel}, MaxFALL {other.MaxFrameAverageLightLevel} in sample 31 and 1 more range(s).", conflict.Message);
    }

    [Fact]
    public void Case13_TheAlternativeTransferSei_IsNeverCompared()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.Agreeing with { PreferredTransfer = [Sei(1, 0, 59, 18)] });

        Assert.Empty(Findings(snapshot));
        AssertComplete(snapshot);
    }

    // R4: PQ without mastering display metadata

    [Fact]
    public void Case14_PqWithoutAnyMasteringDisplay_IsSaidOnceWhenTheEvidenceIsComplete()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly);

        var finding = Assert.Single(Findings(snapshot));
        Assert.Equal((ColorRules.HdrIncomplete.Id, Severity.Info), (finding.RuleId, finding.Severity));
        Assert.Equal("PQ transfer is declared, but no mastering display metadata was observed in the container or scanned bitstream.", finding.Message);
        // Nothing was left unread, so the finding needs no coverage entry next to it.
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
        AssertComplete(snapshot);
    }

    [Fact]
    public void Case15_APartialScan_HoldsTheFindingBackAndSaysWhy()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly with { ScanComplete = false });

        // Before: "no mastering display metadata" was said although part of the bitstream had not been read.
        Assert.Empty(Findings(snapshot));
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "bitstream-partially-scanned", true), (hdr.State, hdr.Reason, hdr.Degrades));
        Assert.Equal(HdrScanSentence, hdr.Detail);
        AssertMetadata(snapshot, CoverageState.Partial, "bitstream-partially-scanned");
        Assert.Equal(ScanSentence, Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case16_UnreadSeiData_HoldsTheFindingBackAndSaysWhy()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly with { SeiUnparsedSamples = 2 });

        Assert.Empty(Findings(snapshot));
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "sei-unparsed"), (hdr.State, hdr.Reason));
        Assert.Equal("2 sample(s) carry SEI data that was not read completely; HDR metadata in them was not compared.", hdr.Detail);
        // The colour comparison itself was made for every sample.
        AssertComplete(snapshot);
    }

    [Fact]
    public void Case17_AMasteringRunInTheBitstream_IsMasteringDisplayMetadata()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly with { Mastering = [Sei(1, 0, 0, file.Mdcv)] });

        Assert.Empty(Findings(snapshot));
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
    }

    [Fact]
    public void Case18_AReadableMdcvBox_IsMasteringDisplayMetadata()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.ColourOnly);

        Assert.Empty(Findings(snapshot));
        Assert.False(HasCoverage(snapshot, "hdr-metadata"));
    }

    [Fact]
    public void Case14_PqDeclaredOnlyByTheColr_CountsToo()
    {
        // The VUI has no colour description; the colr box alone says PQ.
        var movie = Movie(Entry(Colr(9, 16, 9)));
        var evidence = new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, new VuiColour(true, false, null, null, false, null, null, null))], ScanComplete = true };

        Assert.Single(Findings(Open(movie, evidence), ColorRules.HdrIncomplete));
        // SDR: nothing to miss.
        Assert.Empty(Findings(Open(Movie(Entry(Colr(1, 1, 1))), evidence)));
    }

    [Fact]
    public void Case14_ACutSampleEntry_DoesNotShowThatTheMdcvBoxIsMissing()
    {
        // The pair to case 14: the same file, but the entry is cut. A box that may lie beyond the cut is not "no box".
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).CutEntry().Bytes, file.ColourOnly);

        Assert.Empty(Findings(snapshot, ColorRules.HdrIncomplete));
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "container-hdr-unreadable"), (hdr.State, hdr.Reason));
        Assert.Equal("Sample entry 1 is cut; an mdcv or clli box beyond the cut was not seen.", hdr.Detail);
    }

    [Fact]
    public void Case14_ACutSampleEntryWithItsMdcvBox_IsComparedAndStillSaysWhatWasNotSeen()
    {
        var file = new Hdr10();
        var other = file.Mdcv with { MaxLuminance = 40_000_000 };
        var snapshot = Open(file.CutEntry().Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 59, other)] });

        Assert.Equal("mdcv", Assert.Single(Findings(snapshot)).FieldPath);
        Assert.Equal("container-hdr-unreadable", Coverage(snapshot, "hdr-metadata").Reason);
    }

    [Fact]
    public void Case29_AHypothesisAlone_HoldsTheFindingBack()
    {
        // R4b does not lean on the analyzer setting ScanComplete to false next to a hypothesis.
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly with { HypothesisedEntries = [1] });

        Assert.Empty(Findings(snapshot, ColorRules.HdrIncomplete));
        AssertMetadata(snapshot, CoverageState.Partial, "nal-length-size-hypothesised");
    }

    // R1 and R5: container colour that cannot be compared

    [Fact]
    public void Case19_AColrBoxThatEndsEarly_IsNotComparedAndCoverageSaysSo()
    {
        var movie = Movie(Entry(CutColr()));
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1))], ScanComplete = true });

        // Before: reason "ambiguous-container-color" for a box that was simply cut.
        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "container-color-unreadable");
        Assert.Equal("The colr box of sample entry 1 is cut or truncated and was not compared. " + HdrCheckNote, Coverage(snapshot, "metadata").Detail);
        Assert.DoesNotContain(snapshot.Coverage, c => c.Reason == "ambiguous-container-color");
    }

    [Fact]
    public void Case19_AColrBoxCutByTheEndOfItsSampleEntry_IsUnreadableToo()
    {
        var file = new Hdr10();
        // The box says it is far longer than the sample entry that holds it.
        file.Bytes[file.ColrBox.Offset + 1] = 0x10;
        var snapshot = Open(file.Bytes, file.Agreeing);

        Assert.Empty(Findings(snapshot, ColorRules.MetadataConflict));
        AssertMetadata(snapshot, CoverageState.Partial, "container-color-unreadable");
    }

    [Fact]
    public void Case20_AnIccProfile_IsNotInterpretedAndCoverageNamesItsType()
    {
        var file = new Hdr10();
        Encoding.ASCII.GetBytes("prof").CopyTo(file.Bytes, file.ColrBox.PayloadOffset);
        var snapshot = Open(file.Bytes, file.Agreeing);

        Assert.Empty(Findings(snapshot));
        var metadata = Coverage(snapshot, "metadata");
        Assert.Equal((CoverageState.Skipped, "unsupported-container-color"), (metadata.State, metadata.Reason));
        Assert.Equal("Sample entry 1 has a colr box of type prof (ICC profile or unknown); its content is not interpreted.", metadata.Detail);
    }

    [Fact]
    public void Case20_AnIccProfileNextToColourCodes_LeavesTheCodesCompared()
    {
        var movie = Movie(Entry(Colr(0, 0, 0, type: "prof"), Colr(9, 16, 9), Mdcv(BoxDisplay)));
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 16, 9))], ScanComplete = true });

        Assert.Equal("colr.colour_primaries", Assert.Single(Findings(snapshot)).FieldPath);
        AssertMetadata(snapshot, CoverageState.Skipped, "unsupported-container-color");
    }

    private const string TooLarge = "Sample entry 1 has a colr box whose payload of 70004 bytes is larger than the 65536 bytes read from a child of a sample entry; "
        + "its content is not interpreted.";

    /// <summary>A whole colr box that is larger than what is copied from a sample entry: its payload is missing, but it is not cut.</summary>
    private static Mp4Atom LargeColr() => new("colr", [.. Encoding.ASCII.GetBytes("prof"), .. new byte[70_000]]);

    [Fact]
    public void Case20_AColrBoxTooLargeToBeRead_IsNotCalledCut()
    {
        // Beyond the task (R1 files "no payload" under unreadable): a large ICC profile is a healthy box, and coverage must not say "cut".
        var snapshot = Open(Movie(Entry(LargeColr())), new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1))], ScanComplete = true });

        Assert.Empty(Findings(snapshot));
        var metadata = Coverage(snapshot, "metadata");
        Assert.Equal((CoverageState.Skipped, "unsupported-container-color"), (metadata.State, metadata.Reason));
        Assert.Equal(TooLarge, metadata.Detail);
    }

    [Fact]
    public void Case20_AColrBoxTooLargeNextToColourCodes_LeavesTheCodesCompared()
    {
        var movie = Movie(Entry(LargeColr(), Colr(9, 16, 9), Mdcv(BoxDisplay)));
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 16, 9))], ScanComplete = true });

        Assert.Equal("colr.colour_primaries", Assert.Single(Findings(snapshot)).FieldPath);
        Assert.Equal(TooLarge, Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case21_TwoColrBoxesWithColourCodes_AreAmbiguousAndNoneIsCompared()
    {
        var movie = Movie(Entry(Colr(1, 1, 1), Colr(9, 16, 9), Mdcv(BoxDisplay)));
        // The run differs from both boxes.
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(5, 6, 5))], Mastering = [Sei(1, 0, 0, BoxDisplay)], ScanComplete = true });

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "ambiguous-container-color");
        Assert.Equal("Sample entry 1 has 2 colr boxes with colour codes; none was compared with the bitstream. " + HdrCheckNote, Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case22_UnresolvedParameterSets_AreACoverageMatter()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.Agreeing with { UnresolvedSamples = 3 });

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "parameter-sets-unresolved");
        Assert.Equal("3 scanned sample(s) refer to parameter sets that were not found; their colour declaration is unknown.", Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case23_TruncatedRunLists_ArePartialForColourAndForHdr()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, file.Agreeing with { RunsTruncated = true });

        AssertMetadata(snapshot, CoverageState.Partial, "history-limit");
        Assert.Equal("More colour or HDR changes were found than are recorded; later ones were not compared.", Coverage(snapshot, "metadata").Detail);
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "bitstream-partially-scanned"), (hdr.State, hdr.Reason));
    }

    [Fact]
    public void Case24_SeveralReasons_AreAllSaidAndTheFirstNamesTheEntry()
    {
        var movie = Movie(Entry(CutColr()));
        var evidence = new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1))], ScanComplete = false, UnresolvedSamples = 3 };
        var snapshot = Open(movie, evidence);

        AssertMetadata(snapshot, CoverageState.Partial, "container-color-unreadable");
        Assert.Equal("The colr box of sample entry 1 is cut or truncated and was not compared. "
            + "3 scanned sample(s) refer to parameter sets that were not found; their colour declaration is unknown. "
            + ScanSentence + " " + HdrCheckNote, Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case24_AnUnsupportedBoxBehindAPartialReason_KeepsTheStatePartial()
    {
        var movie = Movie(Entry(Colr(0, 0, 0, type: "prof")));
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1))], ScanComplete = false });

        AssertMetadata(snapshot, CoverageState.Partial, "bitstream-partially-scanned");
        Assert.EndsWith("Sample entry 1 has a colr box of type prof (ICC profile or unknown); its content is not interpreted.", Coverage(snapshot, "metadata").Detail);
    }

    private static readonly string[] MetadataReasons =
    [
        "container-color-unreadable", "ambiguous-container-color", "parameter-sets-unresolved", "bitstream-color-unreadable", "history-limit",
        "nal-length-size-hypothesised", "bitstream-partially-scanned", "unsupported-container-color"
    ];

    [Theory]
    [InlineData(BitstreamMode.Full)]
    [InlineData(BitstreamMode.Light)]
    public void Case25_TwoSampleEntries_AreComparedInsteadOfGivenUp(BitstreamMode mode)
    {
        var snapshot = Snapshots.Open(TestFiles.FixtureBytes("avc_resolution_change.mp4"), new AnalysisOptions { Bitstream = mode }, AnalyzerRegistry.Default);

        // Before: "changing-configuration", and no comparison, for every track with more than one sample entry.
        var metadata = Coverage(snapshot, "metadata");
        Assert.NotEqual("changing-configuration", metadata.Reason);
        Assert.True(metadata.State == CoverageState.Complete || MetadataReasons.Contains(metadata.Reason), metadata.Reason);
        Assert.Equal(CoverageState.Complete, metadata.State);
        Assert.Empty(Findings(snapshot));
    }

    [Fact]
    public void Case26_WithoutColourEvidence_OneEntrySaysThatNothingWasCompared()
    {
        var file = new Hdr10();
        foreach (var snapshot in new[] { Snapshots.Open(file.Bytes, new AnalysisOptions { Bitstream = BitstreamMode.Off }, AnalyzerRegistry.Default), Open(file.Bytes, null) })
        {
            var metadata = Coverage(snapshot, "metadata");
            Assert.Equal((CoverageState.Skipped, "no-bitstream-color", false), (metadata.State, metadata.Reason, metadata.Degrades));
            Assert.False(HasCoverage(snapshot, "decoded-pixels"));
            Assert.False(HasCoverage(snapshot, "hdr-metadata"));
            Assert.Empty(Findings(snapshot));
        }
    }

    [Fact]
    public void Case26_EmptyEvidenceOfAScanThatDidNotFinish_IsPartialNotSkipped()
    {
        // The analyzer could not look (it stopped before the first sample): that is not "no colour evidence".
        var file = new Hdr10();
        var snapshot = Open(file.Bytes, new BitstreamColorEvidence { ScanComplete = false });

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "bitstream-partially-scanned");
        Assert.Equal("bitstream-partially-scanned", Coverage(snapshot, "hdr-metadata").Reason);
    }

    // R4b: entries parsed under a hypothesised NAL length size

    [Fact]
    public void Case28_ConflictsOfAHypothesisedEntry_AreWarningsThatSayWhatTheyRestOn()
    {
        var file = new Hdr10();
        var evidence = file.Agreeing with { Colour = [Colour(1, 0, 59, Vui(1, 1, 1, file.Colr.FullRange))], HypothesisedEntries = [1], ScanComplete = false };
        var snapshot = Open(file.Bytes, evidence);

        var conflicts = Findings(snapshot, ColorRules.MetadataConflict);
        Assert.Equal(3, conflicts.Count);
        Assert.All(conflicts, f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.All(conflicts, f => Assert.EndsWith("; decoded pixel values were not checked." + HypothesisNote, f.Message));

        AssertMetadata(snapshot, CoverageState.Partial, "nal-length-size-hypothesised");
        Assert.Equal("Sample entry 1 was parsed with a NAL length size the file does not declare; comparisons that use it rest on that guess. " + ScanSentence,
            Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case28_OnlyRunsOfTheHypothesisedEntry_CarryTheNote()
    {
        var movie = Movie(Entry(Colr(9, 16, 9)), Entry(Colr(9, 16, 9)));
        var evidence = new BitstreamColorEvidence
        {
            Colour = [Colour(1, 0, 0, Vui(1, 16, 9)), Colour(2, 1, 1, Vui(1, 16, 9))],
            Mastering = [Sei(1, 0, 0, BoxDisplay), Sei(2, 1, 1, BoxDisplay)],
            HypothesisedEntries = [2],
            ScanComplete = false
        };
        var conflicts = Findings(Open(movie, evidence), ColorRules.MetadataConflict);

        Assert.Equal(2, conflicts.Count);
        Assert.DoesNotContain(HypothesisNote, conflicts[0].Message);
        Assert.EndsWith(HypothesisNote, conflicts[1].Message);
    }

    [Fact]
    public void Case29_UnderAHypothesis_MissingHdrMetadataIsNeverClaimed()
    {
        var file = new Hdr10();
        var snapshot = Open(file.Free(file.MdcvBox, file.ClliBox).Bytes, file.ColourOnly with { HypothesisedEntries = [1], ScanComplete = false });

        Assert.Empty(Findings(snapshot, ColorRules.HdrIncomplete));
        Assert.True(HasCoverage(snapshot, "hdr-metadata"));
    }

    [Fact]
    public void Case30_AnHdrConflictOfAHypothesisedEntry_CarriesTheNote()
    {
        var file = new Hdr10();
        var other = file.Mdcv with { MaxLuminance = 40_000_000 };
        var snapshot = Open(file.Bytes, file.Agreeing with { Mastering = [Sei(1, 0, 59, other)], HypothesisedEntries = [1], ScanComplete = false });

        var conflict = Assert.Single(Findings(snapshot));
        Assert.Equal((ColorRules.HdrMetadataConflict.Id, Severity.Warning), (conflict.RuleId, conflict.Severity));
        Assert.EndsWith(" in samples 1-60." + HypothesisNote, conflict.Message);
    }

    // R1b and R5: container HDR boxes that cannot be compared

    [Fact]
    public void Case31_AnMdcvBoxShorterThanItsSyntax_IsNotComparedAndCoverageSaysSoWithACompleteScan()
    {
        var snapshot = Open(ShortMdcv(), Pq(Sei(1, 0, 0, Display(40_000_000))));

        // Before: a complete scan produced no hdr-metadata entry at all, whatever the boxes looked like.
        Assert.Empty(Findings(snapshot));
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "container-hdr-unreadable", true), (hdr.State, hdr.Reason, hdr.Degrades));
        Assert.Equal("The mdcv box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages.", hdr.Detail);
        // The colr box is fine and was compared.
        AssertComplete(snapshot);
    }

    [Fact]
    public void Case32_AnUnreadableMdcvBox_IsStillABox()
    {
        var snapshot = Open(ShortMdcv(), Pq());

        // The pair to case 14: there the box is absent and the finding is raised; here a box exists, so "no metadata" is not said.
        Assert.Empty(Findings(snapshot));
        Assert.Equal("container-hdr-unreadable", Coverage(snapshot, "hdr-metadata").Reason);
    }

    [Fact]
    public void Case33_AShortClliBox_LeavesTheMdcvComparisonInPlace()
    {
        var movie = Movie(Entry(Colr(9, 16, 9), Mdcv(BoxDisplay), new Mp4Atom("clli", [0x03, 0xE8])));

        var agreeing = Open(movie, Pq(Sei(1, 0, 0, BoxDisplay)));
        Assert.Empty(Findings(agreeing));
        var hdr = Coverage(agreeing, "hdr-metadata");
        Assert.Equal("container-hdr-unreadable", hdr.Reason);
        Assert.Equal("The clli box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages.", hdr.Detail);

        // The mdcv box is compared all the same.
        var differing = Open(movie, Pq(Sei(1, 0, 0, Display(40_000_000))));
        Assert.Equal("mdcv", Assert.Single(Findings(differing)).FieldPath);
    }

    [Fact]
    public void Case34_AnUnreadableBoxAndUnreadSeiData_AreBothSaid()
    {
        var snapshot = Open(ShortMdcv(), Pq(Sei(1, 0, 0, Display(40_000_000))) with { SeiUnparsedSamples = 2 });

        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal("container-hdr-unreadable", hdr.Reason);
        Assert.Equal("The mdcv box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages. "
            + "2 sample(s) carry SEI data that was not read completely; HDR metadata in them was not compared.", hdr.Detail);
    }

    [Fact]
    public void Case35_AnUnreadableBoxAndAPartialScan_AreBothSaid()
    {
        var snapshot = Open(ShortMdcv(), Pq(Sei(1, 0, 0, Display(40_000_000))) with { ScanComplete = false });

        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal("container-hdr-unreadable", hdr.Reason);
        Assert.Equal("The mdcv box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages. " + HdrScanSentence, hdr.Detail);
    }

    [Fact]
    public void Case38_ManyUnreadableHdrBoxes_AreNamedFourTimesAndCounted()
    {
        var shortBox = new Mp4Atom("mdcv", new byte[10]);
        var movie = Movie(Entry(Colr(9, 16, 9), shortBox, shortBox, shortBox, shortBox, shortBox, new Mp4Atom("clli", [0])));
        var hdr = Coverage(Open(movie, Pq()), "hdr-metadata");

        const string Sentence = "The mdcv box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages.";
        Assert.Equal(string.Join(" ", Sentence, Sentence, Sentence, Sentence)[..^1] + ", and 2 more.", hdr.Detail);
    }

    [Fact]
    public void Case36_TwoMdcvBoxes_AreAmbiguousAndNoneIsCompared()
    {
        var movie = Movie(Entry(Colr(9, 16, 9), Mdcv(BoxDisplay), Mdcv(Display(20_000_000))));
        var snapshot = Open(movie, Pq(Sei(1, 0, 0, Display(40_000_000))));

        Assert.Empty(Findings(snapshot));
        var hdr = Coverage(snapshot, "hdr-metadata");
        Assert.Equal((CoverageState.Partial, "ambiguous-container-hdr"), (hdr.State, hdr.Reason));
        Assert.Equal("Sample entry 1 has 2 mdcv boxes; none was compared with the SEI messages.", hdr.Detail);
    }

    [Fact]
    public void Case36_TwoMdcvBoxesAndNoSeiRun_DoNotCountAsNoMetadata()
    {
        var movie = Movie(Entry(Colr(9, 16, 9), Mdcv(BoxDisplay), Mdcv(Display(20_000_000))));
        var snapshot = Open(movie, Pq() with { ContentLight = [] });

        Assert.Empty(Findings(snapshot));
        Assert.Equal("ambiguous-container-hdr", Coverage(snapshot, "hdr-metadata").Reason);
    }

    [Fact]
    public void Case37_AVuiThatEndsBeforeItsColourFields_IsNotComparedAndDeclaresNothing()
    {
        var file = new Hdr10();
        var cut = new VuiColour(true, false, null, null, false, null, null, null) { Cut = true };
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, cut)] });

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "bitstream-color-unreadable");
        Assert.Equal("The VUI of the SPS used in samples 1-60 ends before its colour fields; it was not compared.", Coverage(snapshot, "metadata").Detail);

        // Next to a readable run: the readable one is compared, the cut one is named.
        var mixed = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 29, Vui(1, 16, 9, file.Colr.FullRange)), Colour(1, 30, 59, cut)] });
        Assert.Equal("colr.colour_primaries", Assert.Single(Findings(mixed)).FieldPath);
        Assert.Equal("The VUI of the SPS used in samples 31-60 ends before its colour fields; it was not compared.", Coverage(mixed, "metadata").Detail);
    }

    [Fact]
    public void Case37_ACutVui_IsNotComparedWhateverItHolds()
    {
        // The contract says a cut VUI holds nulls. The stage does not lean on that: a run marked cut takes part in no comparison.
        var file = new Hdr10();
        var cut = Vui(1, 1, 1, !file.Colr.FullRange) with { Cut = true };
        var snapshot = Open(file.Bytes, file.Agreeing with { Colour = [Colour(1, 0, 59, cut)] });

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "bitstream-color-unreadable");
    }

    [Fact]
    public void Case38_ASentencePerSampleEntry_IsWrittenForTheFirstFourOnly()
    {
        var movie = Movie([.. Enumerable.Range(0, 6).Select(_ => Entry(CutColr()))]);
        var snapshot = Open(movie, new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, Vui(1, 1, 1))], ScanComplete = true });

        AssertMetadata(snapshot, CoverageState.Partial, "container-color-unreadable");
        var detail = Coverage(snapshot, "metadata").Detail!;
        Assert.Equal("The colr box of sample entry 1 is cut or truncated and was not compared. "
            + "The colr box of sample entry 2 is cut or truncated and was not compared. "
            + "The colr box of sample entry 3 is cut or truncated and was not compared. "
            + "The colr box of sample entry 4 is cut or truncated and was not compared, and 2 more. " + HdrCheckNote, detail);
    }

    [Fact]
    public void Case39_ALongListOfHypothesisedConflicts_KeepsItsMarkInTheSummary()
    {
        // Three entries, each with a colr box that differs from the run of its samples in primaries, transfer, matrix and range.
        var movie = Movie(Entry(Colr(9, 16, 9, full: true)), Entry(Colr(9, 16, 9, full: true)), Entry(Colr(9, 16, 9, full: true)));
        var evidence = new BitstreamColorEvidence
        {
            Colour = [Colour(1, 0, 0, Vui(1, 1, 1)), Colour(2, 1, 1, Vui(1, 1, 1)), Colour(3, 2, 2, Vui(1, 1, 1))],
            Mastering = [Sei(1, 0, 0, BoxDisplay), Sei(2, 1, 1, BoxDisplay), Sei(3, 2, 2, BoxDisplay)],
            HypothesisedEntries = [1, 2, 3],
            ScanComplete = false
        };
        var conflicts = Findings(Open(movie, evidence), ColorRules.MetadataConflict);

        // 12 conflicts: the sink lists 10 and folds the rest into a summary, which must not lose the mark the others carry.
        Assert.Equal(11, conflicts.Count);
        Assert.All(conflicts.Take(10), f => Assert.EndsWith(HypothesisNote, f.Message));
        Assert.Equal(12, conflicts[10].Count);
        Assert.EndsWith("12 of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.", conflicts[10].Message);
    }

    [Fact]
    public void Case40_AColrThatIsNotCompared_IsNotUsedToFindMissingHdrMetadata()
    {
        // Two nclx boxes, both PQ; no mdcv, no clli; the VUI has no colour description; a complete scan.
        var movie = Movie(Entry(Colr(9, 16, 9), Colr(9, 16, 0)));
        var evidence = new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, new VuiColour(true, true, 5, false, false, null, null, null))], ScanComplete = true };
        var snapshot = Open(movie, evidence);

        Assert.Empty(Findings(snapshot));
        AssertMetadata(snapshot, CoverageState.Partial, "ambiguous-container-color");
        Assert.EndsWith(" " + HdrCheckNote, Coverage(snapshot, "metadata").Detail);
    }

    [Fact]
    public void Case41_TheSameEntryWithOneColr_SaysThatHdrMetadataIsMissing()
    {
        var movie = Movie(Entry(Colr(9, 16, 9), new Mp4Atom("free", new byte[11])));
        var evidence = new BitstreamColorEvidence { Colour = [Colour(1, 0, 0, new VuiColour(true, true, 5, false, false, null, null, null))], ScanComplete = true };
        var snapshot = Open(movie, evidence);

        Assert.Equal(ColorRules.HdrIncomplete.Id, Assert.Single(Findings(snapshot)).RuleId);
        AssertComplete(snapshot);
        Assert.DoesNotContain(HdrCheckNote, Coverage(snapshot, "metadata").Detail ?? "");
    }

    // The rule itself

    [Fact]
    public void TheHdrConflictRule_IsAWarningOnInteroperabilityGrounds()
    {
        var rule = ColorRules.HdrMetadataConflict;

        Assert.Equal(("color.hdr-metadata-conflict", Severity.Warning, FindingBasis.Interop), (rule.Id, rule.DefaultSeverity, rule.Basis));
        Assert.Equal("Container HDR metadata differs from the bitstream SEI", rule.Title);
        Assert.Contains(rule, ColorRules.All);
        Assert.Same(rule, RuleCatalog.Default.Find(rule.Id));
    }
}
