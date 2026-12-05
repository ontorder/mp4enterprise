using System.Buffers.Binary;
using System.Text.Json;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class MovieParserTests
{
    private sealed record Parsed(BoxTree Tree, MovieModel Movie, FrozenFindings Findings, IReadOnlyList<CoverageEntry> Coverage);

    private static Parsed Parse(byte[] data)
    {
        using var source = new MemoryMediaSource(data);
        var budget = AnalysisBudget.Unlimited();
        var scan = BoxScanner.Scan(source, budget, new FindingSink());
        var sink = new FindingSink();
        var result = MovieParser.Parse(source, scan.Tree, budget, sink);
        return new Parsed(scan.Tree, result.Movie, sink.Freeze(), result.Coverage);
    }

    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures")).Order())
        {
            var extension = Path.GetExtension(path);
            if (extension is ".mp4" or ".mov" or ".m4a" && !path.Contains(".packets") && !path.Contains(".frames"))
                data.Add(Path.GetFileName(path));
        }
        return data;
    }

    private static JsonElement[] OracleStreams(string fixture)
    {
        var json = TestFiles.Fixture(Path.GetFileNameWithoutExtension(fixture) + ".streams.json");
        using var document = JsonDocument.Parse(File.ReadAllText(json));
        return document.RootElement.GetProperty("streams").EnumerateArray().Select(x => x.Clone()).ToArray();
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Healthy_fixture_parses_without_findings_and_matches_the_oracle(string fixture)
    {
        var parsed = Parse(TestFiles.FixtureBytes(fixture));
        var movie = parsed.Movie;

        Assert.Empty(parsed.Findings.Items);
        Assert.All(parsed.Coverage, c => Assert.Equal(CoverageState.Complete, c.State));
        Assert.NotNull(movie.Ftyp);
        Assert.NotNull(movie.Header);
        Assert.Equal(1, movie.MoovCount);

        var oracle = OracleStreams(fixture);
        Assert.Equal(oracle.Length, movie.Tracks.Count);
        for (var i = 0; i < oracle.Length; i++)
        {
            var track = movie.Tracks[i];
            var stream = oracle[i];
            var timeBase = stream.GetProperty("time_base").GetString()!.Split('/');
            Assert.Equal(uint.Parse(timeBase[1]), track.TimeScale);
            var handler = stream.GetProperty("codec_type").GetString() switch
            {
                "video" => "vide",
                "audio" => "soun",
                "subtitle" => "sbtl",
                "data" when stream.GetProperty("codec_tag_string").GetString() == "tmcd" => "tmcd",
                _ => throw new InvalidDataException($"No handler expectation for {fixture} stream {i}.")
            };
            Assert.Equal(handler, track.HandlerType);
            Assert.Equal(i + 1, track.Ordinal);
            Assert.NotEmpty(track.Entries);
            Assert.Equal(stream.GetProperty("codec_tag_string").GetString(), track.Entries[0].Type);
            if (track.IsVideo)
            {
                Assert.Equal(stream.GetProperty("width").GetInt32(), track.Entries[0].Width);
                Assert.Equal(stream.GetProperty("height").GetInt32(), track.Entries[0].Height);
            }
            else if (track.IsAudio)
            {
                Assert.Equal(int.Parse(stream.GetProperty("sample_rate").GetString()!), (int)track.Entries[0].SampleRate);
                Assert.Equal(stream.GetProperty("channels").GetInt32(), track.Entries[0].ChannelCount);
            }
            if (!movie.IsFragmented)
            {
                Assert.NotNull(track.Tables.Sizes);
                Assert.NotNull(track.Tables.Stts);
                Assert.NotNull(track.Tables.Stsc);
                Assert.NotNull(track.Tables.ChunkOffsets);
                Assert.Equal(long.Parse(stream.GetProperty("nb_frames").GetString()!), track.Tables.Sizes!.DeclaredCount);
                Assert.False(track.Tables.Sizes.CountExceedsPayload);
            }
        }
    }

    [Fact]
    public void Brand_header_edits_and_children_are_read()
    {
        var movie = Parse(TestFiles.FixtureBytes("avc_aac_bframes.mp4")).Movie;

        Assert.Equal("isom", movie.Ftyp!.MajorBrand);
        Assert.Equal(["isom", "iso2", "avc1", "mp41"], movie.Ftyp.CompatibleBrands);
        Assert.True(movie.Header!.TimeScale > 0);
        Assert.Equal(2.4, (double)movie.Header.Duration / movie.Header.TimeScale, 3);
        Assert.False(movie.IsFragmented);

        var video = movie.Tracks[0];
        Assert.Equal(1u, video.TrackId);
        Assert.True(video.Header!.Enabled);
        Assert.Equal(96, video.Header.DisplayWidth);
        Assert.NotNull(video.Tables.Ctts);
        Assert.NotNull(video.Tables.Stss);
        Assert.NotNull(video.Edits);
        Assert.NotEmpty(video.Edits.Entries);
        Assert.Equal("VideoHandler", video.Handler!.Name);
        Assert.NotNull(video.Entries[0].Child("avcC")?.Payload);
        Assert.Equal(1, video.Entries[0].DescriptionIndex);
        Assert.Equal(1, video.StsdDeclaredCount);

        var audio = movie.Tracks[1];
        Assert.Equal("mp4a", audio.Entries[0].Type);
        Assert.NotNull(audio.Entries[0].Child("esds")?.Payload);
        Assert.Equal("und", audio.Media!.LanguageCode);
    }

    [Fact]
    public void Quicktime_sound_entry_keeps_wave_as_a_child_and_not_as_an_entry()
    {
        var movie = Parse(TestFiles.FixtureBytes("avc_aac_quicktime.mov")).Movie;

        Assert.True(movie.IsQuickTime);
        var audio = movie.Tracks.Single(t => t.IsAudio);
        Assert.Single(audio.Entries);
        Assert.Equal(1, audio.Entries[0].SoundVersion);
        Assert.NotNull(audio.Entries[0].Child("wave")?.Payload);
    }

    [Fact]
    public void Fragmented_fixture_is_recognized_and_has_empty_tables()
    {
        var movie = Parse(TestFiles.FixtureBytes("avc_fragmented.mp4")).Movie;

        Assert.True(movie.HasMvex);
        Assert.True(movie.IsFragmented);
        Assert.True(movie.MoofCount > 0);
        Assert.All(movie.Tracks, t => Assert.Equal(0, t.Tables.Sizes?.DeclaredCount ?? 0));
    }

    [Fact]
    public void Missing_moov_is_reported_as_skipped_coverage()
    {
        var parsed = Parse(TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", new byte[16])));

        Assert.Empty(parsed.Movie.Tracks);
        Assert.Equal(-1, parsed.Movie.MoovBoxIndex);
        Assert.Contains(parsed.Coverage, c => c.State == CoverageState.Skipped && c.Reason == "no-moov");
    }

    private static byte[] WithCount(string fixture, string table, uint count, out int tableIndex)
    {
        var data = TestFiles.FixtureBytes(fixture);
        var parsed = Parse(data);
        tableIndex = parsed.Tree.Nodes.First(n => n.Type == table).Index;
        var node = parsed.Tree[tableIndex];
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan((int)node.PayloadOffset + 4), count);
        return data;
    }

    [Theory]
    [InlineData("stts", 0u)]
    [InlineData("stss", 0u)]
    [InlineData("stsc", 1u)]
    [InlineData("stco", 1u)]
    public void Smaller_counts_leave_unused_bytes_but_no_error(string table, uint count)
    {
        var parsed = Parse(WithCount("avc_aac_bframes.mp4", table, count, out var index));

        var finding = Assert.Single(parsed.Findings.Items, f => f.Subject == EntityKey.Box(index));
        Assert.Equal(TableRules.TrailingBytes.Id, finding.RuleId);
        Assert.Equal(Severity.Info, finding.Severity);
    }

    [Theory]
    [InlineData("stts", 100_000u)]
    [InlineData("stts", 1u << 31)]
    [InlineData("stts", uint.MaxValue)]
    [InlineData("stss", uint.MaxValue)]
    [InlineData("stsc", 1u << 31)]
    [InlineData("stco", uint.MaxValue)]
    public void Counts_beyond_the_payload_are_capped_and_reported(string table, uint count)
    {
        var parsed = Parse(WithCount("avc_aac_bframes.mp4", table, count, out var index));
        var tableRef = parsed.Movie.Tracks.SelectMany(t => new[] { t.Tables.Stts, t.Tables.Stss, t.Tables.Stsc, t.Tables.Stco })
            .First(r => r is not null && r.BoxIndex == index)!;

        var finding = Assert.Single(parsed.Findings.Items, f => f.Subject == EntityKey.Box(index));
        Assert.Equal(TableRules.CountExceedsPayload.Id, finding.RuleId);
        Assert.Equal(count, (uint)tableRef.DeclaredCount);
        Assert.True(tableRef.AvailableCount < tableRef.DeclaredCount);
        Assert.Equal((tableRef.PayloadLength - tableRef.HeaderBytes) / tableRef.EntryBytes, tableRef.AvailableCount);
    }

    [Fact]
    public void A_truncated_file_is_parsed_as_far_as_it_goes_without_repeating_layout_findings()
    {
        var data = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var parsed = Parse(data);
        var stbl = parsed.Tree.Nodes.First(n => n.Type == "stbl");
        var cutAt = (int)(parsed.Tree.Nodes.First(n => n.Type == "stts").Offset + 20);
        var cut = parsed.Tree.Nodes.First(n => n.Type == "moov").End > cutAt ? data[..cutAt] : data;

        var truncated = Parse(cut);

        Assert.Equal(1, truncated.Movie.MoovCount);
        Assert.Empty(truncated.Findings.Items);
        Assert.True(truncated.Movie.Tracks.Count >= 1);
        Assert.True(stbl.Offset < cutAt);
    }

    [Fact]
    public void Duplicate_tables_are_reported_and_the_first_is_used()
    {
        var data = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var parsed = Parse(data);
        var stts = parsed.Tree.Nodes.First(n => n.Type == "stts");
        var other = parsed.Tree.Nodes.First(n => n.Type == "stss" && n.ParentIndex == stts.ParentIndex);
        // Rename stss into a second stts so the stbl holds two of them.
        "stts"u8.CopyTo(data.AsSpan((int)other.Offset + 4));

        var duplicate = Parse(data);

        var finding = Assert.Single(duplicate.Findings.Items);
        Assert.Equal(TableRules.Duplicate.Id, finding.RuleId);
        Assert.Equal(EntityKey.Box(other.Index), finding.Subject);
        Assert.Equal(stts.Index, duplicate.Movie.Tracks[0].Tables.Stts!.BoxIndex);
    }
}
