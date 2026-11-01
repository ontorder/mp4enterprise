namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// Arithmetic for a virtual list that shows <c>window</c> consecutive rows of an <see cref="OutlineTree"/> starting at row
/// <c>top</c>, and for the scrollbar that goes with it. Pure functions: nothing here reads the tree, so they work for any row
/// count up to <see cref="long.MaxValue"/> and every result is a valid <c>top</c> (<c>0 &lt;= top &lt;= MaxTop</c>).
/// </summary>
/// <remarks>
/// A <c>window</c> below 1 behaves as 1 everywhere, and a <c>rowCount</c> below 1 as an empty list, so callers can pass raw
/// control sizes before the first layout pass. Additions saturate instead of overflowing. The scrollbar thumb is expressed as
/// fractions of the track (0..1); the control multiplies by its pixel length.
/// </remarks>
internal static class OutlineMath
{
    private static int Rows(int window) => Math.Max(1, window);

    /// <summary>Largest <c>top</c> that still fills the window (the last page is full); 0 when everything fits.</summary>
    public static long MaxTop(long rowCount, int window)
    {
        var size = Rows(window);
        return rowCount <= size ? 0 : rowCount - size;
    }

    public static long ClampTop(long top, long rowCount, int window) => Math.Clamp(top, 0, MaxTop(rowCount, window));

    /// <summary>Number of rows to read for the window at <paramref name="top"/>: <c>window</c>, fewer on the last page, 0 for an empty list.</summary>
    public static int VisibleCount(long top, long rowCount, int window)
    {
        if (rowCount <= 0) return 0;
        return (int)Math.Min(Rows(window), rowCount - ClampTop(top, rowCount, window));
    }

    /// <summary>Scrolls by <paramref name="delta"/> rows (negative = up) and clamps; any <c>long</c> delta is safe.</summary>
    public static long Scroll(long top, long delta, long rowCount, int window) => ClampTop(SaturatedAdd(top, delta), rowCount, window);

    /// <summary>One page is <c>window - 1</c> rows (at least 1), so the last row of a page is the first of the next.</summary>
    public static long PageDown(long top, long rowCount, int window) => Scroll(top, PageStep(window), rowCount, window);

    public static long PageUp(long top, long rowCount, int window) => Scroll(top, -PageStep(window), rowCount, window);

    private static long PageStep(int window) => Math.Max(1, Rows(window) - 1);

    /// <summary>
    /// The smallest scroll that brings <paramref name="row"/> into the window: <paramref name="top"/> if it is already visible,
    /// the row itself if it is above, the row at the bottom edge if it is below. A row outside the list changes nothing but the clamp.
    /// </summary>
    public static long EnsureVisible(long top, long row, long rowCount, int window)
    {
        var clamped = ClampTop(top, rowCount, window);
        if (row < 0 || row >= rowCount) return clamped;
        if (row < clamped) return row;
        var size = Rows(window);
        return row - clamped >= size ? row - size + 1 : clamped;
    }

    /// <summary>Puts <paramref name="row"/> in the middle of the window (the upper middle for an even window), as far as the list ends allow; a row outside the list is first moved to the nearest end.</summary>
    public static long CenterOn(long row, long rowCount, int window)
    {
        var inside = Math.Clamp(row, 0, Math.Max(0, rowCount - 1));
        return ClampTop(inside - (Rows(window) - 1) / 2, rowCount, window);
    }

    /// <summary>Share of the scrollbar track covered by the thumb: <c>window / rowCount</c>, 1 when everything fits. Never 0.</summary>
    public static double ThumbSize(long rowCount, int window)
    {
        var size = Rows(window);
        return rowCount <= size ? 1.0 : (double)size / rowCount;
    }

    /// <summary>Thumb offset as a fraction (0..1) of the free track length: 0 at the first page, 1 at the last, 0 when there is nothing to scroll.</summary>
    public static double ThumbPosition(long top, long rowCount, int window)
    {
        var max = MaxTop(rowCount, window);
        return max == 0 ? 0.0 : (double)ClampTop(top, rowCount, window) / max;
    }

    /// <summary>
    /// Inverse of <see cref="ThumbPosition"/>: the nearest <c>top</c> for a thumb fraction. NaN and negative fractions give 0,
    /// fractions of 1 or more give <see cref="MaxTop"/>. <c>TopFromThumb(ThumbPosition(top))</c> returns <c>top</c> exactly while
    /// <c>MaxTop &lt;= 2^50</c>; beyond that a double cannot tell neighbouring rows apart and the result is within a relative 2^-51.
    /// </summary>
    public static long TopFromThumb(double fraction, long rowCount, int window)
    {
        var max = MaxTop(rowCount, window);
        if (max == 0 || double.IsNaN(fraction) || fraction <= 0) return 0;
        if (fraction >= 1) return max;
        var scaled = Math.Round(fraction * max);
        return scaled >= max ? max : (long)scaled;
    }

    private static long SaturatedAdd(long value, long delta)
    {
        if (delta >= 0) return value > long.MaxValue - delta ? long.MaxValue : value + delta;
        return value < long.MinValue - delta ? long.MinValue : value + delta;
    }
}
