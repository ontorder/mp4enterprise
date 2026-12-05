using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Esds payloads that between them make the esds describer record every row path it can produce.</summary>
internal static class AacHelpVariants
{
    private static byte[] Bits(params (long Value, int Count)[] fields) => AacKit.PackBits(fields);

    public static IEnumerable<(string Name, byte[] Payload)> Esds()
    {
        foreach (var (name, asc) in Configs())
        {
            yield return ("asc " + name, AacKit.EsdsPayload(0x40, asc, 6144, 128000, 96000));
            yield return ("asc without es " + name, Cat(FullBox(), DecoderConfig(0x40, AacKit.Descriptor(5, asc))));
        }

        var lc = AacKit.LcAsc(4, 2);
        yield return ("padded lengths", AacKit.EsdsPayload(0x40, lc, 0, 0, 0, padded: false));
        yield return ("no sl config", AacKit.EsdsPayload(0x40, lc, 0, 0, 0, slConfig: false));
        yield return ("no decoder specific info", AacKit.EsdsPayload(0x40, null));
        yield return ("upstream", AacKit.EsdsPayload(0x40, lc, streamTypeByte: 0x17));
        yield return ("video object type", AacKit.EsdsPayload(0x21, [1, 2, 3, 4]));
        yield return ("mp3 object type", AacKit.EsdsPayload(0x6B, null));

        var decoderConfig = DecoderConfig(0x40, AacKit.Descriptor(5, lc));
        var sl = AacKit.Descriptor(6, [2]);
        yield return ("es flags", Esds(0xE5, Cat(Be16(2), [3], Ascii("abc"), Be16(3)), decoderConfig, sl));
        yield return ("es without optional parts", Esds(0x1F, [], decoderConfig, sl));
        yield return ("unknown descriptors", Esds(0, [], DecoderConfig(0x40, Cat(AacKit.Descriptor(5, lc), AacKit.Descriptor(0x99, [1, 2, 3]))), Cat(sl, AacKit.Descriptor(0x98, [9]))));
        yield return ("custom sl config", Esds(0, [], decoderConfig, AacKit.Descriptor(6, [0, 7, 7, 7])));
        yield return ("trailing bytes", Cat(Esds(0, [], decoderConfig, sl), [0, 0, 0]));
        yield return ("top level descriptors", Cat(FullBox(), AacKit.Descriptor(0x99, [1]), AacKit.Descriptor(3, Cat(Be16(1), [0], decoderConfig, sl)), AacKit.Descriptor(0x97, [2, 3])));
        yield return ("decoder config only", Cat(FullBox(), decoderConfig));
        yield return ("decoder config with siblings", Cat(FullBox(), DecoderConfig(0x40, Cat(AacKit.Descriptor(5, lc), AacKit.Descriptor(0x99, [1]))), AacKit.Descriptor(0x99, [5]), AacKit.Descriptor(6, [2, 1, 2])));
        yield return ("non-audio decoder config only", Cat(FullBox(), DecoderConfig(0x21, AacKit.Descriptor(5, [1, 2, 3]))));
        yield return ("unknown first descriptor", Cat(FullBox(), AacKit.Descriptor(0x99, [1, 2])));
        yield return ("truncated", Cat(FullBox(), AacKit.Descriptor(3, Cat(Be16(1), [0], decoderConfig, sl))[..14]));
    }

    private static byte[] DecoderConfig(int objectType, byte[] children) =>
        AacKit.Descriptor(4, Cat([(byte)objectType, 0x15], [0, 0x18, 0], Be32(0, 0), children));

    private static byte[] Esds(int flags, byte[] optional, byte[] decoderConfig, byte[] sl) =>
        Cat(FullBox(), AacKit.Descriptor(3, Cat(Be16(1), [(byte)flags], optional, decoderConfig, sl)));

