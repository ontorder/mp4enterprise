using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>The well-known QuickTime / iTunes metadata atoms (item types under <c>ilst</c> and text atoms under <c>udta</c>) with a plain name.</summary>
internal static class MetadataAtoms
{
    private static readonly (string Type, string Name)[] Table =
    [
        ("\u00A9ART", "Artist"), ("\u00A9PRD", "Producer"), ("\u00A9alb", "Album"), ("\u00A9aut", "Author"), ("\u00A9chp", "Chapter"),
        ("\u00A9cmt", "Comment"), ("\u00A9com", "Composer"), ("\u00A9cpy", "Copyright"), ("\u00A9day", "Date"), ("\u00A9dir", "Director"),
        ("\u00A9dis", "Disclaimer"), ("\u00A9ed1", "Edit date"), ("\u00A9enc", "Encoder"), ("\u00A9fmt", "Original format"),
        ("\u00A9gen", "Genre"), ("\u00A9grp", "Grouping"), ("\u00A9hst", "Host computer"), ("\u00A9inf", "Information"),
        ("\u00A9lyr", "Lyrics"), ("\u00A9mak", "Camera or device make"), ("\u00A9mod", "Camera or device model"), ("\u00A9nam", "Title"),
        ("\u00A9ope", "Original artist"), ("\u00A9prd", "Producer"), ("\u00A9prf", "Performers"), ("\u00A9req", "Playback requirements"),
        ("\u00A9src", "Original source"), ("\u00A9st3", "Subtitle"), ("\u00A9swr", "Software"), ("\u00A9too", "Encoding tool"),
        ("\u00A9trk", "Track"), ("\u00A9url", "URL"), ("\u00A9wrn", "Warning"), ("\u00A9wrt", "Writer or composer"), ("\u00A9xyz", "GPS location"),
        ("aART", "Album artist"), ("akID", "Account type"), ("apID", "Account id"), ("catg", "Category"), ("covr", "Cover art"),
        ("cpil", "Compilation flag"), ("cprt", "Copyright"), ("desc", "Description"), ("disk", "Disc number"), ("egid", "Episode unique id"),
        ("gnre", "Genre (ID3 number)"), ("hdvd", "HD video flag"), ("keyw", "Keywords"), ("ldes", "Long description"),
        ("manu", "Manufacturer"), ("modl", "Model"), ("name", "Name"), ("pcst", "Podcast flag"), ("pgap", "Gapless playback flag"),
        ("purd", "Purchase date"), ("rtng", "Rating"), ("soaa", "Sort album artist"), ("soal", "Sort album"), ("soar", "Sort artist"),
        ("soco", "Sort composer"), ("sonm", "Sort name"), ("sosn", "Sort show"), ("stik", "Media type"), ("tmpo", "Tempo (BPM)"),
        ("trkn", "Track number"), ("tven", "Episode id"), ("tves", "Episode number"), ("tvnn", "TV network"), ("tvsh", "TV show"),
        ("tvsn", "TV season"), ("----", "Custom item")
    ];

    private static readonly Dictionary<uint, string> ByType = BuildIndex();

    public static IReadOnlyList<(uint Type, string Name)> All { get; } = Table.Select(t => (Fcc.Of(t.Type), t.Name)).ToArray();

    public static string? NameOf(uint type) => ByType.GetValueOrDefault(type);

    private static Dictionary<uint, string> BuildIndex()
    {
        var map = new Dictionary<uint, string>(Table.Length);
        foreach (var (type, name) in Table) map[Fcc.Of(type)] = name;
        return map;
    }

    /// <summary>True for the 0xA9-prefixed types that QuickTime stores as text atoms in <c>udta</c>.</summary>
    public static bool IsCopyrightSignType(uint type) => (type >> 24) == 0xA9;
}

/// <summary>One value of a metadata item: its declared type and a readable rendering (long text and binary data are shortened).</summary>
internal sealed record MetadataValue(uint DataType, uint Locale, string TypeName, string Display, int Length);

/// <summary>Interprets the type indicator and bytes of an iTunes / QuickTime <c>data</c> atom.</summary>
internal static class MetadataValues
{
    public const int TextCap = 256;

