using System.Buffers.Binary;
using System.Numerics;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Track fragment decode time: the decode time of the first sample of a fragment.</summary>
internal sealed record TfdtInfo(byte Version, ulong BaseMediaDecodeTime);

/// <summary>Parser for <c>tfdt</c> (full box; version 0 = 32-bit, version 1 = 64-bit base media decode time).</summary>
internal static class TfdtBox
{
    public static TfdtInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("tfdt", "Track fragment decode time");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "tfdt", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }
        var meaning = r.Recording ? "decode time of the first sample of the fragment, in the track's time units" : null;
        var time = version == 1 ? r.U64("baseMediaDecodeTime", "Base media decode time", meaning) : r.U32("baseMediaDecodeTime", "Base media decode time", meaning);
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "tfdt", payload.Length, version == 1 ? 12 : 8);
            return null;
        }
        return new TfdtInfo(version, time);
    }
}

/// <summary>Track fragment header: which track the fragment belongs to and the defaults its samples inherit.</summary>
internal sealed record TfhdInfo(uint Flags, uint TrackId, ulong? BaseDataOffset, uint? SampleDescriptionIndex, uint? DefaultSampleDuration,
    uint? DefaultSampleSize, uint? DefaultSampleFlags)
{
    public bool DurationIsEmpty => (Flags & TfhdBox.DurationIsEmpty) != 0;
    public bool DefaultBaseIsMoof => (Flags & TfhdBox.DefaultBaseIsMoof) != 0;
}

/// <summary>Parser for <c>tfhd</c> (full box; flags choose which optional fields follow the track id).</summary>
internal static class TfhdBox
{
    public const uint BaseDataOffsetPresent = 0x000001;
    public const uint SampleDescriptionIndexPresent = 0x000002;
    public const uint DefaultSampleDurationPresent = 0x000008;
    public const uint DefaultSampleSizePresent = 0x000010;
    public const uint DefaultSampleFlagsPresent = 0x000020;
    public const uint DurationIsEmpty = 0x010000;
    public const uint DefaultBaseIsMoof = 0x020000;

    private static readonly (uint Mask, string Name)[] FlagNames =
    [
        (BaseDataOffsetPresent, "base data offset"),
        (SampleDescriptionIndexPresent, "sample description index"),
        (DefaultSampleDurationPresent, "default sample duration"),
        (DefaultSampleSizePresent, "default sample size"),
        (DefaultSampleFlagsPresent, "default sample flags"),
        (DurationIsEmpty, "duration is empty"),
        (DefaultBaseIsMoof, "default base is moof")
    ];

    public static TfhdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("tfhd", "Track fragment header");
        var flagsMeaning = payload.Length >= 4 && r.Recording ? BoxParse.FlagList(BinaryPrimitives.ReadUInt32BigEndian(payload) & 0xFFFFFF, FlagNames) : null;
        if (!BoxParse.FullBoxHeader(ref r, ctx, "tfhd", payload.Length, 0, out _, out var flags, flagsMeaning, hexFlags: true))
        {
            r.Leave();
            return null;
        }
        var trackId = r.U32("track_ID", "Track id");
        ulong? baseOffset = null;
        uint? index = null, duration = null, size = null, sampleFlags = null;
        if ((flags & BaseDataOffsetPresent) != 0) baseOffset = r.U64("base_data_offset", "Base data offset");
        if ((flags & SampleDescriptionIndexPresent) != 0) index = r.U32("sample_description_index", "Sample description index");
        if ((flags & DefaultSampleDurationPresent) != 0) duration = r.U32("default_sample_duration", "Default sample duration");
        if ((flags & DefaultSampleSizePresent) != 0) size = r.U32("default_sample_size", "Default sample size");
        if ((flags & DefaultSampleFlagsPresent) != 0)
            sampleFlags = BoxParse.U32Hex(ref r, "default_sample_flags", "Default sample flags", static v => SampleFlagsText.Describe(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "tfhd", payload.Length, 8 + ((flags & BaseDataOffsetPresent) != 0 ? 8 : 0)
                + 4 * BitOperations.PopCount(flags & (SampleDescriptionIndexPresent | DefaultSampleDurationPresent | DefaultSampleSizePresent | DefaultSampleFlagsPresent)));
            return null;
        }
        return new TfhdInfo(flags, trackId, baseOffset, index, duration, size, sampleFlags);
    }
}

