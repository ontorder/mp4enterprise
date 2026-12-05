using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>A data reference entry (<c>url </c> or <c>urn </c>): where the media samples of a track are stored.</summary>
internal sealed record DataEntryInfo(uint Type, bool SelfContained, string Name, string Location)
{
    public bool IsUrn => Type == DataEntryBox.Urn;
}

/// <summary>Parsers for the data entry boxes <c>url </c> and <c>urn </c> (full boxes, version 0; flag bit 0 = media data is in this file).</summary>
internal static class DataEntryBox
{
    public static readonly uint Url = Fcc.Of("url ");
    public static readonly uint Urn = Fcc.Of("urn ");

    public static DataEntryInfo? ParseUrl(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("url", "Data entry URL");
        var recording = r.Recording;
        if (!BoxParse.FullBoxHeader(ref r, ctx, "url ", payload.Length, 0, out _, out var flags, recording ? FlagsMeaning(payload) : null))
        {
            r.Leave();
            return null;
        }
        var self = (flags & 1) != 0;
        var location = "";
        if (!self && r.Remaining > 0) location = BoxParse.Text(ref r, "location", "Location");
        r.Leave();
        ReportExternal(ctx, self, location, "url ");
        return new DataEntryInfo(Url, self, "", location);
    }

    public static DataEntryInfo? ParseUrn(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("urn", "Data entry URN");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "urn ", payload.Length, 0, out _, out var flags, r.Recording ? FlagsMeaning(payload) : null))
        {
            r.Leave();
            return null;
        }
        var self = (flags & 1) != 0;
        var name = r.Remaining > 0 ? BoxParse.Text(ref r, "name", "Name") : "";
        var location = r.Remaining > 0 ? BoxParse.Text(ref r, "location", "Location") : "";
        r.Leave();
        ReportExternal(ctx, self, string.IsNullOrEmpty(location) ? name : location, "urn ");
        return new DataEntryInfo(Urn, self, name, location);
    }

    /// <summary>True when the entry box payload carries the self-contained flag; false for external references and for payloads too short to say.</summary>
    internal static bool IsSelfContained(ReadOnlySpan<byte> entryPayload) =>
        entryPayload.Length >= 4 && (entryPayload[3] & 1) != 0;

    private static string FlagsMeaning(ReadOnlySpan<byte> payload) =>
        IsSelfContained(payload) ? "self-contained: the media data is in this file" : "not self-contained: the media data is elsewhere";

    private static void ReportExternal(in BoxContext ctx, bool self, string where, string box)
    {
        if (self || ctx.Findings is null) return;
        var target = where.Length == 0 ? "another location" : $"'{where}'";
        BoxParse.Report(ctx, BoxDescriberRules.DrefExternal,
            $"The {box.TrimEnd()} entry is not self-contained: the media data is stored at {target}, which this tool cannot read",
            ctx.PayloadOffset, "url.flags");
    }
}

/// <summary>The data reference box: how many references the track has and whether they all point into this file.</summary>
internal sealed record DrefInfo(uint EntryCount, int EntriesFound, int ExternalCount);

/// <summary>Parser for <c>dref</c> (full box, version 0, entry_count, then the entry boxes).</summary>
internal static class DrefBox
{
    private const int Header = 8;

    public static DrefInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("dref", "Data reference");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "dref", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var count = r.U32("entry_count", "Entry count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "dref", payload.Length, Header);
            return null;
        }

        var found = 0;
        var external = 0;
        var shown = 0;
        var recorder = r.Recorder;
        foreach (var entry in new BoxEnumerator(payload[Header..]))
        {
            found++;
            var self = DataEntryBox.IsSelfContained(entry.Payload);
            if (!self) external++;
            if (recorder is null || found <= hints.FirstEntry || shown >= hints.MaxEntries) continue;
            shown++;
            var offset = ctx.PayloadOffset + Header + entry.Offset;
            recorder.Enter("entry", "Entry", offset, entry.HeaderSize);
            recorder.Field("type", "Type", Fmt.FourCc(entry.TypeCode), null, offset + 4, 4);
            recorder.Field("size", "Size", Fmt.Dec(entry.DeclaredSize), null, offset, 4);
            recorder.Field("self_contained", "Self-contained", self ? "yes" : "no",
                self ? "the media data is in this file" : "the media data is stored elsewhere",
                ctx.PayloadOffset + Header + entry.PayloadOffset, Math.Min(4, entry.Payload.Length));
            recorder.Leave();
        }
        BoxParse.TableNote(recorder, found, hints.FirstEntry, shown);
        r.Leave();
        return new DrefInfo(count, found, external);
    }
}