    public static string TypeName(uint dataType) => dataType switch
    {
        0 => "implicit (no type stated)",
        1 => "UTF-8 text",
        2 => "UTF-16 text",
        3 => "legacy-encoded text",
        4 => "UTF-8 text for sorting",
        5 => "UTF-16 text for sorting",
        13 => "JPEG image",
        14 => "PNG image",
        21 => "signed integer",
        22 => "unsigned integer",
        23 => "32-bit float",
        24 => "64-bit float",
        27 => "BMP image",
        _ => "type " + dataType.ToString(CultureInfo.InvariantCulture)
    };

    public static string Describe(ReadOnlySpan<byte> value, uint dataType, uint itemType)
    {
        if (value.Length == 0) return "(empty)";
        switch (dataType)
        {
            case 1 or 4: return Quote(Encoding.UTF8.GetString(value[..Math.Min(value.Length, TextCap * 4)]), value.Length);
            case 2 or 5: return Quote(Encoding.BigEndianUnicode.GetString(value[..Math.Min(value.Length & ~1, TextCap * 4)]), value.Length / 2);
            case 13 or 14 or 27: return $"{TypeName(dataType)}, {Fmt.Size(value.Length)}";
            case 21 when value.Length <= 8: return Fmt.Dec(ReadSigned(value));
            case 22 when value.Length <= 8: return Fmt.Dec(ReadUnsigned(value));
            case 23 when value.Length == 4:
                return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(value)).ToString("0.######", CultureInfo.InvariantCulture);
            case 24 when value.Length == 8:
                return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(value)).ToString("0.######", CultureInfo.InvariantCulture);
        }
        if (dataType == 0 && value.Length >= 6 && (itemType == Fcc.Of("trkn") || itemType == Fcc.Of("disk")))
        {
            var current = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
            var total = BinaryPrimitives.ReadUInt16BigEndian(value[4..]);
            return total == 0 ? Fmt.Dec(current) : $"{current} of {total}";
        }
        return Fmt.Bytes(value, 12);
    }

    private static string Quote(string text, int length)
    {
        var end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        return text.Length > TextCap ? "\"" + text[..TextCap] + $"\" ... ({length} characters)" : "\"" + text + "\"";
    }

    private static long ReadSigned(ReadOnlySpan<byte> value)
    {
        long v = (sbyte)value[0];
        for (var i = 1; i < value.Length; i++) v = v << 8 | value[i];
        return v;
    }

    private static ulong ReadUnsigned(ReadOnlySpan<byte> value)
    {
        ulong v = 0;
        foreach (var b in value) v = v << 8 | b;
        return v;
    }
}

/// <summary>Parser for the <c>data</c> atom inside an <c>ilst</c> item: type indicator, locale and the value.</summary>
internal static class IlstDataBox
{
    public const int Header = 8;

    /// <param name="itemType">Type of the enclosing item; only used to render track and disc numbers.</param>
    public static MetadataValue? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint itemType = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("data", "Metadata value");
        var typeSet = r.U8("type_set", "Type set", r.Recording && payload.Length >= 1 ? (payload[0] == 0 ? "0 = well-known types" : "a type set this tool does not know") : null);
        var dataType = r.U24("data_type", "Data type", r.Recording && payload.Length >= 4 ? MetadataValues.TypeName((uint)(payload[1] << 16 | payload[2] << 8 | payload[3])) : null);
        var locale = r.U32("locale", "Locale", r.Recording && payload.Length >= 8 ? (BinaryPrimitives.ReadUInt32BigEndian(payload[4..]) == 0 ? "0 = default (no country or language)" : "country and language codes") : null);
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "data", payload.Length, Header);
            return null;
        }
        var value = payload[Header..];
        var display = MetadataValues.Describe(value, typeSet == 0 ? dataType : uint.MaxValue, itemType);
        r.Recorder?.Field("value", "Value", display, null, ctx.PayloadOffset + Header, value.Length);
        r.Leave();
        return new MetadataValue(dataType, locale, MetadataValues.TypeName(dataType), display, value.Length);
    }
}

