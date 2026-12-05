using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>One representative payload of a box the describer registry knows, with the context a caller would pass.</summary>
internal sealed record CorpusItem(string Name, string Type, string Parent, byte[] Payload, bool Healthy = true, bool IsQuickTime = false, BoxHints? Hints = null)
{
    public uint TypeCode => Fcc.Of(Type);
    public uint ParentCode => Parent.Length == 0 ? 0u : Fcc.Of(Parent);

    public DescribeResult Describe(long payloadOffset = Offset) =>
        Run(ctx => Assert.True(BoxDescribers.TryDescribe(TypeCode, ParentCode, Payload, ctx, IsQuickTime, Hints), $"{Name} was not described"), payloadOffset);
}

/// <summary>
/// Hand-built, well-formed examples of every box type the registry describes. Items with <see cref="CorpusItem.Healthy"/> false are
/// well-formed too but deliberately make a rule fire (an external data reference, an unknown sample group).
/// </summary>
internal static class BoxCorpus
{
    public static IReadOnlyList<CorpusItem> Items { get; } = Build();

    public static CorpusItem Get(string name) => Items.Single(i => i.Name == name);

    private static byte[] Hdlr(string type) => Box("hdlr", FullBox(), Be32(0), Ascii(type), new byte[12], Bytes(0));
    private static byte[] Data(int dataType, byte[] value) => Box("data", Be32(dataType), Be32(0), value);

