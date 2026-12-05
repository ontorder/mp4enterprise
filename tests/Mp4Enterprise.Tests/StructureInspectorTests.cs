using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Tests;

public sealed class StructureInspectorTests
{
    [Fact]
    public void Facade_keeps_a_read_only_source_lease_and_exposes_only_revision_pinned_views()
    {
        using var files = new TestFiles();
        var path = files.Write("unicode \u00e8.mp4", TestFiles.FixtureBytes("avc_aac_bframes.mp4"));
        using (var inspector = new MediaInspection(path))
        {
            var result = inspector.Analyze(new(), BitstreamMode.Full);
            Assert.Equal(2, result.Tracks.Count);
            Assert.All(result.Tracks, t => Assert.True(t.AnalyzedSamples > 0));
            Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
            Assert.Throws<IOException>(() => File.Delete(path));
            inspector.RequireRevision(result.Summary.RevisionId);
            Assert.Throws<ArgumentException>(() => inspector.RequireRevision("old"));
            var view = inspector.Outline("outline.open", "media", 0, 0, 100);
            Assert.Contains(view.Rows, row => row.Key == "trk:1");
            var located = inspector.Outline("outline.locate", "media", view.Version, 0, 100, "smp:1:1");
            Assert.True(located.SelectedRow >= 0);
            Assert.Contains(located.Rows, row => row.Key == "smp:1:1");
            Assert.Throws<ArgumentException>(() => inspector.Outline("outline.rows", "media", view.Version, 0, 100));
            var details = inspector.Details("smp:1:1", 0, 100, 0);
            Assert.Equal("Ok", details.Status);
            Assert.Contains(details.Fields, row => row.Path == "sample.size");
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(details, WireJson.Options).Length < WireJson.MaxRequestBytes);
            Assert.Throws<InvalidOperationException>(() => inspector.Analyze(new(), BitstreamMode.Full));
        }
        using var unlocked = File.OpenWrite(path);
    }

    [Fact]
    public void Cancelled_details_do_not_dispose_the_shared_source_or_change_analysis()
    {
        using var files = new TestFiles();
        using var inspector = new MediaInspection(files.Write("details.mp4", TestFiles.FixtureBytes("avc_aac_bframes.mp4")));
        var report = inspector.Analyze(new(), BitstreamMode.Full);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal("Interrupted", inspector.Details("smp:1:1", 0, 100, 0, cancelled.Token).Status);
        Assert.Equal("Ok", inspector.Details("smp:1:1", 0, 100, 0).Status);
        inspector.RequireRevision(report.Summary.RevisionId);
    }

    [Fact]
    public void Deterministic_errors_fail_even_when_the_requested_analysis_completed()
    {
        using var files = new TestFiles();
        using var inspector = new MediaInspection(files.Write("missing-moov.mp4",
            TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", [1, 2, 3]))));
        var result = inspector.Analyze(new(), BitstreamMode.Off);
        Assert.Contains(result.Findings, f => f.RuleId == "layout.no-moov");
        Assert.Equal(1, inspector.ExitCode("error"));
        Assert.Equal(1, inspector.ExitCode("warning"));
        Assert.Equal(2, inspector.ExitCode("none"));
    }

    [Fact]
    public void Read_budget_and_pre_cancelled_analysis_do_not_claim_success()
    {
        using var files = new TestFiles();
        var path = files.Write("bounded.mp4", TestFiles.FixtureBytes("avc_aac_bframes.mp4"));
        using (var inspector = new MediaInspection(path))
        {
            var result = inspector.Analyze(new() { MaxReadBytes = 1 }, BitstreamMode.Full);
            Assert.Equal(InspectionState.Partial, result.Summary.State);
            Assert.Equal(2, inspector.ExitCode("none"));
            Assert.Contains(result.Coverage, c => c.Reason == "read-budget");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var other = new MediaInspection(path);
        Assert.ThrowsAny<OperationCanceledException>(() => other.Analyze(new(), BitstreamMode.Full, token: cancelled.Token));
    }

    [Fact]
    public void Sparse_eight_gibibyte_media_data_is_not_materialized()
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
        using var inspector = new MediaInspection(path);
        var result = inspector.Analyze(new(), BitstreamMode.Off);
        Assert.Equal(size, result.Summary.FileSize);
        Assert.InRange(result.Summary.BytesRead, 1, 65536);
        Assert.Equal(2, result.Summary.BoxCount);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
