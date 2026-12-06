using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Adapters.FFmpeg;

/// <summary>Everything that decides how one tool process is launched and when it is stopped.</summary>
internal sealed record ToolLaunch
{
    public required string Executable { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    /// <summary>Longest the process may run.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Longest the process may stay alive without the consumer seeing progress.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The process is stopped when it has written more than this to stderr.</summary>
    public long MaxStderrBytes { get; init; } = 16L << 20;
    /// <summary>The process is stopped when it has written more than this to stdout.</summary>
    public long MaxStdoutBytes { get; init; } = long.MaxValue;
    /// <summary>Longer lines are cut; the rest of such a line is read and dropped.</summary>
    public int MaxLineBytes { get; init; } = 4096;
    /// <summary>How many stderr lines the run record keeps (the first ones).</summary>
    public int KeepStderrLines { get; init; } = 40;
    /// <summary>Which stderr lines are worth keeping in the run record; null keeps the first ones whatever they say. Every line is still counted and delivered.</summary>
    public Func<string, bool>? KeepStderr { get; init; }
    /// <summary>Environment changes for the child; a null value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
}

/// <summary>
/// Receives the output of a tool one bounded line at a time while it runs. Stdout and stderr arrive on two different
/// threads; each method is only ever called from its own. Nothing is called after <see cref="ToolProcess.Run"/> returns.
/// </summary>
internal interface IToolOutput
{
    /// <summary>One stdout line without its line ending. Returns true when the line shows that the tool made progress.</summary>
    bool Stdout(ReadOnlySpan<byte> line);
    /// <summary>One stderr line, decoded and made safe for display.</summary>
    void Stderr(string line);
    /// <summary>True once the consumer has seen enough; the process is then stopped and the run ends as <see cref="ToolEnd.OutputLimit"/>.</summary>
    bool StopRequested { get; }
}

/// <summary>
/// Runs one known executable with an argument list (never through a shell), with stdin closed and both output pipes
/// drained concurrently into bounded lines, inside a kill-on-close job. The run always ends: by itself, at its time limit,
/// when it stops making progress, when it writes too much, or when the caller cancels. In every case but the first the
/// whole process tree is terminated. A run counts as having ended by itself only when both pipes were read to their end
/// and the output stayed within its limits. This is containment of a misbehaving tool, not a security sandbox.
/// </summary>
internal static class ToolProcess
{
    private const int MaxStderrLineChars = 500;

    public static ToolRun Run(ToolLaunch launch, IToolOutput output, CancellationToken token)
    {
        var program = Path.GetFileName(launch.Executable);
        var clock = Stopwatch.StartNew();
        var start = new ProcessStartInfo(launch.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(launch.Executable) ?? ""
        };
        foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in launch.Environment)
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("The process did not start.");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new ToolRun(program, launch.Arguments, ToolEnd.StartFailed, null, clock.Elapsed) { Detail = Clean(exception.Message) };
        }

        using (process)
        {
            SafeFileHandle? job = null;
            try
            {
                job = WindowsProcess.CreateKillOnCloseJob(process);
            }
            catch (Exception exception) when (exception is Win32Exception or PlatformNotSupportedException or InvalidOperationException)
            {
                // A process that already ended needs no containment; a live one that cannot be contained must not keep running.
                if (!HasExited(process))
                {
                    Kill(process, null);
                    return new ToolRun(program, launch.Arguments, ToolEnd.StartFailed, null, clock.Elapsed)
                    { Detail = "The process could not be placed in an owned job: " + Clean(exception.Message) };
                }
            }

            using (job)
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { }

                var gate = new OutputGate(output, launch.KeepStderrLines, launch.KeepStderr, clock);
                var stdout = new LinePump(process.StandardOutput.BaseStream, launch.MaxLineBytes, gate.Stdout);
                var stderr = new LinePump(process.StandardError.BaseStream, launch.MaxLineBytes, gate.Stderr);
                var pumps = new[]
                {
                    Task.Factory.StartNew(stdout.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
                    Task.Factory.StartNew(stderr.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                };

                var end = ToolEnd.Exited;
                while (!process.WaitForExit(40))
                {
                    if (token.IsCancellationRequested) end = ToolEnd.Cancelled;
                    else if (clock.Elapsed >= launch.Timeout) end = ToolEnd.TimedOut;
                    else if (clock.Elapsed - gate.LastProgress >= launch.StallTimeout) end = ToolEnd.Stalled;
                    else if (output.StopRequested || stderr.Bytes > launch.MaxStderrBytes || stdout.Bytes > launch.MaxStdoutBytes) end = ToolEnd.OutputLimit;
                    else continue;
                    Kill(process, job);
                    break;
                }

                string? detail = null;
                if (end == ToolEnd.Exited && !Task.WaitAll(pumps, DrainAllowance(launch, clock)))
                {
                    // The process is gone but a pipe is still open: something it started holds it. An exit code says
                    // nothing about output that was never read to its end, so the run does not count as having ended
                    // by itself. Whatever was left behind is terminated with the job, which closes the pipes.
                    end = ToolEnd.OutputIncomplete;
                    job?.Dispose();
                    detail = Task.WaitAll(pumps, TimeSpan.FromSeconds(5))
                        ? "The tool exited while a process it had started still held its output; that process was terminated."
                        : "The tool exited but its output pipes stayed open even after its job was terminated; later output was dropped.";
                }
                else if (end != ToolEnd.Exited && !Task.WaitAll(pumps, TimeSpan.FromSeconds(5)))
                    detail = "The output pipes did not close after the process was terminated; later output was dropped.";
                // A pump that still has not finished is cut off from the consumer, so nothing is delivered after this method returns.
                gate.Close();
                // The limits hold for a tool that wrote too much and exited before the next look at it, too.
                if (end == ToolEnd.Exited && (output.StopRequested || stderr.Bytes > launch.MaxStderrBytes || stdout.Bytes > launch.MaxStdoutBytes))
                {
                    end = ToolEnd.OutputLimit;
                    detail = "The tool had already exited when its output was found to be more than this run accepts.";
                }
                int? exitCode = null;
                if (end == ToolEnd.Exited)
                {
                    try { exitCode = process.ExitCode; }
                    catch (InvalidOperationException) { detail = "The exit code could not be read."; }
                }
                return new ToolRun(program, launch.Arguments, end, exitCode, clock.Elapsed)
                {
                    StdoutBytes = stdout.Bytes,
                    StderrBytes = stderr.Bytes,
                    StderrLines = gate.StderrLines,
                    StderrKept = gate.Kept,
                    Detail = detail
                };
            }
        }
    }

