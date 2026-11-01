using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// Judges what the movie box says about itself: that the movie header and every track carry the boxes, timescales and
/// identifiers the standard requires. Reads the box tree and the parsed model only, so it costs nothing on a large file.
/// What the movie parser could not decode has already been reported by it; this validator only adds what is absent or inconsistent.
/// </summary>
internal static class MovieValidator
{
    public const string Scope = "movie-structure";

    public static CoverageEntry Run(ValidationContext context, FindingSink sink)
    {
        var movie = context.Movie;
        if (movie.MoovCount == 0)
            return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Skipped, "no-moov")
            {
                Detail = "The file has no movie box, so there is no movie header or track list to check."
            };

        var tree = context.Tree;
        var moov = tree[movie.MoovBoxIndex];
        var mvhdIndex = tree.FindChild(movie.MoovBoxIndex, "mvhd");
        if (mvhdIndex < 0)
            sink.Report(MovieRules.NoMovieHeader, moov.Key,
                "The movie box has no mvhd box, so the movie timescale and duration are unknown.", moov.Offset);
        else if (movie.Header is { TimeScale: 0 } zero)
            sink.Report(MovieRules.ZeroMovieTimescale, tree[mvhdIndex].Key,
                "The movie timescale in mvhd is 0, so no movie-level time can be converted to seconds.",
                At(tree[mvhdIndex], zero.Version, 12, 20), fieldPath: "mvhd.timescale");

