using System.Buffers.Binary;
using System.Diagnostics;
using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine;

public sealed class StructureInspector : IDisposable
{
    private static readonly HashSet<string> Containers =
        ["moov", "trak", "mdia", "minf", "stbl", "edts", "dinf", "mvex", "moof", "traf", "mfra"];
    private readonly FileStream source;
    private readonly string path;

    public StructureInspector(string path)
    {
        this.path = Path.GetFullPath(path);
        source = new FileStream(this.path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1, FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    public async Task<InspectionSnapshot> InspectAsync(ScanLimits limits, CancellationToken cancellationToken)
    {
        limits.Validate();
        var started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        var readToken = deadline.Token;
        var boxes = new List<BoxHeader>();
        var findings = new List<Finding>();
        var stack = new Stack<Region>();
        var length = source.Length;
        stack.Push(new Region(0, length, null, 0));
        long bytesRead = 0;
        var state = InspectionState.Completed;
        var stop = "supported-header-traversal-complete";
        var recognized = false;
        var buffer = new byte[32];

        void Issue(string code, long offset, string message)
        {
            if (findings.Count >= 999)
            {
                findings.Add(new Finding("finding-budget", "warning", offset,
                    "Finding limit reached; remaining regions were not inspected."));
                throw new FindingBudgetException();
            }
            findings.Add(new Finding(code, "warning", offset, message));
            state = InspectionState.Partial;
            stop = "structural-errors-or-skipped-regions";
        }

        async Task Read(long offset, int bufferOffset, int count)
        {
            if (bytesRead > limits.MaxHeaderBytes - count) throw new HeaderBudgetException();
            var read = 0;
            while (read < count)
            {
                var received = await RandomAccess.ReadAsync(source.SafeFileHandle,
                    buffer.AsMemory(bufferOffset + read, count - read), offset + read, readToken);
                if (received == 0) throw new EndOfStreamException("Source ended during a header read.");
                read += received;
                bytesRead += received;
            }
        }

        try
        {
            while (stack.TryPop(out var region))
            {
                var offset = region.Start;
                while (offset < region.End)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (clock.Elapsed.TotalSeconds >= limits.TimeoutSeconds)
                    {
                        state = InspectionState.Partial;
                        stop = "time-budget";
                        stack.Clear();
                        break;
                    }
                    if (boxes.Count >= limits.MaxBoxes)
                    {
                        state = InspectionState.Partial;
                        stop = "box-budget";
                        stack.Clear();
                        break;
                    }
                    if (region.End - offset < 8)
                    {
                        Issue("truncated-box-header", offset, "Fewer than eight bytes remain in this region.");
                        break;
                    }
                    await Read(offset, 0, 8);
                    var size32 = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                    var typeHex = Convert.ToHexString(buffer.AsSpan(4, 4));
                    var type = new string(buffer.AsSpan(4, 4).ToArray()
                        .Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray());
                    var headerSize = size32 == 1 ? 16 : 8;
                    if (type == "uuid") headerSize += 16;
                    ulong declared = size32;
                    if (region.End - offset < headerSize)
                    {
                        boxes.Add(new BoxHeader(boxes.Count, region.Parent, region.Depth, type, typeHex,
                            offset, declared, region.End - offset, headerSize,
                            Convert.ToHexString(buffer.AsSpan(0, 8)), size32 == 0, "truncated-header"));
                        Issue("truncated-extended-header", offset, "The declared extended/UUID header does not fit.");
                        break;
                    }
                    if (headerSize > 8) await Read(offset + 8, 8, headerSize - 8);
                    if (size32 == 1) declared = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(8, 8));
                    // A zero-size box extends to file EOF, not merely to its parent's end.
                    var effective = size32 == 0 ? (ulong)(length - offset) : declared;
                    var fits = effective >= (ulong)headerSize && effective <= (ulong)(region.End - offset);
                    var available = (long)Math.Min(effective, (ulong)(region.End - offset));
                    var index = boxes.Count;
                    boxes.Add(new BoxHeader(index, region.Parent, region.Depth, type, typeHex,
                        offset, declared, available, headerSize, Convert.ToHexString(buffer.AsSpan(0, headerSize)),
                        size32 == 0, fits ? (Containers.Contains(type) ? "container" : "opaque-payload") : "invalid-extent"));
                    if (!fits)
                    {
                        Issue("invalid-box-extent", offset, "Box size is smaller than its header or exceeds the enclosing region.");
                        break;
                    }
                    if (region.Parent is null && type is "ftyp" or "moov" or "moof") recognized = true;
                    var next = offset + (long)effective;
                    if (Containers.Contains(type) && next > offset + headerSize)
                    {
                        if (region.Depth >= limits.MaxDepth)
                            Issue("depth-budget", offset, "Container children were not inspected: depth limit reached.");
                        else
                        {
                            if (next < region.End) stack.Push(region with { Start = next });
                            stack.Push(new Region(offset + headerSize, next, index, region.Depth + 1));
                            break;
                        }
                    }
                    offset = next;
                }
            }
        }
        catch (HeaderBudgetException)
        {
            state = InspectionState.Partial;
            stop = "header-byte-budget";
        }
        catch (FindingBudgetException)
        {
            state = InspectionState.Partial;
            stop = "finding-budget";
        }
        catch (OperationCanceledException) when (readToken.IsCancellationRequested)
        {
            state = cancellationToken.IsCancellationRequested ? InspectionState.Cancelled : InspectionState.Partial;
            stop = cancellationToken.IsCancellationRequested ? "cancelled" : "time-budget";
        }
        if (!recognized)
        {
            if (findings.Count < 1_000)
                findings.Add(new Finding("format-unconfirmed", "warning", 0,
                    "No supported ISO BMFF identification/container header was observed; file extension is not evidence."));
            if (state == InspectionState.Completed) { state = InspectionState.Partial; stop = "format-unconfirmed"; }
        }
        return new InspectionSnapshot(new InspectionSummary(Guid.NewGuid().ToString("N"), path, length,
            state, stop, recognized ? "ISO BMFF-like structure; MP4 brands not validated" : "Unconfirmed format",
            boxes.Count, bytesRead, findings.Count, started, DateTimeOffset.UtcNow),
            boxes.AsReadOnly(), findings.AsReadOnly());
    }

    public void Dispose() => source.Dispose();

    private sealed record Region(long Start, long End, int? Parent, int Depth);
    private sealed class HeaderBudgetException : Exception;
    private sealed class FindingBudgetException : Exception;
}
