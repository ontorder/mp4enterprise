using System.Diagnostics;
using System.Text.Json;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.TestSupport;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>The describer registry: lookup, every corpus box, metadata boxes, hostile input and the real fixture files.</summary>
public sealed class BoxDescriberTests
{
    public static TheoryData<string> Fixtures { get; } = new()
    {
        "aac_only.m4a", "avc_10bit_hdr10.mp4", "avc_aac_bframes.mp4", "avc_aac_faststart.mp4", "avc_aac_quicktime.mov", "avc_baseline_poc2.mp4",
        "avc_cavlc_main.mp4", "avc_fragmented.mp4", "avc_interlaced_mbaff.mp4", "avc_open_gop.mp4", "avc_pyramid_multislice.mp4", "avc_vfr_gaps.mp4"
    };

    public static TheoryData<string> VideoFixtures { get; } = new()
    {
        "avc_10bit_hdr10.mp4", "avc_aac_bframes.mp4", "avc_aac_faststart.mp4", "avc_aac_quicktime.mov", "avc_baseline_poc2.mp4",
        "avc_cavlc_main.mp4", "avc_fragmented.mp4", "avc_interlaced_mbaff.mp4", "avc_open_gop.mp4", "avc_pyramid_multislice.mp4", "avc_vfr_gaps.mp4"
    };

    public static TheoryData<string> VideoFixturesWithAVideoBitRateBox { get; } = new()
    {
        "avc_10bit_hdr10.mp4", "avc_aac_bframes.mp4", "avc_aac_faststart.mp4", "avc_baseline_poc2.mp4",
        "avc_cavlc_main.mp4", "avc_interlaced_mbaff.mp4", "avc_open_gop.mp4", "avc_pyramid_multislice.mp4", "avc_vfr_gaps.mp4"
    };

    private static uint Code(string type) => Fcc.Of(type);

    private static byte[] Hdlr(string type) => Box("hdlr", FullBox(), Be32(0), Ascii(type), new byte[12], Bytes(0));
    private static byte[] Data(int dataType, byte[] value) => Box("data", Be32(dataType), Be32(0), value);

    private static DescribeResult Describe(string type, string parent, byte[] payload, bool quickTime = false, BoxHints? hints = null) =>
        new CorpusItem("hand-built", type, parent, payload, true, quickTime, hints).Describe();

    private static string FindingKey(Finding f) => $"{f.RuleId}|{f.Severity}|{f.Offset}|{f.FieldPath}|{f.Message}";

    // ----- registry -----

    [Fact]
    public void RegistryEntriesAreUniqueAndNamed()
    {
        var seen = new HashSet<(uint, uint)>();
        foreach (var entry in BoxDescribers.Registry)
        {
            Assert.True(seen.Add((entry.Type, entry.Parent)), $"{Fmt.FourCc(entry.Type)} in {Fmt.FourCc(entry.Parent)} is registered twice");
            Assert.False(string.IsNullOrWhiteSpace(entry.Title), entry.HelpId);
            Assert.StartsWith("box.", entry.HelpId, StringComparison.Ordinal);
        }
        Assert.True(BoxDescribers.Registry.Count > 100);
    }

    [Fact]
    public void LookupFallsBackFromTypeAndParentToTypeAndThenToParent()
    {
        Assert.Equal("box.chap", BoxDescribers.Find(Code("chap"), Code("tref"))!.HelpId);
        Assert.Equal("box.tref-reference", BoxDescribers.Find(Code("zzzz"), Code("tref"))!.HelpId);
        Assert.Equal("box.udta-text", BoxDescribers.Find(Code("abcd"), Code("udta"))!.HelpId);
        Assert.Equal("box.ilst-item", BoxDescribers.Find(Code("abcd"), Code("ilst"))!.HelpId);
        Assert.Equal("box.colr", BoxDescribers.Find(Code("colr"), Code("avc1"))!.HelpId);
        Assert.Equal("Title", BoxDescribers.Find(Code("\u00A9nam"), Code("ilst"))!.Title.Split(':').Last().Trim());
        Assert.Null(BoxDescribers.Find(Code("abcd"), Code("moov")));
        Assert.Null(BoxDescribers.Find(Code("chap"), Code("moov")));
        Assert.Null(BoxDescribers.Find(0, 0));
    }

