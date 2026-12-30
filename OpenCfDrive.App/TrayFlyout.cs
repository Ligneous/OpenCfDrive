using System.Drawing.Drawing2D;
using System.Globalization;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>
/// What a click on the notification area icon opens, as OneDrive's and
/// Nextcloud's do: how the drive is doing, the files on their way and those
/// lately sent or downloaded, and the things done most. It stands at the
/// taskbar and goes when something else is clicked.
/// </summary>
internal sealed class TrayFlyout : Form
{
    private readonly IDriveApp _app;
    private readonly GlyphButton _settings = new("Settings", Theme.SettingsGlyph, showText: false);
    private readonly GlyphButton _folder = new("Open folder", Theme.FolderGlyph);
    private readonly GlyphButton _sync = new(TrayApp.SyncNowText, Theme.SyncGlyph);
    private readonly GlyphButton _history = new("Activity", Theme.InfoGlyph);
    private ActivityHistoryForm? _all;
    private string? _root;
    private readonly TransferListBox _list = new();
    private readonly Label _nothing = new()
    {
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Theme.Subtle,
        BackColor = Theme.Card,
        UseMnemonic = false,
    };

    private Font? _heading;
    private string _headline = "Checking...";
    private string _detail = "";
    private Color _color = SystemColors.ControlText;
    private DriveIndicator _indicator = DriveIndicator.NotSetUp;
    private Bitmap? _picture;
    private Point _near;
    private TransferList? _transfers;
    private IReadOnlyList<NotSyncedItem> _notSynced = [];

