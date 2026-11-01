using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>
/// Forward cursors over the entries of the sample tables. Each one streams its table from the file through a small
/// buffer, so a table of millions of entries is never held in memory, and each stops quietly where the bytes end:
/// <see cref="TableRef.AvailableCount"/> already limits every cursor to what the box really holds.
/// </summary>
internal static class TableStreams
{
    private const int MaxBuffer = 64 * 1024;

    public static SequentialReader Open(IMediaSource source, TableRef table, long entryBytes, AnalysisBudget budget) =>
        new(source, table.EntriesOffset, table.EntriesOffset + entryBytes, budget, (int)Math.Min(entryBytes, MaxBuffer));
}

/// <summary>(count, value) pairs: stts (sample_delta) and ctts (sample_offset).</summary>
internal sealed class PairCursor
{
    private readonly SequentialReader reader;
    private long left;

    public PairCursor(IMediaSource source, TableRef table, AnalysisBudget budget)
    {
        left = table.AvailableCount;
        reader = TableStreams.Open(source, table, left * 8, budget);
    }

    public bool TryNext(out uint count, out uint value)
    {
        count = value = 0;
        if (left <= 0) return false;
        if (!reader.TryReadU32(out count) || !reader.TryReadU32(out value))
        {
            left = 0;
            return false;
        }
        left--;
        return true;
    }
}

internal readonly record struct StscEntry(uint FirstChunk, uint SamplesPerChunk, uint DescriptionIndex);

/// <summary>stsc entries: first_chunk, samples_per_chunk, sample_description_index.</summary>
internal sealed class StscCursor
{
    private readonly SequentialReader reader;
    private long left;

    public StscCursor(IMediaSource source, TableRef table, AnalysisBudget budget)
    {
        left = table.AvailableCount;
        reader = TableStreams.Open(source, table, left * 12, budget);
    }

    public bool TryNext(out StscEntry entry)
    {
        entry = default;
        if (left <= 0) return false;
        if (!reader.TryReadU32(out var first) || !reader.TryReadU32(out var perChunk) || !reader.TryReadU32(out var description))
        {
            left = 0;
            return false;
        }
        left--;
        entry = new StscEntry(first, perChunk, description);
        return true;
    }
}

/// <summary>Chunk offsets from stco (32-bit) or co64 (64-bit).</summary>
internal sealed class OffsetCursor
{
    private readonly SequentialReader reader;
    private readonly bool wide;
    private long left;

    public OffsetCursor(IMediaSource source, TableRef table, AnalysisBudget budget)
    {
        wide = table.Type == Fcc.Co64;
        left = table.AvailableCount;
        reader = TableStreams.Open(source, table, left * (wide ? 8 : 4), budget);
    }

    public long Remaining => left;

    public bool TryNext(out ulong offset)
    {
        offset = 0;
        if (left <= 0) return false;
        bool ok;
        if (wide) ok = reader.TryReadU64(out offset);
        else
        {
            ok = reader.TryReadU32(out var narrow);
            offset = narrow;
        }
        if (!ok)
        {
            left = 0;
            return false;
        }
        left--;
        return true;
    }
}

/// <summary>Sample sizes from stsz (constant or one u32 each) or stz2 (4, 8 or 16 bits each; 4-bit values are packed two to a byte, high nibble first).</summary>
internal sealed class SizeCursor
{
    private readonly SequentialReader? reader;
    private readonly uint constant;
    private readonly int bits;
    private long left;
    private int lowNibble = -1;

    public SizeCursor(IMediaSource source, TableRef table, AnalysisBudget budget)
    {
        left = table.AvailableCount;
        if (table.Type == Fcc.Stsz)
        {
            if (table.Aux != 0)
            {
                constant = table.Aux;
                bits = 0;
            }
            else
            {
                bits = 32;
                reader = TableStreams.Open(source, table, left * 4, budget);
            }
        }
        else
        {
            bits = (int)table.Aux;
            var bytes = bits == 4 ? (left + 1) / 2 : left * (bits / 8);
            reader = TableStreams.Open(source, table, bytes, budget);
        }
    }

    public long Remaining => left;

    public bool TryNext(out uint size)
    {
        size = 0;
        if (left <= 0) return false;
        switch (bits)
        {
            case 0:
                size = constant;
                break;
            case 4:
                if (lowNibble >= 0)
                {
                    size = (uint)lowNibble;
                    lowNibble = -1;
                    break;
                }
                if (!reader!.TryReadU8(out var packed)) return Exhausted();
                size = (uint)(packed >> 4);
                lowNibble = packed & 0xF;
                break;
            case 8:
                if (!reader!.TryReadU8(out var small)) return Exhausted();
                size = small;
                break;
            case 16:
                if (!reader!.TryReadU16(out var medium)) return Exhausted();
                size = medium;
                break;
            default:
                if (!reader!.TryReadU32(out size)) return Exhausted();
                break;
        }
        left--;
        return true;
    }

    private bool Exhausted()
    {
        left = 0;
        return false;
    }
}
