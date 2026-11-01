using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

public sealed class CellTextTests
{
    [Theory]
    [InlineData(0L, "0")]
    [InlineData(99_999L, "99999")]
    [InlineData(100_000L, "97.66 KiB")]
    [InlineData(10_000_000L, "9.54 MiB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5 GiB")]
    [InlineData(-1L, "?")]
    public void Byte_counts_are_exact_while_short_and_scaled_after(long bytes, string expected) =>
        Assert.Equal(expected, CellText.Bytes(bytes));

    [Fact]
    public void Byte_counts_of_any_size_come_out_as_text()
    {
        Assert.Equal("?", CellText.Bytes(ulong.MaxValue));
        Assert.Equal("8388608 TiB", CellText.Bytes(long.MaxValue));
        Assert.Equal("1 TiB", CellText.Bytes(1L << 40));
    }

    [Theory]
    [InlineData(0.0, "0 b/s")]
    [InlineData(999.0, "999 b/s")]
    [InlineData(1_000.0, "1 kb/s")]
    [InlineData(1_500.0, "1.5 kb/s")]
    [InlineData(2_500_000.0, "2.5 Mb/s")]
    [InlineData(-5.0, "?")]
    [InlineData(double.NaN, "?")]
    [InlineData(double.PositiveInfinity, "?")]
    public void Bitrates_use_decimal_units_as_streaming_people_expect(double bitsPerSecond, string expected) =>
        Assert.Equal(expected, CellText.Bitrate(bitsPerSecond));

    [Theory]
    [InlineData(0L, "0:00:00")]
    [InlineData(59L, "0:00:59")]
    [InlineData(3_661L, "1:01:01")]
    [InlineData(360_000L, "100:00:00")]
    [InlineData(-61L, "-0:01:01")]
    public void Whole_seconds_read_as_a_clock(long seconds, string expected) => Assert.Equal(expected, CellText.Clock(seconds));

    [Fact]
    public void Clocks_survive_every_extreme()
    {
        Assert.NotEmpty(CellText.Clock(long.MinValue));
        Assert.NotEmpty(CellText.Clock(long.MaxValue));
        Assert.Equal("0:00:01.500", CellText.Clock(1.5));
        Assert.Equal("?", CellText.Clock(double.NaN));
        Assert.Equal("?", CellText.Clock(double.NegativeInfinity));
        Assert.NotEmpty(CellText.Clock(1e300));
    }

    [Theory]
    [InlineData(0, "sample", "0 samples")]
    [InlineData(1, "sample", "1 sample")]
    [InlineData(2, "sync sample", "2 sync samples")]
    [InlineData(2, "entry", "2 entries")]
    [InlineData(1, "entry", "1 entry")]
    [InlineData(3, "box", "3 boxes")]
    [InlineData(3, "track", "3 tracks")]
    [InlineData(2, "key", "2 keys")]
    public void Counts_are_followed_by_the_right_plural(long count, string word, string expected) =>
        Assert.Equal(expected, CellText.Plural(count, word));

    [Fact]
    public void Text_from_a_file_is_made_safe_for_one_line_and_kept_when_it_already_is()
    {
        const string fine = "Video Handler";
        Assert.Same(fine, CellText.Clean(fine, 240));
        Assert.Equal("a b c d", CellText.Clean("a\tb c\0d", 240));
        Assert.Equal("line one line two", CellText.Clean("line one\nline two", 240));
        Assert.Equal("abcde...", CellText.Clean("abcdefghij", 5));
        Assert.Equal("", CellText.Clean("", 5));
        if (CellText.Clean(new string('\u0007', 1000), 240).Any(char.IsControl)) Assert.Fail("Control characters were kept.");
        Assert.True(CellText.Clean(new string('x', 100_000), 240).Length <= 243);
    }
}
