namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>Four-character codes as big-endian integers, for comparisons that must not allocate.</summary>
internal static class Fcc
{
    public static uint Of(string text) => (uint)(text[0] << 24 | text[1] << 16 | text[2] << 8 | text[3]);

    public static readonly uint Ftyp = Of("ftyp");
    public static readonly uint Styp = Of("styp");
    public static readonly uint Moov = Of("moov");
    public static readonly uint Mvhd = Of("mvhd");
    public static readonly uint Trak = Of("trak");
    public static readonly uint Tkhd = Of("tkhd");
    public static readonly uint Edts = Of("edts");
    public static readonly uint Elst = Of("elst");
    public static readonly uint Mdia = Of("mdia");
    public static readonly uint Mdhd = Of("mdhd");
    public static readonly uint Hdlr = Of("hdlr");
    public static readonly uint Minf = Of("minf");
    public static readonly uint Dinf = Of("dinf");
    public static readonly uint Dref = Of("dref");
    public static readonly uint Stbl = Of("stbl");
    public static readonly uint Stsd = Of("stsd");
    public static readonly uint Stts = Of("stts");
    public static readonly uint Ctts = Of("ctts");
    public static readonly uint Cslg = Of("cslg");
    public static readonly uint Stss = Of("stss");
    public static readonly uint Stsc = Of("stsc");
    public static readonly uint Stsz = Of("stsz");
    public static readonly uint Stz2 = Of("stz2");
    public static readonly uint Stco = Of("stco");
    public static readonly uint Co64 = Of("co64");
    public static readonly uint Mvex = Of("mvex");
    public static readonly uint Trex = Of("trex");
    public static readonly uint Moof = Of("moof");
    public static readonly uint Traf = Of("traf");
    public static readonly uint Mfra = Of("mfra");
    public static readonly uint Mdat = Of("mdat");
    public static readonly uint Free = Of("free");
    public static readonly uint Skip = Of("skip");
    public static readonly uint Wide = Of("wide");
    public static readonly uint Udta = Of("udta");
    public static readonly uint Meta = Of("meta");
    public static readonly uint Ilst = Of("ilst");
    public static readonly uint Tref = Of("tref");
    public static readonly uint Sinf = Of("sinf");
    public static readonly uint Schi = Of("schi");
    public static readonly uint Rinf = Of("rinf");
    public static readonly uint Wave = Of("wave");
    public static readonly uint Cmov = Of("cmov");
    public static readonly uint Iprp = Of("iprp");
    public static readonly uint Ipco = Of("ipco");
    public static readonly uint Uuid = Of("uuid");
    public static readonly uint Vide = Of("vide");
    public static readonly uint Soun = Of("soun");
}
