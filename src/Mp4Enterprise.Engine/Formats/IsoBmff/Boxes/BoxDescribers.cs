using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>What a describer is told about the box it describes besides its payload.</summary>
internal readonly record struct BoxCall(uint Type, uint ParentType, bool IsQuickTime, BoxHints Hints);

/// <summary>Describes one box: records its fields, reports its findings and returns false only when it does not apply in this context.</summary>
internal delegate bool BoxDescribeAction(ReadOnlySpan<byte> payload, in BoxContext ctx, in BoxCall call);

/// <summary>
/// One registered describer. <see cref="Type"/> 0 matches every box type under <see cref="Parent"/>; <see cref="Parent"/> 0 matches every parent.
/// <see cref="HelpId"/> is the id of the help entry that explains the box as a whole.
/// </summary>
internal sealed record BoxDescriberEntry(uint Type, uint Parent, string HelpId, string Title, BoxDescribeAction Describe);

/// <summary>
/// Registry of the box describers: one entry per box type this part of the product understands, looked up by type and parent type.
/// A describer records the fields of the payload it is given (when <see cref="BoxContext.Fields"/> is set) and reports findings about that
/// one box only (when <see cref="BoxContext.Findings"/> is set); it never walks into children, because the caller describes every node.
/// </summary>
internal static class BoxDescribers
{
    private static readonly uint Ilst = Fcc.Ilst;
    private static readonly uint Udta = Fcc.Udta;
    private static readonly uint Tref = Fcc.Tref;

    private static readonly string[] ReferenceTypes =
        ["hint", "cdsc", "subt", "chap", "tmcd", "vdep", "vplx", "thmb", "auxl", "font", "dpnd", "ipir", "mpod", "sync", "adda", "adrc"];

    private static readonly IReadOnlyList<BoxDescriberEntry> Entries = Build();
    private static readonly Dictionary<ulong, BoxDescriberEntry> Index = BuildIndex(Entries);

    /// <summary>Every registered describer, in registration order.</summary>
    public static IReadOnlyList<BoxDescriberEntry> Registry => Entries;

    /// <summary>The describer that applies to a box of <paramref name="type"/> inside <paramref name="parentType"/> (0 for a top-level box), or null.</summary>
    public static BoxDescriberEntry? Find(uint type, uint parentType)
    {
        if (Index.TryGetValue(Key(type, parentType), out var entry)) return entry;
        if (Index.TryGetValue(Key(type, 0), out entry)) return entry;
        return Index.GetValueOrDefault(Key(0, parentType));
    }

    /// <summary>
    /// Describes the box when a describer is registered for it. Returns true when a describer ran (even if the payload turned out to be
    /// malformed: that is reported as findings), false when the box is not one of ours or the describer does not apply in this context.
    /// </summary>
    /// <param name="parentType">Type of the enclosing box, 0 for a top-level box.</param>
    /// <param name="hints">Optional facts about the surrounding movie; see <see cref="BoxHints"/>.</param>
    public static bool TryDescribe(uint type, uint parentType, ReadOnlySpan<byte> payload, in BoxContext ctx, bool isQuickTime, BoxHints? hints = null)
    {
        var entry = Find(type, parentType);
        if (entry is null) return false;
        var call = new BoxCall(type, parentType, isQuickTime, hints ?? BoxHints.None);
        return entry.Describe(payload, in ctx, in call);
    }

    private static ulong Key(uint type, uint parent) => (ulong)type << 32 | parent;

    private static Dictionary<ulong, BoxDescriberEntry> BuildIndex(IReadOnlyList<BoxDescriberEntry> entries)
    {
        var map = new Dictionary<ulong, BoxDescriberEntry>(entries.Count);
        foreach (var entry in entries) map[Key(entry.Type, entry.Parent)] = entry;
        return map;
    }

