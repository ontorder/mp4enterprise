using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

internal sealed record BoxScanOptions(int MaxBoxes = 250_000, int MaxDepth = 32, long MaxHeaderBytes = 1L << 30);

/// <param name="Tree">Every box found, in pre-order.</param>
/// <param name="Recognized">A top-level ftyp, styp, moov or moof was seen, so the file looks like ISO base media.</param>
/// <param name="HeaderBytesRead">Bytes actually fetched from the source (page granularity), the true cost of the scan.</param>
/// <param name="Coverage">What the scan could not walk; a single Complete entry when it walked everything.</param>
internal sealed record BoxScanResult(BoxTree Tree, bool Recognized, long HeaderBytesRead, IReadOnlyList<CoverageEntry> Coverage);

/// <summary>
/// Builds the box skeleton by hopping from header to header, never reading payloads, so the cost is proportional
/// to the number of boxes and not to the size of the file. It descends into containers and into the box-shaped parts
/// of sample entries, and it salvages damage instead of stopping: a container cut off by the end of the file is still
/// walked as far as the bytes go (a truncated moov usually still holds usable tracks).
/// </summary>
internal static class BoxScanner
{
    public const string Stage = "structure";

    public static BoxScanResult Scan(IMediaSource source, AnalysisBudget budget, FindingSink findings, BoxScanOptions? options = null) =>
        new Walker(source, budget, findings, options ?? new BoxScanOptions()).Run();

    private enum Mode : byte { Normal, Udta, IlstItems, Entries }

    private enum EntryKind : byte { Unknown, Visual, Audio, Other }

    private readonly record struct Region(long Start, long End, int Parent, int Depth, Mode Mode, EntryKind Hint, bool Clipped);

    private readonly record struct Descent(bool Container, int Prefix, Mode Mode = Mode.Normal, EntryKind Hint = EntryKind.Unknown);

    private static readonly HashSet<uint> PlainContainers =
    [
        Fcc.Moov, Fcc.Trak, Fcc.Mdia, Fcc.Minf, Fcc.Stbl, Fcc.Edts, Fcc.Dinf, Fcc.Mvex, Fcc.Moof, Fcc.Traf, Fcc.Mfra,
        Fcc.Tref, Fcc.Sinf, Fcc.Schi, Fcc.Rinf, Fcc.Wave, Fcc.Cmov, Fcc.Iprp, Fcc.Ipco, Fcc.Of("tapt")
    ];

    private static readonly HashSet<uint> VisualEntries = new[]
    {
        "avc1", "avc2", "avc3", "avc4", "hvc1", "hev1", "hvc2", "hev2", "dvh1", "dvhe", "dva1", "dvav", "mp4v", "s263",
        "h263", "av01", "vp08", "vp09", "vvc1", "vvi1", "encv", "apch", "apcn", "apcs", "apco", "ap4h", "ap4x", "jpeg",
        "mjpa", "mjpb", "png ", "rle ", "rpza", "smc ", "cvid", "svq1", "svq3", "dvc ", "dvcp", "dvpp", "dv5n", "dv5p",
        "dvhp", "dvh5", "dvh6", "AVdn", "AVdh", "icod", "2vuy", "yuv2", "v210", "mjp2"
    }.Select(Fcc.Of).ToHashSet();

    private static readonly HashSet<uint> AudioEntries = new[]
    {
        "mp4a", "ac-3", "ec-3", "ac-4", "alac", "enca", "samr", "sawb", "sawp", "Opus", "fLaC", "mhm1", "mhm2", "sowt",
        "twos", "in24", "in32", "fl32", "fl64", "lpcm", "ulaw", "alaw", ".mp3", "ima4", "ipcm", "fpcm", "dtsc", "dtse",
        "dtsh", "dtsl", "dtsx", "mlpa", "agsm"
    }.Select(Fcc.Of).ToHashSet();

    private sealed class Walker(IMediaSource source, AnalysisBudget budget, FindingSink findings, BoxScanOptions options)
    {
        private readonly PageReader pages = new(source, 4096, budget);
        private readonly List<BoxNode> nodes = [];
        private readonly Dictionary<uint, string> names = [];
        private readonly Dictionary<int, uint> handlers = [];
        private readonly byte[] header = new byte[32];
        private readonly byte[] scratch = new byte[16];
        private readonly Stack<Region> stack = new();
        private string? stopReason;
        private string? stopDetail;
        private bool recognized;
        private int depthLimited;
        private int abandoned;
        private long firstAbandoned = -1;