/// <summary>Track run: the samples of one run inside a fragment (sizes, durations, flags, composition offsets).</summary>
internal sealed record TrunInfo(byte Version, uint Flags, uint SampleCount, int? DataOffset, uint? FirstSampleFlags, long TotalSampleSize,
    long TotalDuration, bool Truncated);

/// <summary>Parser for <c>trun</c> (full box; flags choose the per-sample fields; version 1 makes composition offsets signed).</summary>
internal static class TrunBox
{
    public const uint DataOffsetPresent = 0x000001;
    public const uint FirstSampleFlagsPresent = 0x000004;
    public const uint SampleDurationPresent = 0x000100;
    public const uint SampleSizePresent = 0x000200;
    public const uint SampleFlagsPresent = 0x000400;
    public const uint SampleCompositionOffsetPresent = 0x000800;

    private static readonly (uint Mask, string Name)[] FlagNames =
    [
        (DataOffsetPresent, "data offset"),
        (FirstSampleFlagsPresent, "first sample flags"),
        (SampleDurationPresent, "sample duration"),
        (SampleSizePresent, "sample size"),
        (SampleFlagsPresent, "sample flags"),
        (SampleCompositionOffsetPresent, "sample composition time offset")
    ];

    public static TrunInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("trun", "Track run");
        var flagsMeaning = payload.Length >= 4 && r.Recording ? BoxParse.FlagList(BinaryPrimitives.ReadUInt32BigEndian(payload) & 0xFFFFFF, FlagNames) : null;
        if (!BoxParse.FullBoxHeader(ref r, ctx, "trun", payload.Length, 1, out var version, out var flags, flagsMeaning, hexFlags: true))
        {
            r.Leave();
            return null;
        }
        var count = r.U32("sample_count", "Sample count");
        int? dataOffset = null;
        uint? firstFlags = null;
        if ((flags & DataOffsetPresent) != 0) dataOffset = r.S32("data_offset", "Data offset", r.Recording ? "from the base data offset to the first sample of this run" : null);
        if ((flags & FirstSampleFlagsPresent) != 0)
            firstFlags = BoxParse.U32Hex(ref r, "first_sample_flags", "First sample flags", static v => SampleFlagsText.Describe(v));
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "trun", payload.Length, 8 + (dataOffset is null && (flags & DataOffsetPresent) != 0 ? 4 : 0));
            return null;
        }

        var perSample = 4 * BitOperations.PopCount(flags & (SampleDurationPresent | SampleSizePresent | SampleFlagsPresent | SampleCompositionOffsetPresent));
        var entries = perSample == 0 ? count : Math.Min(count, (uint)(r.Remaining / perSample));
        long totalSize = 0, totalDuration = 0;
        if (perSample > 0 && (flags & (SampleDurationPresent | SampleSizePresent)) != 0)
        {
            var table = r.Rest;
            var durationAt = (flags & SampleDurationPresent) != 0 ? 0 : -1;
            var sizeAt = (flags & SampleSizePresent) != 0 ? ((flags & SampleDurationPresent) != 0 ? 4 : 0) : -1;
            for (var i = 0L; i < entries; i++)
            {
                var row = table[(int)(i * perSample)..];
                if (durationAt >= 0) totalDuration += BinaryPrimitives.ReadUInt32BigEndian(row[durationAt..]);
                if (sizeAt >= 0) totalSize += BinaryPrimitives.ReadUInt32BigEndian(row[sizeAt..]);
            }
        }

        if (r.Recorder is { } recorder)
        {
            if ((flags & SampleSizePresent) != 0) recorder.Field("total_size", "Total sample size", Fmt.Size(totalSize), null);
            if ((flags & SampleDurationPresent) != 0) recorder.Field("total_duration", "Total duration", Fmt.Dec(totalDuration), "in the track's time units");
            var shown = perSample == 0 ? 0 : BoxParse.PageCount(entries, hints.FirstEntry, hints.MaxEntries);
            if (shown > 0)
            {
                BoxParse.BeginTable(recorder, "trun", "Samples");
                r.Skip((int)(hints.FirstEntry * perSample));
                for (var i = 0; i < shown; i++)
                {
                    r.Enter("sample", "Sample " + Fmt.Dec(hints.FirstEntry + i + 1));
                    if ((flags & SampleDurationPresent) != 0) r.U32("sample_duration", "Duration");
                    if ((flags & SampleSizePresent) != 0) r.U32("sample_size", "Size");
                    if ((flags & SampleFlagsPresent) != 0) BoxParse.U32Hex(ref r, "sample_flags", "Flags", static v => SampleFlagsText.Describe(v));
                    if ((flags & SampleCompositionOffsetPresent) != 0)
                    {
                        if (version == 0) r.U32("sample_composition_time_offset", "Composition time offset");
                        else r.S32("sample_composition_time_offset", "Composition time offset");
                    }
                    r.Leave();
                }
                BoxParse.EndTable(recorder, entries, hints.FirstEntry, shown);
            }
        }
        r.Leave();

        var truncated = perSample > 0 && count > entries;
        if (truncated) BoxParse.TooShort(ctx, "trun", payload.Length, 8L + count * (long)perSample, $"{count} samples");
        return new TrunInfo(version, flags, count, dataOffset, firstFlags, totalSize, totalDuration, truncated);
    }
}

