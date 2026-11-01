using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>
/// Parsers of the small header boxes of the movie. Convention shared by every box parser: given the payload bytes and
/// a <see cref="BoxContext"/>, return the decoded model or null when the box is too short or uses a version this tool
/// does not decode. Rows are recorded only when the context carries a recorder, and syntax findings are reported only
/// when it carries a sink, so one code path serves scanning and displaying.
/// </summary>
internal static class HeaderBoxes
{
    internal static bool Fail(in BoxContext ctx, string box, ref FieldReader r)
    {
        if (!r.Failed) return false;
        ctx.Report(BoxRules.PayloadTooShort, $"The {box} box has only {Fmt.Dec(r.Position)} readable bytes, fewer than its fixed fields need.",
            ctx.PayloadOffset, box);
        return true;
    }

    internal static bool UnsupportedVersion(in BoxContext ctx, string box, byte version, int maxVersion)
    {
        if (version <= maxVersion) return false;
        ctx.Report(BoxRules.VersionUnsupported, $"The {box} box uses version {version}, which is not defined for this box; its fields were not decoded.",
            ctx.PayloadOffset, box + ".version");
        return true;
    }

    internal static byte ReadVersion(ref FieldReader r, string versionMeaning64 = "64-bit time and duration fields")
    {
        var peek = r.PeekU8();
        var meaning = r.Recording ? peek == 0 ? "32-bit time and duration fields" : peek == 1 ? versionMeaning64 : "unknown version" : null;
        return r.U8("version", "Version", meaning);
    }

    internal static ulong ReadTime(ref FieldReader r, byte version, string id, string name)
    {
        var meaning = r.Recording ? Fmt.MovieDate(version == 1 ? r.PeekU64() : r.PeekU32()) : null;
        return version == 1 ? r.U64(id, name, meaning) : r.U32(id, name, meaning);
    }

    internal static ulong ReadDuration(ref FieldReader r, byte version, uint timeScale, string id, string name)
    {
        string? meaning = null;
        if (r.Recording)
        {
            var peek = version == 1 ? r.PeekU64() : r.PeekU32();
            var unknown = version == 1 ? peek == ulong.MaxValue : peek == uint.MaxValue;
            meaning = unknown ? "unknown (all bits set): the writer did not know the duration" : Fmt.Duration(peek, timeScale);
        }
        return version == 1 ? r.U64(id, name, meaning) : r.U32(id, name, meaning);
    }

    internal static int[] ReadMatrix(ref FieldReader r)
    {
        var matrix = new int[9];
        string[] ids = ["a", "b", "u", "c", "d", "v", "x", "y", "w"];
        if (r.Recording)
        {
            for (var i = 0; i < 9; i++) matrix[i] = unchecked((int)r.PeekU32(4 * i));
            r.Enter("matrix", "Transformation matrix", MovieFormat.MatrixMeaning(matrix));
        }
        for (var i = 0; i < 9; i++)
        {
            var meaning = r.Recording ? i is 2 or 5 or 8 ? Fmt.Fixed2_30(unchecked((uint)matrix[i])) : Fmt.Fixed16_16(unchecked((uint)matrix[i])) : null;
            matrix[i] = r.S32(ids[i], ids[i], meaning);
        }
        if (r.Recording) r.Leave();
        return matrix;
    }
}

/// <summary>ftyp: the declared brand. Brands are hints about what the writer intended, never proof of what the file contains.</summary>
internal static class FtypBox
{
    private const int MaxBrands = 4096;

    public static FtypInfo? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("ftyp", "File type");
        var majorCode = r.FourCc("major_brand", "Major brand", r.Recording ? NullIfEmpty(MovieFormat.BrandMeaning(Fmt.FourCc(r.PeekU32()))) : null);
        var minorVersion = r.U32("minor_version", "Minor version", "informative; its meaning depends on the major brand");
        if (HeaderBoxes.Fail(ctx, "ftyp", ref r)) return null;

        var brands = new List<string>();
        var total = r.Remaining / 4;
        var count = Math.Min(total, MaxBrands);
        if (r.Recording && count > 0) r.Enter("compatible_brands", "Compatible brands", $"{count} brand(s)");
        for (var i = 0; i < count; i++)
        {
            var text = Fmt.FourCc(r.PeekU32());
            if (!r.Recording || i < 64)
                r.FourCc("brand", "Compatible brand", r.Recording ? NullIfEmpty(MovieFormat.BrandMeaning(text)) : null);
            else
                r.Skip(4);
            brands.Add(text);
        }
        if (r.Recording && count > 0)
        {
            if (count > 64) r.Recorder!.Note($"{count - 64} further brand(s) are not listed.");
            r.Leave();
        }
        var stray = r.Remaining % 4;
        if (r.Remaining > 0) r.Skip(r.Remaining, "stray_bytes", "Unused bytes", "the box length is not a whole number of brands");
        return new FtypInfo(boxIndex, Fmt.FourCc(majorCode), minorVersion, brands, stray);
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
}