    /// <summary>
    /// How long the pipes may take to reach their end after the process exited. Normally that is immediate; the wait is
    /// what is left of the run's time limit, at most two seconds and never less than a quarter of one, so a pipe held
    /// open by someone else cannot stretch a run past its limit.
    /// </summary>
    private static TimeSpan DrainAllowance(ToolLaunch launch, Stopwatch clock)
    {
        var left = launch.Timeout - clock.Elapsed;
        var most = TimeSpan.FromSeconds(2);
        var least = TimeSpan.FromMilliseconds(250);
        return left > most ? most : left < least ? least : left;
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { return true; }
    }

    private static void Kill(Process process, SafeFileHandle? job)
    {
        // Closing the job terminates every process in it; the direct kill covers a process that never entered the job.
        job?.Dispose();
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException) { }
        try { process.WaitForExit(5000); }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
    }

    /// <summary>Text that came out of a tool, made safe for one line of a report: control and formatting characters become spaces and the length is bounded.</summary>
    public static string Clean(string text, int max = MaxStderrLineChars)
    {
        var builder = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (builder.Length >= max) { builder.Append("..."); break; }
            builder.Append(char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c);
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>Serializes delivery to the consumer and stops it for good once the run is over.</summary>
    private sealed class OutputGate(IToolOutput output, int keep, Func<string, bool>? worthKeeping, Stopwatch clock)
    {
        private readonly object sync = new();
        private readonly List<string> kept = [];
        private long lastProgressTicks;
        private long stderrLines;
        private bool closed;

        public TimeSpan LastProgress => new(Interlocked.Read(ref lastProgressTicks));
        public long StderrLines => Interlocked.Read(ref stderrLines);
        public IReadOnlyList<string> Kept { get { lock (sync) return kept.ToArray(); } }

        public void Stdout(ReadOnlySpan<byte> line, bool truncated)
        {
            lock (sync)
            {
                if (closed) return;
                if (output.Stdout(line)) Interlocked.Exchange(ref lastProgressTicks, clock.Elapsed.Ticks);
            }
        }

        public void Stderr(ReadOnlySpan<byte> line, bool truncated)
        {
            var text = Clean(Encoding.UTF8.GetString(line)) + (truncated ? " [line cut]" : "");
            lock (sync)
            {
                if (closed) return;
                Interlocked.Increment(ref stderrLines);
                if (kept.Count < keep && (worthKeeping is null || worthKeeping(text))) kept.Add(text);
                output.Stderr(text);
            }
        }

        public void Close()
        {
            lock (sync) closed = true;
        }
    }

    private delegate void LineHandler(ReadOnlySpan<byte> line, bool truncated);

    /// <summary>Reads a pipe to its end and cuts it into lines of bounded length without ever holding more than one line.</summary>
    private sealed class LinePump(Stream stream, int maxLine, LineHandler handler)
    {
        private readonly byte[] line = new byte[maxLine];
        private int length;
        private bool truncated;
        private long bytes;

        public long Bytes => Interlocked.Read(ref bytes);

        public void Run()
        {
            var buffer = new byte[32 * 1024];
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Interlocked.Add(ref bytes, read);
                    Push(buffer.AsSpan(0, read));
                }
                if (length > 0 || truncated) Emit();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The pipe broke because the process was terminated; what was read so far has been delivered.
            }
        }

        private void Push(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var newline = data.IndexOf((byte)'\n');
                var part = newline < 0 ? data : data[..newline];
                var room = line.Length - length;
                if (part.Length > room)
                {
                    part[..room].CopyTo(line.AsSpan(length));
                    length = line.Length;
                    truncated = true;
                }
                else
                {
                    part.CopyTo(line.AsSpan(length));
                    length += part.Length;
                }
                if (newline < 0) return;
                Emit();
                data = data[(newline + 1)..];
            }
        }

        private void Emit()
        {
            var end = length;
            if (end > 0 && line[end - 1] == (byte)'\r') end--;
            handler(line.AsSpan(0, end), truncated);
            length = 0;
            truncated = false;
        }
    }
}
