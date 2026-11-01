using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

public sealed class OutlineMathTests
{
    [Theory]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(1, 10)]
    [InlineData(10, 10)]
    public void AListThatFitsTheWindowNeverScrolls(long rowCount, int window)
    {
        Assert.Equal(0, OutlineMath.MaxTop(rowCount, window));
        Assert.Equal(0, OutlineMath.ClampTop(7, rowCount, window));
        Assert.Equal(0, OutlineMath.Scroll(0, 1_000, rowCount, window));
        Assert.Equal(0, OutlineMath.PageDown(0, rowCount, window));
        Assert.Equal(0, OutlineMath.EnsureVisible(3, rowCount - 1, rowCount, window));
        Assert.Equal(0, OutlineMath.CenterOn(rowCount / 2, rowCount, window));
        Assert.Equal(Math.Max(0, rowCount), OutlineMath.VisibleCount(0, rowCount, window));
        Assert.Equal(1.0, OutlineMath.ThumbSize(rowCount, window));
        Assert.Equal(0.0, OutlineMath.ThumbPosition(0, rowCount, window));
        Assert.Equal(0, OutlineMath.TopFromThumb(0.7, rowCount, window));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(int.MinValue)]
    public void AWindowBelowOneBehavesLikeOne(int window)
    {
        Assert.Equal(99, OutlineMath.MaxTop(100, window));
        Assert.Equal(1, OutlineMath.VisibleCount(5, 100, window));
        Assert.Equal(6, OutlineMath.PageDown(5, 100, window));
        Assert.Equal(4, OutlineMath.PageUp(5, 100, window));
        Assert.Equal(5, OutlineMath.EnsureVisible(5, 5, 100, window));
        Assert.Equal(50, OutlineMath.EnsureVisible(5, 50, 100, window));
        Assert.Equal(50, OutlineMath.CenterOn(50, 100, window));
        Assert.Equal(0.01, OutlineMath.ThumbSize(100, window), 12);
        Assert.Equal(1.0, OutlineMath.ThumbPosition(99, 100, window));
    }

    [Fact]
    public void TheLastPageIsFullAndTheVisibleCountOnlyShrinksForShortLists()
    {
        Assert.Equal(90, OutlineMath.MaxTop(100, 10));
        Assert.Equal(10, OutlineMath.VisibleCount(0, 100, 10));
        Assert.Equal(10, OutlineMath.VisibleCount(90, 100, 10));
        Assert.Equal(10, OutlineMath.VisibleCount(95, 100, 10));
        Assert.Equal(7, OutlineMath.VisibleCount(0, 7, 10));
        Assert.Equal(0, OutlineMath.VisibleCount(0, 0, 10));
        Assert.Equal(long.MaxValue - 10, OutlineMath.MaxTop(long.MaxValue, 10));
    }

    [Fact]
    public void ScrollClampsAtBothEndsAndSaturatesAbsurdDeltas()
    {
        Assert.Equal(12, OutlineMath.Scroll(10, 2, 100, 10));
        Assert.Equal(0, OutlineMath.Scroll(10, -11, 100, 10));
        Assert.Equal(90, OutlineMath.Scroll(85, 10, 100, 10));
        Assert.Equal(90, OutlineMath.Scroll(10, long.MaxValue, 100, 10));
        Assert.Equal(0, OutlineMath.Scroll(10, long.MinValue, 100, 10));
        Assert.Equal(90, OutlineMath.Scroll(long.MaxValue, 5, 100, 10));
        Assert.Equal(0, OutlineMath.Scroll(long.MinValue, -5, 100, 10));
        Assert.Equal(long.MaxValue - 10, OutlineMath.Scroll(0, long.MaxValue, long.MaxValue, 10));
    }

    [Fact]
    public void PagingMovesByWindowMinusOneAndVisitsEveryRow()
    {
        Assert.Equal(9, OutlineMath.PageDown(0, 100, 10));
        Assert.Equal(18, OutlineMath.PageDown(9, 100, 10));
        Assert.Equal(90, OutlineMath.PageDown(85, 100, 10));
        Assert.Equal(90, OutlineMath.PageDown(90, 100, 10));
        Assert.Equal(0, OutlineMath.PageUp(5, 100, 10));
        Assert.Equal(81, OutlineMath.PageUp(90, 100, 10));
        Assert.Equal(1, OutlineMath.PageDown(0, 100, 2));
        Assert.Equal(1, OutlineMath.PageDown(0, 100, 1));

        var random = new Random(17);
        for (var i = 0; i < 300; i++)
        {
            var window = random.Next(2, 60);
            var rowCount = random.NextInt64(0, 5_000);
            var max = OutlineMath.MaxTop(rowCount, window);

            var top = 0L;
            var covered = 0L;
            for (var pages = 0; ; pages++)
            {
                Assert.True(top <= covered, $"rows {covered}..{top - 1} were skipped (rowCount {rowCount}, window {window})");
                covered = Math.Max(covered, top + OutlineMath.VisibleCount(top, rowCount, window));
                var next = OutlineMath.PageDown(top, rowCount, window);
                if (next == top) break;
                Assert.Equal(Math.Min(window - 1, max - top), next - top);
                top = next;
                Assert.True(pages <= rowCount, "paging down does not terminate");
            }
            Assert.Equal(max, top);
            Assert.Equal(rowCount, covered);

            while (top > 0)
            {
                var next = OutlineMath.PageUp(top, rowCount, window);
                Assert.Equal(Math.Min(window - 1, top), top - next);
                top = next;
            }
        }
    }

    [Fact]
    public void EnsureVisibleMakesTheSmallestMove()
    {
        Assert.Equal(20, OutlineMath.EnsureVisible(20, 20, 100, 10));
        Assert.Equal(20, OutlineMath.EnsureVisible(20, 29, 100, 10));
        Assert.Equal(21, OutlineMath.EnsureVisible(20, 30, 100, 10));
        Assert.Equal(19, OutlineMath.EnsureVisible(20, 19, 100, 10));
        Assert.Equal(0, OutlineMath.EnsureVisible(20, 0, 100, 10));
        Assert.Equal(90, OutlineMath.EnsureVisible(20, 99, 100, 10));
        Assert.Equal(90, OutlineMath.EnsureVisible(95, 99, 100, 10));
        Assert.Equal(20, OutlineMath.EnsureVisible(20, -1, 100, 10));
        Assert.Equal(20, OutlineMath.EnsureVisible(20, 100, 100, 10));
        Assert.Equal(90, OutlineMath.EnsureVisible(500, 100, 100, 10));

        var random = new Random(3);
        for (var i = 0; i < 20_000; i++)
        {
            var window = random.Next(-1, 40);
            var size = Math.Max(1, window);
            var rowCount = random.NextInt64(1, 300);
            var top = random.NextInt64(-20, 400);
            var row = random.NextInt64(0, rowCount);
            var clamped = OutlineMath.ClampTop(top, rowCount, window);

            var result = OutlineMath.EnsureVisible(top, row, rowCount, window);
            Assert.InRange(result, 0, OutlineMath.MaxTop(rowCount, window));
            Assert.InRange(row, result, result + size - 1);
            if (row >= clamped && row < clamped + size) Assert.Equal(clamped, result);
            else Assert.True(result == row || result == row - size + 1, $"row {row} from top {top} moved the window to {result} (rowCount {rowCount}, window {window})");
        }
    }

    [Fact]
    public void CenterOnPutsTheRowInTheMiddleUnlessTheEndsInterfere()
    {
        Assert.Equal(45, OutlineMath.CenterOn(50, 100, 11));
        Assert.Equal(46, OutlineMath.CenterOn(50, 100, 10));
        Assert.Equal(0, OutlineMath.CenterOn(2, 100, 11));
        Assert.Equal(89, OutlineMath.CenterOn(98, 100, 11));
        Assert.Equal(0, OutlineMath.CenterOn(-7, 100, 11));
        Assert.Equal(89, OutlineMath.CenterOn(1_000, 100, 11));
        Assert.Equal(0, OutlineMath.CenterOn(5, 0, 10));
        Assert.Equal(50, OutlineMath.CenterOn(50, 100, 0));
    }

    [Fact]
    public void TheThumbIsDescribedAsFractionsOfTheTrack()
    {
        Assert.Equal(0.1, OutlineMath.ThumbSize(100, 10), 12);
        Assert.Equal(0.0, OutlineMath.ThumbPosition(0, 100, 10));
        Assert.Equal(0.5, OutlineMath.ThumbPosition(45, 100, 10));
        Assert.Equal(1.0, OutlineMath.ThumbPosition(90, 100, 10));
        Assert.Equal(1.0, OutlineMath.ThumbPosition(500, 100, 10));
        Assert.Equal(0.0, OutlineMath.ThumbPosition(-500, 100, 10));

        var huge = OutlineTree.RowLimit;
        Assert.InRange(OutlineMath.ThumbSize(huge, 50), double.Epsilon, 1e-12);
        Assert.Equal(0.0, OutlineMath.ThumbPosition(0, huge, 50));
        Assert.Equal(1.0, OutlineMath.ThumbPosition(huge, huge, 50));
    }

    [Fact]
    public void TopFromThumbClampsEveryFraction()
    {
        Assert.Equal(0, OutlineMath.TopFromThumb(double.NaN, 100, 10));
        Assert.Equal(0, OutlineMath.TopFromThumb(double.NegativeInfinity, 100, 10));
        Assert.Equal(0, OutlineMath.TopFromThumb(-0.5, 100, 10));
        Assert.Equal(0, OutlineMath.TopFromThumb(0.005, 100, 10));
        Assert.Equal(1, OutlineMath.TopFromThumb(0.011, 100, 10));
        Assert.Equal(45, OutlineMath.TopFromThumb(0.5, 100, 10));
        Assert.Equal(90, OutlineMath.TopFromThumb(1, 100, 10));
        Assert.Equal(90, OutlineMath.TopFromThumb(7.5, 100, 10));
        Assert.Equal(90, OutlineMath.TopFromThumb(double.PositiveInfinity, 100, 10));
        Assert.Equal(long.MaxValue - 10, OutlineMath.TopFromThumb(1, long.MaxValue, 10));

        // fractions just below 1 of the largest list stay inside the list and never decrease
        var max = OutlineMath.MaxTop(long.MaxValue, 10);
        var previous = 0L;
        foreach (var fraction in new[] { double.Epsilon, 1e-9, 0.25, 0.5, 0.75, 1 - 1e-9, 1 - Math.Pow(2, -53), 1.0 })
        {
            var top = OutlineMath.TopFromThumb(fraction, long.MaxValue, 10);
            Assert.InRange(top, previous, max);
            previous = top;
        }
    }

    [Fact]
    public void TheThumbRoundTripIsExactUpToTwoToTheFiftiethRowsAndCloseBeyond()
    {
        var random = new Random(5);
        for (var i = 0; i < 40_000; i++)
        {
            var window = random.Next(-2, 200);
            var rowCount = random.NextInt64((1L << random.Next(1, 51)) + 1) + 1;
            var max = OutlineMath.MaxTop(rowCount, window);
            long[] tops = [0, 1, max - 1, max, random.NextInt64(max + 1), random.NextInt64(max + 1)];
            foreach (var top in tops.Where(candidate => candidate >= 0 && candidate <= max))
            {
                var back = OutlineMath.TopFromThumb(OutlineMath.ThumbPosition(top, rowCount, window), rowCount, window);
                if (back != top) Assert.Fail($"top {top} of {rowCount} rows (window {window}) came back as {back}");
            }
        }

        var huge = OutlineTree.RowLimit;
        var maxHuge = OutlineMath.MaxTop(huge, 40);
        var last = -1L;
        for (var i = 0; i < 20_000; i++)
        {
            var top = Math.Min(maxHuge, last + 1 + random.NextInt64(maxHuge / 15_000));
            var back = OutlineMath.TopFromThumb(OutlineMath.ThumbPosition(top, huge, 40), huge, 40);
            Assert.InRange(Math.Abs(back - top), 0, (top >> 51) + 1);
            last = top;
        }
    }

    [Fact]
    public void TheWindowReadsExactlyTheRowsTheMathPromises()
    {
        var tree = new OutlineTree(new ProceduralOutlineSource(1, 1_000, 3));
        tree.Expand(EntityKey.File);
        tree.Expand(EntityKey.Track(1));
        Assert.Equal(1_002, tree.RowCount);

        var buffer = new OutlineRow[25];
        foreach (var top in new long[] { -4, 0, 1, 500, 977, 978, 5_000 })
        {
            var clamped = OutlineMath.ClampTop(top, tree.RowCount, buffer.Length);
            Assert.Equal(OutlineMath.VisibleCount(top, tree.RowCount, buffer.Length), tree.ReadRows(clamped, buffer));
            Assert.Equal(clamped, buffer[0].Index);
        }

        // a hidden sample far below the window: reveal it, then scroll just far enough to see it, or to centre it
        var sample = EntityKey.Sample(1, 2_500);
        Assert.True(tree.Reveal(sample, out var row).Changed);
        Assert.Equal(1_005, tree.RowCount);

        var bottom = OutlineMath.EnsureVisible(0, row, tree.RowCount, buffer.Length);
        Assert.Equal(row - 24, bottom);
        Assert.Equal(buffer.Length, tree.ReadRows(bottom, buffer));
        Assert.Equal(sample, buffer[^1].Key);

        var centre = OutlineMath.CenterOn(row, tree.RowCount, buffer.Length);
        Assert.Equal(buffer.Length, tree.ReadRows(centre, buffer));
        Assert.Equal(sample, buffer[12].Key);

        tree.Collapse(EntityKey.File);
        Assert.Equal(1, tree.RowCount);
        Assert.Equal(OutlineMath.VisibleCount(0, tree.RowCount, buffer.Length), tree.ReadRows(OutlineMath.ClampTop(9, tree.RowCount, buffer.Length), buffer));
    }
}