/// <summary>Segment index: the byte size and duration of every subsegment, for seeking in fragmented files.</summary>
internal sealed record SidxInfo(byte Version, uint ReferenceId, uint TimeScale, ulong EarliestPresentationTime, ulong FirstOffset, uint ReferenceCount,
    long TotalReferencedSize, long TotalSubsegmentDuration, bool Truncated);

/// <summary>Parser for <c>sidx</c> (full box, versions 0 and 1; references are 12 bytes each).</summary>
internal static class SidxBox
{
    public static SidxInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("sidx", "Segment index");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "sidx", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }
        var referenceId = r.U32("reference_ID", "Reference id", r.Recording ? "the track the index describes" : null);
        var timeScale = r.U32("timescale", "Time scale", r.Recording ? "ticks per second for the times below" : null);
        ulong earliest, firstOffset;
        if (version == 1)
        {
            earliest = r.U64("earliest_presentation_time", "Earliest presentation time");
            firstOffset = r.U64("first_offset", "First offset", r.Recording ? "bytes from the end of this box to the first referenced subsegment" : null);
        }
        else
        {
            earliest = r.U32("earliest_presentation_time", "Earliest presentation time");
            firstOffset = r.U32("first_offset", "First offset", r.Recording ? "bytes from the end of this box to the first referenced subsegment" : null);
        }
        r.Skip(2);
        var count = (uint)r.U16("reference_count", "Reference count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "sidx", payload.Length, version == 1 ? 32 : 24);
            return null;
        }

        var entries = (int)Math.Min(count, (uint)(r.Remaining / 12));
        var table = r.Rest;
        long totalSize = 0, totalDuration = 0;
        for (var i = 0; i < entries; i++)
        {
            totalSize += BinaryPrimitives.ReadUInt32BigEndian(table[(i * 12)..]) & 0x7FFFFFFF;
            totalDuration += BinaryPrimitives.ReadUInt32BigEndian(table[(i * 12 + 4)..]);
        }

        if (r.Recorder is { } recorder)
        {
            if (timeScale != 0) recorder.Field("total_duration", "Total duration", Fmt.Duration((ulong)totalDuration, timeScale));
            var shown = BoxParse.PageCount(entries, hints.FirstEntry, hints.MaxEntries);
            if (shown > 0)
            {
                BoxParse.BeginTable(recorder, "sidx", "References");
                for (var i = 0; i < shown; i++)
                {
                    var at = (int)hints.FirstEntry + i;
                    var offset = r.Offset + at * 12L;
                    var first = BinaryPrimitives.ReadUInt32BigEndian(table[(at * 12)..]);
                    var third = BinaryPrimitives.ReadUInt32BigEndian(table[(at * 12 + 8)..]);
                    recorder.Enter("reference", "Reference " + Fmt.Dec(at + 1), offset, 12);
                    recorder.Bits("reference_type", "Reference type", first >> 31, offset, 0, 1, (first >> 31) == 0 ? "media" : "another sidx box");
                    recorder.Bits("referenced_size", "Referenced size", first & 0x7FFFFFFF, offset, 1, 31, "bytes");
                    recorder.Number("subsegment_duration", "Subsegment duration", BinaryPrimitives.ReadUInt32BigEndian(table[(at * 12 + 4)..]), offset + 4, 4, "in the time scale above");
                    recorder.Bits("starts_with_SAP", "Starts with a stream access point", third >> 31, offset + 8, 0, 1);
                    recorder.Bits("SAP_type", "Stream access point type", (third >> 28) & 7, offset + 8, 1, 3);
                    recorder.Bits("SAP_delta_time", "Stream access point delta", third & 0x0FFFFFFF, offset + 8, 4, 28);
                    recorder.Leave();
                }
                BoxParse.EndTable(recorder, entries, hints.FirstEntry, shown);
            }
        }
        r.Skip(entries * 12);
        r.Leave();

        var truncated = count > entries;
        if (truncated) BoxParse.TooShort(ctx, "sidx", payload.Length, (version == 1 ? 32L : 24L) + count * 12, $"{count} references");
        return new SidxInfo(version, referenceId, timeScale, earliest, firstOffset, count, totalSize, totalDuration, truncated);
    }
}

