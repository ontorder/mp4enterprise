using System.Buffers.Binary;
using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.IO;

/// <summary>
/// Forward-only buffered reader over one byte range of the media. Table streams (stts, stsz, stco...) are read
/// through it so that a multi-megabyte table costs one 64 KiB buffer instead of being loaded, and every byte
/// fetched is charged to the analysis budget. The range is clipped to the source length; running out of range
/// returns false and never throws. A short read from the source inside its declared length means the file changed
/// under the analysis and throws <see cref="SourceChangedException"/>.
/// </summary>
internal sealed class SequentialReader
{
    private readonly IMediaSource source;
    private readonly AnalysisBudget? budget;
    private readonly byte[] buffer;
    private readonly long end;
    private long nextFetch;
    private int bufferStart;
    private int bufferEnd;

    public SequentialReader(IMediaSource source, long start, long end, AnalysisBudget? budget = null, int bufferSize = 64 * 1024)
    {
        this.source = source;
        this.budget = budget;
        this.end = Math.Min(Math.Max(end, start), source.Length);
        nextFetch = Math.Min(Math.Max(start, 0), this.end);
        buffer = new byte[Math.Clamp(bufferSize, 16, 1 << 20)];
    }

    /// <summary>Absolute file offset of the next byte that will be read.</summary>
    public long Position => nextFetch - (bufferEnd - bufferStart);

    /// <summary>Bytes left in the range.</summary>
    public long Remaining => end - Position;

    public bool TryReadU8(out byte value)
    {
        if (!Ensure(1)) { value = 0; return false; }
        value = buffer[bufferStart++];
        return true;
    }

    public bool TryReadU16(out ushort value)
    {
        if (!Ensure(2)) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(bufferStart));
        bufferStart += 2;
        return true;
    }

    public bool TryReadU32(out uint value)
    {
        if (!Ensure(4)) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(bufferStart));
        bufferStart += 4;
        return true;
    }

    public bool TryReadU64(out ulong value)
    {
        if (!Ensure(8)) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(bufferStart));
        bufferStart += 8;
        return true;
    }

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes or none.</summary>
    public bool TryRead(Span<byte> destination)
    {
        if (Remaining < destination.Length) return false;
        var done = 0;
        while (done < destination.Length)
        {
            if (!Ensure(1)) return false;
            var take = Math.Min(destination.Length - done, bufferEnd - bufferStart);
            buffer.AsSpan(bufferStart, take).CopyTo(destination[done..]);
            bufferStart += take;
            done += take;
        }
        return true;
    }

    public bool TrySkip(long count)
    {
        if (count < 0 || Remaining < count) return false;
        var inBuffer = bufferEnd - bufferStart;
        if (count <= inBuffer)
        {
            bufferStart += (int)count;
            return true;
        }
        count -= inBuffer;
        bufferStart = bufferEnd = 0;
        nextFetch += count;
        return true;
    }

    private bool Ensure(int count)
    {
        if (bufferEnd - bufferStart >= count) return true;
        if (nextFetch >= end && bufferEnd - bufferStart < count) return false;
        var kept = bufferEnd - bufferStart;
        if (kept > 0) Buffer.BlockCopy(buffer, bufferStart, buffer, 0, kept);
        bufferStart = 0;
        bufferEnd = kept;
        var want = (int)Math.Min(buffer.Length - kept, end - nextFetch);
        if (want > 0)
        {
            var read = source.Read(nextFetch, buffer.AsSpan(kept, want));
            if (read < want)
                throw new SourceChangedException($"The source returned fewer bytes than expected at offset {nextFetch + read}.");
            budget?.AddRead(read);
            nextFetch += read;
            bufferEnd += read;
        }
        return bufferEnd - bufferStart >= count;
    }
}
