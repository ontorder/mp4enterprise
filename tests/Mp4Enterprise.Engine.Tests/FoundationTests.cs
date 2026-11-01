using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Bits;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class FoundationTests
{
    private static byte[] Bits(string bits)
    {
        var clean = new string(bits.Where(c => c is '0' or '1').ToArray());
        var bytes = new byte[(clean.Length + 7) / 8];
        for (var i = 0; i < clean.Length; i++)
            if (clean[i] == '1') bytes[i / 8] |= (byte)(0x80 >> (i % 8));
        return bytes;
    }

    [Fact]
    public void BitReaderReadsFixedWidthFieldsAcrossByteBoundaries()
    {
        var reader = new BitReader(Bits("101 1001101 0101"));
        Assert.Equal(0b101u, reader.ReadBits(3));
        Assert.Equal(0b1001101u, reader.ReadBits(7));
        Assert.Equal(0b0101u, reader.ReadBits(4));
        Assert.False(reader.Failed);
        Assert.Equal(0u, reader.ReadBits(8));
        Assert.True(reader.Failed);
    }

    [Fact]
    public void BitReaderDecodesExpGolombCodes()
    {
        var reader = new BitReader(Bits("1 010 011 00100 00101 00110 00111 0001000"));
        var values = new uint[8];
        for (var i = 0; i < values.Length; i++) values[i] = reader.ReadUe();
        Assert.Equal([0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u], values);
        Assert.False(reader.Failed);

        var signed = new BitReader(Bits("1 010 011 00100 00101"));
        var deltas = new int[5];
        for (var i = 0; i < deltas.Length; i++) deltas[i] = signed.ReadSe();
        Assert.Equal([0, 1, -1, 2, -2], deltas);
    }

    [Fact]
    public void BitReaderRejectsOverlongExpGolombInsteadOfWrapping()
    {
        var reader = new BitReader(new byte[8]);
        Assert.Equal(0u, reader.ReadUe());
        Assert.True(reader.Failed);
    }

    [Fact]
    public void BitReaderFindsTheRbspStopBitAndIgnoresCabacZeroWords()
    {
        var data = Bits("101 1 0000").Concat(new byte[] { 0, 0 }).ToArray();
        var reader = new BitReader(data);
        reader.ReadBits(3);
        Assert.False(reader.MoreRbspData());
        var earlier = new BitReader(data);
        earlier.ReadBits(2);
        Assert.True(earlier.MoreRbspData());
        Assert.False(new BitReader(new byte[4]).MoreRbspData());
    }

    [Fact]
    public void FileMediaSourceReadsRangesAndReturnsShortCountsOnlyAtEof()
    {
        using var files = new TestFiles();
        var path = files.Write("source.bin", Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray());
        using var source = new FileMediaSource(path);
        Assert.Equal(1000, source.Length);

        var buffer = new byte[100];
        Assert.Equal(100, source.Read(10, buffer));
        Assert.Equal(10, buffer[0]);
        Assert.Equal(109, buffer[99]);
        Assert.Equal(50, source.Read(950, buffer));
        Assert.Equal(0, source.Read(1000, buffer));
        Assert.Equal(0, source.Read(-5, buffer));
    }

    [Fact]
    public void PageReaderMatchesDirectReadsAndChargesEveryFetchedByte()
    {
        var data = Enumerable.Range(0, 20_000).Select(i => (byte)(i * 7)).ToArray();
        using var source = new MemoryMediaSource(data);
        var budget = AnalysisBudget.Unlimited();
        var pages = new PageReader(source, 4096, budget);
        var random = new Random(1234);
        var expected = new byte[300];
        var actual = new byte[300];
        for (var i = 0; i < 400; i++)
        {
            var offset = random.Next(-10, 20_100);
            var length = random.Next(0, 300);
            var direct = source.Read(offset, expected.AsSpan(0, length));
            var paged = pages.Read(offset, actual.AsSpan(0, length));
            Assert.Equal(direct, paged);
            Assert.True(expected.AsSpan(0, direct).SequenceEqual(actual.AsSpan(0, paged)));
        }
        Assert.Equal(pages.FetchedBytes, budget.ReadBytes);
        Assert.True(pages.FetchedBytes > 0);
    }

    [Fact]
    public void PageReaderServesRepeatedSmallReadsFromOnePage()
    {
        using var source = new MemoryMediaSource(new byte[10_000]);
        var pages = new PageReader(source, 4096);
        var tiny = new byte[8];
        for (var i = 0; i < 100; i++) pages.Read(i * 8, tiny);
        Assert.Equal(4096, pages.FetchedBytes);
    }

    [Fact]
    public void BudgetReportsExhaustionAndThrowsOnlyForCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var budget = new AnalysisBudget(TimeSpan.FromDays(1), maxReadBytes: 100, maxStateBytes: 1000, cts.Token);
        Assert.False(budget.ShouldStop());
        budget.AddRead(100);
        Assert.True(budget.ShouldStop());
        Assert.Equal("read-budget", budget.ExhaustedReason);
        Assert.True(budget.TryReserveState(1000));
        Assert.False(budget.TryReserveState(1));
        budget.ReleaseState(500);
        Assert.True(budget.TryReserveState(500));
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => budget.ShouldStop());

        var expired = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, CancellationToken.None);
        Assert.True(expired.ShouldStop());
        Assert.Equal("time-budget", expired.ExhaustedReason);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("box:0")]
    [InlineData("box:12345")]
    [InlineData("trk:2")]
    [InlineData("sec:1:3600")]
    [InlineData("chk:1:7")]
    [InlineData("smp:2:1000000")]
    [InlineData("gap:4096")]
    [InlineData("fnd:9")]
    [InlineData("gop:1:12")]
    public void EntityKeyRoundTripsItsCanonicalText(string text)
    {
        Assert.True(EntityKey.TryParse(text, out var key));
        Assert.Equal(text, key.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("smp:1")]
    [InlineData("smp:1:2:3")]
    [InlineData("smp:01:2")]
    [InlineData("smp:+1:2")]
    [InlineData("smp:-1:2")]
    [InlineData("trk:1:2")]
    [InlineData("box:x")]
    [InlineData("file:1")]
    [InlineData("SMP:1:2")]
    [InlineData("smp:1: 2")]
    [InlineData("gop:3")]
    public void EntityKeyRejectsAnythingThatIsNotCanonical(string text)
    {
        Assert.False(EntityKey.TryParse(text, out _));
    }

    [Fact]
    public void EntityKeyKnowsWhichTrackItBelongsTo()
    {
        Assert.Equal(3, EntityKey.Sample(3, 9).TrackOrdinal);
        Assert.Equal(2, EntityKey.Second(2, 4).TrackOrdinal);
        Assert.Equal(2, EntityKey.Gop(2, 4).TrackOrdinal);
        Assert.Equal(0, EntityKey.Box(3).TrackOrdinal);
        Assert.Equal(0, EntityKey.File.TrackOrdinal);
    }
}