/// <summary>Protection system specific header: the DRM system id and its opaque data.</summary>
internal sealed record PsshInfo(byte Version, string SystemId, int KeyIdCount, uint DataSize, bool Truncated);

/// <summary>Parser for <c>pssh</c> (full box; version 1 adds a list of key ids before the opaque data).</summary>
internal static class PsshBox
{
    private const int MaxKeyIdsRecorded = 64;

    public static PsshInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("pssh", "Protection system specific header");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "pssh", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }
        if (r.Remaining < 16)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "pssh", payload.Length, 20);
            return null;
        }
        var systemId = FormatId(r.Rest[..16]);
        r.Recorder?.Field("system_id", "System id", systemId, SystemName(systemId), r.Offset, 16);
        r.Skip(16);
        var keyCount = 0;
        if (version >= 1)
        {
            var count = r.U32("key_id_count", "Key id count");
            var available = r.Remaining / 16;
            keyCount = (int)Math.Min(count, (uint)available);
            for (var i = 0; i < Math.Min(keyCount, MaxKeyIdsRecorded); i++)
                r.Bytes(16, "key_id", "Key id " + Fmt.Dec(i + 1));
            r.Skip(Math.Max(0, keyCount - MaxKeyIdsRecorded) * 16);
            if (count > keyCount)
            {
                r.Leave();
                BoxParse.TooShort(ctx, "pssh", payload.Length, 36L + count * 16, $"{count} key ids");
                return new PsshInfo(version, systemId, keyCount, 0, true);
            }
        }
        var dataSize = r.U32("data_size", "Data size", r.Recording ? "bytes of system-specific data" : null);
        var data = (int)Math.Min(dataSize, (uint)Math.Max(0, r.Remaining));
        if (r.Recorder is not null && data > 0)
            r.Bytes(data, "data", "System data", dataSize > data ? "shortened: the box ends first" : null);
        else r.Skip(data);
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "pssh", payload.Length, 24);
            return null;
        }
        var truncated = dataSize > data;
        if (truncated) BoxParse.TooShort(ctx, "pssh", payload.Length, 24L + dataSize, $"{dataSize} bytes of data");
        return new PsshInfo(version, systemId, keyCount, dataSize, truncated);
    }

    private static string FormatId(ReadOnlySpan<byte> id)
    {
        var hex = Convert.ToHexString(id).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static string? SystemName(string id) => id switch
    {
        "edef8ba9-79d6-4ace-a3c8-27dcd51d21ed" => "Widevine",
        "9a04f079-9840-4286-ab92-e65be0885f95" => "PlayReady",
        "94ce86fb-07ff-4f43-adb8-93d2fa968ca2" => "FairPlay",
        "1077efec-c0b2-4d02-ace3-3c1e52e2fb4b" => "Common (W3C) system id",
        "e2719d58-a985-b3c9-781a-b030af78d30e" => "ClearKey",
        _ => id
    };
}
