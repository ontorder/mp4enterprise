using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Sample dependency summary of an <c>sdtp</c> box: one byte per sample describing what it depends on.</summary>
internal sealed record SdtpInfo(int SampleCount, int IndependentSamples, int DependentSamples, int DisposableSamples);

/// <summary>Parser for <c>sdtp</c> (full box; the sample count is the payload length minus four, as FFmpeg derives it).</summary>
internal static class SdtpBox
{
    public static SdtpInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("sdtp", "Sample dependency types");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "sdtp", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }

        var entries = r.Rest;
        int independent = 0, dependent = 0, disposable = 0;
        foreach (var value in entries)
        {
            var dependsOn = (value >> 4) & 3;
            if (dependsOn == 2) independent++;
            else if (dependsOn == 1) dependent++;
            if (((value >> 2) & 3) == 2) disposable++;
        }

        if (r.Recorder is { } recorder)
        {
            recorder.Field("sample_count", "Sample count", Fmt.Dec(entries.Length), "one byte per sample after the version and flags");
            recorder.Field("independent_samples", "Samples that depend on no other", Fmt.Dec(independent));
            recorder.Field("dependent_samples", "Samples that depend on others", Fmt.Dec(dependent));
            recorder.Field("disposable_samples", "Samples no other sample depends on", Fmt.Dec(disposable));
            var shown = BoxParse.PageCount(entries.Length, hints.FirstEntry, hints.MaxEntries);
            if (shown > 0)
            {
                BoxParse.BeginTable(recorder, "sdtp", "Samples");
                for (var i = 0; i < shown; i++)
                {
                    var at = (int)hints.FirstEntry + i;
                    var value = entries[at];
                    var offset = r.Offset + at;
                    recorder.Enter("entry", "Sample " + Fmt.Dec(at + 1), offset, 1);
                    recorder.Bits("is_leading", "Is leading", (ulong)(value >> 6), offset, 0, 2, LeadingText(value >> 6));
                    recorder.Bits("sample_depends_on", "Depends on", (ulong)((value >> 4) & 3), offset, 2, 2, DependsText((value >> 4) & 3));
                    recorder.Bits("sample_is_depended_on", "Is depended on", (ulong)((value >> 2) & 3), offset, 4, 2, DependedOnText((value >> 2) & 3));
                    recorder.Bits("sample_has_redundancy", "Has redundancy", (ulong)(value & 3), offset, 6, 2, RedundancyText(value & 3));
                    recorder.Leave();
                }
                BoxParse.EndTable(recorder, entries.Length, hints.FirstEntry, shown);
            }
        }
        r.Skip(entries.Length);
        r.Leave();
        return new SdtpInfo(entries.Length, independent, dependent, disposable);
    }

    private static string? LeadingText(int value) => value switch
    {
        1 => "leading sample that cannot be decoded on its own",
        2 => "not a leading sample",
        3 => "leading sample that can be decoded",
        _ => null
    };

    private static string? DependsText(int value) => value switch
    {
        1 => "depends on other samples",
        2 => "depends on no other sample (an intra picture)",
        3 => "reserved value",
        _ => null
    };

    private static string? DependedOnText(int value) => value switch
    {
        1 => "other samples may depend on it",
        2 => "no other sample depends on it (disposable)",
        3 => "reserved value",
        _ => null
    };

    private static string? RedundancyText(int value) => value switch
    {
        1 => "the sample has redundant coding",
        2 => "no redundant coding",
        3 => "reserved value",
        _ => null
    };
}

/// <summary>Partial sync sample table (QuickTime): the sample numbers of partial sync points.</summary>
internal sealed record StpsInfo(uint EntryCount, bool Truncated);

/// <summary>Parser for <c>stps</c> (full box, entry_count then one 32-bit sample number per entry).</summary>
internal static class StpsBox
{
    public static StpsInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("stps", "Partial sync samples");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "stps", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var count = r.U32("entry_count", "Entry count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "stps", payload.Length, 8);
            return null;
        }