    private static List<BoxDescriberEntry> Build()
    {
        var list = new List<BoxDescriberEntry>(160);

        void Add(string type, string title, BoxDescribeAction action, uint parent = 0, string? helpId = null) =>
            list.Add(new BoxDescriberEntry(Fcc.Of(type), parent, helpId ?? "box." + type, title, action));

        // Colour, picture and bit-rate descriptions of sample entries
        Add("colr", "Colour information", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ColrBox.Parse(p, c); return true; });
        Add("pasp", "Pixel aspect ratio", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { PaspBox.Parse(p, c); return true; });
        Add("clap", "Clean aperture", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ClapBox.Parse(p, c, k.Hints.EntryWidth, k.Hints.EntryHeight); return true; });
        Add("btrt", "Bit rate", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { BtrtBox.Parse(p, c); return true; });
        Add("mdcv", "Mastering display colour volume", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { MdcvBox.Parse(p, c); return true; });
        Add("clli", "Content light level", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ClliBox.Parse(p, c); return true; });
        Add("dvcC", "Dolby Vision configuration", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DolbyVisionBox.Parse(p, c, "dvcC"); return true; });
        Add("dvvC", "Dolby Vision configuration (profiles above 7)", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DolbyVisionBox.Parse(p, c, "dvvC"); return true; });
        Add("dvwC", "Dolby Vision configuration (profiles above 10)", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DolbyVisionBox.Parse(p, c, "dvwC"); return true; });

        // Media information headers
        Add("smhd", "Sound media header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SmhdBox.Parse(p, c); return true; });
        Add("vmhd", "Video media header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { VmhdBox.Parse(p, c); return true; });
        Add("nmhd", "Null media header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { NmhdBox.Parse(p, c); return true; });
        Add("hmhd", "Hint media header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { HmhdBox.Parse(p, c); return true; });

        // Data references
        Add("dref", "Data reference", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DrefBox.Parse(p, c, k.Hints); return true; });
        Add("url ", "Data entry URL", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DataEntryBox.ParseUrl(p, c); return true; });
        Add("urn ", "Data entry URN", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { DataEntryBox.ParseUrn(p, c); return true; });

        // Padding and media data
        foreach (var padding in new[] { "free", "skip", "wide" })
            Add(padding, padding == "wide" ? "Wide placeholder (QuickTime)" : "Free space",
                (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { PaddingBox.Parse(p, c, k.Type, k.Hints.PayloadLength, k.ParentType != 0); return true; });
        Add("mdat", "Media data", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { MdatBox.Parse(p, c, k.Hints); return true; });

        // Fragmented movies
        Add("mvex", "Movie extends", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "mvex", "Movie extends", 0, k.Hints); return true; });
        Add("mehd", "Movie extends header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { MehdBox.Parse(p, c, k.Hints.MovieTimeScale); return true; });
        Add("trex", "Track extends", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { TrexBox.Parse(p, c); return true; });
        Add("tfhd", "Track fragment header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { TfhdBox.Parse(p, c); return true; });
        Add("tfdt", "Track fragment decode time", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { TfdtBox.Parse(p, c); return true; });
        Add("trun", "Track run", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { TrunBox.Parse(p, c, k.Hints); return true; });
        Add("sidx", "Segment index", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SidxBox.Parse(p, c, k.Hints); return true; });
        Add("pssh", "Protection system specific header", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { PsshBox.Parse(p, c); return true; });

        // Track references: every child of tref is a reference box whose payload is a list of track ids
        Add("tref", "Track reference", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "tref", "Track reference", 0, k.Hints); return true; });
        foreach (var reference in ReferenceTypes)
            Add(reference, "Track reference: " + reference, ReferenceAction, Tref);
        list.Add(new BoxDescriberEntry(0, Tref, "box.tref-reference", "Track reference", ReferenceAction));

        // Sample tables of the leaf kind
        Add("sgpd", "Sample group description", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SgpdBox.Parse(p, c, k.Hints); return true; });
        Add("sbgp", "Sample to group", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SbgpBox.Parse(p, c, k.Hints); return true; });
        Add("sdtp", "Sample dependency types", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SdtpBox.Parse(p, c, k.Hints); return true; });
        Add("stps", "Partial sync samples", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { StpsBox.Parse(p, c, k.Hints); return true; });
        Add("padb", "Padding bits", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { PadbBox.Parse(p, c, k.Hints); return true; });
        Add("cslg", "Composition to decode timeline", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { CslgBox.Parse(p, c); return true; });

        // Content protection
        Add("sinf", "Protection scheme information", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "sinf", "Protection scheme information", 0, k.Hints); return true; });
        Add("frma", "Original format", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { FrmaBox.Parse(p, c); return true; });
        Add("schm", "Scheme type", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { SchmBox.Parse(p, c); return true; });
        Add("schi", "Scheme information", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "schi", "Scheme information", 0, k.Hints); return true; });

        // QuickTime sound description extension
        Add("wave", "QuickTime sound extension", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "wave", "QuickTime sound extension", 0, k.Hints); return true; });

        // MPEG-4 elementary stream descriptor (the AAC decoder configuration)
        Add("esds", "Elementary stream descriptor", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { AacEsds.Parse(p, c); return true; });

        // User data and metadata
        Add("udta", "User data", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { UdtaBox.Parse(p, c, k.IsQuickTime, k.Hints); return true; });
        Add("meta", "Metadata", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { MetaBox.Parse(p, c, k.Hints); return true; });
        Add("ilst", "Metadata item list", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { ContainerBox.Parse(p, c, "ilst", "Metadata item list", 0, k.Hints); return true; });
        Add("keys", "Metadata keys", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { KeysBox.Parse(p, c, k.Hints); return true; });
        Add("data", "Metadata value", (ReadOnlySpan<byte> p, in BoxContext c, in BoxCall k) => { IlstDataBox.Parse(p, c, k.ParentType); return true; });
        foreach (var (type, name) in MetadataAtoms.All)
            list.Add(new BoxDescriberEntry(type, 0, "box." + Fmt.FourCc(type), name, MetadataAtomAction));
        list.Add(new BoxDescriberEntry(0, Ilst, "box.ilst-item", "Metadata item", MetadataAtomAction));
        list.Add(new BoxDescriberEntry(0, Udta, "box.udta-text", "User data text", MetadataAtomAction));

        return list;
    }

    private static bool ReferenceAction(ReadOnlySpan<byte> payload, in BoxContext ctx, in BoxCall call)
    {
        TrefBox.Parse(payload, ctx, call.Type, call.Hints);
        return true;
    }

    /// <summary>A metadata atom is an item under <c>ilst</c> and a QuickTime text atom (only the 0xA9-prefixed ones) under <c>udta</c>.</summary>
    private static bool MetadataAtomAction(ReadOnlySpan<byte> payload, in BoxContext ctx, in BoxCall call)
    {
        if (call.ParentType == Ilst)
        {
            IlstItemBox.Parse(payload, ctx, call.Type, call.Hints);
            return true;
        }
        if (call.ParentType == Udta && MetadataAtoms.IsCopyrightSignType(call.Type))
        {
            QtTextAtomBox.Parse(payload, ctx, call.Type);
            return true;
        }
        return false;
    }
}
