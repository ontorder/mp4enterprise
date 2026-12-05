using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>What one describer run produced: the findings it reported and the field rows it recorded.</summary>
internal sealed class DescribeResult(FrozenFindings findings, FieldDocument document)
{
    public FrozenFindings Findings { get; } = findings;
    public FieldDocument Document { get; } = document;
    public IReadOnlyList<FieldRow> Rows { get; } = document.Rows.ToList();

    public FieldRow Row(string path) => Rows.FirstOrDefault(r => r.Path == path)
        ?? throw new InvalidOperationException($"No row '{path}'. Rows: {string.Join(", ", Rows.Select(r => r.Path))}");

    public bool Has(string path) => Rows.Any(r => r.Path == path);
    public string Raw(string path) => Row(path).Raw;
    public bool Reported(RuleInfo rule) => Findings.Hits.Any(h => h.Rule.Id == rule.Id);
    public Finding Finding(RuleInfo rule) => Findings.Items.First(f => f.RuleId == rule.Id);
    public bool Complaint => Findings.Items.Any(f => f.RuleId == BoxRules.PayloadTooShort.Id || f.RuleId == BoxRules.VersionUnsupported.Id);
    public long Worst => Findings.CountAtLeast(Severity.Warning);
}

/// <summary>Helpers shared by the leaf-box and AAC tests: byte builders, describer runners and fixture walkers.</summary>
internal static class BoxAacKit
{
    public const long Offset = 1000;

    public static DescribeResult Run(Action<BoxContext> parse, long payloadOffset = Offset)
    {
        var sink = new FindingSink();
        var recorder = new FieldRecorder("test");
        parse(new BoxContext(payloadOffset, EntityKey.File, sink, recorder));
        return new DescribeResult(sink.Freeze(), recorder.Complete());
    }

    public static void RunQuiet(Action<BoxContext> parse, long payloadOffset = Offset) =>
        parse(new BoxContext(payloadOffset, EntityKey.File, null, null));

    public static byte[] Be16(params int[] values)
    {
        var data = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(i * 2), unchecked((short)values[i]));
        return data;
    }

    public static byte[] Be32(params long[] values)
    {
        var data = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 4), unchecked((uint)values[i]));
        return data;
    }

    public static byte[] Be64(params long[] values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(i * 8), values[i]);
        return data;
    }

    public static byte[] Cat(params byte[][] parts) => TestFiles.Join(parts);
    public static byte[] Ascii(string text) => System.Text.Encoding.Latin1.GetBytes(text);
    public static byte[] Bytes(params int[] values) => values.Select(v => (byte)v).ToArray();
    public static byte[] FullBox(int version = 0, int flags = 0) => [(byte)version, (byte)(flags >> 16), (byte)(flags >> 8), (byte)flags];
    public static byte[] Box(string type, params byte[][] payloads) => TestFiles.Box(type, payloads);

    /// <summary>
    /// Runs <paramref name="parse"/> on every prefix of <paramref name="valid"/> and on single-bit variants of it. It must never throw, and when it
    /// returns no model for a prefix it must say why with a payload-too-short or version finding.
    /// </summary>
    public static void Robust(byte[] valid, Func<byte[], BoxContext, bool> parse, bool flipBits = true)
    {
        for (var length = 0; length < valid.Length; length++)
        {
            var slice = valid[..length];
            var ok = false;
            var result = Run(ctx => ok = parse(slice, ctx));
            if (!ok)
                Assert.True(result.Complaint, $"A {length}-byte prefix of a {valid.Length}-byte payload produced no model and no complaint");
            RunQuiet(ctx => parse(slice, ctx));
        }

        if (!flipBits) return;
        var step = valid.Length <= 64 ? 1 : 7;
        for (var i = 0; i < valid.Length; i += step)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var variant = (byte[])valid.Clone();
                variant[i] ^= (byte)(1 << bit);
                Run(ctx => parse(variant, ctx));
            }
            var saturated = (byte[])valid.Clone();
            saturated[i] = 0xFF;
            Run(ctx => parse(saturated, ctx));
        }
        Run(ctx => parse(new byte[valid.Length], ctx));
        Run(ctx => parse(Enumerable.Repeat((byte)0xFF, valid.Length).ToArray(), ctx));
    }

    /// <summary>Scans a whole file and describes every box with a registered describer, as the integrator is expected to.</summary>
    public static (FrozenFindings Findings, List<(BoxNode Node, DescribeResult Result)> Described) DescribeFile(byte[] file, bool isQuickTime)
    {
        using var source = new MemoryMediaSource(file);
        var scan = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), new FindingSink(), null);
        var tree = scan.Tree;
        var trackIds = new HashSet<uint>();
        uint movieTimeScale = 0;
        for (var i = 0; i < tree.Count; i++)
        {
            var node = tree[i];
            var body = file.AsSpan((int)node.PayloadOffset, (int)node.PayloadSize);
            if (body.Length < 24) continue;
            var at = body[0] == 1 ? 20 : 12;
            if (node.Type == "tkhd") trackIds.Add(BinaryPrimitives.ReadUInt32BigEndian(body[at..]));
            else if (node.Type == "mvhd") movieTimeScale = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
        }

        var sink = new FindingSink();
        var described = new List<(BoxNode, DescribeResult)>();
        for (var i = 0; i < tree.Count; i++)
        {
            var node = tree[i];
            var parentType = node.ParentIndex < 0 ? 0u : tree[node.ParentIndex].TypeCode;
            if (BoxDescribers.Find(node.TypeCode, parentType) is null) continue;
            var payload = file.AsSpan((int)node.PayloadOffset, (int)node.PayloadSize);
            var recorder = new FieldRecorder(node.Type);
            var ctx = new BoxContext(node.PayloadOffset, node.Key, sink, recorder);
            var hints = new BoxHints
            {
                HeaderSize = node.HeaderSize,
                DeclaredSize = (long)node.DeclaredSize,
                PayloadLength = node.PayloadSize,
                TrackIds = trackIds,
                MovieTimeScale = movieTimeScale,
                SampleCount = node.Type == "sbgp" ? SampleCountOfTrack(file, tree, node) : null
            };
            if (!BoxDescribers.TryDescribe(node.TypeCode, parentType, payload, ctx, isQuickTime, hints)) continue;
            described.Add((node, new DescribeResult(FrozenFindings.Empty, recorder.Complete())));
        }
        return (sink.Freeze(), described);
    }

    private static long? SampleCountOfTrack(byte[] file, BoxTree tree, BoxNode node)
    {
        var trak = node;
        while (trak.Type != "trak")
        {
            if (trak.ParentIndex < 0) return null;
            trak = tree[trak.ParentIndex];
        }
        for (var i = trak.Index + 1; i < tree.SubtreeEnd(trak.Index); i++)
        {
            if (tree[i].Type != "stsz" || tree[i].PayloadSize < 12) continue;
            return BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)tree[i].PayloadOffset + 8));
        }
        return null;
    }
}