    public TrayFlyout(IDriveApp app)
    {
        _app = app;
        Text = "OpenCfDrive";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Card;
        DoubleBuffered = true;
        _settings.Click += (_, _) => Go(() => _app.ShowWindow(settings: true));
        _folder.Click += (_, _) => Go(_app.OpenFolder);
        _history.Click += (_, _) => Go(OpenHistory);
        _sync.Click += async (_, _) => await _app.SyncNowAsync();
        _list.Chosen += transfer =>
        {
            if (transfer.Activity is { } operation) Go(() => OpenHistory(operation));
            else Go(() => _app.ShowItem(transfer.Path));
        };
        _list.TabIndex = 0;
        Controls.AddRange([_list, _nothing, _folder, _sync, _history, _settings]);
        ShowTransfers(null);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    /// <summary>When it went away, in <see cref="Environment.TickCount64"/>: the click that closes it must not open it again.</summary>
    public long HiddenAt { get; private set; }

    internal TransferListBox List => _list;

    private void OpenHistory() => OpenHistory(null);

    private void OpenHistory(ActivityEvent? selected)
    {
        if (string.IsNullOrWhiteSpace(_root)) return;
        if (_all == null || _all.IsDisposed)
            _all = new ActivityHistoryForm(SyncStatePaths.DatabasePath(_root), _root);
        _all.Show();
        if (_all.WindowState == FormWindowState.Minimized) _all.WindowState = FormWindowState.Normal;
        _all.Activate();
        if (selected != null) _ = _all.ShowOperationAsync(selected);
        else _ = _all.ShowAllAsync();
    }

    public void ShowSnapshot(DriveSnapshot snapshot)
    {
        if (_root != snapshot.Settings.SyncRoot.Value)
        {
            _all?.Close();
            _root = snapshot.Settings.SyncRoot.Value;
        }
        _history.Enabled = !string.IsNullOrWhiteSpace(_root);
        var (health, headline, detail) = snapshot.Summary;
        (_headline, _color) = (headline, SystemInformation.HighContrast ? SystemColors.WindowText : MainForm.ColorOf(health));

        // The drive's own problem first. Then what it does now, which says
        // more than that it is connected. Files that could not be synced are
        // listed first: the headline counts them.
        var activity = snapshot.Status?.Activity;
        var notSynced = snapshot.Status?.NotSynced ?? [];
        _detail = health == Health.Problem ? detail
            : activity is { Busy: false, Waiting: 0, Failing: > 0 } && notSynced.Count > 0 && snapshot.Status!.State == ServiceState.Syncing ? SeeBelow
            : activity?.Describe() is { Length: > 0 } doing ? doing
            : health == Health.Good ? snapshot.Remote : detail;
        if (_app.Checking)
        {
            _detail = TrayApp.CheckingText;
        }

        if (!notSynced.SequenceEqual(_notSynced))
        {
            _notSynced = notSynced;
            ShowList();
        }

        if (snapshot.Indicator != _indicator)
        {
            _indicator = snapshot.Indicator;
            _picture?.Dispose();
            _picture = null;
        }

        _folder.Enabled = Directory.Exists(snapshot.Settings.SyncRoot.Value);
        _sync.Enabled = !_app.Busy && !_app.Checking && snapshot.CanSyncNow;
        AccessibleName = $"OpenCfDrive: {_headline}. {_detail}";
        Invalidate();
    }

    /// <summary>What the header says under a count of files not synced: they are listed.</summary>
    internal const string SeeBelow = "See below what went wrong.";

    /// <summary>The files; null when the service does not say.</summary>
    public void ShowTransfers(TransferList? transfers)
    {
        var before = HeaderHeight;
        _transfers = transfers;
        if (HeaderHeight != before) PerformLayout();
        Invalidate();
        ShowList();
    }

    private void ShowList()
    {
        _list.ShowTransfers(_transfers, _notSynced);
        _nothing.Text = _transfers is null ? "The files you add or open show here while the sync service runs." : "The files you add or open show here.";

        // Not read back from the list: a control in a hidden window says it is not visible.
        var any = _list.Items.Count > 0;
        _list.Visible = any;
        _nothing.Visible = !any;
    }

    /// <summary>
    /// To open at the taskbar's edge nearest <paramref name="cursor"/>, whole
    /// on its screen. On that screen first: its scale gives the sizes, once
    /// the window is created there.
    /// </summary>
    public void PlaceNear(Point cursor)
    {
        _near = cursor;
        var area = Screen.FromPoint(cursor).WorkingArea;
        Location = new Point(area.Left + (area.Width / 4), area.Top + (area.Height / 4));
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromPoint(_near).WorkingArea;
        var line = Font.Height;
        var size = new Size(Math.Min(line * 24, area.Width * 9 / 10), Math.Min(line * 32, area.Height * 9 / 10));
        Bounds = new Rectangle(PlaceFor(area, size, _near, LogicalToDeviceUnits(12)), size);

        // Measured again: the lines were added at another scale, maybe.
        _list.Remeasure();
    }

    /// <summary>
    /// Where a window of <paramref name="size"/> goes for a click at
    /// <paramref name="cursor"/>: against the edge of the screen the click is
    /// nearer to (the taskbar's, wherever it is), centred on the click as far
    /// as the screen goes.
    /// </summary>
    internal static Point PlaceFor(Rectangle area, Size size, Point cursor, int gap)
    {
        var y = cursor.Y < area.Top + (area.Height / 2) ? area.Top + gap : area.Bottom - size.Height - gap;
        var x = cursor.X - (size.Width / 2);
        return new Point(
            Math.Clamp(x, area.Left + gap, Math.Max(area.Left + gap, area.Right - size.Width - gap)),
            Math.Max(area.Top, y));
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int ToolWindow = 0x80; // not in Alt+Tab
            const int DropShadow = 0x20000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= ToolWindow;
            parameters.ClassStyle |= DropShadow;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TrayMenu.RoundCorners(Handle);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HiddenAt = Environment.TickCount64;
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

    private int Gap => Font.Height * 3 / 4;

    private int IconSize => Font.Height * 2;

    private int HeaderHeight => IconSize + (Gap * 2) + (Summary.Length > 0 ? Font.Height + 4 : 0);

    private string Summary => Aggregate(_transfers);

    internal static string Aggregate(TransferList? transfers)
    {
        if (transfers is not { Active.Count: > 0 }) return "";
        var active = transfers.Active;
        var parts = new List<string> { $"{active.Count} active" };
        // A partial total or a download offset is not a measured transfer rate.
        if (active.All(t => t.Bytes.HasValue && t.Bytes >= 0 && t.Size >= t.Bytes))
        {
            var remaining = active.Sum(t => (decimal)t.Size - t.Bytes!.Value);
            if (remaining <= long.MaxValue) parts.Add($"{MainForm.FormatBytes((long)remaining)} left");
        }
        foreach (var (kind, symbol) in new[] { (TransferKind.Upload, "↑"), (TransferKind.Download, "↓") })
        {
            var moving = active.Where(t => t.Kind == kind).ToList();
            if (moving.Count == 0 || moving.Any(t => t.Speed is not >= 0)) continue;
            var rate = moving.Sum(t => t.Speed!.Value);
            if (rate < long.MaxValue) parts.Add($"{symbol} {MainForm.FormatBytes((long)rate)}/s");
        }
        return string.Join("   ·   ", parts);
    }

    private int FooterHeight => Font.Height * 3;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var button = Font.Height * 2;
        _settings.Bounds = new Rectangle(ClientSize.Width - Gap - button, (HeaderHeight - button) / 2, button, button);
        _list.Bounds = new Rectangle(1, HeaderHeight + 1, Math.Max(0, ClientSize.Width - 2), Math.Max(0, ClientSize.Height - HeaderHeight - FooterHeight - 2));
        _nothing.Bounds = Rectangle.Inflate(_list.Bounds, -Font.Height, 0);

        // As wide as their words, spread over the footer.
        Control[] footer = [_folder, _sync, _history];
        var top = ClientSize.Height - FooterHeight + ((FooterHeight - button) / 2);
        var widths = footer.Select(b => b.GetPreferredSize(Size.Empty).Width).ToArray();
        var space = Math.Max(0, (ClientSize.Width - widths.Sum()) / (footer.Length + 1));
        var left = space;
        for (var i = 0; i < footer.Length; i++)
        {
            footer[i].Bounds = new Rectangle(left, top, widths[i], button);
            left += widths[i] + space;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var picture = _picture is { } made && made.Width == IconSize ? made : _picture = Redraw();
        g.DrawImageUnscaled(picture, Gap, Gap);

        var left = (Gap * 2) + IconSize;
        var width = _settings.Left - left - (Gap / 2);
        var line = Font.Height + 1;
        const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        var heading = _heading ??= Theme.Heading(Font);
        var tall = TextRenderer.MeasureText("X", heading).Height;
        var summary = Summary;
        var top = (HeaderHeight - (tall + line) - (summary.Length == 0 ? 0 : line + 3)) / 2;
        TextRenderer.DrawText(g, _headline, heading, new Rectangle(left, top, width, tall), _color, Flags | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, _detail, Font, new Rectangle(left, top + tall, width, line), Theme.Subtle, Flags | TextFormatFlags.NoPadding);

        if (summary.Length > 0)
            TextRenderer.DrawText(g, summary, Font, new Rectangle(left, top + tall + line + 2, width, line),
                SystemColors.ControlText, Flags | TextFormatFlags.NoPadding);
        using var pen = new Pen(Theme.CardBorder);
        g.DrawLine(pen, 0, HeaderHeight, ClientSize.Width, HeaderHeight);
        g.DrawLine(pen, 0, ClientSize.Height - FooterHeight - 1, ClientSize.Width, ClientSize.Height - FooterHeight - 1);
        g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _heading?.Dispose();
        _heading = null;
        base.OnFontChanged(e);
    }

    private Bitmap Redraw()
    {
        _picture?.Dispose();
        return TrayIcons.Draw(_indicator, new Size(IconSize, IconSize));
    }

    private void Go(Action action)
    {
        Hide();
        action();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _all?.Dispose();
            _picture?.Dispose();
            _heading?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A flat button: a glyph, and its words beside it.</summary>
internal sealed class GlyphButton : Button
{
    private readonly string _glyph;
    private readonly bool _showText;
    private Font? _glyphs;
    private bool _hover;

    public GlyphButton(string text, string glyph, bool showText = true)
    {
        (_glyph, _showText) = (glyph, showText);
        Text = text;
        AccessibleName = text;
        Cursor = Cursors.Hand;

        // Drawn here, light or dark: in dark mode WinForms leaves a standard
        // button to Windows, which would draw it instead.
        FlatStyle = FlatStyle.Flat;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public override Size GetPreferredSize(Size proposedSize) =>
        new((Font.Height * 2) + (_showText ? TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix).Width + (Font.Height / 2) : 0), Font.Height * 2);

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _glyphs?.Dispose();
        _glyphs = null;
        base.OnFontChanged(e);
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_hover && Enabled)
        {
            using var highlight = new SolidBrush(Theme.Hover);
            using var path = Card.RoundRectangle(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), LogicalToDeviceUnits(4));
            g.FillPath(highlight, path);
        }

        var color = Enabled ? SystemColors.ControlText : SystemColors.GrayText;
        var icon = new Rectangle(0, 0, Font.Height * 2, Height);
        if ((_glyphs ??= Theme.Icons(Font, 7f / 6)) is { } glyphs)
        {
            TextRenderer.DrawText(g, _glyph, glyphs, icon, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        if (_showText)
        {
            TextRenderer.DrawText(g, Text, Font, new Rectangle(icon.Right, 0, Width - icon.Right, Height), color, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }

        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(SystemColors.ControlText, LogicalToDeviceUnits(1));
            using var outline = Card.RoundRectangle(new RectangleF(1, 1, Width - 3, Height - 3), LogicalToDeviceUnits(4));
            g.DrawPath(focus, outline);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _glyphs?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// The files that could not be synced, those on their way, and those lately
/// sent or downloaded. A list box underneath, so the arrow keys, the wheel and screen readers work as in any
/// list; each line is drawn in memory first, so one that changes every second
/// does not flicker.
/// </summary>
internal sealed class TransferListBox : ListBox
{
    private readonly FileIcons _icons = new();
    private readonly ToolTip _paths = new() { AutoPopDelay = 15000, ShowAlways = true };
    private int _hot = -1;
    private int _measuredWidth = -1;

    public TransferListBox()
    {
        DrawMode = DrawMode.OwnerDrawVariable;
        BorderStyle = BorderStyle.None;
        BackColor = Theme.Card;
        IntegralHeight = false;
        AccessibleName = "Recent files";
    }

    /// <summary>A line was clicked, or Enter pressed on it.</summary>
    public event Action<Transfer>? Chosen;

    /// <summary>The lines were measured anew (others, another width or scale): see <see cref="HeightOfLines"/>.</summary>
    public event Action? Measured;

    /// <summary>A line of the list, and the heading above the first of each part.</summary>
    /// <param name="NotSynced">A file or folder that could not be synced: its folder is said too.</param>
    internal sealed record Row(Transfer Transfer, string? Heading, bool NotSynced = false)
    {
        // What a screen reader says.
        public override string ToString() =>
            $"{Transfer.Path}, {Describe(Transfer, DateTimeOffset.Now)}{(NoteOf(this, DateTimeOffset.Now) is { } note ? $" {note}." : "")}";
    }

    internal IEnumerable<Row> Rows => Items.Cast<Row>();

    /// <param name="notSynced">
    /// The files and folders that could not be synced, newest first: shown
    /// first, as failed lines, and not again among the recent ones.
    /// </param>
    /// <param name="headings">A heading above each part; without, where the list has one of its own.</param>
    public void ShowTransfers(TransferList? transfers, IReadOnlyList<NotSyncedItem>? notSynced = null, bool headings = true)
    {
        var rows = new List<Row>();
        var failing = notSynced ?? [];
        var heading = failing.Count >= NotSyncedItem.Most ? $"Not synced: the latest {failing.Count}" : "Not synced";
        rows.AddRange(failing.Select((item, i) => new Row(AsTransfer(item, i), headings && i == 0 ? heading : null, NotSynced: true)));
        if (transfers is not null)
        {
            var listed = failing.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var recent = transfers.Recent.Where(t => !(t is { Kind: TransferKind.Upload, State: TransferState.Failed } && listed.Contains(t.Path)));
            rows.AddRange(transfers.Active.Select((t, i) => new Row(t, i == 0 ? "In progress" : null)));
            var history = (transfers.History ?? [])
                .GroupBy(e => (e.Backend, e.Scope, e.OperationId))
                .Select(g => g.MaxBy(e => e.EventId)!)
                .Select(e => new Transfer(
                long.MinValue + e.EventId, TransferKind.Activity,
                string.IsNullOrEmpty(e.Target ?? e.Path) ? "Sync root" : (e.Target ?? e.Path).TrimEnd('/'),
                e.Size ?? 0, e.State switch
                {
                    ActivityState.Blocked or ActivityState.Unknown or ActivityState.Failed => TransferState.Failed,
                    ActivityState.Succeeded => TransferState.Done,
                    _ => TransferState.Waiting
                }, e.Time) { Activity = e });
            rows.AddRange(recent.Concat(history).OrderByDescending(t => t.Time)
                .Select((t, i) => new Row(t, i == 0 ? "Recent" : null)));
        }

        if (rows.Count == Items.Count && rows.Zip(Rows).All(p => p.First.Transfer.Id == p.Second.Transfer.Id && p.First.Heading == p.Second.Heading &&
                                                                  p.First.Transfer.State == p.Second.Transfer.State &&
                                                                  HeightOf(p.First) == HeightOf(p.Second)))
        {
            // The same lines: only those that say something else are drawn again.
            for (var i = 0; i < rows.Count; i++)
            {
                var before = (Row)Items[i]!;
                if (before != rows[i])
                {
                    if (_hot == i && before.Transfer.Path != rows[i].Transfer.Path) SetHot(-1);
                    SetQuietly(i, rows[i]);
                }

                Invalidate(GetItemRectangle(i));
            }

            return;
        }

        SetHot(-1);
        var top = TopIndex;
        BeginUpdate();
        _measuredWidth = Width;
        Items.Clear();
        Items.AddRange([.. rows]);
        if (rows.Count > 0)
        {
            TopIndex = Math.Min(top, rows.Count - 1);
        }

        EndUpdate();
        Invalidate();
        Measured?.Invoke();
    }

    /// <summary>Each line's height again, for another scale or width.</summary>
    public void Remeasure()
    {
        var rows = Rows.ToArray();
        BeginUpdate();
        _measuredWidth = Width;
        Items.Clear();
        Items.AddRange(rows);
        EndUpdate();
        Measured?.Invoke();
    }

    /// <summary>
    /// A file or folder that could not be synced, as a line of the list: one
    /// that failed, with what went wrong. Numbered below zero, apart from the
    /// files on their way.
    /// </summary>
    internal static Transfer AsTransfer(NotSyncedItem item, int index) =>
        new(-1 - index, TransferKind.Upload, item.Path, 0, TransferState.Failed, item.Time, Problem: item.Problem, RetryAt: item.RetryAt);

    /// <summary>"Uploaded to Photos, 1 min ago", "46.0 MB of 92.0 MB, 3.1 MB/s", or why it failed.</summary>
    internal static string Describe(Transfer transfer, DateTimeOffset now)
    {
        if (transfer.Activity is { } e)
        {
            var detail = e.State switch
            {
                ActivityState.Succeeded => e.Kind switch
                {
                    ActivityKind.LocalDelete => "Removed locally",
                    ActivityKind.Upload => "Uploaded",
                    ActivityKind.Download => "Downloaded",
                    ActivityKind.RemoteAdd when e.Backend == "NativeContinuous" => "Created in LabRemote",
                    ActivityKind.RemoteAdd => "Created in the cloud",
                    ActivityKind.LocalAdd => "Created locally",
                    ActivityKind.RemoteDelete => "Remote removal verified",
                    ActivityKind.Release when e.Released > 0 => $"Freed {MainForm.FormatBytes(e.Released.Value)}",
                    ActivityKind.Pin => "Pinned on this device",
                    ActivityKind.Unpin => "Unpinned",
                    ActivityKind.Move => $"Moved from {e.Path}",
                    ActivityKind.Rename => $"Renamed from {e.Path}",
                    ActivityKind.Adopt => "Adopted on this device",
                    ActivityKind.Detach => "Restored as a local file",
                    ActivityKind.Conflict => "Conflict copy kept",
                    _ => e.Kind.ToString()
                },
                ActivityState.Acknowledged when e.Kind == ActivityKind.RemoteDelete => "Removal request acknowledged",
                ActivityState.Acknowledged => $"{e.Kind} request acknowledged",
                ActivityState.Blocked when e.Kind == ActivityKind.Conflict => "Conflict · Compare both copies",
                ActivityState.Unknown => $"{e.Kind} · Unknown result. Review activity",
                _ => $"{e.Kind} · {e.State}  {e.Reason}".TrimEnd()
            };
            return $"{detail}, {When(e.Time, now)}";
        }
        var up = transfer.Kind == TransferKind.Upload;
        switch (transfer.State)
        {
            case TransferState.Active when transfer.Bytes is { } bytes:
                var sent = $"{MainForm.FormatBytes(bytes)} of {MainForm.FormatBytes(transfer.Size)}";
                return transfer.Speed is { } speed and > 0 ? $"{sent}, {MainForm.FormatBytes((long)speed)}/s" : sent;
            case TransferState.Active:
                return $"{(up ? "Uploading" : "Downloading")} {MainForm.FormatBytes(transfer.Size)}";
            case TransferState.Waiting:
                return "Open in another program; it's sent once closed";
            case TransferState.Done when transfer.VerificationPending:
                return "Verification pending";
            case TransferState.Failed:
                return transfer.Problem is { Length: > 0 } problem ? problem : up ? "Couldn't be uploaded" : "Couldn't be downloaded";
            default:
                var where = transfer.Folder is { Length: > 0 } folder ? $" {(up ? "to" : "from")} {folder[(folder.LastIndexOf('/') + 1)..]}" : "";
                return $"{(up ? "Uploaded" : "Downloaded")}{where}, {When(transfer.Time, now)}";
        }
    }

    /// <summary>
    /// The line under what became of it, or null for none: when one that
    /// failed is tried again, and for a file not synced, its folder:
    /// "In Documents\Work · Trying again in 10 min".
    /// </summary>
    internal static string? NoteOf(Row row, DateTimeOffset now)
    {
        if (row.Transfer.Activity != null) return null;
        var retry = DescribeRetry(row.Transfer, now);
        if (!row.NotSynced || row.Transfer.Folder is not { Length: > 0 } folder)
        {
            return retry;
        }

        var where = $"In {folder.Replace('/', '\\')}";
        return retry is null ? where : $"{where} · {retry}";
    }

    /// <summary>"Trying again in 10 min", or null when it is not.</summary>
    internal static string? DescribeRetry(Transfer transfer, DateTimeOffset now) =>
        transfer.State == TransferState.Failed ? DescribeRetry(transfer.RetryAt, now) : null;

    /// <summary>"Trying again in 10 min" for a try at <paramref name="at"/>, or null for none.</summary>
    internal static string? DescribeRetry(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is null)
        {
            return null;
        }

        var left = at.Value - now;
        return left.TotalSeconds < 60 ? "Trying again soon"
            : left.TotalMinutes < 60 ? $"Trying again in {Math.Ceiling(left.TotalMinutes):0} min"
            : Math.Round(left.TotalHours) <= 1 ? "Trying again in 1 hour" : $"Trying again in {Math.Round(left.TotalHours):0} hours";
    }

    internal static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var ago = now - time;
        return ago.TotalMinutes < 1 ? "just now"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago"
            : ago.TotalDays < 1 ? (int)ago.TotalHours == 1 ? "1 hour ago" : $"{(int)ago.TotalHours} hours ago"
            : time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
    }

    private int HeadingHeight => Font.Height * 2;

    /// <summary>A problem takes up to this many lines; a longer one ends in "...". Four files still fit.</summary>
    private const int MostProblemLines = 2;

    private const TextFormatFlags ProblemFlags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis |
                                                 TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private int Gap => Font.Height * 3 / 4;

    private int IconSize => LogicalToDeviceUnits(20);

    /// <summary>How wide the words of a line are: beside the icon, to the edge less a gap.</summary>
    private int TextWidth => ClientSize.Width - (Gap * 3) - IconSize;

    /// <summary>
    /// The lines what became of the file takes: one, but what went wrong
    /// with one that failed is said whole, on up to <see cref="MostProblemLines"/>.
    /// </summary>
    internal int DescriptionLines(Transfer transfer)
    {
        if (transfer.State != TransferState.Failed || TextWidth <= 0)
        {
            return 1;
        }

        // In lines as Windows draws them, which may be a pixel higher than the font.
        var area = new Size(TextWidth, int.MaxValue);
        var needs = TextRenderer.MeasureText(Describe(transfer, DateTimeOffset.Now), Font, area, ProblemFlags).Height;
        var line = Math.Max(1, TextRenderer.MeasureText("X", Font, area, ProblemFlags).Height);
        return Math.Clamp((needs + (line / 2)) / line, 1, MostProblemLines);
    }

    /// <summary>How much higher than a plain file's a line is: a heading, a problem on more lines, a note under it.</summary>
    internal int ExtraHeight(Row row) =>
        (row.Heading is null ? 0 : HeadingHeight) +
        ((DescriptionLines(row.Transfer) - 1 + (NoteOf(row, DateTimeOffset.Now) is null ? 0 : 1)) * (Font.Height + 1));

    private int HeightOf(Row row) => (Font.Height * 7 / 2) + ExtraHeight(row);

    /// <summary>How high the first <paramref name="count"/> lines are, at the width the list has.</summary>
    internal int HeightOfLines(int count) => Rows.Take(count).Sum(HeightOf);

    /// <summary>Wider or narrower, a problem may take another number of lines.</summary>
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Items.Count > 0 && Width != _measuredWidth && IsHandleCreated)
        {
            Remeasure();
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (Items.Count > 0 && IsHandleCreated)
        {
            Remeasure();
        }
    }

    /// <summary>Windows measures the lines as it gets them: at the width the list has now.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _measuredWidth = Width;
        Measured?.Invoke();
    }

    protected override void OnMeasureItem(MeasureItemEventArgs e)
    {
        if (e.Index >= 0 && e.Index < Items.Count && Items[e.Index] is Row row)
        {
            e.ItemHeight = HeightOf(row);
        }

        base.OnMeasureItem(e);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count || Items[e.Index] is not Row row || e.Bounds.Width <= 0 || e.Bounds.Height <= 0)
        {
            return;
        }

        using var buffer = BufferedGraphicsManager.Current.Allocate(e.Graphics, e.Bounds);
        Draw(buffer.Graphics, e.Bounds, row, (e.State & DrawItemState.Selected) != 0 && Focused || e.Index == _hot);
        buffer.Render(e.Graphics);
    }

    private void Draw(Graphics g, Rectangle bounds, Row row, bool highlighted)
    {
        using (var back = new SolidBrush(BackColor))
        {
            g.FillRectangle(back, bounds);
        }

        // Drawn in memory, where the line starts at the top: the text must keep to that.
        var gap = Gap;
        const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                                      TextFormatFlags.PreserveGraphicsTranslateTransform | TextFormatFlags.PreserveGraphicsClipping;
        if (row.Heading is { } heading)
        {
            TextRenderer.DrawText(g, heading, Font, new Rectangle(bounds.Left + gap, bounds.Top, bounds.Width - gap, HeadingHeight), Theme.Subtle, Flags);
            bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top + HeadingHeight, bounds.Right, bounds.Bottom);
        }

        var contrast = SystemInformation.HighContrast;
        if (highlighted)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var highlight = new SolidBrush(contrast ? SystemColors.Highlight : Theme.Shade(BackColor, 0.12f));
            var inset = LogicalToDeviceUnits(4);
            using var path = Card.RoundRectangle(new RectangleF(bounds.Left + inset, bounds.Top + 0.5f, bounds.Width - (inset * 2), bounds.Height - 1.5f), inset);
            g.FillPath(highlight, path);
            g.SmoothingMode = SmoothingMode.Default;
        }

