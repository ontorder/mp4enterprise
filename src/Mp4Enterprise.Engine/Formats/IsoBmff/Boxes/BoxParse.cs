using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>
/// Optional facts the caller knows about the box being described and the surrounding movie. Every member is optional:
/// a describer skips the cross-checks that need a value that was not supplied, and never guesses.
/// </summary>
internal sealed record BoxHints
{
    /// <summary>Real payload length when the span handed to the describer is only a prefix (padding, mdat).</summary>
    public long? PayloadLength { get; init; }
    /// <summary>Size of the box header in bytes (8, 16 for a 64-bit size); lets <c>mdat</c> record its header fields.</summary>
    public int HeaderSize { get; init; }
    /// <summary>Total box size as declared in the header (0 = extends to the end of the file).</summary>
    public long DeclaredSize { get; init; }
    /// <summary>Coded picture size of the sample entry a visual box belongs to (for the clap aperture check).</summary>
    public int EntryWidth { get; init; }
    public int EntryHeight { get; init; }
    /// <summary>Track ids that exist in the movie (for tref references).</summary>
    public IReadOnlyCollection<uint>? TrackIds { get; init; }
    /// <summary>Sample count of the track the box belongs to (for sbgp totals).</summary>
    public long? SampleCount { get; init; }
    /// <summary>First table entry to record and the page size, for boxes whose tables can be long.</summary>
    public long FirstEntry { get; init; }
    public int MaxEntries { get; init; } = BoxParse.DefaultPage;
    /// <summary>Movie timescale (mvhd), used to show durations of mehd.</summary>
    public uint MovieTimeScale { get; init; }
    /// <summary>Key names of the movie's <c>keys</c> box, used to name numbered <c>ilst</c> items.</summary>
    public IReadOnlyList<string>? MetadataKeys { get; init; }

    public static BoxHints None { get; } = new();
}

/// <summary>Shared mechanics of the box describers: reads whose meaning depends on the value, and the shared syntax findings.</summary>
internal static class BoxParse
{
    /// <summary>Table rows recorded per page; longer tables get a note row and can be paged with <see cref="BoxHints.FirstEntry"/>.</summary>
    public const int DefaultPage = 200;

