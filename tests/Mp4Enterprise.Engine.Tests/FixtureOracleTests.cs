using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// Every committed fixture against its manifest entry and its ffprobe oracles. The oracles are committed files, so nothing here needs
/// FFmpeg at run time; regenerating them is the job of tools\New-Fixtures.ps1.
/// </summary>
public sealed class FixtureOracleTests
{
    public static IEnumerable<object[]> FixtureNames() => TestFixtures.Manifest.Fixtures.Select(f => new object[] { f.Name });

    [Fact]
    public void ManifestListsEveryFileOfTheFolderAndEveryHashMatches()
    {
        var manifest = TestFixtures.Manifest;
        Assert.Equal(1, manifest.Schema);
        Assert.Equal(manifest.Fixtures.Length, manifest.Fixtures.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count());

        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fixture in manifest.Fixtures)
        {
            Assert.Equal(["fixture", "packets", "frames", "streams", "rawPackets"], fixture.Files.Select(f => f.Kind));
            Assert.Equal(fixture.Name, fixture.Files[0].Name);
            foreach (var file in fixture.Files)
            {
                Assert.True(listed.Add(file.Name), $"{file.Name} is listed twice");
                var path = TestFixtures.PathOf(file.Name);
                Assert.True(File.Exists(path), $"{file.Name} is listed in the manifest but missing from the folder");
                var bytes = File.ReadAllBytes(path);
                var actual = TestFixtures.Sha256(bytes);
                Assert.True(file.Bytes == bytes.Length && file.Sha256 == actual, $"{file.Name}: manifest says {file.Bytes} bytes / {file.Sha256}, the file has {bytes.Length} bytes / {actual}");
            }
        }

