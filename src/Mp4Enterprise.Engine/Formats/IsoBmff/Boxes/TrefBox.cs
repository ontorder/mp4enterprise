using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>A track reference of one type (<c>chap</c>, <c>tmcd</c>, <c>hint</c>...): the ids of the tracks it points at.</summary>
internal sealed record TrefInfo(uint ReferenceType, int TrackIdCount, IReadOnlyList<uint> TrackIds, int UnknownTrackCount);

/// <summary>Parser for the reference-type boxes inside <c>tref</c>; their payload is simply a list of 32-bit track ids.</summary>
internal static class TrefBox
{
    /// <summary>Ids kept in the model; longer lists are still counted and checked up to <see cref="MaxChecked"/>.</summary>
    public const int MaxIds = 4096;
    public const int MaxChecked = 65536;

    /// <param name="referenceType">The type of the reference box (the child's own type).</param>
    public static TrefInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint referenceType = 0, BoxHints? hints = null)
    {
        hints ??= BoxHints.None;
        var count = payload.Length / 4;
        var ids = new List<uint>(Math.Min(count, MaxIds));
        var unknown = 0;
        uint firstUnknown = 0;
        var known = hints.TrackIds;
        for (var i = 0; i < Math.Min(count, MaxChecked); i++)
        {
            var id = BinaryPrimitives.ReadUInt32BigEndian(payload[(i * 4)..]);
            if (ids.Count < MaxIds) ids.Add(id);
            if (id == 0 || known is not null && !known.Contains(id))
            {
                if (unknown++ == 0) firstUnknown = id;
            }
        }

        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("tref", "Track reference");
        if (r.Recording)
        {
            r.Recorder!.Field("reference_type", "Reference type", Fmt.FourCc(referenceType), ReferenceMeaning(referenceType), ctx.PayloadOffset - 4, 4);
            var shown = BoxParse.PageCount(count, hints.FirstEntry, hints.MaxEntries);
            r.Skip((int)Math.Min(Math.Max(hints.FirstEntry, 0), count) * 4);
            for (var i = 0; i < shown; i++)
            {
                var id = BinaryPrimitives.ReadUInt32BigEndian(r.Rest);
                r.U32("track_ID", "Track id", known is null ? null : id == 0 ? "0 is never a valid track id" : known.Contains(id) ? "a track of this movie" : "no such track in this movie");
            }
            BoxParse.TableNote(r.Recorder, count, hints.FirstEntry, shown);
            if (payload.Length % 4 != 0)
                r.Recorder.Note($"{payload.Length % 4} trailing byte(s) do not form a complete track id");
        }
        r.Leave();

        if (unknown > 0 && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.TrefBadTrack,
                firstUnknown == 0
                    ? $"{Fmt.FourCc(referenceType)} reference lists track id 0, which can never be a track"
                    : $"{Fmt.FourCc(referenceType)} reference points at {unknown} track id(s) that do not exist in the movie, the first being {firstUnknown}",
                ctx.PayloadOffset, "tref.track_ID");
        return new TrefInfo(referenceType, count, ids, unknown);
    }

    private static string? ReferenceMeaning(uint type) => Fmt.FourCc(type) switch
    {
        "hint" => "this hint track packetises the referenced media track(s)",
        "cdsc" => "this track describes the referenced track(s)",
        "subt" => "this track provides subtitles or text for the referenced track(s)",
        "chap" => "the referenced track holds the chapter titles of this track",
        "tmcd" => "the referenced track is the timecode track of this track",
        "thmb" => "this track provides thumbnails for the referenced track(s)",
        "auxl" => "this track holds auxiliary data (for example alpha) for the referenced track(s)",
        "font" => "this track uses fonts carried by the referenced track(s)",
        _ => null
    };
}