    public static byte U8(ref FieldReader r, string id, string name, Func<byte, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 1) text = meaning(r.Rest[0]);
        return r.U8(id, name, text);
    }

    public static ushort U16(ref FieldReader r, string id, string name, Func<ushort, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 2) text = meaning(BinaryPrimitives.ReadUInt16BigEndian(r.Rest));
        return r.U16(id, name, text);
    }

    public static uint U32(ref FieldReader r, string id, string name, Func<uint, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 4) text = meaning(BinaryPrimitives.ReadUInt32BigEndian(r.Rest));
        return r.U32(id, name, text);
    }

    public static uint FourCc(ref FieldReader r, string id, string name, Func<uint, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 4) text = meaning(BinaryPrimitives.ReadUInt32BigEndian(r.Rest));
        return r.FourCc(id, name, text);
    }

    public static short S16(ref FieldReader r, string id, string name, Func<short, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 2) text = meaning(BinaryPrimitives.ReadInt16BigEndian(r.Rest));
        return r.S16(id, name, text);
    }

    public static int S32(ref FieldReader r, string id, string name, Func<int, string?> meaning)
    {
        string? text = null;
        if (r.Recording && r.Remaining >= 4) text = meaning(BinaryPrimitives.ReadInt32BigEndian(r.Rest));
        return r.S32(id, name, text);
    }

    /// <summary>
    /// Reads and records version and flags of a full box. Returns false (after reporting) when the box is too short for them
    /// or its version is newer than <paramref name="highestVersion"/>; the caller then stops reading and returns no model.
    /// </summary>
    public static bool FullBoxHeader(ref FieldReader r, in BoxContext ctx, string box, int payloadLength, int highestVersion,
        out byte version, out uint flags, string? flagsMeaning = null, bool hexFlags = false)
    {
        if (hexFlags && r.Recorder is { } recorder)
        {
            version = r.U8("version", "Version");
            var at = r.Offset;
            flags = r.Remaining >= 3 ? (uint)(r.Rest[0] << 16 | r.Rest[1] << 8 | r.Rest[2]) : 0;
            r.Skip(3);
            if (!r.Failed) recorder.Field("flags", "Flags", Fmt.Hex(flags, 6), flagsMeaning, at, 3);
        }
        else r.FullBox(out version, out flags, flagsMeaning);
        if (r.Failed)
        {
            TooShort(ctx, box, payloadLength, 4);
            return false;
        }
        return VersionOk(ctx, box, version, highestVersion);
    }

    /// <summary>Reads a 32-bit bit set and records it in hexadecimal, with a meaning computed from its value.</summary>
    public static uint U32Hex(ref FieldReader r, string id, string name, Func<uint, string?> meaning)
    {
        var offset = r.Offset;
        var value = QuietU32(ref r);
        if (r.Recorder is { } recorder && !r.Failed) recorder.Field(id, name, Fmt.Hex(value, 8), meaning(value), offset, 4);
        return value;
    }

    /// <summary>Reads one byte without recording it, so its bit fields can be recorded individually.</summary>
    public static byte QuietByte(ref FieldReader r)
    {
        if (r.Remaining < 1) { r.Skip(1); return 0; }
        var value = r.Rest[0];
        r.Skip(1);
        return value;
    }

    public static uint QuietU32(ref FieldReader r)
    {
        if (r.Remaining < 4) { r.Skip(4); return 0; }
        var value = BinaryPrimitives.ReadUInt32BigEndian(r.Rest);
        r.Skip(4);
        return value;
    }

    public static ushort QuietU16(ref FieldReader r)
    {
        if (r.Remaining < 2) { r.Skip(2); return 0; }
        var value = BinaryPrimitives.ReadUInt16BigEndian(r.Rest);
        r.Skip(2);
        return value;
    }

    /// <summary>Records a bit field of the byte that starts at <paramref name="offset"/> (most significant bit is bit 0).</summary>
    public static void Bits(ref FieldReader r, string id, string name, int value, long offset, int bitStart, int bitLength, string? meaning = null) =>
        r.Recorder?.Bits(id, name, (ulong)value, offset, bitStart, bitLength, meaning);

    public static void TooShort(in BoxContext ctx, string box, int have, long need, string? what = null)
    {
        if (ctx.Findings is null) return;
        var message = need > 0
            ? $"{box} payload is {have} bytes but {need} are needed{(what is null ? "" : " for " + what)}"
            : $"{box} payload is {have} bytes, too short for its fields";
        ctx.Report(BoxRules.PayloadTooShort, message, ctx.PayloadOffset);
    }

    /// <summary>True when the version is one this describer can read; otherwise reports it and returns false.</summary>
    public static bool VersionOk(in BoxContext ctx, string box, byte version, int highest)
    {
        if (version <= highest) return true;
        if (ctx.Findings is not null)
            ctx.Report(BoxRules.VersionUnsupported, $"{box} version {version} is not understood (versions 0 to {highest} are read)", ctx.PayloadOffset);
        return false;
    }

    public static void Report(in BoxContext ctx, RuleInfo rule, string message, long? offset = null, string? fieldPath = null, Severity? severity = null) =>
        ctx.Findings?.Report(rule, ctx.Subject, message, offset, severity, fieldPath);

    public static string Ratio(long numerator, long denominator) =>
        denominator == 0 ? "undefined" : (numerator / (double)denominator).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Reads a NUL-terminated UTF-8 string, recording at most <paramref name="cap"/> bytes of it; the rest is skipped so a hostile length never builds a huge string.</summary>
    public static string Text(ref FieldReader r, string id, string name, int cap = 512)
    {
        var rest = r.Rest;
        var nul = rest.IndexOf((byte)0);
        var length = nul < 0 ? rest.Length : nul;
        var shown = Math.Min(length, cap);
        var text = r.Text(shown, id, name, shown < length ? $"first {shown} of {length} bytes" : null);
        if (shown < length) r.Skip(length - shown);
        if (nul >= 0) r.Skip(1);
        return text;
    }

    /// <summary>Names the flag bits that are set, for the meaning of a flags field; bits without a name are listed as a number.</summary>
    public static string FlagList(uint flags, (uint Mask, string Name)[] names)
    {
        if (flags == 0) return "none set";
        var text = new System.Text.StringBuilder();
        var known = 0u;
        foreach (var (mask, name) in names)
        {
            known |= mask;
            if ((flags & mask) == 0) continue;
            if (text.Length > 0) text.Append(", ");
            text.Append(name);
        }
        if ((flags & ~known) != 0)
        {
            if (text.Length > 0) text.Append(", ");
            text.Append("other bits 0x").Append((flags & ~known).ToString("X"));
        }
        return text.ToString();
    }

    /// <summary>The effective number of entries to record on this page.</summary>
    public static int PageCount(long total, long first, int max)
    {
        if (first < 0 || first >= total) return 0;
        return (int)Math.Min(Math.Min(total - first, Math.Max(1, max)), int.MaxValue);
    }

    /// <summary>Notes that a list was recorded only partially (no separate section, so the window is not flagged).</summary>
    public static void TableNote(FieldRecorder? recorder, long total, long first, int shown)
    {
        if (recorder is null) return;
        var after = total - first - shown;
        if (after > 0) recorder.Note($"... {Fmt.Dec(after)} more entries not shown");
    }

    /// <summary>
    /// Starts a separate section for a long table. The section has no row of its own for the box, so the root group is entered
    /// again and row paths keep their <paramref name="root"/> prefix; the caller's final <c>Leave</c> closes it.
    /// </summary>
    public static void BeginTable(FieldRecorder? recorder, string root, string title)
    {
        if (recorder is null) return;
        recorder.Section(title);
        recorder.Enter(root, title);
    }

    /// <summary>Tells the recorder which window of the table was recorded and notes what was left out.</summary>
    public static void EndTable(FieldRecorder? recorder, long total, long first, int shown)
    {
        if (recorder is null) return;
        recorder.Table(total, first);
        TableNote(recorder, total, first, shown);
    }
}