        public BoxScanResult Run()
        {
            stack.Push(new Region(0, source.Length, -1, 0, Mode.Normal, EntryKind.Unknown, false));
            while (stopReason is null && stack.TryPop(out var region)) Walk(region);

            var coverage = new List<CoverageEntry>();
            if (stopReason is not null)
                coverage.Add(new CoverageEntry(Stage, 0, "box-tree", CoverageState.Partial, stopReason) { Detail = stopDetail });
            if (abandoned > 0)
                coverage.Add(new CoverageEntry(Stage, 0, "box-tree", CoverageState.Partial, "structure-damaged")
                {
                    Detail = $"{abandoned} region(s) could not be walked to their end (first at offset {Fmt.Dec(firstAbandoned)}); boxes after the damage were not located."
                });
            if (depthLimited > 0)
                coverage.Add(new CoverageEntry(Stage, 0, "box-tree", CoverageState.Partial, "depth-budget")
                {
                    Detail = $"{depthLimited} container(s) nested deeper than {options.MaxDepth} levels were not opened."
                });
            if (!recognized && stopReason is null)
            {
                findings.Report(LayoutRules.FormatUnconfirmed, EntityKey.File,
                    source.Length == 0
                        ? "The file is empty."
                        : "No supported ISO BMFF identification/container header was observed; file extension is not evidence.", 0);
                coverage.Add(new CoverageEntry(Stage, 0, "format", CoverageState.Partial, "format-unconfirmed")
                {
                    Detail = "No top-level ftyp, styp, moov or moof box was found."
                });
            }
            if (coverage.Count == 0) coverage.Add(CoverageEntry.Complete(Stage, 0, "box-tree"));
            return new BoxScanResult(new BoxTree(nodes), recognized, pages.FetchedBytes, coverage);
        }

        private void Walk(Region region)
        {
            var offset = region.Start;
            while (offset < region.End)
            {
                if (LimitReached(region, offset)) return;
                var remaining = region.End - offset;
                if (remaining < 8)
                {
                    // QuickTime ends a user-data list with a 32-bit zero instead of a box. Inside a region that was
                    // already reported as cut off, stray bytes are just the cut and not a second problem.
                    if (region.Mode == Mode.Udta && remaining == 4 && IsZero(offset)) return;
                    if (!region.Clipped)
                        findings.Report(LayoutRules.TruncatedBoxHeader, ParentKey(region),
                            $"Only {remaining} byte(s) remain where a box header was expected.", offset);
                    return;
                }

                ReadExact(offset, header.AsSpan(0, 8));
                var size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
                var typeCode = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                var headerSize = size32 == 1 ? 16 : 8;
                if (typeCode == Fcc.Uuid) headerSize += 16;
                var type = Name(typeCode);
                ulong declared = size32;
                if (remaining < headerSize)
                {
                    var truncated = Add(region, type, typeCode, offset, declared, remaining, headerSize, size32 == 0, BoxDisposition.TruncatedHeader, null);
                    if (!region.Clipped)
                        findings.Report(LayoutRules.TruncatedExtendedHeader, EntityKey.Box(truncated),
                            $"The {headerSize}-byte header of this {type} box does not fit in the {remaining} byte(s) left.", offset);
                    return;
                }
                if (headerSize > 8) ReadExact(offset + 8, header.AsSpan(8, headerSize - 8));
                if (size32 == 1) declared = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                var userType = typeCode == Fcc.Uuid ? Convert.ToHexString(header.AsSpan(headerSize - 16, 16)) : null;
                var extendsToEnd = size32 == 0;
                // A size of zero means "to the end", which for a nested box is the end of its parent.
                var effective = extendsToEnd ? (ulong)remaining : declared;
                var fitsHeader = effective >= (ulong)headerSize;
                var exceeds = effective > (ulong)remaining;
                var available = (long)Math.Min(effective, (ulong)remaining);

                var disposition = BoxDisposition.Leaf;
                var descent = default(Descent);
                if (!fitsHeader) disposition = BoxDisposition.InvalidExtent;
                else
                {
                    if (exceeds) disposition = region.Parent < 0 || region.Clipped ? BoxDisposition.TruncatedExtent : BoxDisposition.InvalidExtent;
                    descent = Classify(region, typeCode, offset + headerSize, available - headerSize);
                    if (descent.Container && disposition == BoxDisposition.Leaf) disposition = BoxDisposition.Container;
                }
                var index = Add(region, type, typeCode, offset, declared, available, headerSize, extendsToEnd, disposition, userType);
                var key = EntityKey.Box(index);

                if (!fitsHeader)
                {
                    findings.Report(LayoutRules.InvalidBoxExtent, key,
                        $"{type} declares {Fmt.Dec(declared)} bytes, fewer than its own {headerSize}-byte header; the rest of this region cannot be walked.",
                        offset, evidence: SizeEvidence(declared, available));
                    abandoned++;
                    if (firstAbandoned < 0) firstAbandoned = offset;
                    return;
                }
                if (exceeds && region.Parent < 0)
                    findings.Report(LayoutRules.BoxExceedsFile, key,
                        $"{type} declares {Fmt.Dec(declared)} bytes but only {Fmt.Dec(available)} remain in the file.",
                        offset, evidence: SizeEvidence(declared, available));
                else if (exceeds && !region.Clipped)
                    findings.Report(LayoutRules.InvalidBoxExtent, key,
                        $"{type} declares {Fmt.Dec(declared)} bytes but only {Fmt.Dec(available)} remain in its parent box.",
                        offset, evidence: SizeEvidence(declared, available));

                if (region.Parent < 0 && (typeCode == Fcc.Ftyp || typeCode == Fcc.Moov || typeCode == Fcc.Moof || typeCode == Fcc.Styp))
                    recognized = true;
                if (typeCode == Fcc.Hdlr && region.Parent >= 0 && nodes[region.Parent].TypeCode == Fcc.Mdia && available - headerSize >= 12)
                {
                    var handler = scratch.AsSpan(0, 12);
                    ReadExact(offset + headerSize, handler);
                    handlers[region.Parent] = BinaryPrimitives.ReadUInt32BigEndian(handler[8..]);
                }

                var next = offset + available;
                if (descent.Container)
                {
                    var childStart = offset + headerSize + descent.Prefix;
                    if (childStart < next)
                    {
                        if (region.Depth >= options.MaxDepth)
                        {
                            findings.Report(LayoutRules.DepthBudget, key, $"The children of this {type} box were not inspected: nesting is deeper than {options.MaxDepth} levels.", offset);
                            depthLimited++;
                        }
                        else
                        {
                            if (next < region.End) stack.Push(region with { Start = next });
                            stack.Push(new Region(childStart, next, index, region.Depth + 1, descent.Mode, descent.Hint, exceeds));
                            return;
                        }
                    }
                }
                offset = next;
            }
        }