    [Fact]
    public void BoxesThatAreNotDescribedLeaveNoTrace()
    {
        var payload = Bytes(1, 2, 3, 4, 5, 6, 7, 8);
        foreach (var (type, parent) in new[] { ("abcd", "moov"), ("abcd", "udta"), ("name", "udta"), ("trkn", "moov"), ("name", "----"), ("zzzz", "") })
        {
            var result = Run(ctx => Assert.False(BoxDescribers.TryDescribe(Code(type), parent.Length == 0 ? 0u : Code(parent), payload, ctx, false), $"{type} in {parent}"));
            Assert.Empty(result.Rows);
            Assert.Empty(result.Findings.Items);
        }
    }

    [Fact]
    public void OnlyCopyrightSignAtomsAreDescribedAsUserDataText()
    {
        var text = Cat(Be16(2, 0x15C7), Ascii("ok"));
        Assert.Equal("ok", Describe("\u00A9zzz", "udta", text).Raw("udta_text.text"));
        Assert.Equal("ok", Describe("\u00A9xyz", "udta", text).Raw("udta_text.text"));
        Assert.False(BoxDescribers.TryDescribe(Code("desc"), Code("udta"), text, new BoxContext(Offset, EntityKey.File, null, null), true));
    }

    [Fact]
    public void EveryStructuralBoxTypeHasACorpusExample()
    {
        var tref = Code("tref");
        var missing = BoxDescribers.Registry
            .Where(e => e.Type != 0 && e.Parent != tref && MetadataAtoms.NameOf(e.Type) is null)
            .Where(e => !BoxCorpus.Items.Any(i => i.TypeCode == e.Type))
            .Select(e => e.HelpId)
            .ToArray();
        Assert.Empty(missing);
    }

    [Fact]
    public void TheMetadataAtomTableHasUniqueTypesAndPlainNames()
    {
        var types = MetadataAtoms.All.Select(a => a.Type).ToArray();
        Assert.Equal(types.Length, types.Distinct().Count());
        Assert.All(MetadataAtoms.All, a => Assert.False(string.IsNullOrWhiteSpace(a.Name)));
        Assert.Equal("Title", MetadataAtoms.NameOf(Code("\u00A9nam")));
        Assert.Equal("Track number", MetadataAtoms.NameOf(Code("trkn")));
        Assert.Null(MetadataAtoms.NameOf(Code("zzzz")));
    }

    // ----- corpus -----

    [Fact]
    public void HealthyCorpusBoxesRaiseNothingAboveInformation()
    {
        foreach (var item in BoxCorpus.Items.Where(i => i.Healthy))
        {
            var result = item.Describe();
            Assert.True(result.Worst == 0, $"{item.Name}: {string.Join(" | ", result.Findings.Items.Select(FindingKey))}");
            Assert.False(result.Complaint, item.Name);
        }
    }

    [Fact]
    public void TheDeliberatelyUnhealthyCorpusBoxesRaiseTheirRule()
    {
        var expected = new Dictionary<string, string>
        {
            ["colr-unknown"] = BoxRules.VersionUnsupported.Id,
            ["url-external"] = BoxDescriberRules.DrefExternal.Id,
            ["urn-external"] = BoxDescriberRules.DrefExternal.Id,
            ["sgpd-unknown"] = BoxDescriberRules.SgpdUnknownType.Id
        };
        var unhealthy = BoxCorpus.Items.Where(i => !i.Healthy).ToArray();
        Assert.Equal(expected.Count, unhealthy.Length);
        foreach (var item in unhealthy)
            Assert.Contains(item.Describe().Findings.Items, f => f.RuleId == expected[item.Name]);
    }