    /// <summary>AudioSpecificConfigs that reach every field the reader records.</summary>
    public static IEnumerable<(string Name, byte[] Asc)> Configs()
    {
        yield return ("lc", AacKit.LcAsc());
        yield return ("explicit rate", Bits((2, 5), (15, 4), (44100, 24), (2, 4), (0, 3)));
        yield return ("sbr", Bits((5, 5), (6, 4), (2, 4), (3, 4), (2, 5), (0, 3)));
        yield return ("sbr explicit rate", Bits((5, 5), (6, 4), (2, 4), (15, 4), (48000, 24), (2, 5), (0, 3)));
        yield return ("ps", Bits((29, 5), (6, 4), (1, 4), (3, 4), (2, 5), (0, 3)));
        yield return ("sbr over scalable", Bits((5, 5), (6, 4), (2, 4), (3, 4), (22, 5), (1, 4), (0, 1), (0, 1), (0, 1), (0, 2)));
        yield return ("sync sbr", Bits((2, 5), (6, 4), (2, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4)));
        yield return ("sync sbr explicit rate", Bits((2, 5), (6, 4), (2, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (15, 4), (48000, 24)));
        yield return ("sync sbr ps", Bits((2, 5), (6, 4), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4), (0x548, 11), (1, 1)));
        yield return ("escaped object type", Bits((31, 5), (10, 6), (4, 4), (2, 4), (0xABCD, 16)));
        yield return ("error resilient", Bits((17, 5), (4, 4), (1, 4), (0, 1), (0, 1), (1, 1), (1, 1), (0, 1), (1, 1), (0, 1), (0, 2)));
        yield return ("error protection", Bits((17, 5), (4, 4), (1, 4), (0, 1), (0, 1), (0, 1), (2, 2), (0xFF, 8)));
        yield return ("scalable", Bits((6, 5), (4, 4), (2, 4), (0, 1), (1, 1), (100, 14), (1, 1), (3, 3), (0, 1)));
        yield return ("layered", Bits((22, 5), (4, 4), (2, 4), (0, 1), (0, 1), (1, 1), (5, 5), (300, 11), (0, 1), (0, 2)));
        yield return ("er scalable", Bits((20, 5), (4, 4), (2, 4), (0, 1), (0, 1), (1, 1), (3, 3), (1, 1), (0, 1), (1, 1), (0, 1), (0, 2)));
        yield return ("eld", Bits((31, 5), (7, 6), (4, 4), (2, 4), (1, 1)));
        yield return ("celp", Bits((8, 5), (4, 4), (1, 4), (0x5A, 8)));
        yield return ("program config", Bits((2, 5), (4, 4), (0, 4), (0, 1), (0, 1), (0, 1),
            (1, 4), (1, 2), (4, 4), (2, 4), (1, 4), (1, 4), (1, 2), (1, 3), (1, 4), (1, 1), (1, 4), (1, 1), (2, 4), (1, 1), (2, 2), (1, 1),
            (0, 1), (0, 4), (1, 1), (1, 4), (1, 1), (2, 4), (0, 1), (3, 4), (0, 4), (0, 4), (1, 1), (5, 4), (0, 2), (3, 8), (0x616263, 24)));
        yield return ("program config without parts", Bits((2, 5), (4, 4), (0, 4), (0, 1), (0, 1), (0, 1),
            (1, 4), (1, 2), (4, 4), (0, 4), (0, 4), (0, 4), (0, 2), (0, 3), (0, 4), (0, 1), (0, 1), (0, 1), (0, 8)));
    }
}

public sealed class BoxDescriberHelpTests
{
    private static readonly IReadOnlyList<HelpEntry> Entries = [.. BoxHelp.All, .. AacHelp.All];
    private static readonly HashSet<string> Ids = Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

