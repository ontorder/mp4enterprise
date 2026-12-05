using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Padding box (<c>free</c>, <c>skip</c> or QuickTime <c>wide</c>): space that readers ignore.</summary>
internal sealed record PaddingInfo(uint Type, long PayloadLength, bool AllZero);

/// <summary>Parser for <c>free</c>, <c>skip</c> and <c>wide</c>: records the padding length; the content is irrelevant by definition.</summary>
internal static class PaddingBox
{
    public const long LargeThreshold = 1024 * 1024;

    /// <param name="type">The box type; selects the group name of the recorded rows (defaults to <c>free</c>).</param>
    /// <param name="payloadLength">Real payload length when <paramref name="payload"/> is only a prefix of it.</param>
    /// <param name="insideMoov">True when the parent is <c>moov</c>; enables the large-padding note.</param>
    public static PaddingInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint type = 0, long? payloadLength = null, bool insideMoov = false)
    {
        if (type == 0) type = Fcc.Free;
        var length = payloadLength ?? payload.Length;
        var allZero = payload.IndexOfAnyExcept((byte)0) < 0;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        var id = Fmt.FourCc(type);
        r.Enter(id, type == Fcc.Wide ? "Wide placeholder" : "Free space");
        if (r.Recording)
        {
            r.Recorder!.Field("padding_length", "Padding length", Fmt.Size(length), length == 0 ? "an empty padding box" : null, ctx.PayloadOffset, (int)Math.Min(length, int.MaxValue));
            if (payload.Length > 0)
                r.Recorder.Field("content", "Content", Fmt.Bytes(payload),
                    allZero && payload.Length == length ? "all zero bytes" : "players ignore this content", ctx.PayloadOffset, payload.Length);
        }
        r.Leave();
        if (insideMoov && length > LargeThreshold && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.FreeLarge,
                $"{id} padding inside moov is {Fmt.Size(length)}; this is harmless but enlarges the movie box that players read before playback",
                ctx.PayloadOffset, id + ".padding_length");
        return new PaddingInfo(type, length, allZero);
    }
}

/// <summary>Header facts of a media data box. The payload (the media samples themselves) is never read here.</summary>
internal sealed record MdatInfo(int HeaderSize, long DeclaredSize, long PayloadLength, bool UsesLargeSize, bool ExtendsToEndOfFile);

/// <summary>Describer for the <c>mdat</c> header (size, type and the optional 64-bit size).</summary>
internal static class MdatBox
{
    /// <summary>Records the header fields of <c>mdat</c> from the facts in <paramref name="hints"/>; never reads the payload span.</summary>
    public static MdatInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var headerSize = hints.HeaderSize is 8 or 16 ? hints.HeaderSize : 0;
        var payloadLength = hints.PayloadLength ?? payload.Length;
        var large = headerSize == 16;
        var toEnd = hints.DeclaredSize == 0 && headerSize != 0;
        if (ctx.Fields is { } recorder)
        {
            recorder.Enter("mdat", "Media data", headerSize == 0 ? -1 : ctx.PayloadOffset - headerSize, headerSize);
            if (headerSize != 0)
            {
                var start = ctx.PayloadOffset - headerSize;
                recorder.Field("size", "Size", Fmt.Dec(large ? 1 : hints.DeclaredSize),
                    large ? "1 = the real size is in the 64-bit field below" : toEnd ? "0 = the box extends to the end of the file" : "bytes from the start of this header to the end of the box",
                    start, 4);
                recorder.Field("type", "Type", "mdat", null, start + 4, 4);
                if (large)
                    recorder.Field("largesize", "Large size", Fmt.Dec(hints.DeclaredSize), "size of the whole box as a 64-bit number", start + 8, 8);
            }
            recorder.Field("payload_length", "Media data length", Fmt.Size(payloadLength), "the media samples; not examined by this view", ctx.PayloadOffset, 0);
            recorder.Leave();
        }
        return new MdatInfo(headerSize, hints.DeclaredSize, payloadLength, large, toEnd);
    }
}
