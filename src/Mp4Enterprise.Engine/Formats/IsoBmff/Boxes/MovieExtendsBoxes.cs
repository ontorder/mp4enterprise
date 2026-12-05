using System.Text;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Plain-language reading of the 32-bit sample flags used by trex, tfhd and trun (ISO/IEC 14496-12, sample_flags).</summary>
internal static class SampleFlagsText
{
    public const uint NonSync = 0x00010000;
    public const uint DependsMask = 0x03000000;
    public const uint DependsNo = 0x02000000;
    public const uint DependsYes = 0x01000000;
    public const uint IsDependedOnMask = 0x00C00000;
    public const uint HasRedundancyMask = 0x00300000;
    public const uint PaddingMask = 0x000E0000;
    public const uint IsLeadingMask = 0x0C000000;

    public static string Describe(uint flags)
    {
        var text = new StringBuilder(96);
        void Add(string part)
        {
            if (text.Length > 0) text.Append(", ");
            text.Append(part);
        }

        Add((flags & NonSync) != 0 ? "non-sync sample" : "sync sample");
        switch (flags & DependsMask)
        {
            case DependsYes: Add("depends on other samples"); break;
            case DependsNo: Add("depends on no other sample"); break;
            case DependsMask: Add("depends-on value 3 (reserved)"); break;
        }
        switch ((flags & IsDependedOnMask) >> 22)
        {
            case 1: Add("other samples may depend on it"); break;
            case 2: Add("no other sample depends on it (disposable)"); break;
            case 3: Add("is-depended-on value 3 (reserved)"); break;
        }
        switch ((flags & IsLeadingMask) >> 26)
        {
            case 1: Add("leading sample, not decodable alone"); break;
            case 2: Add("not a leading sample"); break;
            case 3: Add("leading sample, decodable"); break;
        }
        switch ((flags & HasRedundancyMask) >> 20)
        {
            case 1: Add("redundant coding"); break;
            case 2: Add("no redundant coding"); break;
            case 3: Add("redundancy value 3 (reserved)"); break;
        }
        var padding = (flags & PaddingMask) >> 17;
        if (padding != 0) Add("padding " + padding);
        var priority = flags & 0xFFFF;
        if (priority != 0) Add("degradation priority " + priority);
        if ((flags & 0xF0000000) != 0) Add("reserved bits set");
        return text.ToString();
    }
}

/// <summary>Movie extends header: the total duration of a fragmented movie, when the writer knew it.</summary>
internal sealed record MehdInfo(byte Version, ulong FragmentDuration);

/// <summary>Parser for <c>mehd</c> (full box; version 0 = 32-bit, version 1 = 64-bit duration in movie timescale units).</summary>
internal static class MehdBox
{
    public static MehdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, uint movieTimeScale = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("mehd", "Movie extends header");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "mehd", payload.Length, 1, out var version, out _))
        {
            r.Leave();
            return null;
        }
        var meaning = movieTimeScale == 0 ? null : "in movie time units";
        var duration = version == 1 ? r.U64("fragment_duration", "Fragment duration", meaning) : r.U32("fragment_duration", "Fragment duration", meaning);
        if (r.Recording && !r.Failed && movieTimeScale != 0)
            r.Recorder!.Field("duration", "Duration", Fmt.Duration(duration, movieTimeScale), null, -1, 0);
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "mehd", payload.Length, version == 1 ? 12 : 8);
            return null;
        }
        return new MehdInfo(version, duration);
    }
}

/// <summary>Defaults a fragmented movie uses for the samples of one track.</summary>
internal sealed record TrexInfo(uint TrackId, uint DefaultSampleDescriptionIndex, uint DefaultSampleDuration, uint DefaultSampleSize, uint DefaultSampleFlags);

/// <summary>Parser for <c>trex</c> (track extends; full box, version 0, five 32-bit fields).</summary>
internal static class TrexBox
{
    public const int Size = 24;

    public static TrexInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("trex", "Track extends");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "trex", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var trackId = r.U32("track_ID", "Track id");
        var index = r.U32("default_sample_description_index", "Default sample description");
        var duration = r.U32("default_sample_duration", "Default sample duration", r.Recording ? "in the track's time units; 0 = not set" : null);
        var size = r.U32("default_sample_size", "Default sample size", r.Recording ? "bytes; 0 = not set" : null);
        var flags = BoxParse.U32Hex(ref r, "default_sample_flags", "Default sample flags", static v => SampleFlagsText.Describe(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "trex", payload.Length, Size);
            return null;
        }
        return new TrexInfo(trackId, index, duration, size, flags);
    }
}

/// <summary>Cross-checks between <c>mvex</c> and the movie's tracks.</summary>
internal static class MvexBox
{
    /// <summary>
    /// Reports <c>movie.trex-missing</c> once, against the subject of <paramref name="ctx"/>, when some track of a fragmented movie
    /// has no <c>trex</c> box. Returns how many tracks are missing one.
    /// </summary>
    public static int CheckTrexCoverage(IEnumerable<uint> trackIds, IReadOnlyCollection<uint> trexTrackIds, in BoxContext ctx)
    {
        var missing = 0;
        var names = new StringBuilder();
        foreach (var id in trackIds)
        {
            if (trexTrackIds.Contains(id)) continue;
            if (missing < 8)
            {
                if (names.Length > 0) names.Append(", ");
                names.Append(id);
            }
            missing++;
        }
        if (missing > 0 && ctx.Findings is not null)
            BoxParse.Report(ctx, BoxDescriberRules.TrexMissing,
                $"The movie has an mvex box but no trex box for track id {names}{(missing > 8 ? $" and {missing - 8} more" : "")}; players such as FFmpeg skip the fragments of those tracks",
                ctx.PayloadOffset);
        return missing;
    }
}