/// <summary>mvhd: timescale and duration of the whole movie, preferred rate and volume, next free track ID.</summary>
internal static class MvhdBox
{
    public static MovieHeader? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("mvhd", "Movie header");
        var version = HeaderBoxes.ReadVersion(ref r);
        r.U24("flags", "Flags", "no flags are defined");
        if (HeaderBoxes.Fail(ctx, "mvhd", ref r) || HeaderBoxes.UnsupportedVersion(ctx, "mvhd", version, 1)) return null;

        var created = HeaderBoxes.ReadTime(ref r, version, "creation_time", "Creation time");
        var modified = HeaderBoxes.ReadTime(ref r, version, "modification_time", "Modification time");
        var timeScale = r.U32("timescale", "Timescale", "time units per second; every movie duration and edit duration is counted in these units");
        var duration = HeaderBoxes.ReadDuration(ref r, version, timeScale, "duration", "Duration");
        var rate = r.U32("rate", "Preferred rate", r.Recording ? MovieFormat.RateMeaning(r.PeekU32()) : null);
        var volume = r.U16("volume", "Preferred volume", r.Recording ? MovieFormat.VolumeMeaning(r.PeekU16()) : null);
        r.Skip(2, "reserved1", "Reserved", "must be 0");
        r.Skip(8, "reserved2", "Reserved", "must be 0");
        HeaderBoxes.ReadMatrix(ref r);
        r.Skip(24, "pre_defined", "Pre-defined", "must be 0 (QuickTime stores preview and selection times here)");
        var nextTrackId = r.U32("next_track_id", "Next track ID", "a track ID not yet used in this file; must exceed the highest track ID");
        if (HeaderBoxes.Fail(ctx, "mvhd", ref r)) return null;
        return new MovieHeader(boxIndex, version, created, modified, timeScale, duration, rate, volume, nextTrackId);
    }
}

/// <summary>tkhd: identity, enable flags, display size and orientation of one track.</summary>
internal static class TkhdBox
{
    public static TrackHeader? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx, uint movieTimeScale = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("tkhd", "Track header");
        var version = HeaderBoxes.ReadVersion(ref r);
        var flags = r.U24("flags", "Flags", r.Recording ? Fmt.Flags(r.PeekU24(), (1, "enabled"), (2, "in movie"), (4, "in preview"), (8, "size is aspect ratio")) : null);
        if (HeaderBoxes.Fail(ctx, "tkhd", ref r) || HeaderBoxes.UnsupportedVersion(ctx, "tkhd", version, 1)) return null;

        var created = HeaderBoxes.ReadTime(ref r, version, "creation_time", "Creation time");
        var modified = HeaderBoxes.ReadTime(ref r, version, "modification_time", "Modification time");
        var trackId = r.U32("track_id", "Track ID", "identifies this track in edit lists, references and fragments; must be unique and not 0");
        r.Skip(4, "reserved1", "Reserved", "must be 0");
        var duration = HeaderBoxes.ReadDuration(ref r, version, movieTimeScale, "duration", "Duration");
        r.Skip(8, "reserved2", "Reserved", "must be 0");
        var layer = r.S16("layer", "Layer", "front-to-back ordering of visual tracks; lower numbers are closer to the viewer");
        var group = r.S16("alternate_group", "Alternate group", "tracks of one group are alternatives of each other (for example languages); 0 means no group");
        var volume = r.U16("volume", "Volume", r.Recording ? MovieFormat.VolumeMeaning(r.PeekU16()) : null);
        r.Skip(2, "reserved3", "Reserved", "must be 0");
        var matrix = HeaderBoxes.ReadMatrix(ref r);
        var width = r.U32("width", "Width", r.Recording ? Fmt.Fixed16_16(r.PeekU32()) + " (16.16 fixed point; the display size, which can differ from the coded size)" : null);
        var height = r.U32("height", "Height", r.Recording ? Fmt.Fixed16_16(r.PeekU32()) + " (16.16 fixed point)" : null);
        if (HeaderBoxes.Fail(ctx, "tkhd", ref r)) return null;
        return new TrackHeader(boxIndex, version, flags, created, modified, trackId, duration, layer, group, volume, matrix, width, height);
    }
}

/// <summary>mdhd: timescale, duration and language of the media of one track.</summary>
internal static class MdhdBox
{
    public static MediaHeader? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("mdhd", "Media header");
        var version = HeaderBoxes.ReadVersion(ref r);
        r.U24("flags", "Flags", "no flags are defined");
        if (HeaderBoxes.Fail(ctx, "mdhd", ref r) || HeaderBoxes.UnsupportedVersion(ctx, "mdhd", version, 1)) return null;