/// <summary>An <c>ilst</c> item (one tag): its type, a readable name and the values of its <c>data</c> children.</summary>
internal sealed record IlstItemInfo(uint ItemType, string Name, IReadOnlyList<MetadataValue> Values, bool Malformed);

/// <summary>Parser for one <c>ilst</c> item box (a container of <c>data</c>, and for custom items <c>mean</c> and <c>name</c>, boxes).</summary>
internal static class IlstItemBox
{
    private const int MaxValues = 16;
    private static readonly uint Data = Fcc.Of("data");
    private static readonly uint Mean = Fcc.Of("mean");
    private static readonly uint NameBox = Fcc.Of("name");

    /// <param name="itemType">The item's box type: a tag such as <c>©nam</c>, or a 1-based index into the movie's <c>keys</c> box.</param>
    public static IlstItemInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint itemType, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var name = ItemName(itemType, hints);
        var values = new List<MetadataValue>();
        var malformed = false;
        var dataBoxes = 0;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("item", name);
        if (r.Recording) r.Recorder!.Field("type", "Item type", Fmt.FourCc(itemType), IsIndex(itemType) ? "a number that points into the keys box" : null, ctx.PayloadOffset - 4, 4);

        var walker = new BoxEnumerator(payload);
        while (walker.MoveNext())
        {
            var child = walker.Current;
            var childContext = ctx with { PayloadOffset = ctx.PayloadOffset + child.PayloadOffset, Findings = null };
            if (child.TypeCode == Data)
            {
                dataBoxes++;
                if (child.Truncated || child.Payload.Length < IlstDataBox.Header) malformed = true;
                else if (values.Count < MaxValues)
                {
                    var value = IlstDataBox.Parse(child.Payload, childContext with { Fields = null }, itemType);
                    if (value is not null)
                    {
                        values.Add(value);
                        r.Recorder?.Field("value", "Value", value.Display, value.TypeName + (value.Locale == 0 ? "" : ", locale " + Fmt.Hex(value.Locale)),
                            childContext.PayloadOffset + IlstDataBox.Header, value.Length);
                    }
                }
            }
            else if ((child.TypeCode == Mean || child.TypeCode == NameBox) && r.Recorder is { } recorder && child.Payload.Length >= 4)
            {
                var text = Encoding.UTF8.GetString(child.Payload[4..Math.Min(child.Payload.Length, 4 + MetadataValues.TextCap)]);
                recorder.Field(child.TypeCode == Mean ? "mean" : "name", child.TypeCode == Mean ? "Namespace" : "Name", text, null,
                    childContext.PayloadOffset + 4, child.Payload.Length - 4);
            }
        }
        malformed |= walker.Malformed || dataBoxes == 0;
        r.Leave();

        if (malformed && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.IlstMalformed,
                dataBoxes == 0 ? $"Metadata item {Fmt.FourCc(itemType)} has no data box, so players will not show it"
                    : $"Metadata item {Fmt.FourCc(itemType)} has a data box that is too short or runs past the item", ctx.PayloadOffset, "item");
        return new IlstItemInfo(itemType, name, values, malformed);
    }

    /// <summary>True when the item type is a small number (a key index) rather than a four-character tag.</summary>
    public static bool IsIndex(uint itemType) => itemType != 0 && itemType < 0x01000000;

    private static string ItemName(uint itemType, BoxHints hints)
    {
        if (IsIndex(itemType))
        {
            var keys = hints.MetadataKeys;
            return keys is not null && itemType <= keys.Count ? $"Metadata item '{keys[(int)itemType - 1]}'" : $"Metadata item (key number {itemType})";
        }
        var known = MetadataAtoms.NameOf(itemType);
        return known is null ? $"Metadata item {Fmt.FourCc(itemType)}" : $"Metadata item: {known}";
    }
}

/// <summary>A QuickTime text atom in <c>udta</c> (for example <c>©swr</c>): length, packed language and text.</summary>
internal sealed record QtTextInfo(uint Type, ushort Language, string Text);

