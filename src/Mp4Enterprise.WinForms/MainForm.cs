using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.WinForms;

internal sealed class MainForm : Form
{
    private readonly Button open = new() { Text = "Open...", AutoSize = true };
    private readonly Button cancel = new() { Text = "Cancel", Enabled = false, AutoSize = true };
    private readonly Button export = new() { Text = "Export report...", Enabled = false, AutoSize = true };
    private readonly Label status = new() { AutoSize = true, Text = "Read-only box-header inspection. No repair or playback validation." };
    private readonly Label logs = new() { AutoSize = true };
    private readonly ListView boxes = new() { Dock = DockStyle.Fill, View = View.Details, VirtualMode = true, FullRowSelect = true, HideSelection = false };
    private readonly TextBox details = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both };
    private readonly TextBox findings = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Dictionary<int, BoxHeader[]> pages = new();
    private readonly HashSet<int> pendingPages = new();
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 500 };
    private readonly CancellationTokenSource lifetime = new();
    private WorkerClient? worker;
    private InspectionSummary? summary;
    private EventLog? guiLog;
    private string? logFolder;
    private bool polling;
    private bool closing;
    private int generation;
    private const int PageSize = 100;

    public MainForm(string? initialPath = null)
    {
        Text = "MP4 Enterprise - Structure Inspector";
        Width = 1100;
        Height = 750;
        MinimumSize = new Size(800, 550);
        BackColor = SystemColors.Control;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        toolbar.Controls.AddRange([open, cancel, export]);
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, Padding = new Padding(6) };
        header.Controls.AddRange([status, logs]);
        foreach (var (name, width) in new[] { ("Box / hierarchy", 230), ("Offset", 130), ("Declared bytes", 130), ("Available bytes", 130), ("Disposition", 180) })
            boxes.Columns.Add(name, width);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var evidenceTab = new TabPage("Selected header / explanation");
        var findingsTab = new TabPage("Findings / coverage");
        evidenceTab.Controls.Add(details);
        findingsTab.Controls.Add(findings);
        tabs.TabPages.AddRange([evidenceTab, findingsTab]);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(boxes);
        split.Panel2.Controls.Add(tabs);
        Controls.Add(split);
        Controls.Add(header);
        Controls.Add(toolbar);
        Shown += async (_, _) =>
        {
            split.SplitterDistance = Math.Max(150, split.Height * 2 / 3);
            await GuardAsync(InitializeLogAsync);
            if (initialPath is not null) await GuardAsync(() => InspectPathAsync(Path.GetFullPath(initialPath)));
        };
        open.Click += async (_, _) => await GuardAsync(OpenAsync);
        cancel.Click += async (_, _) => await GuardAsync(async () =>
        {
            if (worker is not null)
            {
                await LogAsync("cancel-clicked", "Cancellation requested.");
                await worker.SendAsync(Request("cancel"), lifetime.Token);
                cancel.Enabled = false;
                status.Text = "Cancelling; waiting for a pinned partial result...";
            }
        });
        export.Click += async (_, _) => await GuardAsync(ExportAsync);
        poll.Tick += async (_, _) => await PollAsync();
        boxes.RetrieveVirtualItem += RetrieveItem;
        boxes.SelectedIndexChanged += (_, _) => ShowSelection();
        FormClosing += OnClosing;
    }

    private async Task InitializeLogAsync()
    {
        logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mp4Enterprise", "Sessions");
        Directory.CreateDirectory(logFolder);
        var path = Path.Combine(logFolder, $"gui-{Guid.NewGuid():N}.jsonl");
        guiLog = new EventLog(new LogOptions { Path = path }, "gui");
        await LogAsync("gui-initialized", "Read-only inspection UI initialized.");
        logs.Text = $"GUI log: {path}";
    }

    private async Task OpenAsync()
    {
        if (guiLog is null || logFolder is null) throw new InvalidOperationException("Logging could not be initialized.");
        using var dialog = new OpenFileDialog { Filter = "MP4 / MOV files|*.mp4;*.mov;*.m4v|All files|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await InspectPathAsync(dialog.FileName);
    }

    private async Task InspectPathAsync(string path)
    {
        if (guiLog is null || logFolder is null) throw new InvalidOperationException("Logging could not be initialized.");
        open.Enabled = false;
        poll.Stop();
        generation++;
        if (worker is not null) { await worker.DisposeAsync(); worker = null; }
        pages.Clear();
        pendingPages.Clear();
        summary = null;
        boxes.VirtualListSize = 0;
        details.Clear();
        findings.Clear();
        export.Enabled = false;
        await LogAsync("open-requested", path);
        var jobId = Guid.NewGuid().ToString("N");
        var logPath = Path.Combine(logFolder, $"{jobId}.jsonl");
        worker = await WorkerClient.StartAsync(Path.Combine(AppContext.BaseDirectory, "worker", "Mp4Enterprise.Worker.exe"), lifetime.Token);
        await worker.SendAsync(Request("inspect") with
        {
            Job = new InspectionRequest
            {
                JobId = jobId,
                InputPath = path,
                Logging = new LogOptions { Path = logPath }
            }
        }, lifetime.Token);
        status.Text = "Inspecting headers. Payloads are not being validated.";
        logs.Text = $"Worker log: {logPath}";
        cancel.Enabled = true;
        poll.Start();
    }

    private async Task PollAsync()
    {
        if (polling || worker is null || closing) return;
        polling = true;
        try
        {
            await GuardAsync(async () =>
            {
                var response = await worker.SendAsync(Request("status"), lifetime.Token);
                if (response.Status == "running") return;
                poll.Stop();
                cancel.Enabled = false;
                open.Enabled = true;
                summary = response.Summary;
                if (summary is null) throw new IOException(response.Error ?? "Worker produced no inspection result.");
                status.Text = $"{summary.State}: {summary.StopReason} | {summary.BoxCount:N0} headers | {summary.FileSize:N0} bytes";
                findings.Text = summary.Scope + Environment.NewLine + summary.FormatEvidence + Environment.NewLine +
                    string.Join(Environment.NewLine, (response.Findings ?? []).Select(f => $"{f.RuleId} @ {f.Offset}: {f.Message}"));
                boxes.VirtualListSize = summary.BoxCount;
                export.Enabled = true;
                if (summary.BoxCount > 0) await LoadPageAsync(0, generation);
            });
        }
        finally { polling = false; }
    }

    private void RetrieveItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        var page = e.ItemIndex / PageSize;
        if (pages.TryGetValue(page, out var rows) && e.ItemIndex % PageSize < rows.Length)
        {
            var box = rows[e.ItemIndex % PageSize];
            e.Item = new ListViewItem([new string(' ', box.Depth * 2) + box.Type,
                box.Offset.ToString("N0"), box.ExtendsToEnd ? "to file EOF" : box.DeclaredSize.ToString("N0"),
                box.AvailableSize.ToString("N0"), box.Disposition]);
        }
        else
        {
            e.Item = new ListViewItem(["Loading...", "", "", "", ""]);
            if (pendingPages.Add(page))
            {
                var requestedGeneration = generation;
                BeginInvoke((Action)(async () => await LoadPageAsync(page, requestedGeneration)));
            }
        }
    }

    private async Task LoadPageAsync(int page, int requestedGeneration)
    {
        try
        {
            if (worker is null || summary is null || closing || generation != requestedGeneration) return;
            var revision = summary.RevisionId;
            var response = await worker.SendAsync(Request("page") with
            {
                RevisionId = revision,
                Offset = page * PageSize,
                Count = PageSize
            }, lifetime.Token);
            if (closing || generation != requestedGeneration || summary?.RevisionId != revision) return;
            if (pages.Count >= 8) pages.Remove(pages.Keys.First());
            pages[page] = response.Boxes?.ToArray() ?? [];
            var start = page * PageSize;
            if (start < boxes.VirtualListSize)
                boxes.RedrawItems(start, Math.Min(start + PageSize, boxes.VirtualListSize) - 1, false);
            ShowSelection();
        }
        catch (Exception ex) { if (!closing && generation == requestedGeneration) ShowError(ex); }
        finally { if (generation == requestedGeneration) pendingPages.Remove(page); }
    }

    private void ShowSelection()
    {
        if (boxes.SelectedIndices.Count == 0) return;
        var index = boxes.SelectedIndices[0];
        if (!pages.TryGetValue(index / PageSize, out var rows) || index % PageSize >= rows.Length) return;
        var item = rows[index % PageSize];
        details.Text = $"Box #{item.Index}; parent: {item.ParentIndex?.ToString() ?? "(file)"}\r\n" +
            $"Type: {item.Type} (raw FourCC: {item.TypeHex})\r\n" +
            $"Offset: {item.Offset} (0x{item.Offset:X}); header: {item.HeaderSize} bytes\r\n" +
            $"Declared size: {item.DeclaredSize}; available extent: {item.AvailableSize}\r\n" +
            $"Disposition: {item.Disposition}\r\nHeader bytes: {item.HeaderHex}\r\n\r\n" +
            "Sizes include the header. Size 1 uses an extended 64-bit size; size 0 extends to file EOF.\r\n" +
            "Only known structural containers are descended. Opaque payloads and sample tables are not validated.\r\n" +
            $"Evidence revision: {summary?.RevisionId}";
    }

    private async Task ExportAsync()
    {
        if (worker is null || summary is null) return;
        using var dialog = new SaveFileDialog { Filter = "JSON report|*.json", FileName = "inspection.json", OverwritePrompt = false };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await LogAsync("export-requested", dialog.FileName);
        await worker.SendAsync(Request("export") with { OutputPath = dialog.FileName, RevisionId = summary.RevisionId }, lifetime.Token);
        status.Text = $"Report saved: {dialog.FileName}";
    }

    private static WorkerRequest Request(string command) => new() { RequestId = Guid.NewGuid().ToString("N"), Command = command };
    private Task LogAsync(string code, string message) => guiLog?.WriteAsync("application", "info", code, message) ?? Task.CompletedTask;

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            if (!closing)
            {
                ShowError(ex);
                try { if (guiLog is not null) await guiLog.WriteAsync("application", "error", "ui-operation-failed", ex.Message); }
                catch (Exception) { logs.Text = "Logging failed. No further work should be started."; open.Enabled = false; }
            }
        }
    }

    private void ShowError(Exception ex)
    {
        poll.Stop();
        status.Text = $"Error: {ex.Message}";
        open.Enabled = true;
        cancel.Enabled = false;
    }

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (closing) return;
        e.Cancel = true;
        closing = true;
        poll.Stop();
        lifetime.Cancel();
        try
        {
            if (worker is not null) await worker.DisposeAsync();
            await LogAsync("gui-closed", "Owned worker stopped.");
        }
        catch (Exception) { }
        finally
        {
            try { if (guiLog is not null) await guiLog.DisposeAsync(); }
            catch (Exception) { }
            poll.Dispose();
            lifetime.Dispose();
            Close();
        }
    }
}
