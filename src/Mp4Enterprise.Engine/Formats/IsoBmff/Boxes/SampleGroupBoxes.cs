using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Grouping types of sample groups registered with the MP4 registration authority.</summary>
internal static class SampleGroupTypes
{
    public static readonly uint Roll = Fcc.Of("roll");
    public static readonly uint Prol = Fcc.Of("prol");
    public static readonly uint Rap = Fcc.Of("rap ");
    public static readonly uint Sap = Fcc.Of("sap ");
    public static readonly uint Sync = Fcc.Of("sync");
    public static readonly uint Tele = Fcc.Of("tele");
    public static readonly uint Seig = Fcc.Of("seig");

    private static readonly Dictionary<uint, string> Names = new()
    {
        [Fcc.Of("alst")] = "alternative startup sequence",
        [Fcc.Of("drap")] = "dependent random access point",
        [Prol] = "pre-roll",
        [Rap] = "random access point",
        [Roll] = "roll recovery",
        [Sap] = "stream access point",
        [Seig] = "common encryption key information",
        [Sync] = "sync sample (NAL unit type)",
        [Tele] = "temporal level",
        [Fcc.Of("rash")] = "rate share",
        [Fcc.Of("refs")] = "sample references"
    };

    public static bool IsKnown(uint type) => Names.ContainsKey(type);
    public static string? Describe(uint type) => Names.GetValueOrDefault(type);
}

/// <summary>Sample-to-group box: runs of samples and the group description each run belongs to.</summary>
internal sealed record SbgpInfo(uint GroupingType, uint GroupingTypeParameter, uint EntryCount, long TotalSamples, bool Truncated);

/// <summary>Parser for <c>sbgp</c> (full box, versions 0 and 1; entries are 8 bytes: sample_count, group_description_index).</summary>
internal static class SbgpBox
{
    public static SbgpInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("sbgp", "Sample to group");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "sbgp", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }
        var type = BoxParse.FourCc(ref r, "grouping_type", "Grouping type", static t => SampleGroupTypes.Describe(t));
        uint parameter = 0;
        if (version == 1) parameter = r.U32("grouping_type_parameter", "Grouping type parameter");
        var count = r.U32("entry_count", "Entry count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "sbgp", payload.Length, version == 1 ? 16 : 12);
            return null;
        }

        var available = r.Remaining / 8;
        var entries = (int)Math.Min(count, (uint)available);
        var table = r.Rest;
        long total = 0;
        for (var i = 0; i < entries; i++) total += BinaryPrimitives.ReadUInt32BigEndian(table[(i * 8)..]);

        var shown = BoxParse.PageCount(entries, hints.FirstEntry, hints.MaxEntries);
        if (r.Recorder is { } recorder && entries > 0)
        {
            BoxParse.BeginTable(recorder, "sbgp", "Entries");
            for (var i = 0; i < shown; i++)
            {
                var at = (int)hints.FirstEntry + i;
                var offset = r.Offset + at * 8L;
                recorder.Enter("entry", "Entry", offset, 8);
                recorder.Number("sample_count", "Sample count", BinaryPrimitives.ReadUInt32BigEndian(table[(at * 8)..]), offset, 4, "consecutive samples in this run");
                var index = BinaryPrimitives.ReadUInt32BigEndian(table[(at * 8 + 4)..]);
                recorder.Number("group_description_index", "Group description index", index, offset + 4, 4, index == 0 ? "0 = these samples belong to no group" : "1-based entry of the matching sgpd box");
                recorder.Leave();
            }
            BoxParse.EndTable(recorder, entries, hints.FirstEntry, shown);
        }
        r.Skip(entries * 8);
        r.Leave();

        var truncated = count > entries;
        if (truncated)
            BoxParse.TooShort(ctx, "sbgp", payload.Length, 16L + count * 8, $"{count} entries");
        if (hints.SampleCount is { } samples && total > samples && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.SbgpCountMismatch,
                $"The runs in this sbgp box add up to {total} samples but the track has only {samples}", ctx.PayloadOffset, "sbgp.entry_count");
        return new SbgpInfo(type, parameter, count, total, truncated);
    }
}

