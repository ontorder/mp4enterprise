using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>Whether a clue is text the file carries (<see cref="Stated"/>) or a pattern the tool observed in the structure (<see cref="Observed"/>). Neither proves who wrote the file.</summary>
internal enum ClueBasis : byte { Stated, Observed }

/// <summary>One thing the file says or shows about how it was produced. <see cref="Meaning"/> explains what writers it is typical of, worded as a hint.</summary>
internal sealed record ProducerClue(string Group, string Name, string Value, ClueBasis Basis, string? Meaning = null);

/// <summary>
/// Collects everything in the container that hints at the producing software or device: declared brands, encoder and
/// handler names, and the layout habits that differ between muxers (where the movie box sits, how samples are chunked,
/// how edit lists are used). The clues are the raw material for source identification, they are not a verdict.
/// </summary>
internal static class ProducerClues
{
    public static IReadOnlyList<ProducerClue> Collect(MovieModel movie, BoxTree tree, IndexResult index, IReadOnlyList<TrackBitstream> bitstreams)
    {
        var clues = new List<ProducerClue>();
        AddBrands(movie, clues);
        AddLayout(movie, tree, clues);
        foreach (var track in movie.Tracks) AddTrack(track, index.ForTrack(track.Ordinal), clues);
        foreach (var bitstream in bitstreams)
        {
            if (bitstream.Analysis is not { } analysis) continue;
            var track = movie.Tracks[bitstream.Track - 1];
            foreach (var fact in analysis.Facts)
            {
                if (fact.Group == "producer")
                    clues.Add(new ProducerClue("Encoder", $"{Fmt.Dec(track.Ordinal)}: {fact.Name}", fact.Value, ClueBasis.Stated, fact.Meaning));
                else if (fact.Group == "fingerprint")
                    clues.Add(new ProducerClue("Fingerprint", $"{Fmt.Dec(track.Ordinal)}: {fact.Name}", fact.Value, ClueBasis.Observed, fact.Meaning));
            }
        }
        return clues;
    }

    private static void AddBrands(MovieModel movie, List<ProducerClue> clues)
    {
        if (movie.Ftyp is not { } ftyp)
        {
            clues.Add(new ProducerClue("Brand", "ftyp", "absent", ClueBasis.Observed,
                "ISO files must start with a file type box; QuickTime movie files may leave it out."));
            return;
        }
        clues.Add(new ProducerClue("Brand", "major brand", ftyp.MajorBrand.Trim(), ClueBasis.Stated, BrandMeaning(ftyp.MajorBrand)));
        clues.Add(new ProducerClue("Brand", "minor version", Fmt.Dec(ftyp.MinorVersion), ClueBasis.Stated,
            "Free-form number whose meaning belongs to the major brand; some writers put a date or a version here."));
        if (ftyp.CompatibleBrands.Count > 0)
            clues.Add(new ProducerClue("Brand", "compatible brands", string.Join(", ", ftyp.CompatibleBrands.Select(b => b.Trim())), ClueBasis.Stated,
                "Specifications the file claims to follow, most specific first by convention."));
    }

    private static void AddLayout(MovieModel movie, BoxTree tree, List<ProducerClue> clues)
    {
        var moov = movie.MoovBoxIndex >= 0 ? tree[movie.MoovBoxIndex] : null;
        var mdat = tree.FindChild(-1, "mdat");
        if (moov is not null && mdat >= 0)
        {
            var before = moov.Offset < tree[mdat].Offset;
            clues.Add(new ProducerClue("Layout", "movie box position", before ? "before the media data" : "after the media data", ClueBasis.Observed,
                before ? "Fast-start layout: playback can begin as soon as the first bytes arrive. Written directly by some muxers, or by a later optimisation pass."
                       : "The tables are at the end of the file, which is how most muxers write a file they cannot rewind. Players must fetch the end first (or the whole file)."));
        }
        if (movie.MdatCount > 1)
            clues.Add(new ProducerClue("Layout", "media data boxes", Fmt.Dec(movie.MdatCount), ClueBasis.Observed,
                "More than one mdat is legal. Some muxers close one per segment or per recording session; recovery tools must handle all of them."));
        if (movie.IsFragmented)
            clues.Add(new ProducerClue("Layout", "fragmented", $"{Fmt.Dec(movie.MoofCount)} movie fragment(s)", ClueBasis.Observed,
                "Samples are stored in moof/mdat pairs, as written by live or segmenting muxers (DASH, HLS fMP4, CMAF, crash-safe recorders)."));
        if (movie.Header is { } header)
            clues.Add(new ProducerClue("Layout", "movie timescale", Fmt.Dec(header.TimeScale), ClueBasis.Observed,
                "Ticks per second of the movie clock. Writers have habits here (1000, 600, 90000 are common), which helps tell them apart."));
    }