        if (movie.Tracks.Count == 0)
        {
            sink.Report(MovieRules.NoTracks, moov.Key, "The movie box has no track (trak) boxes, so there is nothing to play.", moov.Offset);
            return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);
        }

        var firstWithId = new Dictionary<uint, int>();
        uint highest = 0;
        foreach (var track in movie.Tracks)
        {
            ReportMissingBoxes(tree, track, sink);
            highest = Math.Max(highest, ReportTrackHeader(tree, track, firstWithId, sink));
            if (track.Media is { TimeScale: 0 } media)
                sink.Report(MovieRules.ZeroMediaTimescale, tree[media.BoxIndex].Key,
                    $"The media timescale in mdhd of {track.Name} is 0, so its sample durations and timestamps cannot be converted to seconds.",
                    At(tree[media.BoxIndex], media.Version, 12, 20), fieldPath: "mdhd.timescale");
            ReportSampleDescriptions(tree, track, sink);
        }

        // All ones is the defined way to say "search for a free ID when a track is added".
        if (movie.Header is { } header && highest > 0 && header.NextTrackId != uint.MaxValue && header.NextTrackId <= highest)
            sink.Report(MovieRules.NextTrackIdLow, tree[header.BoxIndex].Key,
                $"next_track_ID in mvhd is {Fmt.Dec(header.NextTrackId)}, but a track already uses ID {Fmt.Dec(highest)}; a track added later could be given an ID that is in use.",
                At(tree[header.BoxIndex], header.Version, 96, 108), fieldPath: "mvhd.next_track_id",
                evidence: [new("next-track-id", Fmt.Dec(header.NextTrackId)), new("highest-track-id", Fmt.Dec(highest))]);

        return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);
    }

    private static long At(BoxNode node, byte version, int version0, int version1) =>
        node.PayloadOffset + (version == 1 ? version1 : version0);

    /// <summary>Reports the track ID and enabled flag problems of one track; returns its track ID, which is in use even when it is a duplicate.</summary>
    private static uint ReportTrackHeader(BoxTree tree, TrackModel track, Dictionary<uint, int> firstWithId, FindingSink sink)
    {
        if (track.Header is not { } header) return 0;
        var node = tree[header.BoxIndex];
        var idAt = At(node, header.Version, 12, 20);

        if (header.TrackId == 0)
            sink.Report(MovieRules.ZeroTrackId, node.Key,
                $"The track ID in tkhd of {track.Name} is 0, which is not a valid ID.", idAt, fieldPath: "tkhd.track_id");
        else if (!firstWithId.TryAdd(header.TrackId, track.Ordinal))
            sink.Report(MovieRules.DuplicateTrackId, node.Key,
                $"The track ID {Fmt.Dec(header.TrackId)} of {track.Name} is already used by track {Fmt.Dec(firstWithId[header.TrackId])}.",
                idAt, fieldPath: "tkhd.track_id", evidence: [new("track-id", Fmt.Dec(header.TrackId)), new("first-track", Fmt.Dec(firstWithId[header.TrackId]))]);

        if (!header.Enabled)
            sink.Report(MovieRules.TrackDisabled, node.Key,
                $"The enabled flag in the tkhd of {track.Name} is not set, so players that honour the flag will not present the track.",
                node.PayloadOffset + 1, fieldPath: "tkhd.flags");
        return header.TrackId;
    }

    /// <summary>Reports the first required box that is absent on the path trak → mdia → minf → stbl → stsd; boxes below a missing one are not asked for.</summary>
    private static void ReportMissingBoxes(BoxTree tree, TrackModel track, FindingSink sink)
    {
        // Without a handler the kind of track is unknown, so a missing box is as serious as in a video or audio track.
        var severity = track.IsVideo || track.IsAudio || track.Handler is null ? Severity.Error : Severity.Warning;
        var trak = tree[track.TrakBoxIndex];

        void Missing(string box, BoxNode parent)
        {
            var cut = parent.IsCut ? ", which the end of the file cuts off" : "";
            sink.Report(MovieRules.MissingBox, EntityKey.Track(track.Ordinal),
                $"The {track.Name} has no {box} box inside its {parent.Type} box{cut}.",
                parent.Offset, severity: severity, evidence: [new("missing-box", box), new("parent-box", parent.Type)]);
        }

        if (tree.FindChild(track.TrakBoxIndex, "tkhd") < 0) Missing("tkhd", trak);
        if (track.MdiaBoxIndex < 0)
        {
            Missing("mdia", trak);
            return;
        }
        var mdia = tree[track.MdiaBoxIndex];
        if (tree.FindChild(mdia.Index, "mdhd") < 0) Missing("mdhd", mdia);
        if (tree.FindChild(mdia.Index, "hdlr") < 0) Missing("hdlr", mdia);
        if (track.MinfBoxIndex < 0)
        {
            Missing("minf", mdia);
            return;
        }
        var minf = tree[track.MinfBoxIndex];
        if (track.StblBoxIndex < 0)
        {
            Missing("stbl", minf);
            return;
        }
        if (track.StsdBoxIndex < 0) Missing("stsd", tree[track.StblBoxIndex]);
    }

    private static void ReportSampleDescriptions(BoxTree tree, TrackModel track, FindingSink sink)
    {
        if (track.StsdBoxIndex < 0) return;
        var stsd = tree[track.StsdBoxIndex];
        if (track.Entries.Count == 0)
        {
            // A cut box can end before the entry_count field, and a finding must not point past the end of the file.
            var cut = stsd.IsCut ? " (the box is cut short)" : "";
            sink.Report(MovieRules.StsdEmpty, stsd.Key,
                $"The sample description box (stsd) of {track.Name} holds no sample entry{cut}, so the codec of the track is unknown.",
                Math.Min(stsd.PayloadOffset + 4, stsd.End), fieldPath: "stsd.entry_count");
            return;
        }

        var handlerKind = SampleEntryKinds.OfHandler(track.Handler?.HandlerCode ?? 0);
        if (handlerKind is not (SampleEntryKind.Visual or SampleEntryKind.Audio)) return;
        foreach (var entry in track.Entries)
        {
            var kind = SampleEntryKinds.Of(Fcc.Of(entry.Type));
            if (kind is not (SampleEntryKind.Visual or SampleEntryKind.Audio) || kind == handlerKind) continue;
            sink.Report(MovieRules.HandlerEntryMismatch, EntityKey.Track(track.Ordinal),
                $"Sample entry {Fmt.Dec(entry.DescriptionIndex)} of {track.Name} is {entry.Type}, a {(kind == SampleEntryKind.Visual ? "video" : "audio")} codec, which does not fit the handler type {Fmt.FourCc(track.Handler!.HandlerCode)} of the track.",
                entry.Offset, evidence: [new("handler", track.HandlerType), new("entry", entry.Type)]);
            break;
        }
    }
}
