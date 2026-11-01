using System.Buffers.Binary;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Self-tests of the Mp4Builder: every variant must round-trip through the independent walker and the independent table reader.</summary>
public sealed class BuilderTests
{
    private static Mp4Spec Spec(Action<Mp4Spec>? tweak = null)
    {
        var spec = Mp4Spec.Basic();
        tweak?.Invoke(spec);
        return spec;
    }

    private static Mp4Spec Fragmented(Action<Mp4Spec>? tweak = null) => Spec(s =>
    {
        s.Fragments = new Mp4FragmentSpec { SamplesPerFragment = 5 };
        tweak?.Invoke(s);
    });

    private static readonly Dictionary<string, Func<Mp4Spec>> Variants = new()
    {
        ["basic"] = () => Spec(),
        ["moov-first"] = () => Spec(s => s.MoovFirst = true),
        ["moov-first-multi-mdat-free"] = () => Spec(s => { s.MoovFirst = true; s.Mdats = 3; s.FreeBetweenMdats = 24; s.FreePadding = 32; }),
        ["multi-mdat-uneven"] = () => Spec(s => { s.Mdats = 2; s.MdatChunkCounts = [1, 10]; }),
        ["skip-padding"] = () => Spec(s => { s.FreePadding = 40; s.FreeType = "skip"; s.FreeAtEnd = 24; }),
        ["wide-large-mdat"] = () => Spec(s => { s.Wide = true; s.LargeMdatHeader = true; s.MoovFirst = true; }),
        ["sequential-chunks"] = () => Spec(s =>
        {
            s.Interleave = Mp4Interleave.Sequential;
            s.Tracks[0].ChunkSizes = [1, 2, 3];
            s.Tracks[1].ChunkSizes = [5];
        }),
        ["explicit-chunk-order"] = () => Spec(s => s.ChunkOrder = Enumerable.Range(0, 5).Select(c => (1, 4 - c)).Concat(Enumerable.Range(0, 6).Select(c => (0, 5 - c))).ToList()),
        ["co64"] = () => Spec(s => s.Tracks.ForEach(t => t.OffsetBox = Mp4ChunkOffsetMode.Co64)),
        ["stz2-4bit-odd-count"] = () => Spec(s => Stz2(s, Mp4StszMode.Stz2Bits4, 15, 39)),
        ["stz2-8bit"] = () => Spec(s => Stz2(s, Mp4StszMode.Stz2Bits8, 255, 40)),
        ["stz2-16bit"] = () => Spec(s => Stz2(s, Mp4StszMode.Stz2Bits16, 4000, 40)),
        ["stsz-table-for-constant-sizes"] = () => Spec(s => s.Tracks[1].StszMode = Mp4StszMode.Table),
        ["ctts-v0-bframes"] = () => Spec(s => s.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2)),
        ["ctts-v1-negative-cslg"] = () => Spec(s =>
        {
            s.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
            s.Tracks[0].Samples.ForEach(x => x.CompositionOffset -= 1024);
            s.Tracks[0].WriteCslg = true;
        }),
        ["edit-lists"] = () => Spec(s =>
        {
            s.Tracks[0].Edits = [new Mp4EditEntry(500, -1), new Mp4EditEntry(1500, 1024)];
            s.Tracks[1].Edits = [new Mp4EditEntry(1000, 0, 1, 0)];
            s.Tracks[1].ElstVersion = 1;
        }),
        ["sdtp"] = () => Spec(s => s.Tracks[0].WriteSdtp = true),
        ["multi-entry-stsd"] = () => Spec(s =>
        {
            var video = s.Tracks[0];
            video.Entries.Add(Mp4AvcEntry.High128x96());
            video.SamplesPerChunk = 5;
            for (var i = 12; i < video.Samples.Count; i++) video.Samples[i].EntryIndex = 2;
        }),
        ["quicktime-v1"] = () => Spec(s =>
        {
            s.QuickTime = true;
            s.Wide = true;
            s.Tracks[1].Entries[0] = Mp4AacEntry.QuickTime(1);
            s.Udta = [new Mp4Atom("\u00A9swr", [0, 5, 0, 0, (byte)'L', (byte)'a', (byte)'v', (byte)'f', (byte)'x'])];
        }),
        ["quicktime-v2-udta-terminator"] = () => Spec(s =>
        {
            s.QuickTime = true;
            s.MoovFirst = true;
            s.Tracks[1].Entries[0] = Mp4AacEntry.QuickTime(2);
            s.Udta = [new Mp4Atom("\u00A9swr", [0, 5, 0, 0, (byte)'L', (byte)'a', (byte)'v', (byte)'f', (byte)'x'])];
            s.UdtaTerminator = true;
        }),
        ["avc3-without-parameter-sets"] = () => Spec(s => s.Tracks[0].Entries[0] = new Mp4AvcEntry("avc3") { OmitParameterSets = true }),
        ["avc-high-with-extra-sets"] = () => Spec(s =>
        {
            var entry = Mp4AvcEntry.High1080p();
            entry.ExtraSps.Add(Mp4Presets.Sps96x64High());
            entry.ExtraPps.Add(Mp4Presets.Pps96x64High());
            s.Tracks[0].Entries[0] = entry;
        }),
        ["colour-and-hdr-boxes"] = () => Spec(s => s.Tracks[0].Entries[0] = new Mp4AvcEntry
        {
            Pasp = (1, 1),
            Colr = Mp4Colr.Hdr10,
            Mdcv = Mp4Mdcv.Hdr10Test,
            Clli = new Mp4Clli(1000, 400),
            Btrt = new Mp4Btrt(0, 800_000, 600_000),
            CompressorName = "Test Encoder",
        }),
        ["he-aac-asc"] = () => Spec(s => ((Mp4AacEntry)s.Tracks[1].Entries[0]).Asc = Mp4Presets.AscExplicitSbr(7, 1, 4)),
        ["text-timecode-unknown-tracks"] = () => Spec(s =>
        {
            var text = new Mp4TrackSpec { Handler = "sbtl", Payload = Mp4PayloadKind.Text, SamplesPerChunk = 2 };
            text.Entries.Add(new Mp4Tx3gEntry());
            text.AddSamples(3, 0, 1000);
            var timecode = new Mp4TrackSpec { Handler = "tmcd", Timescale = 25 };
            timecode.Entries.Add(new Mp4TmcdEntry());
            timecode.Samples.Add(new Mp4SampleSpec { Duration = 60, Data = [0x01, 0x00, 0x00, 0x00] });
            var unknown = new Mp4TrackSpec { Handler = "meta" };
            unknown.Entries.Add(new Mp4GenericEntry("xxxx", new byte[20]));
            unknown.AddSamples(2, 7, 100);
            s.Tracks.AddRange([text, timecode, unknown]);
        }),
        ["fragmented"] = () => Fragmented(),
        ["fragmented-cmaf-negative-cts-tfdt64"] = () => Fragmented(s =>
        {
            s.Fragments!.Cmaf = true;
            s.Fragments.TfdtVersion1 = true;
            s.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
            s.Tracks[0].Samples.ForEach(x => x.CompositionOffset -= 1024);
        }),
    };

    private static void Stz2(Mp4Spec s, Mp4StszMode mode, int maxSize, int count)
    {
        var audio = s.Tracks[1];
        audio.Samples.RemoveRange(count, audio.Samples.Count - count);
        for (var i = 0; i < audio.Samples.Count; i++) audio.Samples[i].Size = 1 + i * 7 % maxSize;
        audio.StszMode = mode;
    }

    public static IEnumerable<object[]> VariantNames() => Variants.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void Variant_LayoutEqualsIndependentWalk(string name)
    {
        var built = Mp4Builder.Build(Variants[name]());

        var walked = Mp4BoxWalker.Walk(built.Bytes);
        Assert.Equal(built.Layout.Boxes.Count, walked.Count);
        for (var i = 0; i < walked.Count; i++) Assert.Equal(built.Layout.Boxes[i], walked[i]);

        var cursor = 0L;
        foreach (var top in built.Layout.TopLevel)
        {
            Assert.Equal(cursor, top.Offset);
            cursor = top.End;
        }

        Assert.Equal(built.Bytes.Length, cursor);
        Assert.Equal(built.Bytes.Length, built.Layout.Length);
    }

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void Variant_SampleLayoutEqualsIndependentTableRead(string name)
    {
        var built = Mp4Builder.Build(Variants[name]());

        var read = Mp4TableReader.Read(built.Bytes);
        Assert.Equal(built.Layout.Samples.Count, read.Count);
        foreach (var expected in built.Layout.Samples)
        {
            var actual = read.Single(r => r.Track == expected.Track && r.Index == expected.Index);
            Assert.Equal((expected.Offset, (long)expected.Size, expected.Dts, expected.Cts, expected.Duration, expected.IsSync, expected.Chunk, expected.EntryIndex),
                (actual.Offset, actual.Size, actual.Dts, actual.Cts, actual.Duration, actual.IsSync, actual.Chunk, actual.EntryIndex));
        }
    }

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void Variant_SamplesLieInsideMdatPayloadsWithoutOverlap(string name)
    {
        var built = Mp4Builder.Build(Variants[name]());
        var mdats = built.Layout.Boxes.Where(b => b.Type == "mdat").ToArray();

        var previousEnd = 0L;
        foreach (var sample in built.Layout.Samples.OrderBy(s => s.Offset))
        {
            Assert.Contains(mdats, m => sample.Offset >= m.PayloadOffset && sample.End <= m.End);
            Assert.True(sample.Offset >= previousEnd, $"sample {sample.Track}/{sample.Index} overlaps its predecessor");
            previousEnd = sample.End;
        }
    }

    [Fact]
    public void Variants_AreExportedForExternalValidationWhenAFolderIsConfigured()
    {
        // MP4_BUILDER_EXPORT_DIR=<folder> dotnet test --filter Variants_AreExported...  then  tools\Test-BuilderOutputs.ps1 -Folder <folder>
        var folder = Environment.GetEnvironmentVariable("MP4_BUILDER_EXPORT_DIR");
        if (string.IsNullOrEmpty(folder)) return;

        Directory.CreateDirectory(folder);
        foreach (var (name, make) in Variants)
        {
            var built = Mp4Builder.Build(make());
            File.WriteAllBytes(Path.Combine(folder, name + ".mp4"), built.Bytes);
            File.WriteAllLines(Path.Combine(folder, name + ".layout.csv"),
                built.Layout.Samples.Select(s => string.Join(',', s.Track, s.Index, s.Offset, s.Size, s.Dts, s.Cts, s.Duration, s.IsSync ? 1 : 0, s.Chunk, s.EntryIndex)));
        }
    }

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void Variant_IsDeterministic(string name)
    {
        var first = Mp4Builder.Build(Variants[name]());
        var second = Mp4Builder.Build(Variants[name]());

        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(first.Layout.Samples, second.Layout.Samples);
    }

    [Fact]
    public void Seed_ChangesSampleBytesButNotTheLayout()
    {
        var a = Mp4Builder.Build(Spec());
        var b = Mp4Builder.Build(Spec(s => s.Seed = 99));

        Assert.NotEqual(a.Bytes, b.Bytes);
        Assert.Equal(a.Layout.Boxes, b.Layout.Boxes);
        Assert.Equal(a.Layout.Samples, b.Layout.Samples);
        var moov = a.Layout.Box("moov");
        Assert.Equal(a.Bytes.AsSpan((int)moov.Offset, (int)moov.Size).ToArray(), b.Bytes.AsSpan((int)moov.Offset, (int)moov.Size).ToArray());
    }

    [Fact]
    public void VideoSamples_AreLengthPrefixedNalUnits()
    {
        var built = Mp4Builder.Build(Spec());

        foreach (var sample in built.Layout.TrackSamples(0))
        {
            var span = built.Bytes.AsSpan((int)sample.Offset, sample.Size);
            Assert.Equal((uint)(sample.Size - 4), BinaryPrimitives.ReadUInt32BigEndian(span));
            Assert.Equal(sample.IsSync ? 0x65 : 0x41, span[4]);
            Assert.DoesNotContain((byte)0, span[5..].ToArray());
        }
    }

    [Fact]
    public void NalsPerSample_SplitsEverySampleIntoTilingNalUnits()
    {
        var spec = Spec(s => s.Tracks[0].NalsPerSample = 3);
        var built = Mp4Builder.Build(spec);

        foreach (var sample in built.Layout.TrackSamples(0))
        {
            var pos = 0;
            var nals = 0;
            while (pos < sample.Size)
            {
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(built.Bytes.AsSpan((int)sample.Offset + pos));
                pos += 4 + length;
                nals++;
            }

            Assert.Equal(sample.Size, pos);
            Assert.Equal(3, nals);
        }
    }

    [Fact]
    public void ExplicitNalSizes_AreHonoured()
    {
        var spec = Spec(s => s.Tracks[0].Samples[2].NalSizes = [10, 20, 30]);
        var built = Mp4Builder.Build(spec);

        Assert.Equal(10 + 20 + 30 + 3 * 4, built.Layout.Sample(0, 2).Size);
    }

    [Fact]
    public void Layout_ResolvesPathsWithAndWithoutOrdinals()
    {
        var built = Mp4Builder.Build(Spec(s => s.Mdats = 2));
        var layout = built.Layout;

        Assert.Equal(layout.Box("moov/trak[1]/mdia/minf/stbl/stts"), layout.Boxes.Single(b => b.Path == "moov/trak[1]/mdia/minf/stbl/stts"));
        Assert.Equal(layout.Box("moov/trak"), layout.Box("moov/trak[0]"));
        Assert.Equal(["ftyp", "mdat[0]", "mdat[1]", "moov"], layout.TopLevel.Select(b => b.Path).ToArray());
        Assert.Equal(["mvhd", "trak[0]", "trak[1]"], layout.Children("moov").Select(b => b.Path.Split('/')[^1]).ToArray());
        Assert.Null(layout.Find("moov/trak[2]"));
        Assert.Null(layout.Find("moov/udta"));
        Assert.Throws<KeyNotFoundException>(() => layout.Box("moov/udta"));
        var stts = layout.IndexOf("moov/trak[0]/mdia/minf/stbl/stts");
        Assert.Equal(["stbl", "minf", "mdia", "trak[0]", "moov"], layout.AncestorIndexes(stts).Select(i => layout.Boxes[i].Path.Split('/')[^1]).ToArray());
    }

    [Fact]
    public void Layout_DepthAndHeaderSizesFollowTheFile()
    {
        var built = Mp4Builder.Build(Spec(s => { s.LargeMdatHeader = true; s.Wide = true; }));

        Assert.Equal(0, built.Layout.Box("moov").Depth);
        Assert.Equal(4, built.Layout.Box("moov/trak[0]/mdia/minf/stbl").Depth);
        Assert.Equal(16, built.Layout.Box("mdat").HeaderSize);
        Assert.Equal(8, built.Layout.Box("wide").Size);
        Assert.Equal(built.Layout.Box("mdat").Offset + 16, built.Layout.Box("mdat").PayloadOffset);
    }

    private static readonly Dictionary<string, Action<Mp4Spec>> Invalid = new()
    {
        ["negative-sample-size"] = s => s.Tracks[1].Samples[3].Size = -1,
        ["no-sample-entry"] = s => s.Tracks[1].Entries.Clear(),
        ["entry-index-out-of-range"] = s => s.Tracks[0].Samples[0].EntryIndex = 2,
        ["zero-mdats"] = s => s.Mdats = 0,
        ["mdat-chunk-counts-length"] = s => { s.Mdats = 2; s.MdatChunkCounts = [11]; },
        ["mdat-chunk-counts-sum"] = s => { s.Mdats = 2; s.MdatChunkCounts = [1, 1]; },
        ["free-too-small"] = s => s.FreePadding = 7,
        ["free-type-length"] = s => s.FreeType = "fre",
        ["brand-length"] = s => s.Brand = "isom1",
        ["handler-length"] = s => s.Tracks[0].Handler = "vid",
        ["samples-per-chunk-zero"] = s => s.Tracks[0].SamplesPerChunk = 0,
        ["chunk-size-zero"] = s => s.Tracks[0].ChunkSizes = [2, 0],
        ["chunk-order-incomplete"] = s => s.ChunkOrder = [(0, 0)],
        ["chunk-order-out-of-range"] = s => s.ChunkOrder = Enumerable.Range(0, 11).Select(i => (0, i)).ToList(),
        ["stz2-size-too-large"] = s => s.Tracks[1].StszMode = Mp4StszMode.Stz2Bits4,
        ["stco-offset-overflow"] = s => { s.Tracks[0].ChunkOffsets = [5_000_000_000UL]; s.Tracks[0].OffsetBox = Mp4ChunkOffsetMode.Stco; },
        ["nal-sample-too-small"] = s => s.Tracks[0].Samples[1].Size = 4,
        ["width-does-not-fit-16-bits"] = s => s.Tracks[0].Entries[0].Width = 70_000,
        ["compressor-name-too-long"] = s => ((Mp4AvcEntry)s.Tracks[0].Entries[0]).CompressorName = new string('x', 32),
        ["fragment-without-samples"] = s => s.Fragments = new Mp4FragmentSpec { SamplesPerFragment = 0 },
        ["movie-volume-negative"] = s => s.Movie.Volume = -1,
    };

    public static IEnumerable<object[]> InvalidNames() => Invalid.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void InvalidSpec_ThrowsArgumentException(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => Mp4Builder.Build(Spec(Invalid[name])));
    }

    [Fact]
    public void InitAndSegmentBuilds_RequireAFragmentedSpec()
    {
        Assert.Throws<ArgumentException>(() => Mp4Builder.BuildInit(Spec()));
        Assert.Throws<ArgumentException>(() => Mp4Builder.BuildSegment(Spec(), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Builder.BuildSegment(Fragmented(), 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Builder.BuildSegment(Fragmented(), -1));
    }

    [Fact]
    public void CmafFile_IsTheInitSegmentFollowedByEveryMediaSegment()
    {
        Mp4Spec Make() => Fragmented(s => s.Fragments!.Cmaf = true);
        var whole = Mp4Builder.Build(Make());
        var init = Mp4Builder.BuildInit(Make());

        var joined = init.Bytes.ToList();
        for (var i = 0; i < 8; i++)
        {
            var segment = Mp4Builder.BuildSegment(Make(), i);
            Assert.Equal(["styp", "moof", "mdat"], segment.Layout.TopLevel.Select(b => b.Type).ToArray());
            joined.AddRange(segment.Bytes);
        }

        Assert.Equal(whole.Bytes, joined.ToArray());
        Assert.Equal(["ftyp", "moov"], init.Layout.TopLevel.Select(b => b.Type).ToArray());
        Assert.Empty(init.Layout.Samples);
    }

    [Fact]
    public void MediaSegment_CarriesOnlyItsOwnSamplesWithSegmentRelativeOffsets()
    {
        var spec = Fragmented();
        var segment = Mp4Builder.BuildSegment(spec, 1);

        Assert.Equal(["styp", "moof", "mdat"], segment.Layout.TopLevel.Select(b => b.Type).ToArray());
        Assert.Equal(10, segment.Layout.Samples.Count);
        Assert.All(segment.Layout.Samples, s => Assert.Equal(1, s.Chunk));
        Assert.Equal([5, 6, 7, 8, 9], segment.Layout.TrackSamples(0).Select(s => s.Index).ToArray());
        var read = Mp4TableReader.Read(segment.Bytes, new Mp4Layout(segment.Bytes.Length, 0, Mp4BoxWalker.Walk(segment.Bytes), []), [1, 2]);
        Assert.Equal(segment.Layout.Samples.Select(s => (s.Track, s.Offset, (long)s.Size, s.Dts)).ToArray(),
            read.Select(s => (s.Track, s.Offset, s.Size, s.Dts)).ToArray());
    }
}
