using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Mp4Enterprise.Hosting;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Tests;

public sealed class DesktopTests
{
    [Fact]
    [Trait("Category", "Desktop")]
    public async Task InitialVirtualRowsRenderAndWindowClosesWithoutCrashing()
    {
        using var files = new TestFiles();
        var source = files.Write("desktop-input.mp4",
            TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("moov"), TestFiles.Box("mdat"),
                TestFiles.Join(Enumerable.Repeat(TestFiles.Box("free"), 500).ToArray())));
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
                        if (text.ToString().Contains("503 boxes") && text.ToString().Contains("samples"))
                            ready = true;
                        return true;
                    }, IntPtr.Zero);
                }
                await Task.Delay(100, deadline.Token);
            }
            // Let the first uncached virtual-row paint and async page response complete.
            await Task.Delay(500, deadline.Token);
            IntPtr combo = IntPtr.Zero, list = IntPtr.Zero;
            EnumChildWindows(process.MainWindowHandle, (window, _) =>
            {
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                if (name.ToString().Contains("COMBOBOX", StringComparison.OrdinalIgnoreCase)) combo = window;
                if (name.ToString().Contains("SysListView32", StringComparison.OrdinalIgnoreCase) &&
                    (GetWindowLong(window, -16) & 0x1000) != 0) list = window;
                return true;
            }, IntPtr.Zero);
            Assert.NotEqual(IntPtr.Zero, combo);
            Assert.NotEqual(IntPtr.Zero, list);
            SendMessage(combo, 0x14E, new IntPtr(2), IntPtr.Zero); // Select the boxes view.
            SendMessage(GetParent(combo), 0x111, new IntPtr((GetDlgCtrlID(combo) & 0xFFFF) | (1 << 16)), combo);
            while (SendMessage(list, 0x1004, IntPtr.Zero, IntPtr.Zero).ToInt64() != 504)
                await Task.Delay(25, deadline.Token);
            SendMessage(list, 0x1000 + 19, new IntPtr(503), IntPtr.Zero); // Scroll to an uncached row.
            Assert.True(PostMessage(list, 0x201, new IntPtr(1), new IntPtr((40 << 16) | 40))); // Queue a targeted click without moving the real pointer.
            Assert.True(PostMessage(list, 0x202, IntPtr.Zero, new IntPtr((40 << 16) | 40)));
            Assert.True(PostMessage(list, 0x100, new IntPtr(0x23), new IntPtr(1))); // End selects the last row without real keyboard input.
            var selected = false;
            while (!selected)
            {
                if (deadline.IsCancellationRequested)
                    throw new TimeoutException($"Last-row details did not load. Selected index: " +
                        $"{SendMessage(list, 0x100C, new IntPtr(-1), new IntPtr(2))}. {WindowTexts(process.MainWindowHandle)}");
                EnumChildWindows(process.MainWindowHandle, (window, _) =>
                {
                    var text = new StringBuilder(2048);
                    GetWindowText(window, text, text.Capacity);
                    if (text.ToString().Contains("box:502", StringComparison.Ordinal)) selected = true;
                    return true;
                }, IntPtr.Zero);
                await Task.Delay(25);
            }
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

    private static string WindowTexts(IntPtr parent)
    {
        var result = new StringBuilder();
        EnumChildWindows(parent, (window, _) =>
        {
            var text = new StringBuilder(2048);
            GetWindowText(window, text, text.Capacity);
            if (text.Length > 0) result.Append(text).Append(" | ");
            return true;
        }, IntPtr.Zero);
        return result.ToString();
    }

    private static IntPtr SendMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam)
    {
        if (SendMessageTimeout(window, message, wparam, lparam, 2, 2000, out var result) == IntPtr.Zero)
            throw new TimeoutException($"Desktop control did not respond to message {message:X}.");
        return result;
    }

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wparam, IntPtr lparam,
        uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
}
