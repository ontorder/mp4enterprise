using System.Globalization;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>Compact number and time text for the columns of an outline, where a full sentence would not fit.</summary>
internal static class CellText
{
    /// <summary>An exact byte count while it stays short, then a scaled one (<c>1.23 MiB</c>).</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "?";
        if (bytes < 100_000) return Fmt.Dec(bytes);
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return Fmt.Num(value, value >= 100 ? "0.#" : "0.##") + " " + units[unit];
    }

    public static string Bytes(ulong bytes) => bytes > long.MaxValue ? "?" : Bytes((long)bytes);

    public static string Bitrate(double bitsPerSecond)
    {
        if (double.IsNaN(bitsPerSecond) || double.IsInfinity(bitsPerSecond) || bitsPerSecond < 0) return "?";
        if (bitsPerSecond >= 1_000_000) return Fmt.Num(bitsPerSecond / 1_000_000, "0.##") + " Mb/s";
        if (bitsPerSecond >= 1_000) return Fmt.Num(bitsPerSecond / 1_000, "0.#") + " kb/s";
        return Fmt.Num(bitsPerSecond, "0") + " b/s";
    }

    /// <summary>Whole seconds as h:mm:ss.</summary>
    public static string Clock(long seconds)
    {
        if (seconds < 0) return "-" + Clock(-Math.Max(seconds, -long.MaxValue));
        var minutes = seconds / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}:{minutes % 60:00}:{seconds % 60:00}");
    }

    /// <summary>A length of time in seconds as h:mm:ss.mmm.</summary>
    public static string Clock(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return "?";
        return Fmt.Clock((long)Math.Round(seconds * 1000.0), 1000);
    }

    public static string Plural(long count, string singular) => Fmt.Dec(count) + " " + (count == 1 ? singular : Pluralize(singular));

    private static string Pluralize(string word)
    {
        if (word.Length > 1 && word[^1] == 'y' && "aeiou".IndexOf(word[^2]) < 0) return word[..^1] + "ies";
        if (word.EndsWith('x') || word.EndsWith('s') || word.EndsWith("ch", StringComparison.Ordinal) || word.EndsWith("sh", StringComparison.Ordinal)) return word + "es";
        return word + "s";
    }

    /// <summary>
    /// Text that came out of a file (a handler name, a message quoting one) made safe for a one-line cell: control
    /// characters become spaces and an over-long text is cut. The same instance comes back when nothing needed changing.
    /// </summary>
    public static string Clean(string text, int max)
    {
        var clean = text.Length <= max;
        if (clean)
            foreach (var c in text)
                if (Unsafe(c)) { clean = false; break; }
        if (clean) return text;

        var builder = new System.Text.StringBuilder(Math.Min(text.Length, max + 3));
        foreach (var c in text)
        {
            if (builder.Length >= max) { builder.Append("..."); break; }
            builder.Append(Unsafe(c) ? ' ' : c);
        }
        return builder.ToString();
    }

    private static bool Unsafe(char value) => char.IsControl(value) ||
        char.GetUnicodeCategory(value) == UnicodeCategory.Format;
}
