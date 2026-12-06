using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.WinForms;

internal sealed class MainForm : Form
{
    private readonly Button open = new() { Text = "Open...", AutoSize = true };
    private readonly Button cancel = new() { Text = "Cancel", Enabled = false, AutoSize = true };
    private readonly Button export = new() { Text = "Export report...", Enabled = false, AutoSize = true };
    private readonly ComboBox view = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Enabled = false };
    // A button with a menu, not a second combo box: external checks are an explicit choice per session, off by default.
    private readonly Button external = new() { Text = "External checks: none", AutoSize = true };
    private readonly ContextMenuStrip externalMenu = new();
    private readonly Label status = new() { AutoSize = true, Text = "Read-only MP4 sample/header analysis. No repair. Nothing is decoded unless an external check is selected." };
    private readonly Label logs = new() { AutoSize = true };
    private readonly ListView outline = new() { Dock = DockStyle.Fill, View = View.Details, VirtualMode = true, FullRowSelect = true, HideSelection = false };
    private readonly ListView fields = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false };
    private readonly TextBox explanation = new() { Dock = DockStyle.Bottom, Height = 90, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label selectedTitle = new() { AutoSize = true };
    private readonly Button previous = new() { Text = "Previous fields", AutoSize = true, Enabled = false };
    private readonly Button next = new() { Text = "More fields", AutoSize = true, Enabled = false };
    private readonly Button subject = new() { Text = "Go to finding subject", AutoSize = true, Enabled = false };
    private readonly NumericUpDown tableStart = new() { Maximum = 100_000_000, Width = 100 };
    private readonly Button tableGo = new() { Text = "Table from row", AutoSize = true };
    private readonly Dictionary<int, OutlineRowDto[]> pages = new();
    private readonly HashSet<int> pendingPages = [];
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 500 };
    private readonly CancellationTokenSource lifetime = new();
    private WorkerClient? worker;
    private InspectionSummary? summary;
    private EventLog? guiLog;
    private string? logFolder;
    private OutlinePageDto? outlineState;
    private DetailsDto? details;
    private string activeView = "media";
    private bool polling, closing, changingView;
    private int generation, selectionGeneration;
    private const int PageSize = 100;
    private int externalMode;
    private string? ffmpegFolder;

    private static readonly (string Label, ProbeMode Probe, DecodeMode Decode)[] ExternalModes =
    [
        ("none", ProbeMode.Off, DecodeMode.Off),
        ("FFprobe streams", ProbeMode.Streams, DecodeMode.Off),
        ("FFprobe packets", ProbeMode.Packets, DecodeMode.Off),
        ("FFprobe packets + sampled FFmpeg decode", ProbeMode.Packets, DecodeMode.Sampled),
        ("FFprobe packets + full FFmpeg decode", ProbeMode.Packets, DecodeMode.Full)
    ];

    private static string FfmpegFolderFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mp4Enterprise", "ffmpeg-folder.txt");

    public MainForm(string? initialPath = null)
    {
        Text = "MP4 Enterprise - Media Inspector";
        Width = 1200;
        Height = 820;
        MinimumSize = new Size(850, 600);
        BackColor = SystemColors.Control;
        view.Items.AddRange(["media", "gop", "boxes", "findings"]);
        view.SelectedIndex = 0;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        toolbar.Controls.AddRange([open, cancel, export, view, external]);
        ffmpegFolder = ReadFfmpegFolder();
        external.Click += (_, _) => ShowExternalMenu();
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, Padding = new Padding(6) };
        header.Controls.AddRange([status, logs]);
        foreach (var (name, width) in new[] { ("Hierarchy (double-click to expand)", 300), ("Time", 130), ("Offset", 130), ("Bytes", 110), ("Information", 430) })
            outline.Columns.Add(name, width);
        foreach (var (name, width) in new[] { ("Field", 300), ("Value", 220), ("Meaning", 550) })
            fields.Columns.Add(name, width);
        var detailTools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        detailTools.Controls.AddRange([previous, next, subject, tableGo, tableStart, selectedTitle]);
        var lower = new Panel { Dock = DockStyle.Fill };
        lower.Controls.Add(fields);
        lower.Controls.Add(explanation);
        lower.Controls.Add(detailTools);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(outline);
        split.Panel2.Controls.Add(lower);
        Controls.Add(split);
        Controls.Add(header);
        Controls.Add(toolbar);
        Shown += async (_, _) =>
        {
            split.SplitterDistance = Math.Max(150, split.Height / 2);
            await GuardAsync(InitializeLogAsync);
            if (initialPath is not null) await GuardAsync(() => InspectPathAsync(Path.GetFullPath(initialPath)));
        };
        open.Click += async (_, _) => await GuardAsync(OpenAsync);
        cancel.Click += async (_, _) => await GuardAsync(async () =>
        {
            if (worker is null) return;
            await LogAsync("cancel-clicked", "Cancellation requested.");
            await worker.SendAsync(Request("cancel"), lifetime.Token);
            cancel.Enabled = false;
            status.Text = "Cancelling...";
        });
        export.Click += async (_, _) => await GuardAsync(ExportAsync);
        view.SelectedIndexChanged += async (_, _) =>
        {
            if (!changingView && summary is not null)
                await GuardAsync(() => OpenViewAsync(view.SelectedItem?.ToString() ?? "media"));
        };
        poll.Tick += async (_, _) => await PollAsync();
        outline.RetrieveVirtualItem += RetrieveItem;
        outline.SelectedIndexChanged += async (_, _) => await GuardAsync(ShowSelectionAsync);
        outline.DoubleClick += async (_, _) => await GuardAsync(ToggleAsync);
        outline.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = true; await GuardAsync(ToggleAsync); }
        };
        fields.SelectedIndexChanged += (_, _) => ShowFieldHelp();
        previous.Click += async (_, _) => await GuardAsync(() => LoadDetailsAsync(details?.Key, Math.Max(0, (details?.FirstField ?? 0) - 200)));
        next.Click += async (_, _) => await GuardAsync(() => LoadDetailsAsync(details?.Key, (details?.FirstField ?? 0) + (details?.Fields.Count ?? 0)));
        tableGo.Click += async (_, _) => await GuardAsync(() => LoadDetailsAsync(details?.Key, 0));
        subject.Click += async (_, _) => await GuardAsync(LocateSubjectAsync);
        FormClosing += OnClosing;
    }

    private async Task InitializeLogAsync()
    {
        logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mp4Enterprise", "Sessions");
        Directory.CreateDirectory(logFolder);
        var path = Path.Combine(logFolder, $"gui-{Guid.NewGuid():N}.jsonl");
        guiLog = new EventLog(new LogOptions { Path = path }, "gui");
        await LogAsync("gui-initialized", "Read-only media inspection UI initialized.");
        logs.Text = $"GUI log: {path}";
    }

    private void ShowExternalMenu()
    {
        externalMenu.Items.Clear();
        for (var i = 0; i < ExternalModes.Length; i++)
        {
            var mode = i;
            externalMenu.Items.Add(new ToolStripMenuItem(ExternalModes[i].Label, null, (_, _) => SelectExternalMode(mode)) { Checked = i == externalMode });
        }
        externalMenu.Items.Add(new ToolStripSeparator());
        externalMenu.Items.Add(new ToolStripMenuItem("FFmpeg folder...", null, (_, _) => ChooseFfmpegFolder()));
        externalMenu.Items.Add(new ToolStripMenuItem(ffmpegFolder is null ? "No FFmpeg folder chosen; nothing is searched for" : "Folder: " + ffmpegFolder) { Enabled = false });
        externalMenu.Items.Add(new ToolStripMenuItem("Applies to the next file you open. A decode without errors is not proof of an undamaged file.") { Enabled = false });
        externalMenu.Show(external, new Point(0, external.Height));
    }

    private void SelectExternalMode(int mode)
    {
        if (mode != 0 && !HasTools(mode) && (!ChooseFfmpegFolder() || !HasTools(mode)))
        {
            MessageBox.Show(this, "That check needs ffprobe.exe" + (ExternalModes[mode].Decode == DecodeMode.Off ? "" : " and ffmpeg.exe") +
                " in the chosen FFmpeg folder. External checks stay off.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            mode = 0;
        }
        externalMode = mode;
        external.Text = "External checks: " + ExternalModes[mode].Label;
    }

    private bool HasTools(int mode) => ffmpegFolder is not null && File.Exists(Path.Combine(ffmpegFolder, "ffprobe.exe")) &&
        (ExternalModes[mode].Decode == DecodeMode.Off || File.Exists(Path.Combine(ffmpegFolder, "ffmpeg.exe")));

    private bool ChooseFfmpegFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Folder that contains ffprobe.exe and ffmpeg.exe", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (ffmpegFolder is not null) dialog.SelectedPath = ffmpegFolder;
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        try
        {
            // The worker accepts tools on local drive-letter paths only; say so here instead of failing the next analysis.
            InspectionRequest.RequireAbsolute(Path.Combine(dialog.SelectedPath, "ffprobe.exe"));
        }
        catch (ArgumentException exception)
        {
            MessageBox.Show(this, exception.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        ffmpegFolder = dialog.SelectedPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FfmpegFolderFile)!);
            File.WriteAllText(FfmpegFolderFile, ffmpegFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still holds for this session.
        }
        return true;
    }

    private static string? ReadFfmpegFolder()
    {
        try
        {
            if (!File.Exists(FfmpegFolderFile)) return null;
            var folder = File.ReadAllText(FfmpegFolderFile).Trim();
            return folder.Length is > 0 and < 1024 && Path.IsPathFullyQualified(folder) ? folder : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The external checks of the next analysis, or null. Only the two executables of the chosen folder are named; nothing is searched for.</summary>
    private ExternalToolOptions? ExternalOptions()
    {
        var (_, probe, decode) = ExternalModes[externalMode];
        if (externalMode == 0 || ffmpegFolder is null) return null;
        return new ExternalToolOptions
        {
            Probe = probe,
            Decode = decode,
            Ffprobe = new ToolPathOptions { Path = Path.Combine(ffmpegFolder, "ffprobe.exe") },
            Ffmpeg = decode == DecodeMode.Off ? null : new ToolPathOptions { Path = Path.Combine(ffmpegFolder, "ffmpeg.exe") }
        };
    }

    private async Task OpenAsync()
    {
        using var dialog = new OpenFileDialog { Filter = "MP4 / MOV files|*.mp4;*.mov;*.m4v;*.m4a|All files|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) await InspectPathAsync(dialog.FileName);
    }

    private async Task InspectPathAsync(string path)
    {
        if (guiLog is null || logFolder is null) throw new InvalidOperationException("Logging could not be initialized.");
        open.Enabled = false;
        view.Enabled = export.Enabled = false;
        poll.Stop();
        generation++;
        selectionGeneration++;
        if (worker is not null) { await worker.DisposeAsync(); worker = null; }
        ClearRows();
        fields.Items.Clear();
        explanation.Clear();
        summary = null;
        details = null;
        outlineState = null;
        await LogAsync("open-requested", path);
        var externalTools = ExternalOptions();
        if (externalTools is not null) await LogAsync("external-checks-requested", $"probe {externalTools.Probe}, decode {externalTools.Decode}, tools in {ffmpegFolder}");
        var jobId = Guid.NewGuid().ToString("N");
        var logPath = Path.Combine(logFolder, $"{jobId}.jsonl");
        worker = await WorkerClient.StartAsync(Path.Combine(AppContext.BaseDirectory, "worker", "Mp4Enterprise.Worker.exe"), lifetime.Token);
        await worker.SendAsync(Request("open") with
        {
            Job = new InspectionRequest { JobId = jobId, InputPath = path, Logging = new LogOptions { Path = logPath }, ExternalTools = externalTools }
        }, lifetime.Token);
        status.Text = "Analyzing container, timing and compressed headers..." + (externalTools is null ? "" : " External checks run after that.");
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
                if (response.Status == "running")
                {
                    if (response.Progress is { } p) status.Text = $"{p.Stage}: {p.Message} {p.Fraction:P0}";
                    return;
                }
                poll.Stop();
                cancel.Enabled = false;
                open.Enabled = true;
                summary = response.Summary;
                if (summary is null) { status.Text = response.Error ?? response.Status; return; }
                status.Text = $"{summary.State}: {summary.BoxCount:N0} boxes | {summary.SampleCount:N0} samples | " +
                    $"{summary.Errors:N0} errors, {summary.Warnings:N0} warnings. Coverage and limitations: select the file.";
                view.Enabled = export.Enabled = true;
                await OpenViewAsync(activeView);
                await LoadDetailsAsync("file", 0);
            });
        }
        finally { polling = false; }
    }

    private async Task OpenViewAsync(string name)
    {
        if (worker is null || summary is null) return;
        generation++;
        activeView = name;
        ClearRows();
        outlineState = null;
        var response = await worker.SendAsync(Query("outline.open"), lifetime.Token);
        if (response.Outline is { } page) ApplyPage(page);
        await LogAsync("view-opened", name);
    }

    private void ClearRows()
    {
        outline.VirtualListSize = 0;
        pages.Clear();
        pendingPages.Clear();
        ClearDetails();
    }

    private void ApplyPage(OutlinePageDto page)
    {
        if (outlineState?.Version != page.Version) ClearRows();
        outlineState = page;
        if (pages.Count >= 8) pages.Remove(pages.Keys.First());
        if (page.Rows.Count > 0) pages[(int)(page.FirstRow / PageSize)] = page.Rows.ToArray();
        outline.VirtualListSize = (int)Math.Min(int.MaxValue, page.TotalRows);
        outline.Invalidate();
    }

    private void RetrieveItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (RowAt(e.ItemIndex) is { } row)
        {
            var prefix = new string(' ', row.Depth * 2) + (row.Expandable ? row.Expanded ? "- " : "+ " : "  ");
            e.Item = new ListViewItem([prefix + row.Label, row.Time, row.Offset, row.Size,
                (row.Mark is { } mark ? mark + ": " : "") + row.Info]);
        }
        else
        {
            e.Item = new ListViewItem(["Loading...", "", "", "", ""]);
            var page = e.ItemIndex / PageSize;
            if (pendingPages.Add(page))
            {
                var expected = generation;
                BeginInvoke((Action)(async () => await LoadPageAsync(page, expected)));
            }
        }
    }

    private OutlineRowDto? RowAt(int index) => pages.TryGetValue(index / PageSize, out var rows)
        && index % PageSize < rows.Length ? rows[index % PageSize] : null;

    private async Task LoadPageAsync(int page, int expected)
    {
        try
        {
            if (worker is null || summary is null || outlineState is null || closing || generation != expected) return;
            var version = outlineState.Version;
            var response = await worker.SendAsync(Query("outline.rows") with { Offset = (long)page * PageSize }, lifetime.Token);
            if (closing || generation != expected || outlineState?.Version != version) return;
            if (response.Outline is { } rows)
            {
                ApplyPage(rows);
                await ShowSelectionAsync();
            }
        }
        catch (Exception ex) { if (!closing && generation == expected) ShowError(ex); }
        finally { if (generation == expected) pendingPages.Remove(page); }
    }

    private async Task ShowSelectionAsync()
    {
        if (outline.SelectedIndices.Count == 0) { ClearDetails(); return; }
        var row = RowAt(outline.SelectedIndices[0]);
        if (row is null) { ClearDetails(); return; }
        tableStart.Value = 0;
        await LoadDetailsAsync(row.Key, 0);
    }

    private void ClearDetails()
    {
        selectionGeneration++;
        details = null;
        fields.Items.Clear();
        explanation.Clear();
        selectedTitle.Text = "";
        previous.Enabled = next.Enabled = subject.Enabled = false;
    }

    private async Task ToggleAsync()
    {
        if (worker is null || outline.SelectedIndices.Count == 0) return;
        var row = RowAt(outline.SelectedIndices[0]);
        if (row is null || !row.Expandable) return;
        var response = await worker.SendAsync(Query("outline.toggle") with
        {
            Key = row.Key,
            Offset = row.Index / PageSize * PageSize
        }, lifetime.Token);
        generation++;
        if (response.Outline is { } page) ApplyPage(page);
        await ShowSelectionAsync();
    }

    private async Task LoadDetailsAsync(string? key, int offset)
    {
        if (worker is null || summary is null || key is null) return;
        var expected = ++selectionGeneration;
        var response = await worker.SendAsync(Query("details") with
        {
            Key = key,
            Offset = (long)tableStart.Value,
            FieldOffset = offset,
            Count = 200
        }, lifetime.Token);
        if (closing || expected != selectionGeneration || response.Details is not { } page) return;
        details = page;
        fields.BeginUpdate();
        try
        {
            fields.Items.Clear();
            foreach (var field in page.Fields)
                fields.Items.Add(new ListViewItem([new string(' ', Math.Min(64, field.Depth) * 2) + field.Name,
                    field.Value, (field.Mark is { } mark ? mark + ": " : "") + field.Meaning])
                { Tag = field });
        }
        finally { fields.EndUpdate(); }
        selectedTitle.Text = $"{page.Title} ({page.Key}, {page.Status}); fields {page.FirstField + 1}-{page.FirstField + page.Fields.Count}/{page.TotalFields}";
        previous.Enabled = page.FirstField > 0;
        next.Enabled = page.FirstField + page.Fields.Count < page.TotalFields;
        subject.Enabled = page.Subject is not null;
        explanation.Text = page.StatusText + Environment.NewLine + page.Help?.Summary + Environment.NewLine + page.Help?.Detail;
        if (page.FindingsOmitted > 0)
            explanation.AppendText($"{Environment.NewLine}{page.FindingsOmitted:N0} related finding examples omitted from this page; use the Findings view or exported report.");
    }

    private void ShowFieldHelp()
    {
        if (fields.SelectedItems.Count == 0 || fields.SelectedItems[0].Tag is not FieldDto field) return;
        explanation.Text = $"{field.Path} | offset {field.Offset}; {field.Length} bytes; bits {field.BitStart}:{field.BitLength}\r\n" +
            field.Meaning + "\r\n" + field.Help?.Summary + "\r\n" + field.Help?.Detail + "\r\n" + field.Help?.Source;
    }

    private async Task LocateSubjectAsync()
    {
        if (worker is null || details?.Subject is not { } key) return;
        var destination = key.StartsWith("box:", StringComparison.Ordinal) || key.StartsWith("gap:", StringComparison.Ordinal) ? "boxes" : "media";
        changingView = true;
        try { view.SelectedItem = destination; }
        finally { changingView = false; }
        await OpenViewAsync(destination);
        var response = await worker.SendAsync(Query("outline.locate") with { Key = key }, lifetime.Token);
        generation++;
        if (response.Outline is not { } page) return;
        ApplyPage(page);
        if (page.SelectedRow >= 0 && page.SelectedRow < outline.VirtualListSize)
        {
            outline.SelectedIndices.Clear();
            outline.SelectedIndices.Add((int)page.SelectedRow);
            outline.EnsureVisible((int)page.SelectedRow);
        }
    }

    private async Task ExportAsync()
    {
        if (worker is null || summary is null) return;
        using var dialog = new SaveFileDialog { Filter = "JSON report|*.json", FileName = "inspection.json", OverwritePrompt = false };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await LogAsync("export-requested", dialog.FileName);
        await worker.SendAsync(Query("report.export") with { OutputPath = dialog.FileName }, lifetime.Token);
        status.Text = $"Report saved: {dialog.FileName}";
    }

    private static WorkerRequest Request(string command) => new() { RequestId = Guid.NewGuid().ToString("N"), Command = command };
    private WorkerRequest Query(string command) => Request(command) with
    {
        RevisionId = summary?.RevisionId,
        View = activeView,
        ViewVersion = outlineState?.Version ?? 0,
        Count = PageSize
    };
    private Task LogAsync(string code, string message) => guiLog?.WriteAsync("application", "info", code, message) ?? Task.CompletedTask;

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            if (closing) return;
            ShowError(ex);
            try { if (guiLog is not null) await guiLog.WriteAsync("application", "error", "ui-operation-failed", ex.Message); }
            catch (Exception) { logs.Text = "Logging failed. No further work should be started."; open.Enabled = false; }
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