    private static string[] Missing(IEnumerable<string> paths) =>
        paths.Where(p => p.Length > 0 && !Ids.Contains(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> PathsOf(IEnumerable<FieldRow> rows) => rows.Select(r => r.Path);

    [Fact]
    public void Help_ids_are_unique()
    {
        var duplicates = Entries.GroupBy(e => e.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        Assert.Empty(duplicates);
    }

    [Fact]
    public void Help_texts_are_plain_and_within_their_limits()
    {
        var problems = new List<string>();
        foreach (var entry in Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || entry.Id.StartsWith(' ')) problems.Add($"'{entry.Id}': bad id");
            if (string.IsNullOrWhiteSpace(entry.Summary)) problems.Add($"{entry.Id}: empty summary");
            else if (entry.Summary.Length > 120) problems.Add($"{entry.Id}: summary is {entry.Summary.Length} characters");
            if (entry.Detail is not null && (entry.Detail.Length == 0 || entry.Detail.Length > 400)) problems.Add($"{entry.Id}: detail is {entry.Detail.Length} characters");
            if (entry.Source is not null && entry.Source.Length == 0) problems.Add($"{entry.Id}: empty source");
            if (entry.Summary.Any(c => c < ' ' || c == '\uFFFD') || (entry.Detail?.Any(c => c < ' ' || c == '\uFFFD') ?? false)) problems.Add($"{entry.Id}: control or replacement character");
        }
        Assert.True(problems.Count == 0, string.Join(" | ", problems));
    }

    [Fact]
    public void Every_registered_box_has_help()
    {
        var missing = BoxDescribers.Registry.Select(e => e.HelpId).Where(id => !Ids.Contains(id)).Distinct().Order().ToArray();
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_box_help_entry_that_names_a_box_describes_it_in_one_sentence()
    {
        foreach (var entry in BoxHelp.All.Concat(AacHelp.All).Where(e => e.Id.StartsWith("box.", StringComparison.Ordinal)))
            Assert.True(entry.Summary.Length >= 20, $"{entry.Id}: summary is too short to describe the box");
    }

    [Fact]
    public void Every_row_of_the_corpus_has_help()
    {
        var paths = BoxCorpus.Items.SelectMany(item => PathsOf(item.Describe().Rows));
        Assert.Empty(Missing(paths));
    }

    [Fact]
    public void Every_row_of_every_fixture_has_help()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures")))
        {
            if (!file.EndsWith(".mp4", StringComparison.Ordinal) && !file.EndsWith(".mov", StringComparison.Ordinal) && !file.EndsWith(".m4a", StringComparison.Ordinal)) continue;
            var (_, described) = DescribeFile(File.ReadAllBytes(file), file.EndsWith(".mov", StringComparison.Ordinal));
            Assert.Empty(Missing(described.SelectMany(d => PathsOf(d.Result.Rows))));
        }
    }

    [Fact]
    public void Every_row_of_the_esds_variants_has_help()
    {
        var paths = new List<string>();
        foreach (var (name, payload) in AacHelpVariants.Esds())
        {
            var result = Run(ctx => AacEsds.Parse(payload, ctx));
            var missing = Missing(PathsOf(result.Rows));
            Assert.True(missing.Length == 0, $"{name}: no help for {string.Join(", ", missing)}");
            paths.AddRange(PathsOf(result.Rows));
        }
        Assert.Contains("esds.es_descriptor.decoder_config.decoder_specific_info.ga_specific_config.program_config_element.comment_field_data", paths);
        Assert.Contains("esds.es_descriptor.decoder_config.decoder_specific_info.sync_extension.ps_present_flag", paths);
    }

    [Fact]
    public void Every_row_of_a_described_aac_sample_and_epoch_has_help()
    {
        var file = TestFiles.FixtureBytes("aac_only.m4a");
        var track = AacKit.LoadAudio("aac_only.m4a");
        var result = AacKit.Analyze(track, file);
        using var source = new MemoryMediaSource(file);
        var recorder = new FieldRecorder("sample");
        result.Aac.DescribeSample(0, source, recorder);
        result.Aac.DescribeEpoch(0, recorder);
        var rows = recorder.Complete().Rows;
        Assert.Contains(rows, r => r.Path == "aac_sample.first_element");
        Assert.Empty(Missing(PathsOf(rows)));
    }

    [Fact]
    public void Every_rule_has_what_a_reader_needs()
    {
        var all = BoxDescriberRules.All.Concat(AacRules.All).ToArray();
        Assert.Equal(all.Length, all.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());
        foreach (var rule in all)
        {
            Assert.Matches("^(layout|limit|movie|table|time|avc|aac|color|video|audio|box)\\.[a-z0-9]+(-[a-z0-9]+)*$", rule.Id);
            Assert.False(string.IsNullOrWhiteSpace(rule.Title), $"{rule.Id}: no title");
            Assert.False(string.IsNullOrWhiteSpace(rule.Explanation), $"{rule.Id}: no explanation");
            Assert.False(string.IsNullOrWhiteSpace(rule.WhatToCheck), $"{rule.Id}: nothing to check");
        }
    }
}
