using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Tests;

public sealed class DesktopTests
{
    [Fact]
    [Trait("Category", "Desktop")]
    public async Task InitialVirtualRowsRenderAndWindowClosesWithoutCrashing()
    {
        using var files = new TestFiles();
        var source = files.Write("desktop-input.mp4",
            TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("moov"), TestFiles.Box("mdat")));
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "desktop", "Mp4Enterprise.WinForms.exe"))
        {
            UseShellExecute = false
        };
        start.ArgumentList.Add(source);
        using var process = Process.Start(start)!;
        using var job = WindowsProcess.CreateKillOnCloseJob(process);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var ready = false;
            while (!ready)
            {
                deadline.Token.ThrowIfCancellationRequested();
                process.Refresh();
                Assert.False(process.HasExited, "GUI exited while loading virtual rows.");
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    EnumChildWindows(process.MainWindowHandle, (window, _) =>
                    {
                        var text = new StringBuilder(2048);
                        GetWindowText(window, text, text.Capacity);
                        if (text.ToString().Contains("Completed:") && text.ToString().Contains("3 headers"))
                            ready = true;
                        return true;
                    }, IntPtr.Zero);
                }
                await Task.Delay(100, deadline.Token);
            }
            // Let the first uncached virtual-row paint and async page response complete.
            await Task.Delay(500, deadline.Token);
            process.Refresh();
            Assert.False(process.HasExited, "GUI crashed during virtual-row painting.");
            Assert.True(process.CloseMainWindow());
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, process.ExitCode);
            using var unlocked = File.OpenWrite(source);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        }
    }

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
}
