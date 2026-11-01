using System.Globalization;
using System.Text;

namespace Mp4Enterprise.Engine.Fields;

/// <summary>Number and text formatting shared by every field describer so that equal values always read the same way.</summary>
internal static class Fmt
{
    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static string Dec(long value) => value.ToString(CultureInfo.InvariantCulture);
    public static string Dec(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Hex(ulong value, int digits = 0) =>
        "0x" + value.ToString(digits > 0 ? "X" + digits.ToString(CultureInfo.InvariantCulture) : "X", CultureInfo.InvariantCulture);

    /// <summary>Four-character code as text when printable, otherwise hexadecimal.</summary>
    public static string FourCc(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return FourCc(bytes);
    }

    public static string FourCc(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 4) return Hex(0);
        var printable = true;
        foreach (var b in bytes)
            if (b < 0x20 || b > 0x7E && b != 0xA9) { printable = false; break; }
        if (!printable) return "0x" + Convert.ToHexString(bytes);
        var chars = new char[4];
        for (var i = 0; i < 4; i++) chars[i] = bytes[i] == 0xA9 ? '\u00A9' : (char)bytes[i];
        return new string(chars);
    }

    /// <summary>Hex dump of up to <paramref name="max"/> bytes: "00 11 22 ... (+N bytes)".</summary>
    public static string Bytes(ReadOnlySpan<byte> data, int max = 16)
    {
        if (data.Length == 0) return "(empty)";
        var shown = Math.Min(max, data.Length);
        var builder = new StringBuilder(shown * 3 + 16);
        for (var i = 0; i < shown; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        if (data.Length > shown) builder.Append(" ... (").Append(data.Length).Append(" bytes)");
        return builder.ToString();
    }

    public static string Fixed16_16(uint value) =>
        (value / 65536.0).ToString("0.######", CultureInfo.InvariantCulture);

    public static string Fixed8_8(ushort value) =>
        (value / 256.0).ToString("0.###", CultureInfo.InvariantCulture);

    public static string Fixed2_30(uint value) =>
        (unchecked((int)value) / 1073741824.0).ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Seconds since 1904-01-01 UTC as used by mvhd/tkhd/mdhd; zero is conventionally "not set".</summary>
    public static string MovieDate(ulong seconds)
    {
        if (seconds == 0) return "not set";
        if (seconds > (ulong)(DateTime.MaxValue - Epoch1904).TotalSeconds) return "out of range";
        return Epoch1904.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    }

    public static string Seconds(long ticks, uint timeScale)
    {
        if (timeScale == 0) return Dec(ticks) + " ticks (timescale 0)";
        return (ticks / (double)timeScale).ToString("0.######", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>A real number in the invariant culture, so a message reads the same on every machine.</summary>
    public static string Num(double value, string format = "0.###") => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Named apart from <c>Dec</c> so that calls with a <c>uint</c> argument stay unambiguous.</summary>
    public static string Dec128(UInt128 value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Seconds128(UInt128 ticks, uint timeScale)
    {
        if (timeScale == 0) return Dec128(ticks) + " ticks (timescale 0)";
        return ((double)ticks / timeScale).ToString("0.######", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>A moment as h:mm:ss.mmm, for messages that point at a place in the timeline.</summary>
    public static string Clock(long ticks, uint timeScale)
    {
        if (timeScale == 0) return "unknown time";
        var milliseconds = Math.Round(Math.Abs((double)ticks) * 1000.0 / timeScale);
        if (milliseconds > 9e15) return "out of range";
        var total = (long)milliseconds;
        return string.Create(CultureInfo.InvariantCulture,
            $"{(ticks < 0 ? "-" : "")}{total / 3_600_000}:{total / 60_000 % 60:00}:{total / 1000 % 60:00}.{total % 1000:000}");
    }

    public static string Duration(ulong ticks, uint timeScale)
    {
        if (timeScale == 0) return Dec(ticks) + " ticks (timescale 0)";
        var seconds = ticks / (double)timeScale;
        return seconds.ToString("0.###", CultureInfo.InvariantCulture) + " s (" + Dec(ticks) + " ticks at " + Dec(timeScale) + "/s)";
    }

    public static string Size(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unit = 0;
        while (Math.Abs(value) >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0
            ? Dec(bytes) + " B"
            : value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit] + " (" + Dec(bytes) + " bytes)";
    }

    /// <summary>Names the set bits of a flag field using the supplied (mask, label) table.</summary>
    public static string Flags(uint value, params (uint Mask, string Label)[] names)
    {
        var builder = new StringBuilder();
        uint known = 0;
        foreach (var (mask, label) in names)
        {
            known |= mask;
            if ((value & mask) == 0) continue;
            if (builder.Length > 0) builder.Append(", ");
            builder.Append(label);
        }
        var unknown = value & ~known;
        if (unknown != 0)
        {
            if (builder.Length > 0) builder.Append(", ");
            builder.Append("unknown bits ").Append(Hex(unknown));
        }
        return builder.Length == 0 ? "(none set)" : builder.ToString();
    }
}