    private static List<CorpusItem> Build()
    {
        var items = new List<CorpusItem>();
        void Add(string name, string type, string parent, byte[] payload, bool healthy = true, bool quickTime = false, BoxHints? hints = null) =>
            items.Add(new CorpusItem(name, type, parent, payload, healthy, quickTime, hints));

        var icc = new byte[128];
        icc[3] = 128;
        "acsp"u8.CopyTo(icc.AsSpan(36));
        Add("colr-nclx", "colr", "", Cat(Ascii("nclx"), Be16(1, 1, 1), Bytes(0x80)));
        Add("colr-nclc", "colr", "", Cat(Ascii("nclc"), Be16(1, 1, 1)), quickTime: true);
        Add("colr-prof", "colr", "", Cat(Ascii("prof"), icc));
        Add("colr-unknown", "colr", "", Cat(Ascii("abcd"), Bytes(1, 2, 3)), healthy: false);
        Add("pasp", "pasp", "", Be32(4, 3));
        Add("clap", "clap", "", Be32(1920, 1, 1080, 1, 0, 1, 0, 1), hints: new BoxHints { EntryWidth = 1920, EntryHeight = 1088 });
        Add("btrt", "btrt", "", Be32(0, 24000, 23793));
        Add("mdcv", "mdcv", "", Cat(Be16(13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450), Be32(10_000_000, 1)));
        Add("clli", "clli", "", Be16(1000, 400));

        var dolby = new byte[24];
        dolby[0] = 1;
        dolby[2] = 0x10;
        dolby[3] = 0x4D;
        dolby[4] = 0x10;
        Add("dvcC", "dvcC", "", dolby);
        Add("dvvC", "dvvC", "", dolby);
        Add("dvwC", "dvwC", "", dolby);

        Add("smhd", "smhd", "", Cat(FullBox(), Be16(0, 0)));
        Add("vmhd", "vmhd", "", Cat(FullBox(0, 1), Be16(0, 0, 0, 0)));
        Add("nmhd", "nmhd", "", FullBox());
        Add("hmhd", "hmhd", "", Cat(FullBox(), Be16(1500, 1000), Be32(64000, 32000, 0)));

        Add("dref", "dref", "", Cat(FullBox(), Be32(1), Box("url ", FullBox(0, 1))));
        Add("dref-external", "dref", "", Cat(FullBox(), Be32(2), Box("url ", FullBox(0, 1)), Box("urn ", FullBox(), Ascii("urn:example\0http://example.com/\0"))));
        Add("url-self", "url ", "dref", FullBox(0, 1));
        Add("url-external", "url ", "dref", Cat(FullBox(), Ascii("http://example.com/a.mp4\0")), healthy: false);
        Add("urn-external", "urn ", "dref", Cat(FullBox(), Ascii("urn:example\0http://example.com/\0")), healthy: false);

        Add("free", "free", "", new byte[40]);
        Add("skip", "skip", "moov", new byte[16]);
        Add("wide", "wide", "", []);
        Add("mdat", "mdat", "", [], hints: new BoxHints { HeaderSize = 8, DeclaredSize = 108, PayloadLength = 100 });
        Add("mdat-large", "mdat", "", [], hints: new BoxHints { HeaderSize = 16, DeclaredSize = 5_000_000_000, PayloadLength = 4_999_999_984 });

        Add("mvex", "mvex", "moov", Cat(Box("mehd", FullBox(), Be32(1000)), Box("trex", FullBox(), Be32(1, 1, 1024, 0, 0))));
        Add("mehd-v0", "mehd", "mvex", Cat(FullBox(), Be32(90_000)), hints: new BoxHints { MovieTimeScale = 1000 });
        Add("mehd-v1", "mehd", "mvex", Cat(FullBox(1), Be64(90_000)), hints: new BoxHints { MovieTimeScale = 1000 });
        Add("trex", "trex", "mvex", Cat(FullBox(), Be32(1, 1, 1024, 0, 0x02000000)));
        Add("tfhd", "tfhd", "traf", Cat(FullBox(0, 0x020038), Be32(1, 512, 1487, 0x01010000)));
        Add("tfhd-all", "tfhd", "traf", Cat(FullBox(0, 0x03003B), Be32(1), Be64(1000), Be32(1, 1024, 512, 0x01010000)));
        Add("tfdt-v0", "tfdt", "traf", Cat(FullBox(), Be32(90_000)));
        Add("tfdt-v1", "tfdt", "traf", Cat(FullBox(1), Be64(1L << 33)));
        Add("trun", "trun", "traf", Cat(FullBox(0, 0x305), Be32(2, 716, 0x02000000, 512, 1487, 512, 100)));
        Add("trun-all", "trun", "traf", Cat(FullBox(1, 0xF05), Be32(2, 716, 0x02000000), Be32(512, 1487, 0x02000000, 0), Be32(512, 100, 0x01010000, -512)));
        Add("trun-empty", "trun", "traf", Cat(FullBox(0, 0), Be32(3)));
        var references = Cat(Be32(0x80000000L | 1000, 90_000, 0x90000000L), Be32(2000, 45_000, 0));
        Add("sidx-v0", "sidx", "", Cat(FullBox(), Be32(1, 90_000, 0, 0), Be16(0, 2), references));
        Add("sidx-v1", "sidx", "", Cat(FullBox(1), Be32(1, 90_000), Be64(0, 0), Be16(0, 2), references));
        var widevine = Bytes(0xed, 0xef, 0x8b, 0xa9, 0x79, 0xd6, 0x4a, 0xce, 0xa3, 0xc8, 0x27, 0xdc, 0xd5, 0x1d, 0x21, 0xed);
        Add("pssh-v0", "pssh", "moov", Cat(FullBox(), widevine, Be32(3), Bytes(1, 2, 3)));
        Add("pssh-v1", "pssh", "moov", Cat(FullBox(1), widevine, Be32(1), new byte[16], Be32(3), Bytes(1, 2, 3)));

        var tracks = new BoxHints { TrackIds = new HashSet<uint> { 1, 2 } };
        Add("tref", "tref", "trak", Box("chap", Be32(2)));
        Add("tref-chap", "chap", "tref", Be32(2), hints: tracks);
        Add("tref-tmcd", "tmcd", "tref", Be32(2), hints: tracks);
        Add("tref-other", "zzzz", "tref", Be32(1, 2), hints: tracks);

        Add("sgpd-roll", "sgpd", "stbl", Cat(FullBox(1), Ascii("roll"), Be32(2, 2), Be16(-1, -2)));
        Add("sgpd-rap", "sgpd", "stbl", Cat(FullBox(), Ascii("rap "), Be32(1), Bytes(0x85)));
        Add("sgpd-sap", "sgpd", "stbl", Cat(FullBox(), Ascii("sap "), Be32(1), Bytes(0x81)));
        Add("sgpd-sync", "sgpd", "stbl", Cat(FullBox(), Ascii("sync"), Be32(1), Bytes(0x05)));
        Add("sgpd-tele", "sgpd", "stbl", Cat(FullBox(), Ascii("tele"), Be32(1), Bytes(0x80)));
        Add("sgpd-seig", "sgpd", "stbl", Cat(FullBox(1), Ascii("seig"), Be32(20, 1), Bytes(0, 0x19, 1, 8), new byte[16]));
        Add("sgpd-v2", "sgpd", "stbl", Cat(FullBox(2), Ascii("roll"), Be32(2, 1, 1), Be16(-1)));
        Add("sgpd-unknown", "sgpd", "stbl", Cat(FullBox(1), Ascii("zzzz"), Be32(0, 1), Be32(3), Bytes(1, 2, 3)), healthy: false);
        Add("sbgp-v0", "sbgp", "stbl", Cat(FullBox(), Ascii("roll"), Be32(2), Be32(100, 1, 5, 0)), hints: new BoxHints { SampleCount = 105 });
        Add("sbgp-v1", "sbgp", "stbl", Cat(FullBox(1), Ascii("seig"), Be32(7, 1), Be32(105, 1)), hints: new BoxHints { SampleCount = 105 });
        Add("sdtp", "sdtp", "stbl", Cat(FullBox(), Bytes(0x20, 0x10, 0x08, 0x24)));
        Add("stps", "stps", "stbl", Cat(FullBox(), Be32(2), Be32(1, 5)));
        Add("padb", "padb", "stbl", Cat(FullBox(), Be32(3), Bytes(0x12, 0x30)));
        Add("cslg-v0", "cslg", "stbl", Cat(FullBox(), Be32(1024, -1024, 2048, 0, 105_000)));
        Add("cslg-v1", "cslg", "stbl", Cat(FullBox(1), Be64(1024, -1024, 2048, 0, 105_000)));

        Add("sinf", "sinf", "mp4a", Cat(Box("frma", Ascii("mp4a")), Box("schm", FullBox(), Ascii("cenc"), Be32(0x10000)), Box("schi", Box("tenc", new byte[24]))));
        Add("frma", "frma", "sinf", Ascii("mp4a"));
        Add("schm", "schm", "sinf", Cat(FullBox(), Ascii("cenc"), Be32(0x10000)));
        Add("schm-uri", "schm", "sinf", Cat(FullBox(0, 1), Ascii("cbcs"), Be32(0x10000), Ascii("urn:example\0")));
        Add("schi", "schi", "sinf", Box("tenc", new byte[24]));
        Add("wave", "wave", "mp4a", Cat(Box("frma", Ascii("mp4a")), Box("mp4a", Be32(0)), Box("esds", AacKit.EsdsPayload(0x40, AacKit.LcAsc(), 0, 24000, 23793)), Be32(8, 0)));
        Add("esds", "esds", "mp4a", AacKit.EsdsPayload(0x40, AacKit.LcAsc(), 0, 24000, 23793));

        var title = Box("\u00A9nam", Data(1, Ascii("Title")));
        var software = Box("\u00A9swr", Be16(5, 0x15C7), Ascii("Lavf5"));
        var keysPayload = Cat(FullBox(), Be32(2), Be32(8 + 5), Ascii("mdta"), Ascii("model"), Be32(8 + 8), Ascii("mdta"), Ascii("software"));
        Add("udta-quicktime", "udta", "moov", Cat(software, Be32(0)), quickTime: true);
        Add("udta-iso", "udta", "moov", Box("meta", FullBox(), Hdlr("mdir"), Box("ilst", title)));
        Add("udta-text", "\u00A9swr", "udta", Cat(Be16(5, 0x15C7), Ascii("Lavf5")));
        Add("meta-iso", "meta", "moov", Cat(FullBox(), Hdlr("mdir"), Box("ilst", title)));
        Add("meta-quicktime", "meta", "moov", Cat(Hdlr("mdta"), Box("keys", keysPayload), Box("ilst", Box("\0\0\0\u0001", Data(1, Ascii("camera"))))), quickTime: true);
        Add("keys", "keys", "meta", keysPayload);
        Add("ilst", "ilst", "meta", Cat(title, Box("trkn", Data(0, Bytes(0, 0, 0, 3, 0, 12, 0, 0)))));
        Add("ilst-title", "\u00A9nam", "ilst", Data(1, Ascii("Title")));
        Add("ilst-track", "trkn", "ilst", Data(0, Bytes(0, 0, 0, 3, 0, 12, 0, 0)));
        Add("ilst-cover", "covr", "ilst", Data(13, new byte[300]));
        Add("ilst-custom", "----", "ilst", Cat(Box("mean", FullBox(), Ascii("com.apple.iTunes")), Box("name", FullBox(), Ascii("iTunNORM")), Data(1, Ascii(" 00000000"))));
        Add("ilst-keyed", "\0\0\0\u0001", "ilst", Data(1, Ascii("camera")), hints: new BoxHints { MetadataKeys = ["model", "software"] });
        Add("data", "data", "\u00A9nam", Cat(Be32(1), Be32(0), Ascii("Title")));
        return items;
    }
}
