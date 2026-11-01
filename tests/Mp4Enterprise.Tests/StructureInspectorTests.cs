using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;

namespace Mp4Enterprise.Tests;

public sealed class StructureInspectorTests
{
    [Fact]
    public async Task MapsNestedHeadersWithoutInterpretingOpaquePayload()
    {
        using var files = new TestFiles();
        var path = files.Write("unicode \u00e8.mp4", TestFiles.Join(TestFiles.Ftyp(),
            TestFiles.Box("moov", TestFiles.Box("trak", TestFiles.Box("free"))),
            TestFiles.Box("mdat", [0, 0, 0, 1, 255])));
        using var inspector = new StructureInspector(path);
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal(InspectionState.Completed, result.Summary.State);
        Assert.Equal(["ftyp", "moov", "trak", "free", "mdat"], result.Boxes.Select(b => b.Type));
        Assert.Equal(1, result.Boxes[2].ParentIndex);
        Assert.Equal(2, result.Boxes[3].Depth);
        Assert.Equal(40, result.Summary.HeaderBytesRead);
        Assert.Contains("not validated", result.Summary.Scope);
        Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.Throws<IOException>(() => File.Delete(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public async Task TruncatedInitialHeaderCannotPass(int length)
    {
        using var files = new TestFiles();
        using var inspector = new StructureInspector(files.Write("bad.mp4", new byte[length]));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal(InspectionState.Partial, result.Summary.State);
        Assert.Contains(result.Findings, f => f.RuleId == "layout.format-unconfirmed");
    }

    [Theory]
    [InlineData("moov", 8)]
    [InlineData("uuid", 16)]
    public async Task RejectsTruncatedExtendedHeaders(string type, int bytes)
    {
        using var files = new TestFiles();
        var data = new byte[bytes];
        BinaryPrimitives.WriteUInt32BigEndian(data, 1);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(data, 4);
        using var inspector = new StructureInspector(files.Write("bad.mp4", data));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Contains(result.Findings, f => f.RuleId == "layout.truncated-extended-header");
        Assert.Equal("truncated-header", Assert.Single(result.Boxes).Disposition);
    }

    [Fact]
    public async Task HandlesUuidAndUnsignedOversizedExtentWithoutOverflow()
    {
        using var files = new TestFiles();
        var uuid = TestFiles.Box("uuid", new byte[16]);
        var huge = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(huge, 1);
        "mdat"u8.CopyTo(huge.AsSpan(4));
        BinaryPrimitives.WriteUInt64BigEndian(huge.AsSpan(8), ulong.MaxValue);
        using var inspector = new StructureInspector(files.Write("bad.mp4", TestFiles.Join(TestFiles.Ftyp(), uuid, huge)));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal(24, result.Boxes[1].HeaderSize);
        Assert.Equal(ulong.MaxValue, result.Boxes[2].DeclaredSize);
        Assert.Contains(result.Findings, f => f.RuleId == "layout.invalid-box-extent");
    }

    [Fact]
    public async Task ZeroSizeChildExtendsToFileEndNotParentEnd()
    {
        using var files = new TestFiles();
        var child = TestFiles.Box("free");
        BinaryPrimitives.WriteUInt32BigEndian(child, 0);
        using var inspector = new StructureInspector(files.Write("zero.mp4",
            TestFiles.Join(TestFiles.Box("moov", child), TestFiles.Box("mdat"))));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Contains(result.Findings, f => f.RuleId == "layout.invalid-box-extent" && f.Offset == 8);
        Assert.Equal("mdat", result.Boxes[^1].Type);
    }

    [Fact]
    public async Task ZeroSizeTopLevelPayloadDoesNotGetLoaded()
    {
        using var files = new TestFiles();
        var mdat = TestFiles.Box("mdat", new byte[1024]);
        BinaryPrimitives.WriteUInt32BigEndian(mdat, 0);
        using var inspector = new StructureInspector(files.Write("zero.mp4", TestFiles.Join(TestFiles.Ftyp(), mdat)));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal(InspectionState.Completed, result.Summary.State);
        Assert.True(result.Boxes[^1].ExtendsToEnd);
        Assert.Equal(16, result.Summary.HeaderBytesRead);
    }

    [Fact]
    public async Task LimitsAndCancellationRetainHonestPartialEvidence()
    {
        using var files = new TestFiles();
        using var inspector = new StructureInspector(files.Write("bounded.mp4",
            TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("moov", TestFiles.Box("trak", TestFiles.Box("mdia"))), TestFiles.Box("free"))));
        var count = await inspector.InspectAsync(new() { MaxBoxes = 2 }, default);
        Assert.Equal("box-budget", count.Summary.StopReason);
        Assert.Equal(2, count.Boxes.Count);
        var depth = await inspector.InspectAsync(new() { MaxDepth = 1 }, default);
        Assert.Contains(depth.Findings, f => f.RuleId == "limit.depth-budget");
        var bytes = await inspector.InspectAsync(new() { MaxHeaderBytes = 32 }, default);
        Assert.Equal("header-byte-budget", bytes.Summary.StopReason);
        Assert.Equal(32, bytes.Summary.HeaderBytesRead);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var cancelled = await inspector.InspectAsync(new(), cancel.Token);
        Assert.Equal(InspectionState.Cancelled, cancelled.Summary.State);
        Assert.Equal("cancelled", cancelled.Summary.StopReason);
    }

    [Fact]
    public async Task DiagnosticLimitStopsTraversalRatherThanSilentlyDroppingFindings()
    {
        using var files = new TestFiles();
        var damaged = Enumerable.Repeat(TestFiles.Box("moov", [255]), 1100).ToArray();
        using var inspector = new StructureInspector(files.Write("many-errors.mp4", TestFiles.Join(damaged)));
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal("finding-budget", result.Summary.StopReason);
        Assert.Equal(1000, result.Findings.Count);
        Assert.Equal("limit.finding-budget", result.Findings[^1].RuleId);
        Assert.True(result.Boxes.Count < damaged.Length);
    }

    [Fact]
    public async Task ReadsSparseEightGiBFileWithOnlyHeaderIO()
    {
        using var files = new TestFiles();
        var path = files.PathFor("large.mp4");
        const long size = 8L * 1024 * 1024 * 1024 + 128;
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
        {
            if (!DeviceIoControl(stream.SafeFileHandle, 0x900c4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new IOException("Sparse-file support is required for this bounded large-file fixture.");
            stream.Write(TestFiles.Ftyp());
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(header, 1);
            "mdat"u8.CopyTo(header.AsSpan(4));
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), (ulong)(size - 16));
            stream.Write(header);
            stream.SetLength(size);
        }
        using var inspector = new StructureInspector(path);
        var result = await inspector.InspectAsync(new(), default);
        Assert.Equal(size, result.Summary.FileSize);
        Assert.Equal(24, result.Summary.HeaderBytesRead);
        Assert.Equal(InspectionState.Completed, result.Summary.State);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
