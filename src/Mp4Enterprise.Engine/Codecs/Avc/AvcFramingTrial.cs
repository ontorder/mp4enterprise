using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>How the NAL length size of a sample entry is known. There is no default size: a state without a size means the samples are not parsed.</summary>
internal enum AvcFramingKind : byte
{
    /// <summary>The file does not declare a size and the scan reached no sample of the entry, so no trial ran.</summary>
    NotReached = 0,
    /// <summary>The file does not declare a size and the analysis budget stopped the trial before it had a result.</summary>
    Untried,
    /// <summary>The avcC record of the entry declares the size.</summary>
    Declared,
    /// <summary>The file does not declare a size; the trial found exactly one that frames every sample it tried. A guess of this tool, never a fact of the file.</summary>
    Hypothesised,
    /// <summary>The file does not declare a size and the trial found none, or more than one.</summary>
    Unknown
}

/// <summary>The framing state of one sample entry: the only place a NAL length size can be obtained from.</summary>
/// <param name="LengthSize">Bytes of the length prefix; 0 unless the state is Declared or Hypothesised.</param>
/// <param name="Tried">Samples the trial used (Hypothesised and Unknown).</param>
/// <param name="Why">Why the trial gave no single size (Unknown): one of the texts of <see cref="AvcFramingTrial"/>.</param>
internal readonly record struct AvcFraming(AvcFramingKind Kind, int LengthSize = 0, int Tried = 0, string? Why = null)
{
    public bool IsDeclared => Kind == AvcFramingKind.Declared;
    public bool IsHypothesised => Kind == AvcFramingKind.Hypothesised;
    public bool IsUnknown => Kind == AvcFramingKind.Unknown;
    /// <summary>The samples of the entry can be walked: a size is declared or hypothesised.</summary>
    public bool HasSize => Kind is AvcFramingKind.Declared or AvcFramingKind.Hypothesised;

    public static AvcFraming Declared(int lengthSize) => new(AvcFramingKind.Declared, lengthSize);
    public static AvcFraming Hypothesised(int lengthSize, int tried) => new(AvcFramingKind.Hypothesised, lengthSize, tried);
    public static AvcFraming Unknown(int tried, string why) => new(AvcFramingKind.Unknown, 0, tried, why);
    public static AvcFraming Untried => new(AvcFramingKind.Untried);
}

/// <summary>
/// Finds the NAL length size of a sample entry that does not declare one, by trying 4, 2 and 1 bytes on its first samples.
/// A size is accepted only when it is the single candidate that frames every trial sample without leftover bytes; there is no majority vote.
/// The trial reads only the length prefixes and the NAL header bytes, through the reader of the scan, so its reads are charged to the read budget.
/// </summary>
internal static class AvcFramingTrial
{
    public const int MaxSamples = 32;
    public const string NoSize = "no size";
    public const string MoreThanOneSize = "more than one size";
    public const string NoSample = "no sample to try";

    /// <summary>The sizes tried, in this order. Three bytes is never tried.</summary>
    private static readonly int[] Candidates = [4, 2, 1];

    /// <summary>
    /// Runs the trial on the samples <paramref name="first"/> (inclusive) to <paramref name="end"/> (exclusive): the first of them, at most
    /// <see cref="MaxSamples"/>, that have a size above 0 and lie wholly inside the source.
    /// </summary>
    /// <returns>Hypothesised or Unknown; null when the budget ran out before the trial could accept a result, also when its own last read did it.</returns>
    public static AvcFraming? Run(ITrackIndex index, int first, int end, PageReader pages, AnalysisBudget budget)
    {
        Span<int> chosen = stackalloc int[MaxSamples];
        var tried = 0;
        var polls = 0;
        for (var sample = first; sample < end && tried < MaxSamples; sample++)
        {
            if ((++polls & 4095) == 0 && budget.ShouldStop()) return null;
            var offset = index.Offset(sample);
            var size = (long)index.Size(sample);
            if (size <= 0 || offset < 0 || offset > pages.Length - size) continue;
            chosen[tried++] = sample;
        }
        if (tried == 0) return AvcFraming.Unknown(0, NoSample);

        var alive = (1 << Candidates.Length) - 1;
        for (var i = 0; i < tried && alive != 0; i++)
        {
            if (budget.ShouldStop()) return null;
            var sample = chosen[i];
            for (var c = 0; c < Candidates.Length; c++)
            {
                if ((alive & (1 << c)) == 0) continue;
                var frames = Frames(pages, index.Offset(sample), index.Size(sample), Candidates[c], budget);
                if (frames is null) return null;
                if (frames == false) alive &= ~(1 << c);
            }
        }

        // The reads of the last sample can be the ones that exhaust the budget, and no later poll of the loop would notice. A result
        // reached on an exhausted budget is no result: the scan stops, and the entry must not be left with a hypothesis or an "unknown".
        if (budget.ShouldStop()) return null;

        var found = 0;
        var count = 0;
        for (var c = 0; c < Candidates.Length; c++)
        {
            if ((alive & (1 << c)) == 0) continue;
            count++;
            if (found == 0) found = Candidates[c];
        }
        return count == 1 ? AvcFraming.Hypothesised(found, tried) : AvcFraming.Unknown(tried, count == 0 ? NoSize : MoreThanOneSize);
    }

    /// <summary>True when length prefixes of <paramref name="lengthSize"/> bytes frame the sample cleanly (see <see cref="Frames"/>).</summary>
    public static bool FramesCleanly(PageReader pages, long offset, long size, int lengthSize) => Frames(pages, offset, size, lengthSize, null) == true;

    /// <summary>
    /// Walks the sample with length prefixes of the given size. It is framed cleanly when every length is at least 1, prefixes and lengths add up
    /// to exactly the sample size, every NAL header has forbidden_zero_bit 0 and nal_unit_type 1 to 23, at least one NAL unit is a slice
    /// (type 1 or 5) and there are no more NAL units than the walker accepts in one sample.
    /// </summary>
    /// <returns>Null when the budget stopped the walk.</returns>
    private static bool? Frames(PageReader pages, long offset, long size, int lengthSize, AnalysisBudget? budget)
    {
        Span<byte> head = stackalloc byte[5];
        var wanted = head[..(lengthSize + 1)];
        long position = 0;
        var nals = 0;
        var picture = false;
        while (position < size)
        {
            if ((nals & 1023) == 1023 && budget is not null && budget.ShouldStop()) return null;
            var remaining = size - position;
            if (remaining <= lengthSize) return false;
            pages.ReadExact(offset + position, wanted);
            long declared = AvcNal.ReadLength(wanted, lengthSize);
            if (declared < 1 || declared > remaining - lengthSize) return false;
            var header = wanted[lengthSize];
            if (AvcNal.ForbiddenBit(header)) return false;
            var type = AvcNal.TypeOf(header);
            if (type is < 1 or > 23) return false;
            if (type is AvcNal.Slice or AvcNal.IdrSlice) picture = true;
            if (++nals > AvcAccessUnitWalker.MaxNalsPerSample) return false;
            position += lengthSize + declared;
        }
        return picture;
    }
}