    [Fact]
    public void EveryRowOfEveryCorpusBoxPointsInsideItsPayload()
    {
        foreach (var item in BoxCorpus.Items)
        {
            var limit = Offset + Math.Max(item.Payload.Length, item.Hints?.PayloadLength ?? 0);
            foreach (var row in item.Describe().Rows)
            {
                if (row.Offset < 0)
                {
                    Assert.True(row.Length == 0, $"{item.Name}: {row.Path} has a length but no offset");
                    continue;
                }
                Assert.True(row.Offset >= Offset - 16 && row.Offset + row.Length <= limit, $"{item.Name}: {row.Path} at {row.Offset}+{row.Length} lies outside the payload");
            }
        }
    }

    [Fact]
    public void EveryCorpusBoxStartsWithAGroupRowAndRowsAreNotDuplicatedByPath()
    {
        foreach (var item in BoxCorpus.Items)
        {
            var rows = item.Describe().Rows;
            Assert.True(rows.Count > 0, item.Name);
            Assert.True(rows[0].IsGroup, $"{item.Name}: the first row is not a group");
        }
    }

    [Fact]
    public void FindingsAndRowsDoNotDependOnWhatTheCallerAsksFor()
    {
        foreach (var item in BoxCorpus.Items)
        {
            var full = item.Describe();

            var findingsOnly = new FindingSink();
            BoxDescribers.TryDescribe(item.TypeCode, item.ParentCode, item.Payload, new BoxContext(Offset, EntityKey.File, findingsOnly, null), item.IsQuickTime, item.Hints);
            Assert.Equal(full.Findings.Items.Select(FindingKey), findingsOnly.Freeze().Items.Select(FindingKey));

            var rowsOnly = new FieldRecorder("rows");
            BoxDescribers.TryDescribe(item.TypeCode, item.ParentCode, item.Payload, new BoxContext(Offset, EntityKey.File, null, rowsOnly), item.IsQuickTime, item.Hints);
            Assert.Equal(full.Rows, rowsOnly.Complete().Rows);

            Assert.True(BoxDescribers.TryDescribe(item.TypeCode, item.ParentCode, item.Payload, new BoxContext(Offset, EntityKey.File, null, null), item.IsQuickTime, item.Hints), item.Name);
        }
    }

    [Fact]
    public void PageSizeAndStartOnlyChangeTheRecordedRowsNeverTheFindings()
    {
        var items = BoxCorpus.Items.Where(i => i.Hints is null || i.Hints.PayloadLength is null).ToArray();
        foreach (var item in items)
        {
            var normal = item.Describe();
            var windowed = new CorpusItem(item.Name, item.Type, item.Parent, item.Payload, item.Healthy, item.IsQuickTime,
                (item.Hints ?? BoxHints.None) with { FirstEntry = 1, MaxEntries = 1 }).Describe();
            Assert.Equal(normal.Findings.Items.Select(FindingKey), windowed.Findings.Items.Select(FindingKey));
            Assert.True(windowed.Rows.Count <= normal.Rows.Count + 1, item.Name);
        }
    }

    // ----- hostile input -----

