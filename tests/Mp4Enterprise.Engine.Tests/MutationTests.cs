using System.Buffers.Binary;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class MutationTests
{
    private const string Stbl0 = "moov/trak[0]/mdia/minf/stbl";

    private static BuiltMp4 Basic(Action<Mp4Spec>? tweak = null)
    {
        var spec = Mp4Spec.Basic();
        tweak?.Invoke(spec);
        return Mp4Builder.Build(spec);
    }

    // ctts, elst, sdtp, stz2 and co64 next to the ordinary tables.
    private static BuiltMp4 Rich() => Basic(s =>
    {
        s.Tracks[0] = Mp4TrackSpec.Video(24, reorderBFrames: 2);
        s.Tracks[0].Edits = [new Mp4EditEntry(500, -1), new Mp4EditEntry(1500, 1024)];
        s.Tracks[0].WriteSdtp = true;
        var audio = s.Tracks[1];
        for (var i = 0; i < audio.Samples.Count; i++) audio.Samples[i].Size = 1 + i * 7 % 255;
        audio.StszMode = Mp4StszMode.Stz2Bits8;
        audio.OffsetBox = Mp4ChunkOffsetMode.Co64;
    });

    private static BuiltMp4 Fragmented() => Basic(s => s.Fragments = new Mp4FragmentSpec { SamplesPerFragment = 5 });

    private static byte[] Box(string type, params byte[][] children) => Mp4Mutations.MakeBox(type, children.SelectMany(c => c).ToArray());

    private static byte[] Be32(params uint[] values)
    {
        var bytes = new byte[4 * values.Length];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4 * i), values[i]);
        return bytes;
    }

    private static void AssertOnlyChanged(byte[] original, byte[] mutated, long from, byte[] expected)
    {
        Assert.Equal(original.Length, mutated.Length);
        for (var i = 0; i < original.Length; i++)
        {
            var inside = i >= from && i < from + expected.Length;
            Assert.Equal(inside ? expected[i - from] : original[i], mutated[i]);
        }
    }

    [Fact]
    public void MakeBox_WritesSmallAndLargeHeaders()
    {
        var small = Mp4Mutations.MakeBox("free", new byte[5]);
        Assert.Equal(13u, BinaryPrimitives.ReadUInt32BigEndian(small));
        Assert.Equal("free", System.Text.Encoding.ASCII.GetString(small, 4, 4));

        var large = Mp4Mutations.MakeBox("free", new byte[5], largeHeader: true);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(large));
        Assert.Equal(21ul, BinaryPrimitives.ReadUInt64BigEndian(large.AsSpan(8)));
        Assert.Equal(21, large.Length);

        Assert.Throws<ArgumentException>(() => Mp4Mutations.MakeBox("toolong", []));
        Assert.Equal(2, Mp4Mutations.Relayout(small.Concat(large).ToArray()).Boxes.Count);
    }

    [Fact]
    public void Mutations_NeverModifyTheirInput()
    {
        var built = Rich();
        var snapshot = (byte[])built.Bytes.Clone();
        var layout = built.Layout;

        _ = Mp4Mutations.PatchU8(built.Bytes, layout, "moov/mvhd", 3, 0xAB);
        _ = Mp4Mutations.PatchU16(built.Bytes, layout, "moov/mvhd", 6, 0xBEEF);
        _ = Mp4Mutations.PatchU32(built.Bytes, layout, "moov/mvhd", 12, 0xDEADBEEF);
        _ = Mp4Mutations.PatchU64(built.Bytes, layout, "moov/mvhd", 20, ulong.MaxValue);
        _ = Mp4Mutations.PatchSize(built.Bytes, layout, "moov", 8);
        _ = Mp4Mutations.RemoveBox(built.Bytes, layout, "moov/trak[1]");
        _ = Mp4Mutations.DuplicateBox(built.Bytes, layout, "moov/trak[1]");
        _ = Mp4Mutations.ReplaceBox(built.Bytes, layout, "moov/mvhd", Box("free"));
        _ = Mp4Mutations.InsertAfter(built.Bytes, layout, "moov/mvhd", Box("free"));
        _ = Mp4Mutations.InsertBefore(built.Bytes, layout, "moov/mvhd", Box("free"));
        _ = Mp4Mutations.TruncateAt(built.Bytes, 100);
        _ = Mp4Mutations.Truncate(built.Bytes, layout, "moov", 20);
        _ = Mp4Mutations.ZeroRange(built.Bytes, 100, 50);
        _ = Mp4Mutations.FlipBit(built.Bytes, 100, 3);
        _ = Mp4Mutations.Append(built.Bytes, [1, 2, 3]);
        _ = Mp4Mutations.ShiftChunkOffsets(built.Bytes, layout, 0, 16);
        _ = Mp4Mutations.SplitMdat(built.Bytes, layout, "mdat", built.Layout.TrackSamples(0).First(x => x.Chunk == 1).Offset);
        foreach (var box in layout.Boxes.Where(b => b.Type == "stts")) _ = Mp4Mutations.CountMutations(built.Bytes, layout, box.Path).ToList();

        Assert.Equal(snapshot, built.Bytes);
    }

    [Fact]
    public void Patches_ChangeExactlyTheAddressedBytes()
    {
        var built = Basic();
        var origin = built.Layout.Box("moov/mvhd").PayloadOffset;

        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchU8(built.Bytes, built.Layout, "moov/mvhd", 3, 0xAB), origin + 3, [0xAB]);
        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchU16(built.Bytes, built.Layout, "moov/mvhd", 6, 0xBEEF), origin + 6, [0xBE, 0xEF]);
        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchU32(built.Bytes, built.Layout, "moov/mvhd", 12, 0xDEADBEEF), origin + 12, [0xDE, 0xAD, 0xBE, 0xEF]);
        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchU64(built.Bytes, built.Layout, "moov/mvhd", 20, 0x0102030405060708), origin + 20, [1, 2, 3, 4, 5, 6, 7, 8]);
    }

    [Fact]
    public void Patches_RejectFieldsOutsideTheFileAndUnknownBoxes()
    {
        var built = Basic();
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.PatchU32(built.Bytes, built.Layout, "moov/mvhd", built.Bytes.Length, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.PatchU8(built.Bytes, built.Layout, "moov/mvhd", -(int)built.Layout.Box("moov/mvhd").PayloadOffset - 1, 1));
        Assert.Throws<KeyNotFoundException>(() => Mp4Mutations.PatchU8(built.Bytes, built.Layout, "moov/nope", 0, 1));
        Assert.Throws<KeyNotFoundException>(() => Mp4Mutations.RemoveBox(built.Bytes, built.Layout, "moov/trak[7]"));
    }

    [Fact]
    public void PatchSize_RewritesOnlyTheDeclaredSize()
    {
        var built = Basic();
        var moov = built.Layout.Box("moov");
        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchSize(built.Bytes, built.Layout, "moov", 0), moov.Offset, [0, 0, 0, 0]);
        AssertOnlyChanged(built.Bytes, Mp4Mutations.PatchSize(built.Bytes, built.Layout, "moov", moov.Size + 1), moov.Offset, Be32((uint)moov.Size + 1));

        var large = Basic(s => { s.Wide = true; s.LargeMdatHeader = true; });
        var mdat = large.Layout.Box("mdat");
        Assert.Equal(16, mdat.HeaderSize);
        var patched = Mp4Mutations.PatchSize(large.Bytes, large.Layout, "mdat", 0x0000000100000010);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(patched.AsSpan((int)mdat.Offset)));
        Assert.Equal(0x0000000100000010ul, BinaryPrimitives.ReadUInt64BigEndian(patched.AsSpan((int)mdat.Offset + 8)));
        Assert.Throws<OverflowException>(() => Mp4Mutations.PatchSize(built.Bytes, built.Layout, "moov", 1L << 32));
    }

    [Fact]
    public void RemoveBox_ShrinksEveryAncestorAndTheFileStillTiles()
    {
        var built = Basic();
        var stss = built.Layout.Box(Stbl0 + "/stss");
        var result = Mp4Mutations.RemoveBox(built.Bytes, built.Layout, Stbl0 + "/stss");
        var layout = Mp4Mutations.Relayout(result);

        Assert.Equal(built.Bytes.Length - stss.Size, result.Length);
        Assert.Null(layout.Find(Stbl0 + "/stss"));
        foreach (var ancestor in new[] { "moov", "moov/trak[0]", "moov/trak[0]/mdia", "moov/trak[0]/mdia/minf", Stbl0 })
            Assert.Equal(built.Layout.Box(ancestor).Size - stss.Size, layout.Box(ancestor).Size);

        var unfixed = Mp4Mutations.RemoveBox(built.Bytes, built.Layout, Stbl0 + "/stss", fixAncestors: false);
        Assert.Throws<InvalidDataException>(() => Mp4Mutations.Relayout(unfixed));
    }

    [Fact]
    public void DuplicateBox_InsertsAnIdenticalSibling()
    {
        var built = Basic();
        var trak = built.Layout.Box("moov/trak[1]");
        var result = Mp4Mutations.DuplicateBox(built.Bytes, built.Layout, "moov/trak[1]");
        var layout = Mp4Mutations.Relayout(result);

        Assert.Equal(3, layout.Children("moov").Count(c => c.Type == "trak"));
        Assert.Equal(built.Layout.Box("moov").Size + trak.Size, layout.Box("moov").Size);
        Assert.Equal(result.AsSpan((int)layout.Box("moov/trak[1]").Offset, (int)trak.Size).ToArray(), result.AsSpan((int)layout.Box("moov/trak[2]").Offset, (int)trak.Size).ToArray());
    }

    [Fact]
    public void InsertBeforeAndAfter_PlaceTheBoxNextToTheAnchor()
    {
        var built = Basic();
        var free = Mp4Mutations.MakeBox("free", new byte[10]);

        var after = Mp4Mutations.Relayout(Mp4Mutations.InsertAfter(built.Bytes, built.Layout, "moov/mvhd", free));
        Assert.Equal("mvhd", after.Children("moov")[0].Type);
        Assert.Equal("free", after.Children("moov")[1].Type);

        var before = Mp4Mutations.Relayout(Mp4Mutations.InsertBefore(built.Bytes, built.Layout, "moov/mvhd", free));
        Assert.Equal("free", before.Children("moov")[0].Type);
        Assert.Equal("mvhd", before.Children("moov")[1].Type);
        Assert.Equal(built.Layout.Box("moov").Size + free.Length, before.Box("moov").Size);

        var topLevel = Mp4Mutations.Relayout(Mp4Mutations.InsertAfter(built.Bytes, built.Layout, built.Layout.TopLevel[^1].Path, free));
        Assert.Equal("free", topLevel.TopLevel[^1].Type);
    }

    [Fact]
    public void ReplaceBox_AcceptsAnyReplacementAndResizesAncestors()
    {
        var built = Basic();
        var bigger = Mp4Mutations.MakeBox("mvhd", new byte[300]);
        var result = Mp4Mutations.ReplaceBox(built.Bytes, built.Layout, "moov/mvhd", bigger);
        var layout = Mp4Mutations.Relayout(result);

        Assert.Equal(bigger.Length, layout.Box("moov/mvhd").Size);
        Assert.Equal(built.Layout.Box("moov").Size - built.Layout.Box("moov/mvhd").Size + bigger.Length, layout.Box("moov").Size);
    }

    [Fact]
    public void FixAncestors_KeepsLargeSizeAndToEndOfFileHeadersConsistent()
    {
        var free = Mp4Mutations.MakeBox("free", new byte[4]);
        var ftyp = Mp4Mutations.MakeBox("ftyp", "isom\0\0\0\0"u8.ToArray());
        var large = ftyp.Concat(Mp4Mutations.MakeBox("moov", free, largeHeader: true)).ToArray();
        var layout = Mp4Mutations.Relayout(large);
        Assert.Equal(16, layout.Box("moov").HeaderSize);

        var grown = Mp4Mutations.InsertAfter(large, layout, "moov/free", Mp4Mutations.MakeBox("skip", new byte[10]));
        var grownLayout = Mp4Mutations.Relayout(grown);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(grown.AsSpan((int)layout.Box("moov").Offset)));
        Assert.Equal(layout.Box("moov").Size + 18, grownLayout.Box("moov").Size);

        var built = Basic();
        var toEnd = Mp4Mutations.PatchSize(built.Bytes, built.Layout, "moov", 0);
        var toEndLayout = Mp4Mutations.Relayout(toEnd);
        var edited = Mp4Mutations.InsertAfter(toEnd, toEndLayout, "moov/mvhd", free);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(edited.AsSpan((int)toEndLayout.Box("moov").Offset)));
        Assert.Equal("free", Mp4Mutations.Relayout(edited).Children("moov")[1].Type);
    }

    [Fact]
    public void TruncationHelpers_CutWhereDocumented()
    {
        var built = Basic();
        var moov = built.Layout.Box("moov");
        Assert.Equal(moov.Offset + 20, Mp4Mutations.Truncate(built.Bytes, built.Layout, "moov", 20).Length);
        Assert.Equal(moov.Offset, Mp4Mutations.Truncate(built.Bytes, built.Layout, "moov", 0).Length);
        Assert.Equal(built.Bytes.AsSpan(0, 77).ToArray(), Mp4Mutations.TruncateAt(built.Bytes, 77));
        Assert.Empty(Mp4Mutations.TruncateAt(built.Bytes, 0));
        Assert.Equal(built.Bytes, Mp4Mutations.TruncateAt(built.Bytes, built.Bytes.Length));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.TruncateAt(built.Bytes, built.Bytes.Length + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.TruncateAt(built.Bytes, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.Truncate(built.Bytes, built.Layout, "moov", moov.Size + 1));
    }

    [Fact]
    public void ZeroRangeFlipBitAndAppend_DoExactlyWhatTheyAreCalled()
    {
        var built = Basic();
        var zeroed = Mp4Mutations.ZeroRange(built.Bytes, 40, 16);
        AssertOnlyChanged(built.Bytes, zeroed, 40, new byte[16]);
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.ZeroRange(built.Bytes, built.Bytes.Length - 4, 5));

        var flipped = Mp4Mutations.FlipBit(built.Bytes, 41, 3);
        AssertOnlyChanged(built.Bytes, flipped, 41, [(byte)(built.Bytes[41] ^ 0x08)]);
        Assert.Equal(built.Bytes, Mp4Mutations.FlipBit(flipped, 41, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.FlipBit(built.Bytes, 41, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.FlipBit(built.Bytes, built.Bytes.Length, 0));

        var appended = Mp4Mutations.Append(built.Bytes, [1, 2], [3]);
        Assert.Equal(built.Bytes.Length + 3, appended.Length);
        Assert.Equal(new byte[] { 1, 2, 3 }, appended[^3..]);
    }

    [Fact]
    public void ShiftChunkOffsets_MovesOnlyEntriesAtOrAfterTheThreshold()
    {
        var built = Rich();
        var original = Mp4TableReader.Read(built.Bytes);

        var everything = Mp4TableReader.Read(Mp4Mutations.ShiftChunkOffsets(built.Bytes, built.Layout, 0, 100));
        Assert.Equal(original.Select(s => s.Offset + 100), everything.Select(s => s.Offset));

        var threshold = built.Layout.TrackSamples(0).First(s => s.Chunk == 2).Offset;
        var shifted = Mp4TableReader.Read(Mp4Mutations.ShiftChunkOffsets(built.Bytes, built.Layout, threshold, -8));
        Assert.Equal(original.Count, shifted.Count);
        foreach (var (before, after) in original.Zip(shifted))
        {
            Assert.Equal((before.Track, before.Index), (after.Track, after.Index));
            var chunkStart = original.First(o => o.Track == before.Track && o.Chunk == before.Chunk).Offset;
            Assert.Equal(chunkStart >= threshold ? before.Offset - 8 : before.Offset, after.Offset);
        }

        Assert.Throws<OverflowException>(() => Mp4Mutations.ShiftChunkOffsets(built.Bytes, built.Layout, 0, uint.MaxValue));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SplitMdat_KeepsEverySampleAddressable(bool moovFirst, bool co64)
    {
        var built = Basic(s =>
        {
            s.MoovFirst = moovFirst;
            if (co64) s.Tracks.ForEach(t => t.OffsetBox = Mp4ChunkOffsetMode.Co64);
        });
        var split = built.Layout.TrackSamples(0).First(x => x.Chunk == 1).Offset;
        var free = Mp4Mutations.MakeBox("free", new byte[20]);
        var result = Mp4Mutations.SplitMdat(built.Bytes, built.Layout, "mdat", split, free);

        var layout = Mp4Mutations.Relayout(result);
        Assert.Equal(["mdat", "free", "mdat"], layout.TopLevel.Where(b => b.Type is "mdat" or "free").Select(b => b.Type).ToArray());
        Assert.Equal(built.Bytes.Length + free.Length + 8, result.Length);
        Assert.Equal(split - built.Layout.Box("mdat").Offset, layout.Box("mdat[0]").Size);

        var original = built.Layout.Samples.ToDictionary(x => (x.Track, x.Index), x => built.Bytes.AsSpan((int)x.Offset, x.Size).ToArray());
        var read = Mp4TableReader.Read(result);
        Assert.Equal(original.Count, read.Count);
        Assert.All(read, x => Assert.Equal(original[(x.Track, x.Index)], result.AsSpan((int)x.Offset, (int)x.Size).ToArray()));
        Assert.All(read, x => Assert.Contains(layout.TopLevel.Where(b => b.Type == "mdat"), m => x.Offset >= m.PayloadOffset && x.Offset + x.Size <= m.End));

        var withoutFree = Mp4Mutations.SplitMdat(built.Bytes, built.Layout, "mdat", split);
        Assert.Equal(built.Bytes.Length + 8, withoutFree.Length);
    }

    [Fact]
    public void SplitMdat_RejectsWhatItCannotSplit()
    {
        var built = Basic();
        var mdat = built.Layout.Box("mdat");
        Assert.Throws<ArgumentException>(() => Mp4Mutations.SplitMdat(built.Bytes, built.Layout, "moov", mdat.PayloadOffset + 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.SplitMdat(built.Bytes, built.Layout, "mdat", mdat.PayloadOffset));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Mutations.SplitMdat(built.Bytes, built.Layout, "mdat", mdat.End));

        var large = Basic(s => { s.Wide = true; s.LargeMdatHeader = true; });
        Assert.Throws<ArgumentException>(() => Mp4Mutations.SplitMdat(large.Bytes, large.Layout, "mdat", large.Layout.Box("mdat").PayloadOffset + 10));
    }

    [Fact]
    public void CountMutations_UsesTheDocumentedValuesAndNames()
    {
        var entries = new byte[] { 0, 0, 0, 0 }.Concat(Be32(3)).Concat(Be32(10, 512, 10, 512, 10, 512)).ToArray();
        var file = Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", Mp4Mutations.MakeBox("stts", entries))))));
        var layout = Mp4Mutations.Relayout(file);
        const string path = "moov/trak/mdia/minf/stbl/stts";
        var count = layout.Box(path).PayloadOffset + 4;

        var mutations = Mp4Mutations.CountMutations(file, layout, path).ToList();
        Assert.Equal(
            [$"{path}: entry_count=0", $"{path}: entry_count=1", $"{path}: entry_count=actual+1", $"{path}: entry_count=2^31", $"{path}: entry_count=2^32-1"],
            mutations.Select(m => m.Name).ToArray());
        Assert.Equal([0u, 1u, 4u, 1u << 31, uint.MaxValue], mutations.Select(m => BinaryPrimitives.ReadUInt32BigEndian(m.Bytes.AsSpan((int)count))).ToArray());
        Assert.All(mutations, m => AssertOnlyChanged(file, m.Bytes, count, m.Bytes.AsSpan((int)count, 4).ToArray()));
    }

    [Fact]
    public void CountMutations_AddsTheFittingCountWhenTheDeclaredCountLies()
    {
        var liar = new byte[] { 0, 0, 0, 0 }.Concat(Be32(100)).Concat(Be32(10, 512, 10, 512, 10, 512)).ToArray();
        var file = Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", Mp4Mutations.MakeBox("stts", liar))))));
        var layout = Mp4Mutations.Relayout(file);
        var names = Mp4Mutations.CountMutations(file, layout, "moov/trak/mdia/minf/stbl/stts").Select(m => m.Name[(m.Name.IndexOf(": ", StringComparison.Ordinal) + 2)..]).ToArray();
        Assert.Equal(["entry_count=0", "entry_count=1", "entry_count=actual+1", "entry_count=fit+1", "entry_count=2^31", "entry_count=2^32-1"], names);
    }

    [Fact]
    public void CountMutations_RunsOfTrunUseSampleCountAtOffsetFour()
    {
        var trun = Mp4Mutations.MakeBox("trun", new byte[] { 0, 0, 3, 1 }.Concat(Be32(2, 0)).Concat(Be32(512, 100, 512, 100)).ToArray());
        var file = Box("moof", Box("traf", trun));
        var layout = Mp4Mutations.Relayout(file);
        var mutations = Mp4Mutations.CountMutations(file, layout, "moof/traf/trun").ToList();
        var position = layout.Box("moof/traf/trun").PayloadOffset + 4;
        Assert.Equal([0u, 1u, 3u, 1u << 31, uint.MaxValue], mutations.Select(m => BinaryPrimitives.ReadUInt32BigEndian(m.Bytes.AsSpan((int)position))).ToArray());
    }

    [Fact]
    public void CountMutations_ValidatesItsArgumentsBeforeEnumerating()
    {
        var built = Basic();
        Assert.Throws<KeyNotFoundException>(() => Mp4Mutations.CountMutations(built.Bytes, built.Layout, "moov/trak[0]/nope"));
        Assert.Throws<ArgumentException>(() => Mp4Mutations.CountMutations(built.Bytes, built.Layout, "moov/mvhd"));
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("fragmented")]
    public void CountMutations_CoverEveryCountBoxAndAreDeterministic(string kind)
    {
        var built = kind == "regular" ? Rich() : Fragmented();
        var snapshot = (byte[])built.Bytes.Clone();
        string[] supported = ["stts", "ctts", "stsc", "stco", "co64", "stss", "elst", "dref", "stsd", "stsz", "stz2", "trun"];
        var targets = built.Layout.Boxes.Where(b => supported.Contains(b.Type)).ToList();
        Assert.Contains(targets, b => b.Type == (kind == "regular" ? "ctts" : "trun"));
        if (kind == "regular") Assert.Superset(new HashSet<string>(["stts", "ctts", "stsc", "stco", "co64", "stss", "elst", "dref", "stsd", "stz2"]), new HashSet<string>(targets.Select(b => b.Type)));

        foreach (var box in targets)
        {
            var offset = box.Type is "stsz" or "stz2" ? 8 : 4;
            var position = box.PayloadOffset + offset;
            var actual = BinaryPrimitives.ReadUInt32BigEndian(built.Bytes.AsSpan((int)position));
            var first = Mp4Mutations.CountMutations(built.Bytes, built.Layout, box.Path).ToList();
            var second = Mp4Mutations.CountMutations(built.Bytes, built.Layout, box.Path).ToList();

            Assert.Equal(first.Select(m => m.Name), second.Select(m => m.Name));
            Assert.All(first.Zip(second), pair => Assert.Equal(pair.First.Bytes, pair.Second.Bytes));
            Assert.Equal(first.Count, first.Select(m => m.Name).Distinct().Count());

            var values = first.Select(m => (long)BinaryPrimitives.ReadUInt32BigEndian(m.Bytes.AsSpan((int)position))).ToList();
            Assert.DoesNotContain((long)actual, values);
            Assert.All(new long[] { 0, 1L << 31, uint.MaxValue }.Where(v => v != actual), v => Assert.Contains(v, values));
            Assert.Contains(actual + 1L, values);
            Assert.All(first, m => AssertChangedOnlyWithin(built.Bytes, m.Bytes, position, 4));
        }

        Assert.Equal(snapshot, built.Bytes);
    }

    private static void AssertChangedOnlyWithin(byte[] original, byte[] mutated, long from, int length)
    {
        Assert.Equal(original.Length, mutated.Length);
        for (var i = 0; i < original.Length; i++)
        {
            if (i >= from && i < from + length) continue;
            Assert.Equal(original[i], mutated[i]);
        }
    }
}
