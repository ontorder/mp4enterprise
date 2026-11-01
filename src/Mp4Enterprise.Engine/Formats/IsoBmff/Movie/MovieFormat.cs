using System.Globalization;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>Plain-language renderings of movie-level values, shared by every describer so the same value always reads the same way.</summary>
internal static class MovieFormat
{
    public static string BrandMeaning(string brand) => brand switch
    {
        "isom" => "ISO base media file, version 1",
        "iso2" => "ISO base media file, version 2",
        "iso3" => "ISO base media file, version 3",
        "iso4" => "ISO base media file, version 4",
        "iso5" => "ISO base media file, version 5 (adds support for large sample tables and movie fragments)",
        "iso6" => "ISO base media file, version 6",
        "iso7" or "iso8" or "iso9" => "ISO base media file, later edition",
        "mp41" => "MP4 file, version 1 (ISO/IEC 14496-1)",
        "mp42" => "MP4 file, version 2 (ISO/IEC 14496-14)",
        "avc1" => "MP4 with AVC (H.264) extensions",
        "M4V " => "iTunes video (M4V)",
        "M4A " => "iTunes audio (M4A)",
        "M4B " => "iTunes audiobook",
        "M4P " => "iTunes protected audio",
        "qt  " => "Apple QuickTime movie",
        "3gp4" or "3gp5" or "3gp6" or "3gp7" or "3gp8" or "3gp9" or "3gg6" or "3ge6" or "3ge7" => "3GPP mobile media file",
        "3g2a" or "3g2b" or "3g2c" => "3GPP2 mobile media file",
        "f4v " => "Adobe Flash video (F4V)",
        "dash" => "MPEG-DASH media",
        "msdh" => "DASH media segment",
        "msix" => "DASH indexed media segment",
        "cmfc" or "cmf2" => "CMAF (Common Media Application Format) chunk",
        "isml" or "piff" => "Microsoft Smooth Streaming / PIFF",
        "mmp4" => "Mobile MP4",
        "XAVC" => "Sony XAVC",
        "MSNV" => "Sony PSP / PlayStation video",
        "heic" or "heix" or "mif1" or "msf1" => "HEIF image file",
        "avif" or "avis" => "AVIF image file",
        "crx " => "Canon Raw",
        _ => ""
    };

    public static string HandlerMeaning(string handler) => handler switch
    {
        "vide" => "video track",
        "soun" => "audio (sound) track",
        "subt" => "subtitle track",
        "sbtl" => "subtitle track (QuickTime)",
        "text" => "text track",
        "clcp" => "closed captions",
        "tmcd" => "timecode track",
        "meta" => "timed metadata track",
        "mdta" or "mdir" => "metadata handler (iTunes/QuickTime keys)",
        "hint" => "hint track (streaming instructions)",
        "alis" => "data handler: file alias",
        "url " => "data handler: URL",
        "mhlr" => "media handler (QuickTime component type)",
        "dhlr" => "data handler (QuickTime component type)",
        _ => ""
    };

    public static string RateMeaning(uint rate) =>
        rate == 0x00010000 ? "normal speed (1.0)" : "unusual preferred rate " + Fmt.Fixed16_16(rate);

    public static string VolumeMeaning(ushort volume) =>
        volume == 0x0100 ? "full volume (1.0)" : volume == 0 ? "silent (0)" : Fmt.Fixed8_8(volume);

    public static string LanguageMeaning(ushort packed)
    {
        Span<char> letters = stackalloc char[3];
        for (var i = 0; i < 3; i++)
        {
            var value = (packed >> (10 - 5 * i)) & 0x1F;
            if (value == 0) return packed == 0 ? "not set" : "packed value does not form letters (possibly a legacy QuickTime language code)";
            letters[i] = (char)(value + 0x60);
        }
        var code = new string(letters);
        return code == "und" ? "undetermined (und)" : "ISO 639-2 language '" + code + "'" + ((packed & 0x8000) != 0 ? " (pad bit is set, which must be 0)" : "");
    }

    /// <summary>
    /// Describes the 3x3 transformation matrix of mvhd/tkhd. Entries are {a, b, u, c, d, v, x, y, w}: a,b,c,d,x,y are
    /// 16.16 fixed point, u,v,w are 2.30. Rotation by a multiple of 90 degrees is what phones use to mark portrait video.
    /// </summary>
    public static string MatrixMeaning(ReadOnlySpan<int> m)
    {
        if (m.Length < 9) return "";
        const int one = 0x10000;
        const int w = 0x40000000;
        if (m[2] != 0 || m[5] != 0 || m[8] != w) return "non-standard matrix";
        var translated = m[6] != 0 || m[7] != 0;
        var suffix = translated ? " (with an offset)" : "";
        if (m[0] == one && m[1] == 0 && m[3] == 0 && m[4] == one) return "identity: no rotation or mirroring" + suffix;
        if (m[0] == 0 && m[1] == one && m[3] == -one && m[4] == 0) return "rotated 90° clockwise" + suffix;
        if (m[0] == -one && m[1] == 0 && m[3] == 0 && m[4] == -one) return "rotated 180°" + suffix;
        if (m[0] == 0 && m[1] == -one && m[3] == one && m[4] == 0) return "rotated 270° clockwise (90° counter-clockwise)" + suffix;
        if (m[0] == -one && m[1] == 0 && m[3] == 0 && m[4] == one) return "mirrored horizontally" + suffix;
        if (m[0] == one && m[1] == 0 && m[3] == 0 && m[4] == -one) return "mirrored vertically" + suffix;
        return "scaling, skew or non-right-angle rotation";
    }

    /// <summary>Clockwise rotation in degrees (0, 90, 180, 270) when the matrix is a pure right-angle rotation, otherwise null.</summary>
    public static int? RotationDegrees(IReadOnlyList<int> m)
    {
        if (m.Count < 9) return null;
        const int one = 0x10000;
        if (m[2] != 0 || m[5] != 0 || m[8] != 0x40000000) return null;
        if (m[0] == one && m[1] == 0 && m[3] == 0 && m[4] == one) return 0;
        if (m[0] == 0 && m[1] == one && m[3] == -one && m[4] == 0) return 90;
        if (m[0] == -one && m[1] == 0 && m[3] == 0 && m[4] == -one) return 180;
        if (m[0] == 0 && m[1] == -one && m[3] == one && m[4] == 0) return 270;
        return null;
    }

    public static string Ticks(long ticks, uint timeScale) =>
        timeScale == 0 ? Fmt.Dec(ticks) + " ticks" : (ticks / (double)timeScale).ToString("0.###", CultureInfo.InvariantCulture) + " s";
}