        var transfer = row.Transfer;
        var icon = _icons.For(transfer.Name, IconSize);
        var imageArea = new Rectangle(bounds.Left + gap, bounds.Top + ((bounds.Height - icon.Height) / 2), icon.Width, icon.Height);
        if (transfer.Activity is { } item)
        {
            var symbol = item.Kind switch
            {
                ActivityKind.RemoteDelete or ActivityKind.LocalDelete => "×",
                ActivityKind.Move or ActivityKind.Rename => "→",
                ActivityKind.Release => "⇣",
                ActivityKind.Upload => "↑",
                ActivityKind.Download => "↓",
                ActivityKind.RemoteAdd or ActivityKind.LocalAdd => "+",
                ActivityKind.Review => "◇",
                ActivityKind.Pin => "+",
                ActivityKind.Unpin => "−",
                ActivityKind.Detach => "↩",
                ActivityKind.Adopt => "✓",
                _ => "!"
            };
            var tint = SystemInformation.HighContrast ? SystemColors.WindowText :
                transfer.State == TransferState.Failed ? Theme.Problem :
                item.State == ActivityState.Succeeded ? Theme.Good : Theme.Busy;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var circle = new SolidBrush(Color.FromArgb(28, tint));
            g.FillEllipse(circle, imageArea);
            g.SmoothingMode = SmoothingMode.Default;
            TextRenderer.DrawText(g, symbol, Font, imageArea, tint, Flags | TextFormatFlags.HorizontalCenter);
        }
        else g.DrawImage(icon, imageArea);