        var available = r.Remaining / 4;
        var entries = (int)Math.Min(count, (uint)available);
        var shown = BoxParse.PageCount(entries, hints.FirstEntry, hints.MaxEntries);
        if (r.Recorder is { } recorder && shown > 0)
        {
            BoxParse.BeginTable(recorder, "stps", "Samples");
            r.Skip((int)hints.FirstEntry * 4);
            for (var i = 0; i < shown; i++) r.U32("sample_number", "Sample number");
            BoxParse.EndTable(recorder, entries, hints.FirstEntry, shown);
        }
        r.Leave();
        var truncated = count > entries;
        if (truncated) BoxParse.TooShort(ctx, "stps", payload.Length, 8L + count * 4, $"{count} entries");
        return new StpsInfo(count, truncated);
    }
}

/// <summary>Sample padding bits: how many padding bits finish the last byte of each sample (rare; ISO/IEC 14496-12 <c>padb</c>).</summary>
internal sealed record PadbInfo(uint SampleCount, int PaddedSamples, bool Truncated);

/// <summary>Parser for <c>padb</c> (full box, sample_count, then two samples per byte: reserved bit + three padding bits each).</summary>
internal static class PadbBox
{
    public static PadbInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("padb", "Padding bits");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "padb", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var count = r.U32("sample_count", "Sample count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "padb", payload.Length, 8);
            return null;
        }

        var table = r.Rest;
        var samples = (int)Math.Min(count, (uint)Math.Min(int.MaxValue, table.Length * 2L));
        var padded = 0;
        for (var i = 0; i < samples; i++)
            if (PadAt(table, i) != 0) padded++;

        if (r.Recorder is { } recorder)
        {
            recorder.Field("padded_samples", "Samples with padding", Fmt.Dec(padded));
            var shown = BoxParse.PageCount(samples, hints.FirstEntry, hints.MaxEntries);
            if (shown > 0)
            {
                BoxParse.BeginTable(recorder, "padb", "Samples");
                for (var i = 0; i < shown; i++)
                {
                    var at = (int)hints.FirstEntry + i;
                    recorder.Bits("padding_bits", "Sample " + Fmt.Dec(at + 1), (ulong)PadAt(table, at), r.Offset + at / 2, at % 2 == 0 ? 1 : 5, 3);
                }
                BoxParse.EndTable(recorder, samples, hints.FirstEntry, shown);
            }
        }
        r.Skip(table.Length);
        r.Leave();

        var truncated = count > samples;
        if (truncated) BoxParse.TooShort(ctx, "padb", payload.Length, 8L + (count + 1) / 2, $"{count} samples");
        return new PadbInfo(count, padded, truncated);
    }

    private static int PadAt(ReadOnlySpan<byte> table, int sample) => (table[sample / 2] >> (sample % 2 == 0 ? 4 : 0)) & 7;
}

/// <summary>Composition-to-decode timeline mapping: the shift and the range of composition-to-decode delays.</summary>
internal sealed record CslgInfo(byte Version, long CompositionToDecodeShift, long LeastDecodeToDisplayDelta, long GreatestDecodeToDisplayDelta,
    long CompositionStartTime, long CompositionEndTime);

/// <summary>Parser for <c>cslg</c> (full box; version 0 = five signed 32-bit fields, version 1 = five signed 64-bit fields).</summary>
internal static class CslgBox
{
    public static CslgInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("cslg", "Composition to decode timeline");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "cslg", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }

        long shift, least, greatest, start, end;
        var recording = r.Recording;
        if (version == 1)
        {
            shift = r.S64("compositionToDTSShift", "Composition to decode shift", recording ? "added to composition times so that none precedes its decode time" : null);
            least = r.S64("leastDecodeToDisplayDelta", "Least decode-to-display delay", recording ? "smallest composition time minus decode time" : null);
            greatest = r.S64("greatestDecodeToDisplayDelta", "Greatest decode-to-display delay", recording ? "largest composition time minus decode time" : null);
            start = r.S64("compositionStartTime", "Composition start time", recording ? "earliest composition time, in track time units" : null);
            end = r.S64("compositionEndTime", "Composition end time", recording ? "end of the last composition, in track time units" : null);
        }
        else
        {
            shift = r.S32("compositionToDTSShift", "Composition to decode shift", recording ? "added to composition times so that none precedes its decode time" : null);
            least = r.S32("leastDecodeToDisplayDelta", "Least decode-to-display delay", recording ? "smallest composition time minus decode time" : null);
            greatest = r.S32("greatestDecodeToDisplayDelta", "Greatest decode-to-display delay", recording ? "largest composition time minus decode time" : null);
            start = r.S32("compositionStartTime", "Composition start time", recording ? "earliest composition time, in track time units" : null);
            end = r.S32("compositionEndTime", "Composition end time", recording ? "end of the last composition, in track time units" : null);
        }
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "cslg", payload.Length, version == 1 ? 44 : 24);
            return null;
        }
        return new CslgInfo(version, shift, least, greatest, start, end);
    }
}