        private int Add(Region region, string type, uint typeCode, long offset, ulong declared, long available,
            int headerSize, bool extendsToEnd, BoxDisposition disposition, string? userType)
        {
            var index = nodes.Count;
            nodes.Add(new BoxNode(index, region.Parent, region.Depth, type, typeCode, offset, declared, available,
                headerSize, extendsToEnd, disposition) { UserType = userType });
            return index;
        }

        private Descent Classify(in Region region, uint type, long payloadOffset, long payloadAvailable)
        {
            switch (region.Mode)
            {
                case Mode.IlstItems:
                    return new Descent(true, 0);
                case Mode.Entries:
                    var kind = KindOf(type);
                    if (kind == EntryKind.Unknown) kind = region.Hint;
                    return kind switch
                    {
                        EntryKind.Visual => new Descent(true, 78),
                        EntryKind.Audio => new Descent(true, AudioEntryPrefix(payloadOffset, payloadAvailable)),
                        _ => default
                    };
            }
            if (type == Fcc.Stsd) return new Descent(true, 8, Mode.Entries, HandlerKind(region.Parent));
            if (type == Fcc.Dref) return new Descent(true, 8);
            if (type == Fcc.Ilst) return new Descent(true, 0, Mode.IlstItems);
            if (type == Fcc.Udta) return new Descent(true, 0, Mode.Udta);
            if (type == Fcc.Meta) return new Descent(true, MetaPrefix(payloadOffset, payloadAvailable));
            return PlainContainers.Contains(type) ? new Descent(true, 0) : default;
        }

        private static EntryKind KindOf(uint type) =>
            VisualEntries.Contains(type) ? EntryKind.Visual : AudioEntries.Contains(type) ? EntryKind.Audio : EntryKind.Unknown;

        /// <summary>The handler of the track that owns an stbl, taken from the earlier hdlr sibling of its minf.</summary>
        private EntryKind HandlerKind(int stbl)
        {
            if (stbl < 0) return EntryKind.Unknown;
            var minf = nodes[stbl].ParentIndex;
            if (minf < 0) return EntryKind.Unknown;
            var mdia = nodes[minf].ParentIndex;
            if (mdia < 0 || !handlers.TryGetValue(mdia, out var handler)) return EntryKind.Unknown;
            return handler == Fcc.Vide ? EntryKind.Visual : handler == Fcc.Soun ? EntryKind.Audio : EntryKind.Other;
        }

