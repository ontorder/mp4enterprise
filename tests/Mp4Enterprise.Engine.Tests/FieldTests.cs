using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Tests;

public sealed class FieldTests
{
    [Fact]
    public void ReaderReadsBigEndianValuesAndRecordsExactOffsets()
    {
        byte[] data = [0x00, 0x00, 0x00, 0x01, 0x12, 0x34, 0x61, 0x76, 0x63, 0x31, 0xFF, 0xFF, 0xFF, 0xFE];
        var recorder = new FieldRecorder("test");
        recorder.Section("Box");
        var reader = new FieldReader(data, 1000, recorder);
        reader.Enter("demo", "Demo box");
        Assert.True(reader.FullBox(out var version, out var flags));
        Assert.Equal(0, version);
        Assert.Equal(1u, flags);
        Assert.Equal(0x1234, reader.U16("word", "Word"));
        Assert.Equal(0x61766331u, reader.FourCc("kind", "Kind"));
        Assert.Equal(-2, reader.S32("delta", "Delta"));
        reader.Leave();
        Assert.False(reader.Failed);

        var rows = recorder.Complete().Rows.ToList();
        Assert.Equal("demo", rows[0].Path);
        Assert.True(rows[0].IsGroup);
        Assert.Equal(("demo.version", 1000L, 1), (rows[1].Path, rows[1].Offset, rows[1].Length));
        Assert.Equal(("demo.flags", 1001L, 3), (rows[2].Path, rows[2].Offset, rows[2].Length));
        Assert.Equal(("demo.word", "4660", 1004L), (rows[3].Path, rows[3].Raw, rows[3].Offset));
        Assert.Equal("avc1", rows[4].Raw);
        Assert.Equal("-2", rows[5].Raw);
        Assert.Equal(1, rows[1].Depth);
    }

    [Fact]
    public void ReaderLatchesFailureInsteadOfThrowingAndReturnsZero()
    {
        var reader = new FieldReader(new byte[3], 0, null);
        Assert.Equal(0u, reader.U32("a", "A"));
        Assert.True(reader.Failed);
        Assert.Equal(0, reader.U8("b", "B"));
        Assert.False(reader.Recording);
    }

    [Fact]
    public void ZeroTerminatedTextConsumesTheTerminatorAndToleratesItsAbsence()
    {
        var withTerminator = new FieldReader("hi\0rest"u8, 0, null);
        Assert.Equal("hi", withTerminator.TextZ("s", "S"));
        Assert.Equal(4, withTerminator.Remaining);
        var without = new FieldReader("tail"u8, 0, null);
        Assert.Equal("tail", without.TextZ("s", "S"));
        Assert.Equal(0, without.Remaining);
        Assert.False(without.Failed);
    }

    [Fact]
    public void RecorderCapsRowsAndSaysSo()
    {
        var recorder = new FieldRecorder("big", maxRows: 10);
        recorder.Section("Rows");
        for (var i = 0; i < 100; i++) recorder.Number("n", "n", (ulong)i, i, 1);
        var document = recorder.Complete();
        Assert.True(document.Truncated);
        Assert.Equal(11, document.Sections[0].Rows.Count);
        Assert.Contains("row limit", document.Sections[0].Rows[^1].Name);
    }

    [Fact]
    public void TableWindowsRecordTheirPlaceInTheWholeTable()
    {
        var recorder = new FieldRecorder("stts");
        recorder.Section("Entries");
        recorder.Table(totalRows: 5000, firstRow: 200);
        var section = recorder.Complete().Sections.Single();
        Assert.Equal(5000, section.TotalRows);
        Assert.Equal(200, section.FirstRow);
    }

    [Fact]
    public void FormatsCommonMp4ValuesTheSameWayEverywhere()
    {
        Assert.Equal("avc1", Fmt.FourCc(0x61766331));
        Assert.Equal("0x00000001", Fmt.FourCc(1));
        Assert.Equal("\u00A9nam", Fmt.FourCc(0xA96E616D));
        Assert.Equal("1", Fmt.Fixed16_16(0x10000));
        Assert.Equal("0.5", Fmt.Fixed8_8(128));
        Assert.Equal("not set", Fmt.MovieDate(0));
        Assert.Equal("1970-01-01 00:00:00 UTC", Fmt.MovieDate(2_082_844_800));
        Assert.Equal("2.4 s (2400 ticks at 1000/s)", Fmt.Duration(2400, 1000));
        Assert.Equal("1 KiB (1024 bytes)", Fmt.Size(1024));
        Assert.Equal("enabled, in-movie", Fmt.Flags(3, (1, "enabled"), (2, "in-movie"), (4, "in-preview")));
        Assert.Equal("(none set)", Fmt.Flags(0, (1, "enabled")));
        Assert.Contains("unknown bits 0x8", Fmt.Flags(8, (1, "enabled")));
        var twenty = new byte[20];
        twenty[1] = 0x11;
        Assert.Equal("00 11 ... (20 bytes)", Fmt.Bytes(twenty, 2));
    }
}
