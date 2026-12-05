using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Original format box inside <c>sinf</c>: the sample entry type the stream had before it was protected.</summary>
internal sealed record FrmaInfo(uint DataFormat);

/// <summary>Parser for <c>frma</c> (a single four-character code).</summary>
internal static class FrmaBox
{
    public static FrmaInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("frma", "Original format");
        var format = r.FourCc("data_format", "Original sample entry type", r.Recording ? "the sample entry type the stream had before it was protected" : null);
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "frma", payload.Length, 4);
            return null;
        }
        return new FrmaInfo(format);
    }
}

/// <summary>Scheme type box inside <c>sinf</c>: which protection scheme (and version) the stream uses.</summary>
internal sealed record SchmInfo(uint SchemeType, uint SchemeVersion, string? SchemeUri);

/// <summary>Parser for <c>schm</c> (full box; flag bit 0 says a NUL-terminated scheme URI follows).</summary>
internal static class SchmBox
{
    public static SchmInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("schm", "Scheme type");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "schm", payload.Length, 0, out _, out var flags,
                r.Recording ? "bit 0: a scheme URI follows" : null))
        {
            r.Leave();
            return null;
        }
        var type = BoxParse.FourCc(ref r, "scheme_type", "Scheme type", static t => SchemeName(t));
        var version = BoxParse.U32(ref r, "scheme_version", "Scheme version", static v => v == 0x00010000 ? "1.0" : null);
        string? uri = null;
        if ((flags & 1) != 0 && !r.Failed && r.Remaining > 0) uri = BoxParse.Text(ref r, "scheme_uri", "Scheme URI");
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "schm", payload.Length, 12);
            return null;
        }
        return new SchmInfo(type, version, uri);
    }

    public static string? SchemeName(uint type) => Fmt.FourCc(type) switch
    {
        "cenc" => "Common Encryption, AES-CTR",
        "cens" => "Common Encryption, AES-CTR with a pattern",
        "cbc1" => "Common Encryption, AES-CBC",
        "cbcs" => "Common Encryption, AES-CBC with a pattern",
        "piff" => "Microsoft PIFF encryption",
        _ => null
    };
}
