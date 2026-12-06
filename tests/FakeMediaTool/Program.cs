using System.Diagnostics;
using System.Globalization;
using System.Text;

// A stand-in for ffprobe.exe and ffmpeg.exe in tests. It is copied under one of those names and does what the script
// next to it says: "<name>.script" has the sections [version], [codecs], [packets] and [run], chosen by the arguments it
// was started with ([packets] for an ffprobe packet listing, when the script has that section), and each line of a
// section is one command. It exists to misbehave on demand (hang, stall, flood, crash), which no real tool can be asked to do.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--fake-child"])
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        var executable = Environment.ProcessPath!;
        var directory = Path.GetDirectoryName(executable)!;
        var script = Path.Combine(directory, Path.GetFileNameWithoutExtension(executable) + ".script");
        if (!File.Exists(script)) return 97;
        var lines = File.ReadAllLines(script);
        var section = args.Contains("-version") ? "[version]" : args.Contains("-codecs") ? "[codecs]"
            : args.Any(a => a.StartsWith("packet=", StringComparison.Ordinal)) && lines.Contains("[packets]") ? "[packets]" : "[run]";
        using var stdout = Console.OpenStandardOutput();
        using var stderr = Console.OpenStandardError();
        var active = false;
        foreach (var line in lines)
        {
            if (line.StartsWith('[')) { active = line.Trim() == section; continue; }
            if (!active || line.Length == 0) continue;
            var space = line.IndexOf(' ');
            var command = space < 0 ? line : line[..space];
            var rest = space < 0 ? "" : line[(space + 1)..];
            switch (command)
            {
                case "out": Write(stdout, rest + "\n"); break;
                case "err": Write(stderr, rest + "\n"); break;
                case "outfile": Write(stdout, File.ReadAllText(Path.Combine(directory, rest))); break;
                case "errfile": Write(stderr, File.ReadAllText(Path.Combine(directory, rest))); break;
                case "sleep": Thread.Sleep(Number(rest)); break;
                case "hang": Thread.Sleep(Timeout.Infinite); break;
                case "exit": return Number(rest);
                case "pid": File.WriteAllText(Path.Combine(directory, rest), Environment.ProcessId.ToString(CultureInfo.InvariantCulture)); break;
                case "args": File.WriteAllLines(Path.Combine(directory, rest), args); break;
                case "cwd": Write(stdout, "cwd=" + Environment.CurrentDirectory + "\n"); break;
                case "env": Write(stdout, $"env {rest}={Environment.GetEnvironmentVariable(rest) ?? "(unset)"}\n"); break;
                case "stdin":
                    {
                        // Returns at once when stdin is closed; blocks forever when the parent left it open.
                        using var input = Console.OpenStandardInput();
                        var total = 0;
                        var buffer = new byte[256];
                        for (int read; (read = input.Read(buffer, 0, buffer.Length)) > 0;) total += read;
                        Write(stdout, $"stdin-bytes={total}\n");
                        break;
                    }
                case "child":
                    {
                        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
                        start.ArgumentList.Add("--fake-child");
                        using var child = Process.Start(start)!;
                        File.WriteAllText(Path.Combine(directory, rest), child.Id.ToString(CultureInfo.InvariantCulture));
                        break;
                    }
                case "flood-out": Flood(stdout, rest); break;
                case "flood-err": Flood(stderr, rest); break;
                case "long-err": Write(stderr, new string('x', Number(rest)) + "\n"); break;
                case "heartbeat":
                    // The same progress block again and again: alive, but not advancing.
                    while (true)
                    {
                        Write(stdout, "frame=1\nout_time_us=1000\nprogress=continue\n");
                        Thread.Sleep(Number(rest));
                    }
                case "advance":
                    {
                        // "advance COUNT MS": COUNT progress blocks, each with a higher frame number, MS apart.
                        var parts = rest.Split(' ');
                        for (var i = 1; i <= Number(parts[0]); i++)
                        {
                            Write(stdout, $"frame={i}\nout_time_us={i * 40000}\nprogress=continue\n");
                            Thread.Sleep(Number(parts[1]));
                        }
                        break;
                    }
                default: return 98;
            }
        }
        return 0;
    }

    private static void Flood(Stream stream, string rest)
    {
        // "flood-xxx COUNT TEXT": COUNT lines of TEXT followed by the line number.
        var space = rest.IndexOf(' ');
        var count = Number(rest[..space]);
        var text = rest[(space + 1)..];
        try
        {
            for (var i = 0; i < count; i++) Write(stream, $"{text} {i}\n");
        }
        catch (IOException)
        {
            // The reader went away.
        }
    }

    private static int Number(string text) => text.StartsWith("0x", StringComparison.Ordinal)
        ? unchecked((int)uint.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture))
        : int.Parse(text, CultureInfo.InvariantCulture);

    private static void Write(Stream stream, string text)
    {
        stream.Write(Encoding.UTF8.GetBytes(text));
        stream.Flush();
    }
}