/// <summary>Dolby Vision configuration (<c>dvcC</c>, <c>dvvC</c> or <c>dvwC</c>): profile, level and which layers the stream carries.</summary>
internal sealed record DolbyVisionInfo(byte VersionMajor, byte VersionMinor, int Profile, int Level, bool RpuPresent, bool ElPresent, bool BlPresent,
    int BlSignalCompatibilityId, int MetadataCompression, bool HasCompatibilityId);

/// <summary>Parser for the Dolby Vision configuration record (layout as FFmpeg's <c>ff_isom_parse_dvcc_dvvc</c> reads it).</summary>
internal static class DolbyVisionBox
{
    public static DolbyVisionInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, string boxType = "dvcC")
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter(boxType, "Dolby Vision configuration");
        var major = r.U8("dv_version_major", "Version major");
        var minor = r.U8("dv_version_minor", "Version minor");
        var offset = r.Offset;
        var bits = BoxParse.QuietU16(ref r);
        var profile = bits >> 9 & 0x7F;
        var level = bits >> 3 & 0x3F;
        var rpu = (bits >> 2 & 1) != 0;
        var el = (bits >> 1 & 1) != 0;
        var bl = (bits & 1) != 0;
        if (!r.Failed && r.Recorder is { } recorder)
        {
            recorder.Bits("dv_profile", "Profile", (ulong)profile, offset, 0, 7, ProfileText(profile));
            recorder.Bits("dv_level", "Level", (ulong)level, offset, 7, 6);
            recorder.Bits("rpu_present_flag", "RPU present", (ulong)(rpu ? 1 : 0), offset + 1, 5, 1, rpu ? "reshaping and mapping metadata is carried" : null);
            recorder.Bits("el_present_flag", "Enhancement layer present", (ulong)(el ? 1 : 0), offset + 1, 6, 1);
            recorder.Bits("bl_present_flag", "Base layer present", (ulong)(bl ? 1 : 0), offset + 1, 7, 1);
        }

        var hasCompatibility = r.Remaining >= 1;
        var compatibility = 0;
        var compression = 0;
        if (hasCompatibility)
        {
            var at = r.Offset;
            var value = BoxParse.QuietByte(ref r);
            compatibility = value >> 4;
            compression = value >> 2 & 3;
            if (r.Recorder is { } rec)
            {
                rec.Bits("dv_bl_signal_compatibility_id", "Base layer compatibility", (ulong)compatibility, at, 0, 4, CompatibilityText(compatibility));
                rec.Bits("dv_md_compression", "Metadata compression", (ulong)compression, at, 4, 2, CompressionText(compression));
            }
        }
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, boxType, payload.Length, 4);
            return null;
        }
        return new DolbyVisionInfo(major, minor, profile, level, rpu, el, bl, compatibility, compression, hasCompatibility);
    }

    private static string? ProfileText(int profile) => profile switch
    {
        5 => "single layer, Dolby Vision only",
        7 => "dual layer, Blu-ray",
        8 => "single layer with a backward compatible base layer",
        9 => "single layer AVC",
        10 => "single layer AV1",
        _ => null
    };

    private static string? CompatibilityText(int id) => id switch
    {
        0 => "none",
        1 => "HDR10 compatible",
        2 => "SDR compatible",
        4 => "HLG compatible",
        _ => null
    };

    private static string? CompressionText(int value) => value switch
    {
        0 => "none",
        1 => "limited",
        2 => "reserved",
        3 => "extended",
        _ => null
    };
}