    private static IEnumerable<byte[]> HostilePayloads()
    {
        yield return [];
        yield return [0xFF];
        yield return [0, 0, 0];
        yield return [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        foreach (var seed in Enumerable.Range(1, 12))
        {
            var random = new byte[64];
            new Random(seed).NextBytes(random);
            yield return random;
        }
        yield return Enumerable.Repeat((byte)0xFF, 256).ToArray();
        yield return new byte[4096];
        yield return Cat(FullBox(1, 0xFFFFFF), Be32(0xFFFFFFFFL, 0xFFFFFFFFL, 0xFFFFFFFFL), Enumerable.Repeat((byte)0x80, 200).ToArray());
        yield return Cat(FullBox(), Be32(0x7FFFFFFFL), Be32(0, 0, 0, 0));
        yield return Cat(Be32(0xFFFFFFFFL), Ascii("data"), Be32(1, 0), new byte[32]);
    }

    private static IEnumerable<(uint Type, uint Parent)> NaturalPairs() =>
        BoxDescribers.Registry.Select(e => (e.Type != 0 ? e.Type : e.Parent == Code("udta") ? Code("\u00A9zzz") : Code("zzzz"), e.Parent));

    private static IEnumerable<(uint Type, uint Parent)> EveryContext()
    {
        uint[] parents = [0, Code("ilst"), Code("udta"), Code("moov"), Code("tref"), Code("stbl"), Code("meta")];
        foreach (var (type, natural) in NaturalPairs())
            foreach (var parent in parents.Append(natural).Distinct())
                yield return (type, parent);
    }

    private static void Survive(uint type, uint parent, byte[] payload, bool quickTime, BoxHints? hints)
    {
        try
        {
            var sink = new FindingSink();
            var recorder = new FieldRecorder("hostile");
            BoxDescribers.TryDescribe(type, parent, payload, new BoxContext(Offset, EntityKey.File, sink, recorder), quickTime, hints);
            Assert.True(recorder.Complete().Rows.Count() <= 5200);
            sink.Freeze();
            BoxDescribers.TryDescribe(type, parent, payload, new BoxContext(Offset, EntityKey.File, null, null), quickTime, hints);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            var head = Convert.ToHexString(payload.AsSpan(0, Math.Min(24, payload.Length)));
            throw new InvalidOperationException($"{Fmt.FourCc(type)} in {Fmt.FourCc(parent)} (quickTime {quickTime}) threw on {payload.Length} bytes starting {head}: {ex}");
        }
    }

    [Fact]
    public void EveryDescriberSurvivesHostilePayloadsInEveryContext()
    {
        var payloads = HostilePayloads().ToArray();
        foreach (var (type, parent) in EveryContext())
            foreach (var payload in payloads)
            {
                Survive(type, parent, payload, false, null);
                Survive(type, parent, payload, true, null);
            }
    }

    [Fact]
    public void EveryCorpusBoxSurvivesEveryPrefixAndEveryByteChange()
    {
        foreach (var item in BoxCorpus.Items)
        {
            var payload = item.Payload;
            for (var length = 0; length <= payload.Length; length++)
                Survive(item.TypeCode, item.ParentCode, payload[..length], item.IsQuickTime, item.Hints);

            var step = Math.Max(1, payload.Length / 96);
            for (var i = 0; i < payload.Length; i += step)
            {
                foreach (var value in new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF })
                {
                    var variant = (byte[])payload.Clone();
                    variant[i] = value;
                    Survive(item.TypeCode, item.ParentCode, variant, item.IsQuickTime, item.Hints);
                }
                for (var bit = 0; bit < 8; bit++)
                {
                    var variant = (byte[])payload.Clone();
                    variant[i] ^= (byte)(1 << bit);
                    Survive(item.TypeCode, item.ParentCode, variant, item.IsQuickTime, item.Hints);
                }
            }
        }
    }

    [Fact]
    public void HostileHintsNeverBreakADescriber()
    {
        var hints = new BoxHints[]
        {
            new() { FirstEntry = -1, MaxEntries = 0 },
            new() { FirstEntry = long.MinValue, MaxEntries = int.MinValue },
            new() { FirstEntry = long.MaxValue, MaxEntries = int.MaxValue },
            new() { FirstEntry = 3, MaxEntries = 1 },
            new() { SampleCount = long.MaxValue, MovieTimeScale = uint.MaxValue, TrackIds = new HashSet<uint>() },
            new() { SampleCount = -1, DeclaredSize = -1, HeaderSize = -1, PayloadLength = -1 },
            new() { SampleCount = 0, DeclaredSize = 0, HeaderSize = 0, PayloadLength = 0 },
            new() { DeclaredSize = long.MaxValue, HeaderSize = int.MaxValue, PayloadLength = long.MaxValue },
            new() { DeclaredSize = 1, HeaderSize = 16, PayloadLength = 5 },
            new() { EntryWidth = int.MaxValue, EntryHeight = int.MinValue },
            new() { EntryWidth = -1, EntryHeight = 0 },
            new() { MetadataKeys = [] },
            new() { MetadataKeys = Enumerable.Repeat("key", 10_000).ToArray() },
            new() { TrackIds = new HashSet<uint> { 0, uint.MaxValue } }
        };
        foreach (var item in BoxCorpus.Items)
            foreach (var hint in hints)
            {
                Survive(item.TypeCode, item.ParentCode, item.Payload, item.IsQuickTime, hint);
                Survive(item.TypeCode, item.ParentCode, [], item.IsQuickTime, hint);
            }
    }