        var created = HeaderBoxes.ReadTime(ref r, version, "creation_time", "Creation time");
        var modified = HeaderBoxes.ReadTime(ref r, version, "modification_time", "Modification time");
        var timeScale = r.U32("timescale", "Timescale", "time units per second for this track; every sample duration and timestamp is counted in these units");
        var duration = HeaderBoxes.ReadDuration(ref r, version, timeScale, "duration", "Duration");
        var language = r.U16("language", "Language", r.Recording ? MovieFormat.LanguageMeaning(r.PeekU16()) : null);
        r.Skip(2, "pre_defined", "Pre-defined", "must be 0");
        if (HeaderBoxes.Fail(ctx, "mdhd", ref r)) return null;
        return new MediaHeader(boxIndex, version, created, modified, timeScale, duration, language);
    }
}

/// <summary>hdlr: the kind of media of a track (video, audio, ...) and a free-form handler name that usually identifies the muxer.</summary>
internal static class HdlrBox
{
    public static HandlerInfo? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("hdlr", "Handler reference");
        r.U8("version", "Version");
        r.U24("flags", "Flags", "no flags are defined");
        var component = r.U32("pre_defined", "Component type", r.Recording ? r.PeekU32() == 0 ? "0 in ISO files; QuickTime stores 'mhlr' (media) or 'dhlr' (data) here" : "QuickTime component type" : null);
        var handlerCode = r.FourCc("handler_type", "Handler type", r.Recording ? NullIfEmpty(MovieFormat.HandlerMeaning(Fmt.FourCc(r.PeekU32()))) : null);
        r.Skip(12, "reserved", "Reserved", "must be 0");
        if (HeaderBoxes.Fail(ctx, "hdlr", ref r)) return null;

        var componentText = component == 0 ? "" : Fmt.FourCc(component);
        var rest = r.Rest;
        string name;
        if (componentText is "mhlr" or "dhlr" && rest.Length > 0 && rest[0] <= rest.Length - 1)
        {
            r.U8("name_length", "Name length", "QuickTime stores the name as a counted string");
            name = r.Text(rest[0], "name", "Name");
            if (r.Remaining > 0) r.Skip(r.Remaining, "padding", "Unused bytes");
        }
        else
        {
            name = r.TextZ("name", "Name", "usually names the muxer or the platform handler that wrote the track");
            if (r.Remaining > 0) r.Skip(r.Remaining, "trailing", "Bytes after the name");
        }
        return new HandlerInfo(boxIndex, Fmt.FourCc(handlerCode), handlerCode, componentText, name);
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
}

/// <summary>elst: maps the presentation timeline onto the media timeline (start offsets, trimming, deliberate gaps).</summary>
internal static class ElstBox
{
    private const int MaxEntries = 8192;

    public static EditList? Parse(ReadOnlySpan<byte> payload, int boxIndex, in BoxContext ctx, uint movieTimeScale = 0, uint mediaTimeScale = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("elst", "Edit list");
        var version = HeaderBoxes.ReadVersion(ref r, "64-bit segment duration and media time");
        r.U24("flags", "Flags", "no flags are defined");
        var declared = r.U32("entry_count", "Entry count");
        if (HeaderBoxes.Fail(ctx, "elst", ref r) || HeaderBoxes.UnsupportedVersion(ctx, "elst", version, 1)) return null;

        var entrySize = version == 1 ? 20 : 12;
        var available = r.Remaining / entrySize;
        if (declared > available)
            ctx.Report(TableRules.CountExceedsPayload, $"elst declares {Fmt.Dec(declared)} entries but its payload holds {Fmt.Dec(available)}.",
                ctx.PayloadOffset + 4, "elst.entry_count");

        var count = (int)Math.Min(Math.Min((long)declared, (long)available), MaxEntries);
        var entries = new List<EditEntry>(count);
        for (var i = 0; i < count; i++)
        {
            r.Enter("entry", $"Entry {i + 1}");
            string? durationMeaning = null;
            if (r.Recording)
                durationMeaning = Fmt.Duration(version == 1 ? r.PeekU64() : r.PeekU32(), movieTimeScale) + " in the movie timescale";
            var duration = version == 1 ? r.U64("segment_duration", "Segment duration", durationMeaning) : r.U32("segment_duration", "Segment duration", durationMeaning);
            string? timeMeaning = null;
            if (r.Recording)
            {
                var peek = version == 1 ? unchecked((long)r.PeekU64()) : unchecked((int)r.PeekU32());
                timeMeaning = peek == -1 ? "-1: empty edit; the track shows nothing during this segment" : "position in the media: " + MovieFormat.Ticks(peek, mediaTimeScale);
            }
            var mediaTime = version == 1 ? r.S64("media_time", "Media time", timeMeaning) : r.S32("media_time", "Media time", timeMeaning);
            var integer = r.S16("media_rate_integer", "Media rate (integer part)", r.Recording && r.PeekU16() == 1 ? "normal speed" : null);
            var fraction = r.S16("media_rate_fraction", "Media rate (fraction)", r.Recording && r.PeekU16() == 0 ? "no fractional part" : null);
            r.Leave();
            entries.Add(new EditEntry(duration, mediaTime, integer, fraction));
        }
        if (r.Recording && declared > count) r.Recorder!.Note($"{Fmt.Dec(declared - (uint)count)} further entries are not shown.");
        return new EditList(boxIndex, version, declared, entries);
    }
}
