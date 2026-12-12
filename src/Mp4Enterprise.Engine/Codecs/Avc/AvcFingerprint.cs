using System.Security.Cryptography;
using System.Text;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// A stable description of how a stream is built (profile, level, reference frames, picture order type, VUI and HRD presence, GOP pattern, SEI set,
/// NAL length size, in-band parameter sets, slices per picture, entropy mode) and a short hash of it, so the same encoder set-up can be recognised in
/// another file. Resolution, duration and content do not enter it.
/// </summary>
internal sealed record AvcFingerprint(string Summary, string Hash)
{
    public static readonly AvcFingerprint Empty = new("not available", "0000000000000000");

    /// <summary>What an item says when the VUI ends before the part it describes.</summary>
    public const string NotReadable = "not readable";

    public static AvcFingerprint Compute(AvcCatalog catalog, IReadOnlyList<AvcEntryState> entries, AvcTrackTotals totals)
    {
        var text = new StringBuilder(256);

        void Add(string name, string value)
        {
            if (text.Length > 0) text.Append("; ");
            text.Append(name).Append(' ').Append(value);
        }

        static string Flag(bool value) => value ? "yes" : "no";

        if (catalog.First is { } sps)
        {
            Add("profile", Fmt.Dec(sps.ProfileIdc));
            Add("constraints", $"0x{sps.ConstraintFlags:x2}");
            Add("level", Fmt.Dec(sps.LevelIdc));
            Add("refs", Fmt.Dec(sps.MaxNumRefFrames));
            Add("poc type", Fmt.Dec(sps.PocType));
            Add("log2 frame_num", Fmt.Dec(sps.Log2MaxFrameNum));
            Add("log2 poc_lsb", Fmt.Dec(sps.PocType == 0 ? sps.Log2MaxPocLsb : 0));
            Add("scan", sps.FrameMbsOnly ? "progressive" : sps.MbAdaptiveFrameField ? "mbaff" : "field");

            // A part of the VUI that was not read (the VUI ends before it) is neither present nor absent: the item says "not readable".
            var vui = sps.Vui;
            bool Read(AvcVuiPart part) => vui is null || vui.Has(part);
            Add("vui", Flag(vui is not null));
            Add("vui timing", Read(AvcVuiPart.Timing) ? Flag(vui is { TimingInfoPresent: true }) : NotReadable);
            Add("vui colour", Read(AvcVuiPart.SignalType) ? Flag(vui is { VideoSignalTypePresent: true }) : NotReadable);
            Add("vui hrd", !Read(AvcVuiPart.Hrd) ? NotReadable
                : vui is null || !vui.HrdPresent ? "none" : vui.NalHrd is not null && vui.VclHrd is not null ? "nal+vcl" : vui.NalHrd is not null ? "nal" : "vcl");
            Add("vui restriction", Read(AvcVuiPart.Restriction) ? Flag(vui is { BitstreamRestriction: true }) : NotReadable);
            Add("vui pic_struct", Read(AvcVuiPart.PicStruct) ? Flag(vui is { PicStructPresent: true }) : NotReadable);
        }
        else
        {
            Add("profile", "none");
        }

        var interval = AvcFactBuilder.KeyInterval(totals);
        Add("key interval", interval is { } span ? Fmt.Dec(span.Typical) : "none");
        Add("max b run", Fmt.Dec(totals.MaxBRun));
        Add("b pyramid", Flag(totals.PyramidSeen));

        var sei = new StringBuilder();
        for (var type = 0; type < 64; type++)
        {
            if ((totals.SeiTypes & (1UL << type)) == 0) continue;
            if (sei.Length > 0) sei.Append(',');
            sei.Append(Fmt.Dec(type));
        }
        if (totals.SeiOther) sei.Append(sei.Length > 0 ? ",other" : "other");
        Add("sei", sei.Length == 0 ? "none" : sei.ToString());

        var lengthSize = 0;
        foreach (var entry in entries)
        {
            if (entry.Config is not { } config) continue;
            lengthSize = config.LengthSize;
            break;
        }
        Add("nal length", Fmt.Dec(lengthSize));
        Add("in-band sets", Flag(totals.InbandSetSamples > 0));
        Add("slices", Fmt.Dec(AvcFactBuilder.TypicalSliceCount(totals)));

        var cabac = (totals.Features & AvcFeature.Cabac) != 0;
        var cavlc = (totals.Features & AvcFeature.Cavlc) != 0;
        Add("entropy", cabac && cavlc ? "both" : cabac ? "cabac" : cavlc ? "cavlc" : "unknown");

        var summary = text.ToString();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(summary));
        return new AvcFingerprint(summary, Convert.ToHexStringLower(hash.AsSpan(0, 8)));
    }
}