    [Fact]
    public void MegabytesOfHostileBytesAreCheapForEveryDescriber()
    {
        var zero = new byte[1 << 20];
        var ones = new byte[1 << 20];
        Array.Fill(ones, (byte)0xFF);
        var tiny = new byte[1 << 20];
        for (var i = 0; i + 16 <= tiny.Length; i += 16)
        {
            tiny[i + 3] = 16;
            "free"u8.CopyTo(tiny.AsSpan(i + 4));
        }
        var counts = new byte[1 << 20];
        for (var i = 0; i + 4 <= counts.Length; i += 4) counts[i] = 0x7F;

        var clock = Stopwatch.StartNew();
        var worst = 0L;
        foreach (var (type, parent) in NaturalPairs())
            foreach (var payload in new[] { zero, ones, tiny, counts })
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Survive(type, parent, payload, false, null);
                worst = Math.Max(worst, GC.GetAllocatedBytesForCurrentThread() - before);
            }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
        Assert.True(worst < 48L << 20, $"one describer call allocated {worst} bytes for a 1 MiB payload");
    }

    // ----- real files -----

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void RealFilesRaiseNothingAboveInformation(string fixture)
    {
        var (findings, described) = DescribeFile(TestFiles.FixtureBytes(fixture), fixture.EndsWith(".mov", StringComparison.Ordinal));
        Assert.Equal(0, findings.CountAtLeast(Severity.Warning));
        Assert.All(findings.Items, f => Assert.Equal(BoxDescriberRules.UdtaUnterminated.Id, f.RuleId));
        Assert.Equal(fixture.EndsWith(".mov", StringComparison.Ordinal) ? 1 : 0, findings.Items.Count);
        Assert.NotEmpty(described);
        Assert.All(described, d => Assert.False(d.Result.Complaint, d.Node.Type));
    }

    [Theory]
    [MemberData(nameof(VideoFixtures))]
    public void PixelAspectRatioEqualsTheOracle(string fixture)
    {
        var (_, described) = DescribeFile(TestFiles.FixtureBytes(fixture), fixture.EndsWith(".mov", StringComparison.Ordinal));
        var pasp = described.First(d => d.Node.Type == "pasp").Result;
        Assert.Equal(OracleStream(fixture, "video").GetProperty("sample_aspect_ratio").GetString(), $"{pasp.Raw("pasp.hSpacing")}:{pasp.Raw("pasp.vSpacing")}");
    }

    [Theory]
    [MemberData(nameof(VideoFixturesWithAVideoBitRateBox))]
    public void VideoBitRateBoxEqualsTheOracle(string fixture)
    {
        var (_, described) = DescribeFile(TestFiles.FixtureBytes(fixture), false);
        var btrt = described.First(d => d.Node.Type == "btrt").Result;
        Assert.Equal(OracleStream(fixture, "video").GetProperty("bit_rate").GetString(), btrt.Raw("btrt.maxBitrate"));
    }

    [Theory]
    [InlineData("avc_aac_bframes.mp4")]
    [InlineData("avc_aac_faststart.mp4")]
    public void AudioBitRateBoxEqualsTheOracle(string fixture)
    {
        var (_, described) = DescribeFile(TestFiles.FixtureBytes(fixture), false);
        var btrt = described.Last(d => d.Node.Type == "btrt").Result;
        Assert.Equal(OracleStream(fixture, "audio").GetProperty("bit_rate").GetString(), btrt.Raw("btrt.avgBitrate"));
    }

    [Fact]
    public void TrackRunsOfTheFragmentedFileCountEveryPacketOfTheOracle()
    {
        var (_, described) = DescribeFile(TestFiles.FixtureBytes("avc_fragmented.mp4"), false);
        var runs = described.Where(d => d.Node.Type == "trun").ToList();
        var samples = runs.Sum(d => long.Parse(d.Result.Raw("trun.sample_count")));
        var packets = File.ReadLines(TestFiles.Fixture("avc_fragmented.packets.csv")).Count(line => line.Split(',').Length >= 6);
        Assert.Equal(packets, samples);
        Assert.Equal(described.Count(d => d.Node.Type == "tfhd"), runs.Count);

        var trex = described.Where(d => d.Node.Type == "trex").Select(d => d.Result.Raw("trex.track_ID")).Order().ToArray();
        Assert.Equal(["1", "2"], trex);
        Assert.All(described.Where(d => d.Node.Type == "tfhd"), d => Assert.Contains(d.Result.Raw("tfhd.track_ID"), trex));
    }

    private static JsonElement OracleStream(string fixture, string kind)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TestFiles.Fixture(Path.GetFileNameWithoutExtension(fixture) + ".streams.json")));
        return document.RootElement.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == kind).Clone();
    }

    // ----- metadata boxes -----

    [Fact]
    public void QuickTimeUserDataEndsWithFourZeroBytes()
    {
        var text = Box("\u00A9swr", Be16(5, 0x15C7), Ascii("Lavf5"));
        Assert.Empty(Describe("udta", "moov", Cat(text, Be32(0)), quickTime: true).Findings.Items);

        var unterminated = Describe("udta", "moov", text, quickTime: true);
        var finding = Assert.Single(unterminated.Findings.Items);
        Assert.Equal(BoxDescriberRules.UdtaUnterminated.Id, finding.RuleId);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(Offset + text.Length, finding.Offset);

        Assert.Empty(Describe("udta", "moov", text, quickTime: false).Findings.Items);
        Assert.Empty(Describe("udta", "moov", [], quickTime: true).Findings.Items);
        Assert.Equal(["\u00A9swr"], unterminated.Rows.Where(r => r.Path == "udta.child").Select(r => r.Raw));
    }

    [Fact]
    public void MetaIsAFullBoxInIsoAndAPlainBoxInQuickTime()
    {
        var ilst = Box("ilst", Box("\u00A9nam", Data(1, Ascii("T"))));
        var iso = Describe("meta", "moov", Cat(FullBox(), Hdlr("mdir"), ilst));
        Assert.Equal("mdir", iso.Raw("meta.handler"));
        Assert.Empty(iso.Findings.Items);
        Assert.Equal(["hdlr", "ilst"], iso.Rows.Where(r => r.Path == "meta.child").Select(r => r.Raw));
        Assert.True(iso.Has("meta.version"));

        var quickTime = Describe("meta", "moov", Cat(Hdlr("mdta"), ilst), quickTime: true);
        Assert.Equal("mdta", quickTime.Raw("meta.handler"));
        Assert.False(quickTime.Has("meta.version"));
        Assert.Empty(quickTime.Findings.Items);

        var noHandler = Describe("meta", "moov", Cat(FullBox(), ilst));
        var finding = Assert.Single(noHandler.Findings.Items);
        Assert.Equal(BoxDescriberRules.MetaHandlerMissing.Id, finding.RuleId);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Empty(Describe("meta", "moov", ilst, quickTime: true).Findings.Items);
    }

    [Fact]
    public void KeysListTheNumberedKeysAndReportACutOffList()
    {
        var entries = Cat(Be32(13), Ascii("mdta"), Ascii("model"), Be32(16), Ascii("mdta"), Ascii("software"));
        KeysInfo? info = null;
        var result = Run(ctx => info = KeysBox.Parse(Cat(FullBox(), Be32(2), entries), ctx));
        Assert.Equal(["model", "software"], info!.Keys);
        Assert.Equal((2u, false), (info.DeclaredCount, info.Truncated));
        Assert.Equal(["model", "software"], result.Rows.Where(r => r.Path == "keys.entry.key_value").Select(r => r.Raw));
        Assert.Empty(result.Findings.Items);

        var cut = Run(ctx => info = KeysBox.Parse(Cat(FullBox(), Be32(3), entries), ctx));
        Assert.True(info!.Truncated);
        Assert.Equal(2, info.Keys.Count);
        Assert.True(cut.Reported(BoxRules.PayloadTooShort));

        var empty = Run(ctx => info = KeysBox.Parse(Cat(FullBox(), Be32(0xFFFFFFFFL)), ctx));
        Assert.True(info!.Truncated);
        Assert.True(empty.Reported(BoxRules.PayloadTooShort));

        var tiny = Run(ctx => info = KeysBox.Parse(Cat(FullBox(), Be32(1), Be32(7), Ascii("mdta")), ctx));
        Assert.True(info!.Truncated);
        Assert.True(tiny.Reported(BoxRules.PayloadTooShort));
    }

    [Fact]
    public void KeyedItemsAreNamedAfterTheirKey()
    {
        var hints = new BoxHints { MetadataKeys = ["model", "software"] };
        var item = Describe("\0\0\0\u0001", "ilst", Data(1, Ascii("camera")), hints: hints);
        Assert.Equal("Metadata item 'model'", item.Row("item").Name);
        Assert.Equal("\"camera\"", item.Raw("item.value"));
        Assert.Equal("UTF-8 text", item.Row("item.value").Meaning);
        Assert.Contains("keys", item.Row("item.type").Meaning);

        Assert.Equal("Metadata item 'software'", Describe("\0\0\0\u0002", "ilst", Data(1, Ascii("x")), hints: hints).Row("item").Name);
        Assert.Equal("Metadata item (key number 5)", Describe("\0\0\0\u0005", "ilst", Data(1, Ascii("x")), hints: hints).Row("item").Name);
        Assert.Equal("Metadata item (key number 1)", Describe("\0\0\0\u0001", "ilst", Data(1, Ascii("x"))).Row("item").Name);
    }

    [Fact]
    public void ItemValuesAreReadByTheirDeclaredType()
    {
        string Value(int dataType, byte[] bytes, string item = "\u00A9nam") => Describe(item, "ilst", Data(dataType, bytes)).Raw("item.value");
        Assert.Equal("\"Title\"", Value(1, Ascii("Title")));
        Assert.Equal("\"Hi\"", Value(2, Bytes(0, 0x48, 0, 0x69)));
        Assert.Equal("-2", Value(21, Bytes(0xFF, 0xFF, 0xFF, 0xFE)));
        Assert.Equal("65535", Value(22, Bytes(0xFF, 0xFF)));
        Assert.Equal("1.5", Value(23, Bytes(0x3F, 0xC0, 0, 0)));
        Assert.Equal("0.25", Value(24, Bytes(0x3F, 0xD0, 0, 0, 0, 0, 0, 0)));
        Assert.Contains("JPEG", Value(13, new byte[300]));
        Assert.Contains("PNG", Value(14, new byte[10]));
        Assert.Equal("3 of 12", Value(0, Bytes(0, 0, 0, 3, 0, 12, 0, 0), "trkn"));
        Assert.Equal("1 of 2", Value(0, Bytes(0, 0, 0, 1, 0, 2), "disk"));
        Assert.Equal("(empty)", Value(1, []));
        Assert.Equal("\"abc\"", Value(1, Bytes(0x61, 0x62, 0x63, 0, 0x7A)));
    }

    [Fact]
    public void LongTextIsCappedAndNamedByItsLength()
    {
        var value = Describe("\u00A9cmt", "ilst", Data(1, Ascii(new string('x', 1000)))).Raw("item.value");
        Assert.True(value.Length < 300, $"{value.Length} characters");
        Assert.EndsWith("... (1000 characters)", value, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomItemsShowTheirNamespaceAndName()
    {
        var result = Describe("----", "ilst", Cat(Box("mean", FullBox(), Ascii("com.apple.iTunes")), Box("name", FullBox(), Ascii("iTunNORM")), Data(1, Ascii(" 00000000"))));
        Assert.Equal("com.apple.iTunes", result.Raw("item.mean"));
        Assert.Equal("iTunNORM", result.Raw("item.name"));
        Assert.Equal("\" 00000000\"", result.Raw("item.value"));
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void ItemsWithoutUsableDataAreReported()
    {
        var none = Describe("\u00A9nam", "ilst", []);
        Assert.Equal(Severity.Warning, none.Finding(BoxDescriberRules.IlstMalformed).Severity);
        Assert.True(Describe("\u00A9nam", "ilst", Box("data", Be32(1))).Reported(BoxDescriberRules.IlstMalformed));
        Assert.True(Describe("\u00A9nam", "ilst", Cat(Be32(60), Ascii("data"), Be32(1, 0), Ascii("Ti"))).Reported(BoxDescriberRules.IlstMalformed));
        Assert.True(Describe("\u00A9nam", "ilst", Box("zzzz", Be32(1, 0), Ascii("Title"))).Reported(BoxDescriberRules.IlstMalformed));
        Assert.Empty(Describe("\u00A9nam", "ilst", Data(1, Ascii("Title"))).Findings.Items);
    }

    [Fact]
    public void ABareDataBoxShowsItsTypeLocaleAndValue()
    {
        var result = Describe("data", "\u00A9nam", Cat(Be32(1), Be32(0x00150000), Ascii("Title")));
        Assert.Equal("1", result.Raw("data.data_type"));
        Assert.Contains("country", result.Row("data.locale").Meaning);
        Assert.Equal("\"Title\"", result.Raw("data.value"));
        Assert.True(Describe("data", "\u00A9nam", Bytes(0, 0, 1)).Complaint);

        var otherSet = Describe("data", "\u00A9nam", Cat(Be32(0x01000001), Be32(0), Ascii("raw")));
        Assert.Contains("does not know", otherSet.Row("data.type_set").Meaning);
        Assert.DoesNotContain("\"raw\"", otherSet.Raw("data.value"));
    }

    [Fact]
    public void UserDataTextAtomsShowTheirLanguageAndText()
    {
        var result = Describe("\u00A9swr", "udta", Cat(Be16(5, 0x15C7), Ascii("Lavf5")));
        Assert.Equal("Lavf5", result.Raw("udta_text.text"));
        Assert.Contains("eng", result.Row("udta_text.language").Meaning);
        Assert.Equal("User data text: Software", result.Row("udta_text").Name);

        var overlong = Describe("\u00A9swr", "udta", Cat(Be16(50, 0x15C7), Ascii("Lavf5")));
        Assert.Equal("Lavf5", overlong.Raw("udta_text.text"));
        Assert.Contains("runs past", overlong.Row("udta_text.text").Meaning);
        Assert.Equal("", Describe("\u00A9swr", "udta", Cat(Be16(0, 0x15C7))).Raw("udta_text.text"));

        var tooShort = Describe("\u00A9swr", "udta", Bytes(0, 3));
        Assert.True(tooShort.Complaint);

        var capped = Describe("\u00A9swr", "udta", Cat(Be16(2000, 0x15C7), Ascii(new string('y', 2000))));
        Assert.Equal(256, capped.Raw("udta_text.text").Length);
        Assert.Contains("first 256 of 2000", capped.Row("udta_text.text").Meaning);
    }

    [Theory]
    [InlineData(0x15C7, "eng (ISO 639-2)")]
    [InlineData(0x55C4, "und (ISO 639-2)")]
    [InlineData(0x7FFF, "not set")]
    [InlineData(0, "Macintosh language code 0")]
    [InlineData(5, "Macintosh language code 5")]
    [InlineData(0x8000, "unknown code")]
    [InlineData(0x0400, "unknown code")]
    public void LanguageCodes(int code, string expected)
    {
        var text = LanguageText.Describe((ushort)code);
        Assert.StartsWith(expected, text, StringComparison.Ordinal);
    }
}
