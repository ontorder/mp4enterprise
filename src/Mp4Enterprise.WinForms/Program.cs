using Mp4Enterprise.Contracts;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WindowsProcess.SuppressErrorDialogs();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            LogFatal(e.Exception);
            Environment.Exit(4);
        };
        try
        {
            ApplicationConfiguration.Initialize();
            if (args.Length > 1) throw new ArgumentException("Supply at most one file to open.");
            Application.Run(new MainForm(args.FirstOrDefault()));
            return 0;
        }
        catch (Exception ex)
        {
            LogFatal(ex);
            return 4;
        }
    }

    private static void LogFatal(Exception exception)
    {
        try
        {
            Task.Run(async () =>
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mp4Enterprise", "Sessions");
                Directory.CreateDirectory(folder);
                await using var log = new EventLog(new LogOptions { Path = Path.Combine(folder, $"fatal-{Guid.NewGuid():N}.jsonl") }, "gui");
                await log.WriteAsync("application", "error", "gui-failed", exception.Message);
            }).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception) { }
    }
}
