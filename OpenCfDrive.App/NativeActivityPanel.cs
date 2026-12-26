using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>Settings owns all commands. The flyout projects only its current status and evidence.</summary>
internal sealed class NativeActivityPanel : Form
{
    private readonly Label _title;
    private readonly Label _status;
    private readonly Button _pause;
    private readonly Button _folder;
    private readonly Button _cancel;
    private readonly Button _history;
    private readonly ProgressBar _overall = new() { Dock = DockStyle.Top, Height = 5, Maximum = 1000,
        AccessibleName = "Batch transfer progress", Margin = new Padding(14, 0, 14, 6) };
    private readonly Label _empty;
    private readonly TransferListBox _activity = new() { Dock = DockStyle.Fill };
    private readonly Font _heading;
    private readonly ToolTip _tips = new();
    private long _lastHide = -1000;
    private readonly Action<string> _command;

    internal NativeActivityPanel(Action<string> command, Action<ActivityEvent>? inspect = null)
    {
        _command = command;
        Text = "Native sync panel";
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Theme.Card;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Padding = new(1);
        _heading = Theme.Heading(Font);
        _title = Theme.Heading("Koofr Native", _heading);
        _status = Theme.Text();
        _status.UseMnemonic = false;
        _empty = Theme.Text("Scan and review the samples in Settings to begin.");
        _empty.TextAlign = ContentAlignment.MiddleCenter;
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) },
            RowStyles = { new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.Percent, 100), new RowStyle(SizeType.AutoSize) }
        };
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize) }
        };
        _title.Margin = new(12, 8, 0, 2);
        _status.Margin = new(14, 0, 14, 12);
        top.Controls.Add(_title, 0, 0);
        var settings = new GlyphButton("Settings", Theme.SettingsGlyph, false) { AutoSize = true };
        _tips.SetToolTip(settings, "Settings");
        settings.Click += (_, _) => Dispatch("settings");
        top.Controls.Add(settings, 1, 0);
        body.Controls.Add(top, 0, 0);
        body.Controls.Add(_status, 0, 1);
        body.Controls.Add(_overall, 0, 2);
        var rows = new Panel { Dock = DockStyle.Fill };
        rows.Controls.AddRange([_activity, _empty]);
        _activity.Chosen += transfer =>
        {
            if (transfer.Activity is { } entry && inspect != null) { Hide(); inspect(entry); }
            else Dispatch(transfer.Activity == null ? "local" : "history");
        };
        body.Controls.Add(rows, 0, 3);
        Button Quick(string label)
        {
            var b = Theme.Button(label);
            b.MinimumSize = Size.Empty;
            b.Padding = new(6, 3, 6, 3);
            return b;
        }
        _folder = Quick("Folder");
        _folder.Click += (_, _) => Dispatch("local");
        _pause = Quick("Pause");
        _pause.Click += (_, _) => Dispatch((string)_pause.Tag!);
        _history = Quick("All activity");
        _history.Click += (_, _) => Dispatch((string)_history.Tag!);
        _cancel = Quick("Cancel");
        _cancel.Click += (_, _) => Dispatch("cancel");
        _tips.SetToolTip(_cancel, "Cancel the active copy and pause. Pending work is kept.");
        var bottom = Theme.ButtonRow(_folder, _pause, _cancel, _history);
        bottom.Padding = new(10, 4, 0, 6);
        bottom.BackColor = Theme.Page;
        body.Controls.Add(bottom, 0, 4);
        Controls.Add(body);
    }

    internal static string BatchSummary(DesktopProgress? snapshot)
    {
        if (snapshot is not { Remaining: > 0, RemainingBytes: >= 0 } p) return "";
        var text = $"{p.Remaining:N0} {(p.Remaining == 1 ? "file" : "files")} left  ·  {MainForm.FormatBytes(p.RemainingBytes)}";
        // Only estimate while bytes are actually moving. Never count an
        // adopted file as transferred or turn verification into a time estimate.
        if (!p.Active || p.Paused || p.Blocked || p.Speed <= 0 || p.RemainingBytes == 0) return text;
        var seconds = (long)Math.Ceiling((double)p.RemainingBytes / p.Speed);
        if (seconds is <= 0 or > 86400) return text;
        var eta = seconds switch
        {
            < 60 => $"{seconds} s",
            < 3600 => $"{(seconds + 59) / 60} min",
            _ => $"{seconds / 3600d:0.#} h"
        };
        return $"{text}  ·  ~{eta}";
    }

    internal static bool NeedsAttention(string message, DesktopProgress? snapshot) =>
        snapshot?.Blocked == true || message.StartsWith("Blocked", StringComparison.Ordinal) ||
        message.StartsWith("Needs attention", StringComparison.Ordinal) ||
        message.StartsWith("Paused", StringComparison.Ordinal) && !message.StartsWith("Paused by you", StringComparison.Ordinal);

    internal void Display(string message, IReadOnlyList<ActivityEvent> rows, bool connected, bool busy,
        DesktopProgress? progress = null, bool reviewed = false)
    {
        var attention = NeedsAttention(message, progress);
        var paused = connected && !attention && (progress?.Paused == true || message.StartsWith("Paused by you", StringComparison.Ordinal));
        if (!connected || paused || attention) progress = null;
        var active = connected && !attention && !paused && progress is { Active: true };
        var summary = attention ? ReviewHint(message) : BatchSummary(progress);
        _status.Text = summary.Length == 0 ? message : message + Environment.NewLine + summary;
        _overall.Visible = progress is { Remaining: > 0, TotalBytes: > 0 } && progress.RemainingBytes <= progress.TotalBytes;
        if (progress is { TotalBytes: > 0 })
            _overall.Value = (int)Math.Clamp((progress.TotalBytes - progress.RemainingBytes) / (double)progress.TotalBytes * _overall.Maximum, 0, _overall.Maximum);
        _status.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText :
            paused ? Theme.Busy : attention ? Theme.Problem : !connected || busy ? Theme.Subtle : SystemColors.ControlText;
        _title.Text = "Native Lab   ·   " + (paused ? "Paused" : attention ? "Review" : active ? "Syncing" : busy ? "Working" :
            connected ? reviewed ? "Monitoring" : "Synthetic catalog" : "Stopped");
        AccessibleName = $"{_title.Text}. {_status.Text}";
        _pause.Enabled = !busy;
        _pause.Text = !connected ? "Start" : paused ? "Resume" : "Pause";
        _pause.Tag = !connected ? "start" : paused ? "resume" : "pause";
        _history.Text = attention ? "Review issues" : "All activity";
        _history.Tag = attention ? "review" : "history";
        _folder.Enabled = reviewed && connected && !busy && !paused;
        _cancel.Visible = active;
        _cancel.Enabled = active && !busy;
        Transfer[] moving = [];
        if (active && progress is { } p)
        {
            moving = [new(1, p.Upload ? TransferKind.Upload : TransferKind.Download, p.Path,
                p.Size, TransferState.Active, DateTimeOffset.Now, p.Done, p.Speed > 0 ? p.Speed : null)];
            if (p.OperationId.Length != 0)
                rows = rows.Where(x => x.Backend != "NativeContinuous" || x.OperationId != p.OperationId).ToArray();
        }
        _activity.ShowTransfers(new TransferList(moving, []) { History = rows });
        _activity.Visible = active || rows.Count > 0;
        _empty.Visible = !active && rows.Count == 0;
    }

    internal static string ReviewHint(string message) =>
        message.Contains("conflict", StringComparison.OrdinalIgnoreCase) ? "Keep both copies. Review the conflict in history." :
        message.Contains("Busy, changed or unsafe", StringComparison.Ordinal) ? "Close open editors. Leave unsafe items untouched." :
        "Review the last confirmed state before retrying.";

    internal void Toggle(Point cursor)
    {
        if (Visible) { Hide(); return; }
        if (Environment.TickCount64 - _lastHide < 300) return;
        var area = Screen.FromPoint(cursor).WorkingArea;
        Location = new(area.Left + area.Width / 4, area.Top + area.Height / 4);
        // Create the window on the selected monitor before measuring it.
        _ = Handle;
        Bounds = PanelBounds(area, cursor, Font.Height, LogicalToDeviceUnits(12));
        Show();
        Activate();
        _activity.Remeasure();
    }

    internal static Rectangle PanelBounds(Rectangle area, Point cursor, int line, int gap)
    {
        gap = Math.Min(gap, Math.Min(area.Width, area.Height) / 20);
        var size = new Size(Math.Min(line * 25, area.Width - gap * 2),
            Math.Min(line * 31, area.Height - gap * 2));
        return new(TrayFlyout.PlaceFor(area, size, cursor, gap), size);
    }

    private void Dispatch(string op)
    {
        Hide();
        _command(op);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TrayMenu.RoundCorners(Handle);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _lastHide = Environment.TickCount64;
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            Hide();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var edge = new Pen(Theme.CardBorder);
        e.Graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tips.Dispose(); _heading.Dispose(); }
        base.Dispose(disposing);
    }
}
