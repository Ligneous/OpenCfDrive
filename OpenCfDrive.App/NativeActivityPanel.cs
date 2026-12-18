using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>Settings owns all commands. The flyout projects only its current status and evidence.</summary>
internal sealed class NativeActivityPanel : Form
{
    private readonly Label _title;
    private readonly Label _status;
    private readonly Button _pause;
    private readonly Button _folder;
    private readonly Label _empty;
    private readonly TransferListBox _activity = new() { Dock = DockStyle.Fill };
    private readonly Font _heading;
    private readonly ToolTip _tips = new();
    private long _lastHide = -1000;
    private readonly Action<string> _command;

    internal NativeActivityPanel(Action<string> command)
    {
        _command = command;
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
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) },
            RowStyles = { new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100), new RowStyle(SizeType.AutoSize) }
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
        var rows = new Panel { Dock = DockStyle.Fill };
        rows.Controls.AddRange([_activity, _empty]);
        _activity.Chosen += _ => Dispatch("history");
        body.Controls.Add(rows, 0, 2);
        Button Quick(string label)
        {
            var b = Theme.Button(label);
            b.MinimumSize = Size.Empty;
            b.Padding = new(6, 3, 6, 3);
            return b;
        }
        _folder = Quick("Samples");
        _folder.Click += (_, _) => Dispatch("folder");
        _pause = Quick("Pause");
        _pause.Click += (_, _) => Dispatch((string)_pause.Tag!);
        var history = Quick("All activity");
        history.Click += (_, _) => Dispatch("history");
        var bottom = Theme.ButtonRow(_folder, _pause, history);
        bottom.Padding = new(10, 4, 0, 6);
        bottom.BackColor = Theme.Page;
        body.Controls.Add(bottom, 0, 3);
        Controls.Add(body);
    }

    internal void Display(string message, IReadOnlyList<ActivityEvent> rows, bool connected, bool busy)
    {
        var paused = message.StartsWith("Paused by you", StringComparison.Ordinal);
        var attention = message.StartsWith("Paused", StringComparison.Ordinal) || message.StartsWith("Blocked", StringComparison.Ordinal);
        _status.Text = message;
        _status.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText :
            paused ? Theme.Busy : attention ? Theme.Problem : !connected || busy ? Theme.Subtle : SystemColors.ControlText;
        _title.Text = "Native Lab   ·   " + (paused ? "Paused" : attention ? "Needs attention" : busy ? "Working" :
            connected ? "Synthetic catalog" : "Stopped");
        AccessibleName = $"{_title.Text}. {message}";
        _pause.Enabled = !busy && (!connected || !attention || paused);
        _pause.Text = !connected ? "Start" : paused ? "Resume" : "Pause";
        _pause.Tag = !connected ? "start" : paused ? "resume" : "pause";
        _folder.Enabled = connected && !busy;
        _activity.ShowTransfers(TransferList.Empty with { History = rows });
        _activity.Visible = rows.Count > 0;
        _empty.Visible = rows.Count == 0;
    }

    internal void Toggle(Point cursor)
    {
        if (Visible) { Hide(); return; }
        if (Environment.TickCount64 - _lastHide < 300) return;
        var area = Screen.FromPoint(cursor).WorkingArea;
        Location = new(area.Left + area.Width / 4, area.Top + area.Height / 4);
        var size = new Size(Math.Min(Font.Height * 25, area.Width * 9 / 10),
            Math.Min(Font.Height * 31, area.Height * 9 / 10));
        Bounds = new(TrayFlyout.PlaceFor(area, size, cursor, LogicalToDeviceUnits(12)), size);
        Show();
        Activate();
        _activity.Remeasure();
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