        var onDisk = Directory.GetFiles(TestFixtures.FolderPath)
            .Select(p => Path.GetFileName(p)!)
            .Where(n => n is not "fixtures-manifest.json" and not "fixtures-provenance.txt")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(listed.Order(StringComparer.Ordinal), onDisk);
    }

    [Fact]
    public void ProvenanceRecordsTheSameHashesAsTheManifest()
    {
        var recorded = File.ReadAllLines(TestFixtures.PathOf("fixtures-provenance.txt"))
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("sha256 ", StringComparison.Ordinal))
            .Select(l => l["sha256 ".Length..].Split("  ", 2))
            .ToDictionary(p => p[1], p => p[0], StringComparer.Ordinal);
        var expected = TestFixtures.Manifest.Fixtures.SelectMany(f => f.Files).ToDictionary(f => f.Name, f => f.Sha256, StringComparer.Ordinal);
        Assert.Equal(expected.OrderBy(kv => kv.Key, StringComparer.Ordinal), recorded.OrderBy(kv => kv.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void FixturesThatAreNotPlainRealEncoderOutputSayWhy()
    {
        var synthetic = TestFixtures.Manifest.Fixtures.Where(f => f.IsSynthetic).Select(f => f.Name).Order(StringComparer.Ordinal);
        Assert.Equal(["aac_he_esds.mp4", "avc_10bit_hdr10.mp4", "avc_aac_multi_mdat.mp4", "avc_resolution_change.mp4"], synthetic);
        Assert.All(TestFixtures.Manifest.Fixtures, f => Assert.False(string.IsNullOrWhiteSpace(f.Role)));
        Assert.All(TestFixtures.Manifest.Fixtures, f => Assert.NotEmpty(f.Commands));
        Assert.Contains("SYNTHETIC mastering metadata", File.ReadAllText(TestFixtures.PathOf("fixtures-provenance.txt")), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void ScannerFindsNothingAboveTheManifestLimitAndTheTopLevelBoxesTileTheFile(string name)
    {
        var fixture = TestFixtures.Get(name);
        using var source = new FileMediaSource(TestFixtures.PathOf(name));
        var sink = new FindingSink();
        var result = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), sink);

        var limit = Enum.Parse<Severity>(fixture.MustNotFire.SeverityAbove);
        var offending = sink.Freeze().Items
            .Where(f => f.Severity > limit || fixture.MustNotFire.RuleIds.Contains(f.RuleId))
            .Select(f => $"{f.RuleId} ({f.Severity}): {f.Message}")
            .ToArray();
        Assert.Empty(offending);
        Assert.True(result.Recognized);
        Assert.Equal(CoverageState.Complete, Assert.Single(result.Coverage).State);

        var expectedOffset = 0L;
        var types = new List<string>();
        foreach (var index in result.Tree.TopLevel())
        {
            var node = result.Tree[index];
            Assert.Equal(expectedOffset, node.Offset);
            expectedOffset = node.End;
            types.Add(node.Type);
        }

        Assert.Equal(source.Length, expectedOffset);
        Assert.Equal(fixture.Facts.TopLevelBoxes, types);
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void EveryTrackHasASampleTableAndTheTrackCountEqualsTheOracleStreamCount(string name)
    {
        var fixture = TestFixtures.Get(name);
        using var json = TestFixtures.ReadStreamsJson(fixture.FileOfKind("streams"));
        var oracleStreams = json.RootElement.GetProperty("streams").GetArrayLength();

        using var source = new FileMediaSource(TestFixtures.PathOf(name));
        var tree = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), new FindingSink()).Tree;
        int tracks;
        var moov = tree.FindChild(-1, "moov");
        if (moov >= 0)
        {
            var traks = tree.FindChildren(moov, "trak").ToArray();
            Assert.All(traks, trak => Assert.True(Descend(tree, trak, "mdia", "minf", "stbl") >= 0, $"{name}: a trak has no mdia/minf/stbl"));
            tracks = traks.Length;
        }
        else
        {
            // A media segment has no moov: its tracks are the traf boxes of its first moof.
            tracks = tree.FindChildren(tree.Nodes.First(n => n.Type == "moof").Index, "traf").Count();
        }

        Assert.Equal(oracleStreams, tracks);
        Assert.Equal(oracleStreams, fixture.Facts.Streams.Length);
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void SampleTablesAgreeWithTheRawFfprobeOracle(string name)
    {
        var fixture = TestFixtures.Get(name);
        var samples = Mp4TableReader.Read(fixture.OracleBytes());
        var rows = TestFixtures.ReadPackets(fixture.FileOfKind("rawPackets"));
        Assert.Equal(rows.Count, samples.Count);

        foreach (var stream in fixture.Facts.Streams)
        {
            var expected = rows.Where(r => r.Stream == stream.Index).ToArray();
            var actual = samples.Where(s => s.Track == stream.Index).ToArray();
            Assert.Equal(stream.RawPackets, expected.Length);
            Assert.Equal(expected.Length, actual.Length);

            // Positions, sizes and key flags must match exactly, and so must durations and timestamps up to a constant shift per track
            // (FFmpeg re-bases a track with negative composition offsets). The one duration exception is a final sample whose stts delta
            // is 0: ffprobe derives a duration for it from the stream duration (mov.c mov_finalize_packet; 280000 for the trailing gap cue
            // of avc_mov_text.mp4).
            long? dtsShift = null;
            long? ptsShift = null;
            for (var i = 0; i < actual.Length; i++)
            {
                var row = expected[i];
                var sample = actual[i];
                var where = $"{name}, stream {stream.Index}, sample {i}";
                Assert.True(row.Pos == sample.Offset, $"{where}: oracle pos {row.Pos}, table offset {sample.Offset}");
                Assert.True(row.Size == sample.Size, $"{where}: oracle size {row.Size}, table size {sample.Size}");
                Assert.True(row.Duration == sample.Duration || (i == actual.Length - 1 && sample.Duration == 0), $"{where}: oracle duration {row.Duration}, table duration {sample.Duration}");
                Assert.True(row.IsKey == sample.IsSync, $"{where}: oracle flags '{row.Flags}', table sync {sample.IsSync}");
                dtsShift ??= row.Dts - sample.Dts;
                ptsShift ??= row.Pts - sample.Cts;
                Assert.True(row.Dts - sample.Dts == dtsShift, $"{where}: dts {row.Dts} vs table {sample.Dts}, expected a constant shift of {dtsShift}");
                Assert.True(row.Pts - sample.Cts == ptsShift, $"{where}: pts {row.Pts} vs table {sample.Cts}, expected a constant shift of {ptsShift}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void ManifestFactsAgreeWithTheCommittedOracleFiles(string name)
    {
        var fixture = TestFixtures.Get(name);
        using var json = TestFixtures.ReadStreamsJson(fixture.FileOfKind("streams"));
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var packets = TestFixtures.ReadPackets(fixture.FileOfKind("packets"));
        var rawPackets = TestFixtures.ReadPackets(fixture.FileOfKind("rawPackets"));
        Assert.Equal(streams.Length, fixture.Facts.Streams.Length);

        for (var i = 0; i < streams.Length; i++)
        {
            var fact = fixture.Facts.Streams[i];
            var stream = streams[i];
            Assert.Equal(i, fact.Index);
            Assert.Equal(i, stream.GetProperty("index").GetInt32());
            Assert.Equal(fact.CodecType, Text(stream, "codec_type"));
            Assert.Equal(fact.CodecName, Text(stream, "codec_name"));
            Assert.Equal(fact.CodecTag, Text(stream, "codec_tag_string"));
            Assert.Equal(fact.Packets, packets.Count(p => p.Stream == i));
            Assert.Equal(fact.RawPackets, rawPackets.Count(p => p.Stream == i));
            Assert.True(fact.RawPackets >= fact.Packets, "an edit list can only trim samples, never add any");
            if (fact.CodecType == "video")
            {
                Assert.Equal(fact.Width, stream.GetProperty("width").GetInt32());
                Assert.Equal(fact.Height, stream.GetProperty("height").GetInt32());
            }

            if (fact.CodecType == "audio")
            {
                Assert.Equal(fact.SampleRate, int.Parse(Text(stream, "sample_rate")!, System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(fact.Channels, stream.GetProperty("channels").GetInt32());
            }
        }
    }

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void OracleSourceAndPositionBaseDescribeHowTheOraclesWereProduced(string name)
    {
        var fixture = TestFixtures.Get(name);
        Assert.Equal(name, fixture.OracleSource[^1]);
        if (fixture.Container == "segment")
        {
            var init = Assert.Single(fixture.OracleSource, source => source != name);
            Assert.Equal(new FileInfo(TestFixtures.PathOf(init)).Length, fixture.PositionBase);
            Assert.Equal("init", TestFixtures.Get(init).Container);
        }
        else
        {
            Assert.Equal([name], fixture.OracleSource);
            Assert.Equal(0, fixture.PositionBase);
        }
    }

    // FindChild(-1, ...) means "top level", so a missing intermediate box must stop the descent instead of being passed on.
    private static int Descend(BoxTree tree, int parent, params string[] path)
    {
        foreach (var type in path)
        {
            parent = tree.FindChild(parent, type);
            if (parent < 0) return -1;
        }

        return parent;
    }

    private static string? Text(System.Text.Json.JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.GetString() : null;
}
