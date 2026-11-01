using Microsoft.Win32.SafeHandles;
using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.IO;

/// <summary>
/// Read-only random-access lease over the media under analysis. One lease is opened per job and shared by
/// every stage so the file is opened once, never written, and cannot change under the analysis.
/// A read returns fewer bytes than requested only at end of file: a short read is evidence of truncation,
/// never an exception.
/// </summary>
internal interface IMediaSource : IDisposable
{
    string Path { get; }
    long Length { get; }
    int Read(long offset, Span<byte> destination);
}

internal sealed class FileMediaSource : IMediaSource
{
    private readonly SafeFileHandle handle;

    public FileMediaSource(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(handle);
    }

    public string Path { get; }
    public long Length { get; }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0) return 0;
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[total..], offset + total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    public void Dispose() => handle.Dispose();
}

/// <summary>
/// Thrown when the source returns fewer bytes than its own reported length promises: the file changed or the
/// storage misbehaved while it was being analysed. A stage that sees this must end as failed, never as complete.
/// </summary>
internal sealed class SourceChangedException(string message) : IOException(message);

/// <summary>In-memory source for tests and for re-parsing already-loaded bytes.</summary>
internal sealed class MemoryMediaSource(byte[] data, string path = "memory") : IMediaSource
{
    public string Path { get; } = path;
    public long Length => data.Length;

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= data.Length) return 0;
        var count = (int)Math.Min(destination.Length, data.Length - offset);
        data.AsSpan((int)offset, count).CopyTo(destination);
        return count;
    }

    public void Dispose() { }
}

/// <summary>
/// Single-page read cache for hop-style scanners that issue many tiny reads. Reads that are at least one page
/// long bypass the cache. Every byte actually fetched from the source is counted and charged to the budget,
/// so a scan that "reads only headers" still reports its true I/O cost.
/// </summary>
internal sealed class PageReader(IMediaSource source, int pageSize = 4096, AnalysisBudget? budget = null)
{
    private readonly byte[] page = new byte[pageSize];
    private long pageStart = -1;
    private int pageLength;

    public long Length => source.Length;
    public long FetchedBytes { get; private set; }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0) return 0;
        var total = 0;
        while (total < destination.Length)
        {
            var position = offset + total;
            if (position >= source.Length) break;
            var remaining = destination.Length - total;
            if (remaining >= pageSize)
            {
                var direct = source.Read(position, destination[total..]);
                Account(direct);
                total += direct;
                break;
            }
            var start = position - position % pageSize;
            if (start != pageStart)
            {
                pageLength = source.Read(start, page);
                pageStart = start;
                Account(pageLength);
            }
            var inPage = (int)(position - pageStart);
            if (inPage >= pageLength) break;
            var count = Math.Min(remaining, pageLength - inPage);
            page.AsSpan(inPage, count).CopyTo(destination[total..]);
            total += count;
            if (pageLength < pageSize && inPage + count >= pageLength) break;
        }
        return total;
    }

    /// <summary>Reads exactly the requested bytes. A short read inside the length the source reported means the file changed under the analysis.</summary>
    public void ReadExact(long offset, Span<byte> destination)
    {
        if (Read(offset, destination) != destination.Length)
            throw new SourceChangedException($"The source returned fewer bytes than expected at offset {offset:N0}.");
    }

    private void Account(int bytes)
    {
        FetchedBytes += bytes;
        budget?.AddRead(bytes);
    }
}