        var left = bounds.Left + (gap * 2) + icon.Width;
        var width = bounds.Right - left - gap;
        var line = Font.Height + 1;
        var bar = transfer is { State: TransferState.Active, Bytes: not null, Size: > 0 };
        var retry = NoteOf(row, DateTimeOffset.Now);
        var lines = DescriptionLines(transfer);
        var top = bounds.Top + ((bounds.Height - (line * (1 + lines + (retry is null ? 0 : 1))) - (bar ? LogicalToDeviceUnits(6) : 0)) / 2);
        var ink = highlighted && contrast ? SystemColors.HighlightText : SystemColors.ControlText;
        var second = highlighted && contrast ? SystemColors.HighlightText : transfer.State == TransferState.Failed ? Theme.Problem : Theme.Subtle;
        TextRenderer.DrawText(g, transfer.Name, Font, new Rectangle(left, top, width, line), ink, Flags);
        var described = new Rectangle(left, top + line, width, line * lines);
        TextRenderer.DrawText(
            g, Describe(transfer, DateTimeOffset.Now), Font, described, second,
            lines > 1 ? ProblemFlags | TextFormatFlags.PreserveGraphicsTranslateTransform | TextFormatFlags.PreserveGraphicsClipping : Flags);
        if (retry is not null)
        {
            TextRenderer.DrawText(g, retry, Font, new Rectangle(left, described.Bottom, width, line), highlighted && contrast ? SystemColors.HighlightText : Theme.Subtle, Flags);
        }