        /// <summary>
        /// Bytes that precede the child boxes of an audio sample entry: 28 for ISO and QuickTime version 0, 44 for
        /// QuickTime version 1 (four extra 32-bit fields), 64 for QuickTime version 2. ISO entry version 1 also has
        /// version 1 in the same field but no extra fields, so a version-1 entry is told apart by whether a plausible
        /// box header sits right after the common 28 bytes.
        /// </summary>
        private int AudioEntryPrefix(long payloadOffset, long payloadAvailable)
        {
            if (payloadAvailable < 28) return 28;
            Span<byte> version = stackalloc byte[2];
            ReadExact(payloadOffset + 8, version);
            switch (BinaryPrimitives.ReadUInt16BigEndian(version))
            {
                case 2:
                    return 64;
                case 1:
                    if (payloadAvailable < 44) return 28;
                    Span<byte> probe = stackalloc byte[8];
                    ReadExact(payloadOffset + 28, probe);
                    return LooksLikeBoxHeader(probe, payloadAvailable - 28) ? 28 : 44;
                default:
                    return 28;
            }
        }

        /// <summary>ISO meta is a full box (4 extra bytes); QuickTime meta is a plain box. A zero word means version/flags.</summary>
        private int MetaPrefix(long payloadOffset, long payloadAvailable)
        {
            if (payloadAvailable < 8) return 4;
            Span<byte> head = stackalloc byte[8];
            ReadExact(payloadOffset, head);
            if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0) return 4;
            return LooksLikeBoxHeader(head, payloadAvailable) ? 0 : 4;
        }

        private static bool LooksLikeBoxHeader(ReadOnlySpan<byte> head, long available)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (size < 8 || size > available) return false;
            foreach (var b in head.Slice(4, 4))
                if (b < 0x20 || b > 0x7E && b != 0xA9) return false;
            return true;
        }

        private bool LimitReached(in Region region, long offset)
        {
            if (budget.ShouldStop())
            {
                Stop(budget.ExhaustedReason ?? "time-budget", $"The analysis budget ran out at offset {Fmt.Dec(offset)}; later boxes were not inspected.");
                return true;
            }
            if (nodes.Count >= options.MaxBoxes)
            {
                Stop("box-budget", $"Stopped after {Fmt.Dec(nodes.Count)} boxes at offset {Fmt.Dec(offset)}; later boxes were not inspected.");
                findings.Report(LayoutRules.BoxBudget, ParentKey(region), $"Box limit of {Fmt.Dec(options.MaxBoxes)} reached.", offset);
                return true;
            }
            if (pages.FetchedBytes >= options.MaxHeaderBytes)
            {
                Stop("header-byte-budget", $"Stopped after reading {Fmt.Dec(pages.FetchedBytes)} bytes of headers at offset {Fmt.Dec(offset)}; later boxes were not inspected.");
                findings.Report(LayoutRules.HeaderBudget, ParentKey(region), $"Header read budget of {Fmt.Dec(options.MaxHeaderBytes)} bytes reached.", offset);
                return true;
            }
            return false;
        }

        private void Stop(string reason, string detail)
        {
            stopReason = reason;
            stopDetail = detail;
        }

        private static EntityKey ParentKey(in Region region) => region.Parent >= 0 ? EntityKey.Box(region.Parent) : EntityKey.File;

        private static List<EvidenceItem> SizeEvidence(ulong declared, long available) =>
            [new("declared-size", Fmt.Dec(declared)), new("bytes-available", Fmt.Dec(available))];

        private string Name(uint code)
        {
            if (names.TryGetValue(code, out var name)) return name;
            name = Fmt.FourCc(code);
            if (names.Count < 4096) names[code] = name;
            return name;
        }

        private bool IsZero(long offset)
        {
            Span<byte> word = stackalloc byte[4];
            ReadExact(offset, word);
            return word[0] == 0 && word[1] == 0 && word[2] == 0 && word[3] == 0;
        }

        private void ReadExact(long offset, Span<byte> destination)
        {
            if (pages.Read(offset, destination) != destination.Length)
                throw new SourceChangedException($"The source returned fewer bytes than expected at offset {Fmt.Dec(offset)}.");
        }
    }
}
