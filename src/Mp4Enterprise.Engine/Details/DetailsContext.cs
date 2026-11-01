using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// What one details request works with: the snapshot (the source of truth), the open source for the few bytes that are
/// re-read to show them, and the request's cancellation. Created per request and discarded with it.
/// </summary>
internal sealed class DetailsContext(MediaSnapshot snapshot, IMediaSource source, DetailsRequest request, HelpCatalog help,
    RuleCatalog rules, CancellationToken cancellation, DetailsStatus readStatus = DetailsStatus.Ok)
{
    /// <summary>Bytes of a box payload that are re-read to list its fields; boxes with more are described from their first bytes only.</summary>
    public const int MaxPayloadBytes = 1 << 20;
    private MdatRanges? mdat;

    public MediaSnapshot Snapshot { get; } = snapshot;
    public IMediaSource Source { get; } = source;
    public DetailsRequest Request { get; } = request;
    public HelpCatalog Help { get; } = help;
    public RuleCatalog Rules { get; } = rules;
    public CancellationToken Cancellation { get; } = cancellation;

    /// <summary><see cref="DetailsStatus.Ok"/> while the file on disk is the one that was analysed; otherwise why its bytes must not be read.</summary>
    public DetailsStatus ReadStatus { get; } = readStatus;
    public bool CanRead => ReadStatus == DetailsStatus.Ok;

    /// <summary>The sentence a page shows in place of bytes it must not read.</summary>
    public string ReadProblem => ReadStatus switch
    {
        DetailsStatus.SourceChanged => "The file changed after it was analysed, so its bytes are not shown: they would be described by tables that no longer match them.",
        DetailsStatus.SourceUnavailable => "The file could not be read, so its bytes are not shown.",
        _ => ""
    };

    /// <summary>Row cap of the request, kept inside the same bounds for every caller.</summary>
    public int Rows => Math.Clamp(Request.Rows, 1, DetailsBuilder.MaxRows);

    /// <summary>The payload ranges of the file's <c>mdat</c> boxes, built on first use.</summary>
    public MdatRanges Mdat => mdat ??= MdatRanges.Of(Snapshot.Tree);

    public FieldRecorder NewRecorder(string title) => new(title);

    public void ThrowIfCancelled() => Cancellation.ThrowIfCancellationRequested();
}

/// <summary>Bounded reads of the source for the details builders.</summary>
internal static class SourceBytes
{
    /// <summary>Up to <paramref name="count"/> bytes from <paramref name="offset"/>; fewer (possibly none) when the file ends first.</summary>
    public static byte[] Read(IMediaSource source, long offset, long count)
    {
        if (count <= 0 || offset < 0 || offset >= source.Length) return [];
        var wanted = (int)Math.Min(Math.Min(count, source.Length - offset), int.MaxValue);
        var buffer = new byte[wanted];
        var got = source.Read(offset, buffer);
        return got == wanted ? buffer : buffer.AsSpan(0, got).ToArray();
    }
}

/// <summary>Hex-and-text rows of raw file bytes, for the places where no structure is known (a gap, an undecoded box) or where the bytes are the point (a sample's start).</summary>
internal static class HexPreview
{
    private const int PerRow = 16;

    /// <summary>
    /// Records up to <paramref name="maxBytes"/> bytes starting at <paramref name="offset"/> as rows of 16, then a note saying
    /// how much of <paramref name="length"/> was not shown.
    /// </summary>
    public static void Record(DetailsContext context, FieldRecorder recorder, long offset, long length, int maxBytes)
    {
        var bytes = SourceBytes.Read(context.Source, offset, Math.Min(length, maxBytes));
        if (bytes.Length == 0)
        {
            recorder.Note(length > 0 ? "These bytes are not in the file (it ends before them)." : "There are no bytes here.");
            return;
        }
        for (var row = 0; row < bytes.Length; row += PerRow)
        {
            var count = Math.Min(PerRow, bytes.Length - row);
            var slice = bytes.AsSpan(row, count);
            recorder.Field("", Fmt.Hex((ulong)(offset + row), 8), Hex(slice), Text(slice), offset + row, count);
        }
        if (length > bytes.Length)
            recorder.Note($"{Fmt.Dec(length - bytes.Length)} more byte(s) are not shown.");
    }

    private static string Hex(ReadOnlySpan<byte> data)
    {
        Span<char> text = stackalloc char[PerRow * 3];
        var length = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (i > 0) text[length++] = ' ';
            text[length++] = "0123456789ABCDEF"[data[i] >> 4];
            text[length++] = "0123456789ABCDEF"[data[i] & 15];
        }
        return new string(text[..length]);
    }

    private static string Text(ReadOnlySpan<byte> data)
    {
        Span<char> text = stackalloc char[PerRow];
        for (var i = 0; i < data.Length; i++) text[i] = data[i] is >= 0x20 and < 0x7F ? (char)data[i] : '.';
        return new string(text[..data.Length]);
    }
}