/// <summary>Sample group description box: the descriptions the entries of an <c>sbgp</c> box refer to.</summary>
internal sealed record SgpdInfo(byte Version, uint GroupingType, uint EntryCount, uint DefaultLength, uint DefaultDescriptionIndex, bool Truncated);

/// <summary>Parser for <c>sgpd</c> (full box, versions 0 to 2); entries of the common grouping types are decoded, others shown as bytes.</summary>
internal static class SgpdBox
{
    public static SgpdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("sgpd", "Sample group description");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "sgpd", payload.Length, 2, out var version, out _))
        {
            r.Leave();
            return null;
        }
        var type = BoxParse.FourCc(ref r, "grouping_type", "Grouping type", static t => SampleGroupTypes.Describe(t));
        uint defaultLength = 0;
        uint defaultIndex = 0;
        if (version >= 1) defaultLength = r.U32("default_length", "Default entry length", r.Recording ? "0 = every entry states its own length" : null);
        if (version >= 2) defaultIndex = r.U32("default_sample_description_index", "Default description index");
        var count = r.U32("entry_count", "Entry count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "sgpd", payload.Length, version >= 2 ? 20 : version == 1 ? 16 : 12);
            return null;
        }

        var truncated = false;
        var splittable = true;
        long index = 0;
        var shown = 0;
        var tableStarted = false;
        var recorder = r.Recorder;
        while (index < count && r.Remaining > 0)
        {
            var length = EntryLength(r.Rest, version, defaultLength, type, out var lengthPrefix);
            if (length == Unsplittable) { splittable = false; break; }
            if (length < 0 || (long)lengthPrefix + length > r.Remaining) { truncated = true; break; }
            index++;
            if (recorder is not null && index > hints.FirstEntry && shown < hints.MaxEntries)
            {
                if (!tableStarted)
                {
                    BoxParse.BeginTable(recorder, "sgpd", "Entries");
                    tableStarted = true;
                }
                shown++;
                recorder.Enter("entry", "Entry", r.Offset, lengthPrefix + length);
                if (lengthPrefix > 0) recorder.Number("description_length", "Entry length", (uint)length, r.Offset, 4);
                RecordEntry(recorder, type, r.Rest.Slice(lengthPrefix, length), r.Offset + lengthPrefix);
                recorder.Leave();
            }
            r.Skip(lengthPrefix + length);
        }
        if (tableStarted) BoxParse.EndTable(recorder, index, hints.FirstEntry, shown);
        if (recorder is not null && r.Remaining > 0 && (!splittable || truncated))
            recorder.Field("data", "Entry data", Fmt.Bytes(r.Rest), splittable ? "bytes after the last complete entry" : "entries of this type are shown as raw bytes", r.Offset, r.Remaining);
        r.Leave();

        if (splittable && index < count && ctx.Findings is not null)
            ctx.Report(BoxRules.PayloadTooShort, $"sgpd declares {count} entries but only {index} fit in the payload", ctx.PayloadOffset);
        if (!SampleGroupTypes.IsKnown(type) && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.SgpdUnknownType,
                $"Sample group type '{Fmt.FourCc(type)}' is not one of the commonly registered types; its entries are shown as raw bytes", ctx.PayloadOffset + 4, "sgpd.grouping_type");
        return new SgpdInfo(version, type, count, defaultLength, defaultIndex, index < count);
    }

    private const int Unsplittable = -2;

    /// <summary>
    /// Length in bytes of the next entry; -1 when the bytes that give it are missing, <see cref="Unsplittable"/> when the grouping type
    /// has no length this tool knows. <paramref name="prefix"/> is the size of an explicit length field in front of the entry.
    /// </summary>
    private static int EntryLength(ReadOnlySpan<byte> rest, byte version, uint defaultLength, uint type, out int prefix)
    {
        prefix = 0;
        if (version >= 1)
        {
            if (defaultLength != 0) return defaultLength > int.MaxValue ? -1 : (int)defaultLength;
            if (rest.Length < 4) return -1;
            prefix = 4;
            var length = BinaryPrimitives.ReadUInt32BigEndian(rest);
            return length > int.MaxValue ? -1 : (int)length;
        }
        if (type == SampleGroupTypes.Roll || type == SampleGroupTypes.Prol) return 2;
        if (type == SampleGroupTypes.Rap || type == SampleGroupTypes.Sap || type == SampleGroupTypes.Sync || type == SampleGroupTypes.Tele) return 1;
        if (type == SampleGroupTypes.Seig) return SeigLength(rest);
        return Unsplittable;
    }

    private static int SeigLength(ReadOnlySpan<byte> entry)
    {
        const int Fixed = 20;
        if (entry.Length < Fixed) return -1;
        if (entry[2] != 1 || entry[3] != 0) return Fixed;
        return entry.Length < Fixed + 1 ? -1 : Fixed + 1 + entry[Fixed];
    }

    private static void RecordEntry(FieldRecorder recorder, uint type, ReadOnlySpan<byte> entry, long offset)
    {
        if ((type == SampleGroupTypes.Roll || type == SampleGroupTypes.Prol) && entry.Length >= 2)
        {
            var distance = BinaryPrimitives.ReadInt16BigEndian(entry);
            recorder.Signed("roll_distance", "Roll distance", distance, offset, 2,
                distance < 0 ? $"decoding must start {-distance} sample(s) earlier" : distance == 0 ? "no roll needed" : $"{distance} sample(s) after");
        }
        else if (type == SampleGroupTypes.Rap && entry.Length >= 1)
        {
            recorder.Bits("num_leading_samples_known", "Leading samples known", (ulong)(entry[0] >> 7), offset, 0, 1);
            recorder.Bits("num_leading_samples", "Leading samples", (ulong)(entry[0] & 0x7F), offset, 1, 7);
        }
        else if (type == SampleGroupTypes.Sap && entry.Length >= 1)
        {
            recorder.Bits("dependent_flag", "Dependent flag", (ulong)(entry[0] >> 7), offset, 0, 1);
            recorder.Bits("SAP_type", "Stream access point type", (ulong)(entry[0] & 0x0F), offset, 4, 4);
        }
        else if (type == SampleGroupTypes.Sync && entry.Length >= 1)
            recorder.Bits("NAL_unit_type", "NAL unit type", (ulong)(entry[0] & 0x3F), offset, 2, 6);
        else if (type == SampleGroupTypes.Tele && entry.Length >= 1)
            recorder.Bits("level_independently_decodable", "Level independently decodable", (ulong)(entry[0] >> 7), offset, 0, 1);
        else if (type == SampleGroupTypes.Seig && entry.Length >= 20)
        {
            recorder.Bits("crypt_byte_block", "Encrypted blocks in a pattern", (ulong)(entry[1] >> 4), offset + 1, 0, 4);
            recorder.Bits("skip_byte_block", "Clear blocks in a pattern", (ulong)(entry[1] & 0x0F), offset + 1, 4, 4);
            recorder.Number("isProtected", "Is protected", entry[2], offset + 2, 1, entry[2] == 1 ? "samples are encrypted" : entry[2] == 0 ? "samples are in the clear" : null);
            recorder.Number("Per_Sample_IV_Size", "Per-sample IV size", entry[3], offset + 3, 1);
            recorder.Field("KID", "Key id", Convert.ToHexString(entry.Slice(4, 16)), null, offset + 4, 16);
        }
        else if (entry.Length > 0)
            recorder.Field("data", "Entry data", Fmt.Bytes(entry), null, offset, entry.Length);
    }
}