        if (bar)
        {
            var track = new Rectangle(left, top + (line * 2) + LogicalToDeviceUnits(3), width, LogicalToDeviceUnits(3));
            using var empty = new SolidBrush(Theme.CardBorder);
            using var full = new SolidBrush(Theme.Accent);
            g.FillRectangle(empty, track);
            g.FillRectangle(full, track.Left, track.Top, (int)(track.Width * Math.Clamp((double)transfer.Bytes!.Value / transfer.Size, 0, 1)), track.Height);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        SetHot(IndexAt(e.Location));
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetHot(-1);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && IndexAt(e.Location) is >= 0 and var index && Items[index] is Row row)
        {
            Chosen?.Invoke(row.Transfer);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Enter && SelectedItem is Row row)
        {
            e.Handled = true;
            Chosen?.Invoke(row.Transfer);
        }
    }

    /// <summary>The line at a point; below the last there is none (a list box takes it for the last).</summary>
    private int IndexAt(Point point) =>
        IndexFromPoint(point) is >= 0 and var index && index < Items.Count && GetItemRectangle(index).Contains(point) ? index : -1;

    private void SetHot(int index)
    {
        if (index == _hot)
        {
            return;
        }

        foreach (var changed in new[] { _hot, index })
        {
            if (changed >= 0 && changed < Items.Count)
            {
                Invalidate(GetItemRectangle(changed));
            }
        }

        _hot = index;
        var path = index >= 0 && index < Items.Count && Items[index] is Row row
            ? row.Transfer.Activity is { Target: { } target } e ? $"{e.Path} → {target}" : row.Transfer.Path
            : "";
        _paths.SetToolTip(this, path);
        Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
    }

    private void SetQuietly(int index, Row row)
    {
        var selected = SelectedIndex;
        var top = TopIndex;
        Items[index] = row;
        if (SelectedIndex != selected)
        {
            SelectedIndex = selected;
        }

        TopIndex = top;
    }

    protected override void WndProc(ref Message m)
    {
        const int WmEraseBackground = 0x14;
        if (m.Msg == WmEraseBackground)
        {
            // Only what no line covers: the lines draw all of theirs.
            var bottom = Items.Count == 0 ? 0 : GetItemRectangle(Items.Count - 1).Bottom;
            if (bottom < ClientSize.Height)
            {
                using var g = Graphics.FromHdc(m.WParam);
                using var back = new SolidBrush(BackColor);
                g.FillRectangle(back, 0, Math.Max(0, bottom), ClientSize.Width, ClientSize.Height - Math.Max(0, bottom));
            }

            m.Result = 1;
            return;
        }

        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icons.Dispose();
            _paths.Dispose();
        }

        base.Dispose(disposing);
    }
}
