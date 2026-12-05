using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Mp4Enterprise.Hosting;

public static class WindowsProcess
{
    public static void SuppressErrorDialogs()
    {
        if (OperatingSystem.IsWindows()) SetErrorMode(0x0001 | 0x0002 | 0x8000);
    }

    public static void RequireStandardOutput()
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = GetStdHandle(-11);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || GetFileType(handle) == 0)
            throw new IOException("Stdout logging requires a valid inherited output handle.");
    }

    [SupportedOSPlatform("windows")]
    public static NamedPipeServerStream CreateLocalPipe(string name)
    {
        if (name.Length is < 1 or > 100 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("Invalid pipe name.");
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new IOException("Current user SID is unavailable.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"D:P(A;;GA;;;{sid})", 1, out var descriptor, out _))
            throw new Win32Exception();
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            // Local-only byte pipe, first-instance protection, overlapped I/O, current-user ACL.
            var handle = CreateNamedPipe($@"\\.\pipe\{name}", 3 | 0x40000000 | 0x80000,
                8, 1, 65536, 65536, 0, ref attributes);
            if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(); }
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        finally { LocalFree(descriptor); }
    }

    public static SafeFileHandle CreateKillOnCloseJob(Process process) => CreateLimitedJob(process, true);

    public static SafeFileHandle CreateMemoryLimitedJob(Process process) => CreateLimitedJob(process, false);

    private static SafeFileHandle CreateLimitedJob(Process process, bool killOnClose)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Worker ownership requires Windows x64.");
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw new Win32Exception(); }
        var information = Marshal.AllocHGlobal(144);
        try
        {
            Marshal.Copy(new byte[144], 0, information, 144);
            Marshal.WriteInt32(information, 16, (killOnClose ? 0x2000 : 0) | 0x100);
            Marshal.WriteInt64(information, 112, 3L << 30);
            if (!SetInformationJobObject(job, 9, information, 144) || !AssignProcessToJobObject(job, process.Handle))
                throw new Win32Exception();
            return job;
        }
        catch { job.Dispose(); throw; }
        finally { Marshal.FreeHGlobal(information); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint mode, uint pipeMode,
        uint maxInstances, uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text,
        uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
