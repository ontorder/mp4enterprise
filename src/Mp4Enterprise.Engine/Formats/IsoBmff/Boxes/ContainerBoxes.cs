using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>What a container describer found: how many child boxes and how the list ended.</summary>
internal sealed record ContainerInfo(int ChildCount, bool Malformed, bool Terminated);

/// <summary>Describes the child list of a container box (one row per child) without describing the children themselves.</summary>
internal static class ContainerBox
{
    /// <param name="prefix">Bytes of full-box header that precede the children (0 or 4); the full-box fields are recorded when 4.</param>
    public static ContainerInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, string id, string name, int prefix = 0, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter(id, name);
        if (prefix == 4 && !BoxParse.FullBoxHeader(ref r, ctx, id, payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var info = ListChildren(payload[prefix..], ctx.PayloadOffset + prefix, r.Recorder, hints);
        r.Leave();
        return info;
    }

    /// <summary>Walks the boxes in <paramref name="children"/>, recording at most one page of them; shared by every container describer.</summary>
    internal static ContainerInfo ListChildren(ReadOnlySpan<byte> children, long baseOffset, FieldRecorder? recorder, BoxHints hints)
    {
        var count = 0;
        var shown = 0;
        var walker = new BoxEnumerator(children);
        while (walker.MoveNext())
        {
            var child = walker.Current;
            count++;
            if (recorder is null || count <= hints.FirstEntry || shown >= hints.MaxEntries) continue;
            shown++;
            var size = child.TypeCode == 0 && child.DeclaredSize == 8 ? "8 B (QuickTime terminator)" : Fmt.Size(child.DeclaredSize);
            recorder.Field("child", "Child box", Fmt.FourCc(child.TypeCode), size, baseOffset + child.Offset, child.HeaderSize);
        }
        BoxParse.TableNote(recorder, count, hints.FirstEntry, shown);
        var rest = children.Length - walker.Position;
        var terminated = walker.Malformed && rest == 4 && children.Slice(walker.Position, 4).IndexOfAnyExcept((byte)0) < 0;
        if (recorder is not null && walker.Malformed)
            recorder.Note(terminated
                ? "A 4-byte zero terminator ends the list (QuickTime convention)"
                : $"{rest} stray byte(s) at the end are not a complete box");
        return new ContainerInfo(count, walker.Malformed, terminated);
    }
}

/// <summary>User data box: free-form child boxes; QuickTime ends the list with four zero bytes.</summary>
internal static class UdtaBox
{
    public static ContainerInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, bool isQuickTime = false, BoxHints? hints = null)
    {
        var info = ContainerBox.Parse(payload, ctx, "udta", "User data", 0, hints);
        if (info is { ChildCount: > 0, Terminated: false } && isQuickTime && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.UdtaUnterminated,
                "This QuickTime user-data box does not end with the four zero bytes QuickTime writes; ISO files do not need them",
                ctx.PayloadOffset + payload.Length, "udta.child");
        return info;
    }
}

/// <summary>Metadata box. ISO writes it as a full box that holds a <c>hdlr</c>; QuickTime writes a plain box.</summary>
internal sealed record MetaInfo(bool IsFullBox, int ChildCount, bool HasHandler, uint HandlerType)
{
    public bool UsesQuickTimeKeys => HandlerType == MetaBox.Mdta;
}

internal static class MetaBox
{
    public static readonly uint Mdta = Fcc.Of("mdta");
    public static readonly uint Mdir = Fcc.Of("mdir");

    /// <summary>Bytes of full-box header in front of the children, decided the same way the box scanner decides it.</summary>
    public static int Prefix(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8) return 4;
        if (BinaryPrimitives.ReadUInt32BigEndian(payload) == 0) return 4;
        return LooksLikeBoxHeader(payload) ? 0 : 4;
    }

    public static MetaInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var prefix = Prefix(payload);
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("meta", "Metadata");
        if (prefix == 4 && !BoxParse.FullBoxHeader(ref r, ctx, "meta", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var children = payload[prefix..];
        var container = ContainerBox.ListChildren(children, ctx.PayloadOffset + prefix, r.Recorder, hints);

        var hasHandler = false;
        uint handler = 0;
        foreach (var child in new BoxEnumerator(children))
        {
            if (child.TypeCode != Fcc.Hdlr) continue;
            hasHandler = true;
            if (child.Payload.Length >= 12) handler = BinaryPrimitives.ReadUInt32BigEndian(child.Payload[8..]);
            break;
        }
        if (r.Recording && hasHandler && handler != 0)
            r.Recorder!.Field("handler", "Metadata handler", Fmt.FourCc(handler), HandlerMeaning(handler), -1, 0);
        r.Leave();
        if (prefix == 4 && !hasHandler && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.MetaHandlerMissing,
                "This meta box has no hdlr child, so the kind of metadata it holds is not stated", ctx.PayloadOffset, "meta.child");
        return new MetaInfo(prefix == 4, container.ChildCount, hasHandler, handler);
    }

    private static string? HandlerMeaning(uint handler) =>
        handler == Mdir ? "iTunes-style metadata (an ilst list)"
        : handler == Mdta ? "QuickTime key-based metadata (keys + ilst)"
        : null;

    private static bool LooksLikeBoxHeader(ReadOnlySpan<byte> head)
    {
        var size = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (size < 8 || size > head.Length) return false;
        foreach (var b in head.Slice(4, 4))
            if (b < 0x20 || b > 0x7E && b != 0xA9) return false;
        return true;
    }
}