    private static void AddTrack(TrackModel track, TrackIndexResult? result, List<ProducerClue> clues)
    {
        var name = $"{Fmt.Dec(track.Ordinal)} ({track.Label})";
        if (track.Handler is { Name.Length: > 0 } handler)
        {
            var meaning = HandlerMeaning(handler.Name);
            clues.Add(new ProducerClue("Encoder", $"{name}: handler name", handler.Name, ClueBasis.Stated, meaning));
        }
        if (track.Entries.Count > 0 && track.Entries[0].CompressorName is { Length: > 0 } compressor)
            clues.Add(new ProducerClue("Encoder", $"{name}: compressor name", compressor, ClueBasis.Stated,
                "A free text field of the video sample entry. Some encoders and muxers write their own name here; most leave it empty."));
        if (track.Media is { } media)
            clues.Add(new ProducerClue("Layout", $"{name}: media timescale", Fmt.Dec(media.TimeScale), ClueBasis.Observed, null));
        if (track.Edits is { Entries.Count: > 0 } edits)
            clues.Add(new ProducerClue("Layout", $"{name}: edit list", DescribeEdits(edits), ClueBasis.Observed,
                "An empty first edit delays the start; a first edit that starts inside the media trims it (encoder delay, audio priming)."));
        if (result is { Index.Count: > 0 } && ChunkSummary(result.Index) is { } chunks)
            clues.Add(new ProducerClue("Layout", $"{name}: chunking", chunks, ClueBasis.Observed,
                "How the writer interleaves samples of different tracks in the file."));
    }

    private static string DescribeEdits(EditList edits)
    {
        var first = edits.Entries[0];
        var kind = first.IsEmpty ? "starts with an empty edit" : first.MediaTime == 0 ? "plays from the start" : $"starts at media time {Fmt.Dec(first.MediaTime)}";
        return $"{Fmt.Dec(edits.Entries.Count)} edit(s), {kind}";
    }

    private static string? ChunkSummary(ITrackIndex index)
    {
        var chunks = index.ChunkCount;
        if (chunks == 0) return null;
        var counts = new Dictionary<int, int>();
        int min = int.MaxValue, max = 0;
        var distinctOverflow = false;
        for (var i = 0; i < chunks; i++)
        {
            var samples = index.Chunk(i).SampleCount;
            min = Math.Min(min, samples);
            max = Math.Max(max, samples);
            if (distinctOverflow) continue;
            counts.TryGetValue(samples, out var seen);
            if (seen == 0 && counts.Count >= 32) distinctOverflow = true;
            else counts[samples] = seen + 1;
        }
        var typical = counts.Count == 0 ? max : counts.MaxBy(pair => (pair.Value, -pair.Key)).Key;
        var text = min == max ? $"{Fmt.Dec(chunks)} chunk(s) of {Fmt.Dec(min)} sample(s)"
            : $"{Fmt.Dec(chunks)} chunk(s) of {Fmt.Dec(min)} to {Fmt.Dec(max)} sample(s), usually {Fmt.Dec(typical)}";
        if (index.TimeScale != 0 && index.Count > 0)
        {
            var seconds = (double)(index.Dts(index.Count - 1) - index.Dts(0)) / index.TimeScale / chunks;
            text += $", about {Fmt.Num(seconds, "0.###")} s each";
        }
        return text;
    }

    private static string? BrandMeaning(string brand) => brand switch
    {
        "qt  " => "QuickTime movie file. Written by Apple software and by muxers that follow QuickTime conventions.",
        "isom" => "Generic ISO base media file, version 1. Names no product.",
        "iso2" or "iso4" or "iso5" or "iso6" => "Generic ISO base media file of a later edition of ISO/IEC 14496-12. Names no product.",
        "mp41" or "mp42" => "MP4 file format, version 1 or 2 (ISO/IEC 14496-14). Common for general purpose muxers.",
        "M4V " or "M4A " or "M4B " or "M4P " => "Apple-style MP4 variants (video, audio, audiobook, protected). Typical of iTunes-era tools and of encoders that copy the convention.",
        "3gp4" or "3gp5" or "3gp6" or "3g2a" => "3GPP or 3GPP2 mobile file. Older phones and encoders that target 3G devices.",
        "f4v " or "F4V " => "Adobe Flash MP4 video.",
        "dash" or "msdh" or "msix" => "MPEG-DASH segment.",
        "cmfc" or "cmf2" => "CMAF fragmented media.",
        "avc1" => "AVC file format brand (ISO/IEC 14496-15) used by some muxers to say the file carries H.264.",
        _ => null
    };

    private static string? HandlerMeaning(string handler)
    {
        if (handler is "VideoHandler" or "SoundHandler" or "SubtitleHandler") return "The default name written by FFmpeg's MP4 and MOV muxer; other writers copy it.";
        if (handler.StartsWith("Core Media", StringComparison.Ordinal)) return "Written by Apple's Core Media framework: iPhone, iPad and macOS recordings and exports.";
        if (handler.StartsWith("Apple ", StringComparison.Ordinal)) return "Written by classic QuickTime and older Apple software.";
        if (handler.Contains("GPAC", StringComparison.Ordinal)) return "Written by GPAC (MP4Box).";
        if (handler.StartsWith("L-SMASH", StringComparison.Ordinal)) return "Written by L-SMASH based muxers.";
        if (handler.StartsWith("Bento4", StringComparison.Ordinal)) return "Written by Bento4.";
        if (handler.StartsWith("Mainconcept", StringComparison.Ordinal)) return "Written by MainConcept encoders and SDKs (Adobe Media Encoder, Premiere exports and others).";
        if (handler.StartsWith("ISO Media file produced by Google", StringComparison.Ordinal)) return "Written by Google (YouTube downloads and Chrome based recorders).";
        return null;
    }
}