/// <summary>Parser for QuickTime user-data text atoms: u16 text length, u16 language code, then the text.</summary>
internal static class QtTextAtomBox
{
    public static QtTextInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint type = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("udta_text", MetadataAtoms.NameOf(type) is { } known ? $"User data text: {known}" : "User data text");
        var declared = r.U16("text_size", "Text length");
        var language = BoxParse.U16(ref r, "language", "Language", static v => LanguageText.Describe(v));
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "user data text atom", payload.Length, 4);
            return null;
        }
        var length = Math.Min(declared, r.Remaining);
        var shown = Math.Min(length, MetadataValues.TextCap);
        var text = r.Text(shown, "text", "Text", shown < length ? $"first {shown} of {length} bytes" : declared > r.Remaining + shown ? "the declared length runs past the box" : null);
        r.Leave();
        return new QtTextInfo(type, language, text);
    }
}

/// <summary>Reading of the 16-bit language code QuickTime and mdhd use.</summary>
internal static class LanguageText
{
    public static string Describe(ushort code)
    {
        if (code == 0x7FFF) return "not set";
        if (code < 0x400) return "Macintosh language code " + code.ToString(CultureInfo.InvariantCulture);
        Span<char> letters = stackalloc char[3];
        for (var i = 0; i < 3; i++)
        {
            var c = ((code >> (10 - 5 * i)) & 0x1F) + 0x60;
            if (c < 'a' || c > 'z') return "unknown code " + Fmt.Hex(code, 4);
            letters[i] = (char)c;
        }
        return new string(letters) + " (ISO 639-2)";
    }
}

/// <summary>The key list of QuickTime key-based metadata: numbered keys that <c>ilst</c> items refer to by index.</summary>
internal sealed record KeysInfo(IReadOnlyList<string> Keys, uint DeclaredCount, bool Truncated);

/// <summary>Parser for <c>keys</c> (full box, version 0: entry_count, then per entry a size, a namespace code and the key text).</summary>
internal static class KeysBox
{
    private const int MaxKeys = 4096;
    private const int KeyTextCap = 128;

    public static KeysInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("keys", "Metadata keys");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "keys", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var count = r.U32("entry_count", "Key count");
        if (r.Failed)
        {
            r.Leave();
            BoxParse.TooShort(ctx, "keys", payload.Length, 8);
            return null;
        }

        var keys = new List<string>();
        var recorder = r.Recorder;
        var shown = 0;
        long index = 0;
        var truncated = false;
        string? problem = null;
        while (index < count)
        {
            if (r.Remaining < 8) { truncated = true; problem = $"keys entry {index + 1} is cut off"; break; }
            var size = BinaryPrimitives.ReadUInt32BigEndian(r.Rest);
            if (size < 8 || size > r.Remaining)
            {
                truncated = true;
                problem = size < 8 ? $"keys entry {index + 1} declares size {size}, below the 8-byte minimum" : $"keys entry {index + 1} declares {size} bytes but only {r.Remaining} remain";
                break;
            }
            index++;
            var recordThis = recorder is not null && index > hints.FirstEntry && shown < hints.MaxEntries;
            if (recordThis)
            {
                shown++;
                r.Enter("entry", $"Key {index}");
                r.U32("key_size", "Entry size");
                r.FourCc("key_namespace", "Namespace", r.Recording ? "mdta = QuickTime metadata key" : null);
                var textLength = Math.Min((int)size - 8, KeyTextCap);
                var text = r.Text(textLength, "key_value", "Key", textLength < (int)size - 8 ? $"first {textLength} of {size - 8} bytes" : null);
                r.Skip((int)size - 8 - textLength);
                r.Leave();
                if (keys.Count < MaxKeys) keys.Add(text);
            }
            else
            {
                if (keys.Count < MaxKeys)
                    keys.Add(Encoding.UTF8.GetString(r.Rest[8..Math.Min((int)size, 8 + KeyTextCap)]));
                r.Skip((int)size);
            }
        }
        BoxParse.TableNote(recorder, count, hints.FirstEntry, shown);
        r.Leave();
        if (problem is not null && ctx.Findings is not null)
            ctx.Report(BoxRules.PayloadTooShort, problem, ctx.PayloadOffset);
        return new KeysInfo(keys, count, truncated);
    }
}
