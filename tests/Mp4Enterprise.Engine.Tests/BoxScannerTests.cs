using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class BoxScannerTests
{
    private static (BoxScanResult Result, FrozenFindings Findings) Scan(byte[] data, BoxScanOptions? options = null, AnalysisBudget? budget = null)
    {
        using var source = new MemoryMediaSource(data);
        var sink = new FindingSink();
        var result = BoxScanner.Scan(source, budget ?? AnalysisBudget.Unlimited(), sink, options);
        return (result, sink.Freeze());
    }

    private static byte[] Box(string type, params byte[][] payloads) => TestFiles.Box(type, payloads);
    private static byte[] Join(params byte[][] values) => TestFiles.Join(values);
    private static byte[] Ftyp() => TestFiles.Ftyp();

    private static byte[] Hdlr(string handler)
    {
        var payload = new byte[24];
        System.Text.Encoding.ASCII.GetBytes(handler).CopyTo(payload, 8);
        return Box("hdlr", payload);
    }

    private static byte[] Stsd(params byte[][] entries) =>
        Box("stsd", [0, 0, 0, 0, 0, 0, 0, (byte)entries.Length], Join(entries));

    private static byte[] Track(byte[] handler, byte[] stsd) =>
        Box("trak", Box("mdia", handler, Box("minf", Box("stbl", stsd))));

    private static byte[] AudioPrefix(int version, int extra)
    {
        var prefix = new byte[28 + extra];
        BinaryPrimitives.WriteUInt16BigEndian(prefix.AsSpan(8), (ushort)version);
        return prefix;
    }

    private static void SetSize(byte[] box, uint size) => BinaryPrimitives.WriteUInt32BigEndian(box, size);

    private static HashSet<string> Paths(BoxTree tree)
    {
        var set = new HashSet<string>();
        var names = new string[tree.Count];
        for (var i = 0; i < tree.Count; i++)
        {
            var node = tree[i];
            names[i] = node.ParentIndex < 0 ? node.Type : names[node.ParentIndex] + "/" + node.Type;
            set.Add(names[i]);
        }
        return set;
    }

    private static BoxNode Find(BoxTree tree, string type)
    {
        foreach (var node in tree.Nodes)
            if (node.Type == type) return node;
        throw new InvalidOperationException("No " + type + " box in the tree.");
    }

    private static void AssertConsistent(BoxTree tree, long length)
    {
        long previousEnd;
        for (var i = 0; i < tree.Count; i++)
        {
            var node = tree[i];
            Assert.Equal(i, node.Index);
            Assert.InRange(node.Offset, 0, length);
            Assert.True(node.End <= length, $"{node.Type} at {node.Offset} ends past the file");
            if (node.ParentIndex < 0)
            {
                Assert.Equal(0, node.Depth);
                continue;
            }
            Assert.True(node.ParentIndex < i);
            var parent = tree[node.ParentIndex];
            Assert.Equal(parent.Depth + 1, node.Depth);
            Assert.True(node.Offset >= parent.PayloadOffset && node.End <= parent.End,
                $"{node.Type} at {node.Offset} is outside its parent {parent.Type}");
        }
        for (var i = -1; i < tree.Count; i++)
        {
            previousEnd = -1;
            foreach (var child in i < 0 ? tree.TopLevel() : tree.Children(i))
            {
                Assert.True(tree[child].Offset >= previousEnd, "siblings overlap");
                previousEnd = tree[child].End;
            }
        }
    }

    [Fact]
    public void WalksNestedContainersInPreOrderWithoutFindingsOnAValidFile()
    {
        var data = Join(Ftyp(), Box("moov", Box("mvhd", new byte[100]), Track(Hdlr("vide"), Stsd())), Box("mdat", new byte[40]));
        var (result, findings) = Scan(data);
        Assert.Equal(["ftyp", "moov", "mvhd", "trak", "mdia", "hdlr", "minf", "stbl", "stsd", "mdat"], result.Tree.Nodes.Select(n => n.Type));
        Assert.True(result.Recognized);
        Assert.Empty(findings.Items);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
        AssertConsistent(result.Tree, data.Length);
        Assert.Equal([0, 1, 9], result.Tree.TopLevel());
    }

    [Fact]
    public void ATopLevelBoxPastTheEndOfTheFileIsATruncationAndNotADamagedRegion()
    {
        var mdat = Box("mdat", new byte[20]);
        SetSize(mdat, 1000);
        var (result, findings) = Scan(Join(Ftyp(), mdat));
        var node = Find(result.Tree, "mdat");
        Assert.Equal(BoxDisposition.TruncatedExtent, node.Disposition);
        Assert.Equal(28, node.AvailableSize);
        var finding = Assert.Single(findings.Items);
        Assert.Equal("layout.box-exceeds-file", finding.RuleId);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(node.Offset, finding.Offset);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
    }

    [Fact]
    public void ATruncatedMoovIsStillWalkedForItsChildrenWithoutCascadingFindings()
    {
        var entry = Box("avc1", new byte[78], Box("avcC", new byte[7]));
        var moov = Box("moov", Box("mvhd", new byte[100]), Track(Hdlr("vide"), Stsd(entry)));
        SetSize(moov, (uint)moov.Length + 500);
        // The file is cut 40 bytes before its end, inside the avc1 entry, so every box on the path is cut off.
        var whole = Join(Ftyp(), moov);
        var data = whole.AsSpan(0, whole.Length - 40).ToArray();
        var (result, findings) = Scan(data);
        Assert.Contains("moov/trak/mdia/minf/stbl/stsd/avc1", Paths(result.Tree));
        foreach (var type in new[] { "moov", "trak", "mdia", "minf", "stbl", "stsd", "avc1" })
            Assert.Equal(BoxDisposition.TruncatedExtent, Find(result.Tree, type).Disposition);
        var finding = Assert.Single(findings.Items);
        Assert.Equal("layout.box-exceeds-file", finding.RuleId);
        AssertConsistent(result.Tree, data.Length);
    }

    [Fact]
    public void AChildThatOutgrowsItsParentIsAnInvalidExtentAndIsStillOpened()
    {
        var trak = Track(Hdlr("vide"), Stsd());
        var moov = Box("moov", Box("mvhd", new byte[100]), trak);
        // Grow the trak so it claims 200 bytes more than its parent holds.
        var trakOffset = 8 + Box("mvhd", new byte[100]).Length;
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(trakOffset), (uint)trak.Length + 200);
        var (result, findings) = Scan(Join(Ftyp(), moov, Box("mdat", new byte[8])));
        var finding = Assert.Single(findings.Items);
        Assert.Equal("layout.invalid-box-extent", finding.RuleId);
        Assert.Equal(BoxDisposition.InvalidExtent, Find(result.Tree, "trak").Disposition);
        Assert.Contains("moov/trak/mdia", Paths(result.Tree));
        Assert.Contains("mdat", Paths(result.Tree));
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
    }

    [Fact]
    public void ABoxSmallerThanItsOwnHeaderAbandonsOnlyItsRegionAndDegradesCoverage()
    {
        var bad = new byte[12];
        SetSize(bad, 4);
        "free"u8.CopyTo(bad.AsSpan(4));
        var moov = Box("moov", Box("mvhd", new byte[100]), bad, Box("udta"));
        var (result, findings) = Scan(Join(Ftyp(), moov, Box("mdat", new byte[8])));
        Assert.Equal("layout.invalid-box-extent", Assert.Single(findings.Items).RuleId);
        Assert.DoesNotContain("moov/udta", Paths(result.Tree));
        Assert.Contains("mdat", Paths(result.Tree));
        var coverage = Assert.Single(result.Coverage);
        Assert.Equal(CoverageState.Partial, coverage.State);
        Assert.Equal("structure-damaged", coverage.Reason);
    }

    [Fact]
    public void StrayBytesAtTheEndAreAFindingButNotLostCoverage()
    {
        var (result, findings) = Scan(Join(Ftyp(), [1, 2, 3, 4, 5]));
        Assert.Equal("layout.truncated-box-header", Assert.Single(findings.Items).RuleId);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
    }

    [Fact]
    public void AnExtendedHeaderThatDoesNotFitIsRecordedAsATruncatedHeaderNode()
    {
        var tail = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(tail, 1);
        "mdat"u8.CopyTo(tail.AsSpan(4));
        var (result, findings) = Scan(Join(Ftyp(), tail));
        Assert.Equal(BoxDisposition.TruncatedHeader, Find(result.Tree, "mdat").Disposition);
        Assert.Equal("layout.truncated-extended-header", Assert.Single(findings.Items).RuleId);
    }

    [Fact]
    public void ZeroSizeLargeSizeAndUuidBoxesAreDecoded()
    {
        var toEnd = Box("mdat", new byte[10]);
        SetSize(toEnd, 0);
        var large = new byte[16 + 5];
        BinaryPrimitives.WriteUInt32BigEndian(large, 1);
        "free"u8.CopyTo(large.AsSpan(4));
        BinaryPrimitives.WriteUInt64BigEndian(large.AsSpan(8), (ulong)large.Length);
        var uuid = new byte[24 + 3];
        BinaryPrimitives.WriteUInt32BigEndian(uuid, (uint)uuid.Length);
        "uuid"u8.CopyTo(uuid.AsSpan(4));
        for (var i = 0; i < 16; i++) uuid[8 + i] = (byte)(0xA0 + i);

        var (result, findings) = Scan(Join(Ftyp(), large, uuid, toEnd));
        Assert.Empty(findings.Items);
        var free = Find(result.Tree, "free");
        Assert.Equal(16, free.HeaderSize);
        Assert.Equal(5, free.PayloadSize);
        var user = Find(result.Tree, "uuid");
        Assert.Equal(24, user.HeaderSize);
        Assert.Equal("A0A1A2A3A4A5A6A7A8A9AAABACADAEAF", user.UserType);
        var mdat = Find(result.Tree, "mdat");
        Assert.True(mdat.ExtendsToEnd);
        Assert.Equal(18, mdat.AvailableSize);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
    }

    [Fact]
    public void ANestedZeroSizeBoxEndsWithItsParentAndANonPrintableTypeIsShownAsHex()
    {
        var inner = Box("free", new byte[4]);
        SetSize(inner, 0);
        var weird = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(weird, 8);
        weird[4] = 0xFF;
        weird[5] = 0x01;
        var (result, findings) = Scan(Join(Ftyp(), Box("moov", inner), weird));
        Assert.Empty(findings.Items);
        Assert.Equal(12, Find(result.Tree, "free").AvailableSize);
        Assert.Contains(result.Tree.Nodes, n => n.Type.StartsWith("0xFF01", StringComparison.Ordinal));
    }

    [Fact]
    public void FileWithoutAnyKnownTopLevelBoxIsUnconfirmedNotAnError()
    {
        var (result, findings) = Scan(Join(Box("free", new byte[10]), Box("mdat", new byte[10])));
        Assert.False(result.Recognized);
        Assert.Equal("layout.format-unconfirmed", Assert.Single(findings.Items).RuleId);
        var coverage = Assert.Single(result.Coverage);
        Assert.Equal(("format", CoverageState.Partial, "format-unconfirmed"), (coverage.Scope, coverage.State, coverage.Reason));

        var (empty, emptyFindings) = Scan([]);
        Assert.False(empty.Recognized);
        Assert.Equal("The file is empty.", Assert.Single(emptyFindings.Items).Message);
    }

    [Fact]
    public void CmafSegmentsAreRecognizedByStyp()
    {
        var (result, findings) = Scan(Join(Box("styp", "msdh\0\0\0\0"u8.ToArray()), Box("moof", Box("mfhd", new byte[8])), Box("mdat", new byte[8])));
        Assert.True(result.Recognized);
        Assert.Empty(findings.Items);
        Assert.Contains("moof/mfhd", Paths(result.Tree));
    }

    [Fact]
    public void BudgetsEndInExplicitPartialCoverageWithPointerFindings()
    {
        var boxes = Join(Ftyp(), Box("free"), Box("free"), Box("free"), Box("free"), Box("mdat"));
        var (boxLimited, boxFindings) = Scan(boxes, new BoxScanOptions(MaxBoxes: 3));
        Assert.Equal(3, boxLimited.Tree.Count);
        Assert.Equal("box-budget", Assert.Single(boxLimited.Coverage).Reason);
        Assert.Equal("limit.box-budget", Assert.Single(boxFindings.Items).RuleId);

        var deep = Join(Ftyp(), Box("moov", Box("trak", Box("mdia", Box("minf", Box("free"))))));
        var (depthLimited, depthFindings) = Scan(deep, new BoxScanOptions(MaxDepth: 1));
        Assert.DoesNotContain("moov/trak/mdia", Paths(depthLimited.Tree));
        Assert.Contains(depthLimited.Coverage, c => c.Reason == "depth-budget" && c.State == CoverageState.Partial);
        Assert.Contains(depthFindings.Items, f => f.RuleId == "limit.depth-budget");

        var (headerLimited, headerFindings) = Scan(boxes, new BoxScanOptions(MaxHeaderBytes: 1));
        Assert.Equal("header-byte-budget", Assert.Single(headerLimited.Coverage).Reason);
        Assert.Equal("limit.header-byte-budget", Assert.Single(headerFindings.Items).RuleId);
    }

    [Fact]
    public void ExhaustedTimeBudgetIsPartialAndCallerCancellationIsAnException()
    {
        var data = Join(Ftyp(), Box("free"), Box("mdat"));
        var expired = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, CancellationToken.None);
        var (result, _) = Scan(data, budget: expired);
        Assert.Equal("time-budget", Assert.Single(result.Coverage).Reason);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Scan(data, budget: AnalysisBudget.Unlimited(cancelled.Token)));
    }

    [Fact]
    public void ShortReadsFromAShrinkingSourceAreAFailureNotASilentPartial()
    {
        using var inner = new MemoryMediaSource(Join(Ftyp(), Box("free"), Box("mdat")));
        // The last box header lies in the part of the file that has "disappeared".
        using var shrinking = new ShrinkingSource(inner, inner.Length - 4);
        Assert.Throws<SourceChangedException>(() => BoxScanner.Scan(shrinking, AnalysisBudget.Unlimited(), new FindingSink()));
    }

    private sealed class ShrinkingSource(IMediaSource inner, long actualLength) : IMediaSource
    {
        public string Path => inner.Path;
        public long Length => inner.Length;
        public int Read(long offset, Span<byte> destination) =>
            offset >= actualLength ? 0 : inner.Read(offset, destination[..(int)Math.Min(destination.Length, actualLength - offset)]);
        public void Dispose() { }
    }

    [Fact]
    public void SampleEntriesAreOpenedByTheirOwnTypeAndFallBackToTheTrackHandler()
    {
        var video = Track(Hdlr("vide"), Stsd(Box("avc1", new byte[78], Box("avcC", new byte[7]), Box("colr", new byte[11]), Box("pasp", new byte[8]))));
        var audio = Track(Hdlr("soun"), Stsd(Box("mp4a", AudioPrefix(0, 0), Box("esds", new byte[12]))));
        // A mismatched handler must not make the parser mis-read the entry layout.
        var mismatched = Track(Hdlr("vide"), Stsd(Box("mp4a", AudioPrefix(0, 0), Box("esds", new byte[12]))));
        // An entry type the scanner does not know is opened according to the handler.
        var unknownVideo = Track(Hdlr("vide"), Stsd(Box("xyz1", new byte[78], Box("avcC", new byte[7]))));
        var unknownText = Track(Hdlr("text"), Stsd(Box("xyz2", new byte[20])));
        var (result, findings) = Scan(Join(Ftyp(), Box("moov", video, audio, mismatched, unknownVideo, unknownText)));
        Assert.Empty(findings.Items);
        var paths = Paths(result.Tree);
        var stsd = "moov/trak/mdia/minf/stbl/stsd/";
        Assert.Contains(stsd + "avc1/avcC", paths);
        Assert.Contains(stsd + "avc1/colr", paths);
        Assert.Contains(stsd + "avc1/pasp", paths);
        Assert.Contains(stsd + "mp4a/esds", paths);
        Assert.Contains(stsd + "xyz1/avcC", paths);
        Assert.DoesNotContain(stsd + "xyz2/avcC", paths);
        Assert.Equal(2, result.Tree.Nodes.Count(n => n.Type == "mp4a" && result.Tree.ChildCount(n.Index) == 1));
        Assert.Equal(0, result.Tree.ChildCount(Find(result.Tree, "xyz2").Index));
    }

    [Fact]
    public void AudioEntryVersionsPickTheRightPrefixIncludingTheIsoVersusQuickTimeAmbiguity()
    {
        var quickTimeV1 = Box("mp4a", AudioPrefix(1, 16), Box("wave", Box("frma", new byte[4]), Box("esds", new byte[8])));
        var isoV1 = Box("mp4a", AudioPrefix(1, 0), Box("srat", new byte[8]));
        var quickTimeV2 = Box("lpcm", AudioPrefix(2, 36), Box("chan", new byte[12]));
        var (result, findings) = Scan(Join(Ftyp(), Box("moov",
            Track(Hdlr("soun"), Stsd(quickTimeV1)), Track(Hdlr("soun"), Stsd(isoV1)), Track(Hdlr("soun"), Stsd(quickTimeV2)))));
        Assert.Empty(findings.Items);
        var paths = Paths(result.Tree);
        var stsd = "moov/trak/mdia/minf/stbl/stsd/";
        Assert.Contains(stsd + "mp4a/wave/esds", paths);
        Assert.Contains(stsd + "mp4a/srat", paths);
        Assert.Contains(stsd + "lpcm/chan", paths);
    }

    [Fact]
    public void MetaIsOpenedAsAnIsoFullBoxOrAQuickTimePlainBox()
    {
        var item = Box("\u00a9nam", Box("data", new byte[12]));
        var iso = Box("meta", new byte[4], Hdlr("mdir"), Box("ilst", item));
        var quickTime = Box("meta", Hdlr("mdta"), Box("keys", new byte[8]), Box("ilst", item));
        var (result, findings) = Scan(Join(Ftyp(), Box("moov", Box("udta", iso), Box("udta", quickTime))));
        Assert.Empty(findings.Items);
        Assert.Equal(2, result.Tree.Nodes.Count(n => n.Type == "ilst"));
        Assert.Equal(2, result.Tree.Nodes.Count(n => n.Type == "data"));
        Assert.Equal(2, result.Tree.Nodes.Count(n => n.Type == "\u00a9nam"));
    }

    [Fact]
    public void AQuickTimeUserDataTerminatorIsNotAFinding()
    {
        var udta = Box("udta", Box("free", new byte[4]), new byte[4]);
        var (result, findings) = Scan(Join(Ftyp(), Box("moov", udta)));
        Assert.Empty(findings.Items);
        Assert.Contains("moov/udta/free", Paths(result.Tree));
    }

    [Theory]
    [InlineData("avc_aac_bframes.mp4")]
    [InlineData("avc_aac_faststart.mp4")]
    [InlineData("avc_aac_quicktime.mov")]
    [InlineData("avc_fragmented.mp4")]
    [InlineData("avc_10bit_hdr10.mp4")]
    [InlineData("avc_interlaced_mbaff.mp4")]
    [InlineData("avc_vfr_gaps.mp4")]
    [InlineData("aac_only.m4a")]
    public void RealEncoderFilesTileExactlyWithNoFindingsAndFullCoverage(string name)
    {
        using var source = new FileMediaSource(TestFiles.Fixture(name));
        var budget = AnalysisBudget.Unlimited();
        var sink = new FindingSink();
        var result = BoxScanner.Scan(source, budget, sink);
        var findings = sink.Freeze();
        Assert.Empty(findings.Items);
        Assert.True(result.Recognized);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);
        AssertConsistent(result.Tree, source.Length);
        Assert.Equal(source.Length, result.Tree.TopLevel().Sum(i => result.Tree[i].AvailableSize));
        Assert.Equal(budget.ReadBytes, result.HeaderBytesRead);
        Assert.True(result.HeaderBytesRead < 64 * 1024, "a header scan must not read payloads");
        var paths = Paths(result.Tree);
        Assert.Contains("moov/trak/mdia/minf/stbl/stsd", paths);
        if (name.EndsWith(".m4a", StringComparison.Ordinal)) Assert.Contains("moov/trak/mdia/minf/stbl/stsd/mp4a/esds", paths);
        else Assert.Contains("moov/trak/mdia/minf/stbl/stsd/avc1/avcC", paths);
    }

    [Fact]
    public void FragmentedFileExposesItsFragmentStructure()
    {
        using var source = new FileMediaSource(TestFiles.Fixture("avc_fragmented.mp4"));
        var result = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), new FindingSink());
        var paths = Paths(result.Tree);
        Assert.Contains("moov/mvex/trex", paths);
        Assert.Contains("moof/traf/tfhd", paths);
        Assert.Contains("moof/traf/trun", paths);
    }

    [Theory]
    [InlineData("avc_aac_bframes.mp4")]
    [InlineData("avc_fragmented.mp4")]
    [InlineData("avc_aac_quicktime.mov")]
    public void DamagedCopiesOfRealFilesNeverThrowAndAlwaysYieldAConsistentTree(string name)
    {
        var original = TestFiles.FixtureBytes(name);
        var random = new Random(20260115);
        for (var round = 0; round < 250; round++)
        {
            var data = (byte[])original.Clone();
            switch (round % 4)
            {
                case 0:
                    data = data.AsSpan(0, random.Next(0, data.Length)).ToArray();
                    break;
                case 1:
                    for (var flips = 0; flips < 1 + round % 7; flips++) data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
                    break;
                case 2:
                    // Corrupt a size field near a box boundary: the first 4096 bytes hold most of the headers.
                    for (var flips = 0; flips < 3; flips++) data[random.Next(Math.Min(data.Length, 4096))] = (byte)random.Next(256);
                    break;
                default:
                    random.NextBytes(data.AsSpan(random.Next(data.Length / 2), Math.Min(64, data.Length / 2)));
                    break;
            }
            var (result, _) = Scan(data);
            AssertConsistent(result.Tree, data.Length);
        }
    }
}
