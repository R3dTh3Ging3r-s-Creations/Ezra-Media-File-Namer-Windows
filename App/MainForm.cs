using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Ezra.App;

public sealed class MainForm : Form
{
    private readonly TextBox input = new(), output = new(), reference = new();
    private readonly ComboBox kind = new(), operation = new();
    private readonly CheckBox online = new() { Text = "Share show titles with TVmaze for lookup", Checked = false, AutoSize = true };
    private readonly CheckBox versions = new() { Text = "Keep all duplicate versions", Checked = true, AutoSize = true };
    private readonly Button scan = Button("Preview names"), apply = Button("Organize selected"), export = Button("Export preview"), cancel = Button("Cancel"), undo = Button("Undo a move…"), open = Button("Open output");
    private readonly Label summary = new() { AutoSize = true }, status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ProgressBar progress = new() { Width = 160, Height = 18 };
    private readonly DataGridView grid = new();
    private readonly Panel settings = new() { Dock = DockStyle.Fill };
    private readonly string dataDirectory = Path.Combine(AppContext.BaseDirectory, "data");
    private readonly bool persist;
    private RenamePlan? plan;
    private CancellationTokenSource? cancellation;
    private bool busy, loading, synchronizing;
    private string lastJournal = "";

    public MainForm(bool persistSettings = true)
    {
        persist = persistSettings;
        Text = "Ezra Media File Namer";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(244, 246, 249);
        MinimumSize = new Size(1060, 700);
        Size = new Size(1380, 850);
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 6 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 182));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        Controls.Add(layout);
        var header = new Panel { Dock = DockStyle.Fill };
        header.Controls.Add(new Label { Text = "Media, ready for Emby.", Font = new Font("Segoe UI Semibold", 24), AutoSize = true, Location = new Point(0, 0) });
        header.Controls.Add(new Label { Text = "Choose your folders, review the names, then organize your TV shows and movies.", AutoSize = true, ForeColor = Color.FromArgb(80, 91, 110), Location = new Point(2, 48) });
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(settings, 0, 1);
        var paths = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 3, Height = 114 };
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        AddFolder(paths, 0, "Input folder", input); AddFolder(paths, 1, "Output folder", output); AddFolder(paths, 2, "Reference library", reference);
        settings.Controls.Add(paths);
        var options = new FlowLayoutPanel { Location = new Point(0, 119), Height = 55, AutoSize = false, WrapContents = false, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Width = 1270 };
        kind.DropDownStyle = ComboBoxStyle.DropDownList; kind.Items.AddRange(["Auto · TV + movies", "TV shows", "Movies"]); kind.SelectedIndex = 0; kind.Width = 190;
        operation.DropDownStyle = ComboBoxStyle.DropDownList; operation.Items.AddRange(["Copy · keep originals", "Move · remove originals"]); operation.SelectedIndex = 0; operation.Width = 220;
        foreach (var combo in new[] { kind, operation })
        {
            combo.DrawMode = DrawMode.OwnerDrawFixed;
            combo.DrawItem += (_, e) => {
                e.DrawBackground();
                if (e.Index >= 0) TextRenderer.DrawText(e.Graphics, combo.Items[e.Index]?.ToString() ?? "", combo.Font, e.Bounds, e.ForeColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                e.DrawFocusRectangle();
            };
        }
        foreach (var control in new Control[] { kind, operation, online, versions }) { control.Margin = new Padding(0, 8, 22, 0); options.Controls.Add(control); }
        settings.Controls.Add(options);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        scan.BackColor = Color.FromArgb(30, 94, 221); scan.ForeColor = Color.White;
        toolbar.Controls.Add(scan);
        var selectAll = Button("Select ready"); var selectNone = Button("Select none");
        toolbar.Controls.Add(selectAll); toolbar.Controls.Add(selectNone);
        summary.Margin = new Padding(18, 11, 0, 0); toolbar.Controls.Add(summary);
        layout.Controls.Add(toolbar, 0, 2);
        grid.Dock = DockStyle.Fill; grid.AutoGenerateColumns = false; grid.AllowUserToAddRows = false; grid.AllowUserToDeleteRows = false;
        grid.RowHeadersVisible = false; grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect; grid.MultiSelect = true;
        grid.BackgroundColor = Color.White; grid.BorderStyle = BorderStyle.FixedSingle;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None; grid.RowTemplate.Height = 32;
        grid.ColumnHeadersHeight = 40; grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(233, 237, 244);
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 9);
        grid.DefaultCellStyle.Font = new Font("Segoe UI", 9);
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(221, 234, 255); grid.DefaultCellStyle.SelectionForeColor = Color.FromArgb(25, 35, 50);
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(249, 250, 252);
        grid.Columns.Add(new DataGridViewCheckBoxColumn { DataPropertyName = "Selected", HeaderText = "Use", Width = 44 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "Status", HeaderText = "Status", Width = 90, ReadOnly = true });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "SourcePath", HeaderText = "Current file", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 34, ReadOnly = true });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "RelativeDestination", HeaderText = "New path · editable", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 44 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "Note", HeaderText = "Notes", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 22, ReadOnly = true });
        grid.CellFormatting += (_, e) => {
            if (e.RowIndex < 0 || plan == null) return;
            if (e.ColumnIndex == 2 && e.Value is string path) { e.Value = Path.GetRelativePath(plan.InputRoot, path); e.FormattingApplied = true; }
            if (e.ColumnIndex == 1 && e.Value is string text && text != "Ready") e.CellStyle!.ForeColor = Color.FromArgb(155, 86, 12);
        };
        grid.CellToolTipTextNeeded += (_, e) => { if (e.RowIndex >= 0 && grid.Rows[e.RowIndex].DataBoundItem is PlanItem item) e.ToolTipText = item.SourcePath + "\n→ " + item.RelativeDestination + "\n" + item.Note; };
        grid.CurrentCellDirtyStateChanged += (_, _) => { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        grid.CellValueChanged += (_, e) => {
            if (!synchronizing && plan != null && e.RowIndex >= 0 && grid.Rows[e.RowIndex].DataBoundItem is PlanItem item)
            {
                synchronizing = true;
                try {
                    if (e.ColumnIndex == 0) PlanEditing.SetSelected(plan, item, item.Selected);
                    if (e.ColumnIndex == 3) PlanEditing.ChangeDestination(plan, item, item.RelativeDestination);
                    grid.Refresh();
                } finally { synchronizing = false; }
            }
            UpdateSummary();
        };
        layout.Controls.Add(grid, 0, 3);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0), WrapContents = false };
        apply.BackColor = Color.FromArgb(30, 94, 221); apply.ForeColor = Color.White;
        foreach (var button in new[] { apply, export, open, undo, cancel }) actions.Controls.Add(button);
        cancel.Enabled = false; apply.Enabled = false; export.Enabled = false;
        layout.Controls.Add(actions, 0, 4);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 218));
        footer.Controls.Add(status, 0, 0); footer.Controls.Add(progress, 1, 0);
        var attribution = new LinkLabel { Text = "TV data: TVmaze · CC BY-SA", AutoSize = true, Anchor = AnchorStyles.Right };
        attribution.LinkClicked += (_, _) => OpenPath("https://www.tvmaze.com/api"); footer.Controls.Add(attribution, 2, 0);
        layout.Controls.Add(footer, 0, 5);
        scan.Click += async (_, _) => await ScanAsync();
        apply.Click += async (_, _) => await ApplyAsync();
        export.Click += (_, _) => Export();
        open.Click += (_, _) => { if (Directory.Exists(plan?.OutputRoot ?? output.Text)) OpenPath(plan?.OutputRoot ?? output.Text); else MessageBox.Show(this, "The output folder will be created when you organize files."); };
        undo.Click += async (_, _) => await UndoAsync();
        cancel.Click += (_, _) => { cancellation?.Cancel(); status.Text = "Cancelling safely…"; };
        selectAll.Click += (_, _) => SelectRows(true); selectNone.Click += (_, _) => SelectRows(false);
        foreach (var textbox in new[] { input, output, reference }) textbox.TextChanged += (_, _) => InvalidatePreview();
        kind.SelectedIndexChanged += (_, _) => InvalidatePreview(); online.CheckedChanged += (_, _) => InvalidatePreview(); versions.CheckedChanged += (_, _) => InvalidatePreview();
        FormClosing += (_, e) => { if (busy) { e.Cancel = true; cancellation?.Cancel(); status.Text = "Cancelling safely. Close the window after the operation stops."; } else SaveSettings(); };
        loading = true;
        var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Media");
        input.Text = Path.Combine(media, "Shows"); output.Text = Path.Combine(media, "Ready"); reference.Text = "";
        if (persist) LoadSettings();
        loading = false;
        status.Text = "Preview reads filenames. Organize applies only the selected rows.";
    }

    public void LoadPreview(RenamePlan value)
    {
        loading = true; input.Text = value.InputRoot; output.Text = value.OutputRoot; loading = false;
        plan = value;
        grid.DataSource = new BindingList<PlanItem>(value.Items);
        apply.Enabled = export.Enabled = true;
        UpdateSummary();
    }
    private async Task ScanAsync()
    {
        var source = input.Text.Trim(); var destination = output.Text.Trim(); var library = reference.Text.Trim();
        var mediaKind = (MediaKind)kind.SelectedIndex; var useOnline = online.Checked; var keepVersions = versions.Checked;
        SetBusy(true); plan = null; grid.DataSource = null;
        try {
            var reporter = new Progress<string>(message => status.Text = message);
            var created = await Task.Run(() => Catalog.CreatePlanAsync(source, destination, mediaKind, library, useOnline, keepVersions, reporter, cancellation!.Token));
            LoadPreview(created);
            status.Text = created.Warnings.Count == 0 ? "Review the new paths. Double-click a new path to edit it; unchecked files stay in the input." : string.Join(" | ", created.Warnings);
            SaveSettings();
        } catch (OperationCanceledException) { status.Text = "Preview cancelled."; }
        catch (Exception e) { ShowError(e); }
        finally { SetBusy(false); }
    }
    private async Task ApplyAsync()
    {
        grid.EndEdit();
        if (plan == null) return;
        var errors = Transfer.Validate(plan);
        if (errors.Count > 0) { MessageBox.Show(this, string.Join("\n", errors.Take(12)), "Fix the preview first", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        int count = plan.Items.Count(i => i.Selected);
        if (count == 0) return;
        var mode = operation.SelectedIndex == 0 ? TransferMode.Copy : TransferMode.Move;
        if (MessageBox.Show(this, $"{mode} {count} selected files into:\n{plan.OutputRoot}\n\n" + (mode == TransferMode.Move ? "Original paths will be removed after each successful move. A move log supports undo." : "Original files will remain in the input folder."), "Organize files", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        SetBusy(true);
        try {
            Directory.CreateDirectory(dataDirectory);
            Catalog.SavePlan(plan, Path.Combine(dataDirectory, "last-plan.json"));
            var reporter = new Progress<TransferProgress>(Report);
            var result = await Task.Run(() => Transfer.RunAsync(plan, mode, Path.Combine(dataDirectory, "runs"), reporter, cancellation!.Token));
            lastJournal = result.JournalPath;
            status.Text = $"{result.Completed} files completed." + (result.Cancelled ? " Cancelled safely." : "") + (result.Errors.Count > 0 ? " " + string.Join(" | ", result.Errors) : " Log: " + result.JournalPath);
            if (result.Errors.Count > 0) MessageBox.Show(this, string.Join("\n", result.Errors), "Operation stopped", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            // A consumed preview is stale even when only some rows completed. Scan again to resume.
            plan = null; grid.DataSource = null; summary.Text = "Preview again to see remaining files.";
        } catch (Exception e) { ShowError(e); }
        finally { SetBusy(false); }
    }
    private async Task UndoAsync()
    {
        using var dialog = new OpenFileDialog { Title = "Choose the move log to undo", Filter = "Operation logs (*.jsonl)|*.jsonl|All files|*.*", InitialDirectory = Path.Combine(dataDirectory, "runs"), FileName = lastJournal };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, "Restore the moved files to their original paths? Existing files will not be overwritten.", "Undo move", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        SetBusy(true);
        try {
            var reporter = new Progress<TransferProgress>(Report);
            var result = await Task.Run(() => Transfer.UndoAsync(dialog.FileName, reporter, cancellation!.Token));
            status.Text = $"Restored {result.Completed} files. " + string.Join(" | ", result.Errors);
            if (result.Errors.Count > 0) MessageBox.Show(this, string.Join("\n", result.Errors), "Undo results");
            plan = null; grid.DataSource = null;
        } catch (Exception e) { ShowError(e); }
        finally { SetBusy(false); }
    }
    private void Export()
    {
        if (plan == null) return;
        grid.EndEdit();
        using var dialog = new SaveFileDialog { Filter = "CSV preview (*.csv)|*.csv", FileName = "media-preview.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var jsonPath = Path.ChangeExtension(dialog.FileName, ".json");
        if (File.Exists(jsonPath) && MessageBox.Show(this, $"Also replace the existing JSON plan?\n{jsonPath}", "Export preview", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        try { Catalog.ExportCsv(plan, dialog.FileName); Catalog.SavePlan(plan, Path.ChangeExtension(dialog.FileName, ".json")); status.Text = "Saved CSV preview and JSON plan."; } catch (Exception e) { ShowError(e); }
    }
    private void SelectRows(bool value)
    {
        if (busy || plan == null) return;
        foreach (var item in plan.Items) item.Selected = value && item.Status is "Ready" or "Version";
        grid.Refresh(); UpdateSummary();
    }
    private void UpdateSummary()
    {
        if (plan == null) return;
        var selected = plan.Items.Where(i => i.Selected).ToList();
        summary.Text = $"{selected.Count} selected · {selected.Sum(i => i.Size) / 1073741824.0:0.0} GB · {plan.Items.Count(i => !i.Selected)} left in input";
    }
    private void InvalidatePreview()
    {
        if (loading || busy) return;
        plan = null; grid.DataSource = null; apply.Enabled = export.Enabled = false;
        summary.Text = ""; status.Text = "Folder or naming options changed. Preview again.";
    }
    private void SetBusy(bool value)
    {
        busy = value; settings.Enabled = scan.Enabled = undo.Enabled = open.Enabled = !value; grid.Enabled = !value;
        apply.Enabled = export.Enabled = !value && plan != null; cancel.Enabled = value;
        if (value) { cancellation?.Dispose(); cancellation = new CancellationTokenSource(); progress.Style = ProgressBarStyle.Marquee; }
        else progress.Style = ProgressBarStyle.Blocks;
    }
    private void Report(TransferProgress p) { progress.Style = ProgressBarStyle.Blocks; progress.Maximum = Math.Max(p.Total, 1); progress.Value = Math.Clamp(p.Completed, 0, progress.Maximum); status.Text = p.Message; }
    private void ShowError(Exception e) { status.Text = e.Message; MessageBox.Show(this, e.Message, "Media File Namer", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    private static void OpenPath(string path) { try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { } }
    private static Button Button(string text) => new() { Text = text, AutoSize = true, Height = 34, Padding = new Padding(10, 3, 10, 3), FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 10, 0), BackColor = Color.White };
    private static void AddFolder(TableLayoutPanel panel, int row, string label, TextBox box)
    {
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 7, 0, 0) }, 0, row);
        box.Dock = DockStyle.Fill; box.Margin = new Padding(0, 3, 10, 4); panel.Controls.Add(box, 1, row);
        var browse = Button("Browse…"); browse.Dock = DockStyle.Fill; browse.Margin = new Padding(0, 1, 0, 4);
        browse.Click += (_, _) => { using var dialog = new FolderBrowserDialog { SelectedPath = box.Text, ShowNewFolderButton = true }; if (dialog.ShowDialog() == DialogResult.OK) box.Text = dialog.SelectedPath; };
        panel.Controls.Add(browse, 2, row);
    }
    private void LoadSettings()
    {
        try { var s = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(dataDirectory, "settings.json"))); if (s == null) return; input.Text = s.Input; output.Text = s.Output; reference.Text = s.Reference; online.Checked = s.Online; versions.Checked = s.Versions; kind.SelectedIndex = Math.Clamp(s.Kind, 0, 2); operation.SelectedIndex = Math.Clamp(s.Operation, 0, 1); } catch { }
    }
    private void SaveSettings()
    {
        if (!persist) return;
        try { Directory.CreateDirectory(dataDirectory); File.WriteAllText(Path.Combine(dataDirectory, "settings.json"), JsonSerializer.Serialize(new Preferences(input.Text, output.Text, reference.Text, online.Checked, versions.Checked, kind.SelectedIndex, operation.SelectedIndex))); } catch { }
    }
    private sealed record Preferences(string Input, string Output, string Reference, bool Online, bool Versions, int Kind, int Operation);
}
