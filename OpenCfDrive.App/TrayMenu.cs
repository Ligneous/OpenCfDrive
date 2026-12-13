using System.Drawing.Drawing2D;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The notification area icon's menu, in the look of the app's window (see
/// <see cref="Theme"/>): how the drive is doing on top, with the icon's own
/// picture, then what can be done, each with its glyph, a soft round
/// highlight under the pointer and round corners as Windows 11's own menus
/// have. High contrast keeps the system's colours.
/// </summary>
internal sealed class TrayMenu : ContextMenuStrip
{
    private readonly TrayMenuHeader _header = new();
    private Font? _glyphs;

    public TrayMenu()
    {
        Font = SystemFonts.MessageBoxFont ?? Control.DefaultFont;
        BackColor = Theme.Card;
        ForeColor = SystemColors.ControlText;
        Padding = new Padding(LogicalToDeviceUnits(4));
        ShowImageMargin = true;
        ShowCheckMargin = false;
        Renderer = new TrayMenuRenderer(this);
        OpenWindow.Font = new Font(Font, FontStyle.Bold);
        InstallUpdate.Visible = false;
        NotSynced.Visible = false;
        Items.AddRange(
        [
            _header, new ToolStripSeparator(),
            NotSynced, OpenFolder, OpenWindow, new ToolStripSeparator(),
            SyncNow, Start, Stop, Restart, new ToolStripSeparator(),
            OpenLog, InstallUpdate, Exit,
        ]);
    }

    /// <summary>Shown while files could not be synced: the Status page lists them, and why.</summary>
    public ToolStripMenuItem NotSynced { get; } = Item("See the files not synced", Theme.WarningGlyph);

    public ToolStripMenuItem OpenFolder { get; } = Item("Open the " + Core.ProductIdentity.Name + " folder", Theme.FolderGlyph);

    /// <summary>What a double click on the icon would do: bold, as Windows marks it.</summary>
    public ToolStripMenuItem OpenWindow { get; } = Item("Status and settings", Theme.SettingsGlyph);

    public ToolStripMenuItem SyncNow { get; } = Item(TrayApp.SyncNowText, Theme.SyncGlyph);

    public ToolStripMenuItem Start { get; } = Item("Start syncing", Theme.PlayGlyph);

    public ToolStripMenuItem Stop { get; } = Item("Stop syncing", Theme.StopGlyph);

    public ToolStripMenuItem Restart { get; } = Item("Restart syncing", Theme.RestartGlyph);

    public ToolStripMenuItem OpenLog { get; } = Item("View the log", Theme.DocumentGlyph);

    public ToolStripMenuItem InstallUpdate { get; } = Item("Restart and update", Theme.DownloadGlyph);

    public ToolStripMenuItem Exit { get; } = Item("Exit", Theme.CloseGlyph);

    /// <summary>The icons' font at the menu's scale, or null without one.</summary>
    internal Font? Glyphs => _glyphs ??= Theme.Icons(Font, 7f / 6);

    /// <summary>What the menu says and offers for the drive as it is now.</summary>
    public void Show(DriveSnapshot? latest, UpdateStatus update, bool busy, bool checking)
    {
        var (health, headline, _) = latest?.Summary ?? (Health.Idle, "Checking...", "");
        _header.Show(
            headline,
            latest?.Settings.HasRemote == true ? latest.Remote : Core.ProductIdentity.Name,
            SystemInformation.HighContrast ? SystemColors.MenuText : MainForm.ColorOf(health),
            latest?.Indicator ?? DriveIndicator.NotSetUp);

        // Only when the service says which (one from before does not).
        var failing = Math.Max(latest?.Status?.Activity?.Failing ?? 0, latest?.Status?.NotSynced?.Count ?? 0);
        NotSynced.Visible = latest?.Status?.NotSynced is { Count: > 0 };
        NotSynced.Text = failing == 1 ? "See the file not synced, and why" : $"See the {failing:N0} files not synced, and why";

        OpenFolder.Enabled = latest is not null && Directory.Exists(latest.Settings.SyncRoot.Value);
        var running = latest?.Running ?? false;
        SyncNow.Text = checking ? TrayApp.CheckingText : TrayApp.SyncNowText;
        SyncNow.Enabled = !busy && !checking && latest is { CanSyncNow: true };
        Start.Enabled = !busy && latest is { Running: false, SettingsProblem: null } && latest.Settings.HasRemote;
        Stop.Enabled = !busy && running;
        Restart.Enabled = !busy && running;
        InstallUpdate.Visible = update.Stage == UpdateStage.Ready;
        InstallUpdate.Text = update.Available is { } version ? $"Restart and update to {GitHubReleases.Format(version)}" : "Restart and update";
        InstallUpdate.Enabled = !busy;
        Exit.Text = running ? "Exit (syncing continues)" : "Exit";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RoundCorners(Handle);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _glyphs?.Dispose();
        _glyphs = null;
        base.OnFontChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _glyphs?.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Windows 11's round corners; earlier ones have none, and the call says so.</summary>
    internal static bool RoundCorners(IntPtr window)
    {
        const int DwmwaWindowCornerPreference = 33;
        var round = 2;
        return Theme.DwmSetWindowAttribute(window, DwmwaWindowCornerPreference, ref round, sizeof(int)) >= 0;
    }

    // The glyph goes in the item's Tag: the renderer draws it, so it takes
    // the item's colour and follows the menu's scale.
    private static ToolStripMenuItem Item(string text, string glyph) => new(text) { Tag = glyph };

    /// <summary>The drive's picture, how it is doing, and which remote.</summary>
    private sealed class TrayMenuHeader : ToolStripItem
    {
        private string _headline = Core.ProductIdentity.Name;
        private string _remote = "";
        private Color _color = SystemColors.ControlText;
        private DriveIndicator _indicator = DriveIndicator.NotSetUp;
        private Bitmap? _picture;

        public TrayMenuHeader()
        {
            AutoSize = true;
            AccessibleRole = AccessibleRole.StaticText;
        }

        public override bool CanSelect => false;

        public void Show(string headline, string remote, Color color, DriveIndicator indicator)
        {
            (_headline, _remote, _color) = (headline, remote, color);
            if (indicator != _indicator)
            {
                _indicator = indicator;
                _picture?.Dispose();
                _picture = null;
            }

            AccessibleName = $"{headline}, {remote}";
            Text = AccessibleName;
            Invalidate();
        }

        private int Icon => Font.Height * 2;

        private int Gap => Font.Height * 3 / 4;

        public override Size GetPreferredSize(Size constrainingSize)
        {
            using var bold = new Font(Font, FontStyle.Bold);
            var headline = TextRenderer.MeasureText(_headline, bold, Size.Empty, TextFormatFlags.NoPrefix);
            var remote = TextRenderer.MeasureText(_remote, Font, Size.Empty, TextFormatFlags.NoPrefix);

            // A long remote is cut with an ellipsis rather than widening the menu without end.
            var text = Math.Min(Math.Max(headline.Width, remote.Width), Font.Height * 18);
            return new Size(Icon + text, Icon + (Gap * 2));
        }

        /// <summary>
        /// Drawn by the menu, across all of it: the item itself starts after
        /// the column of the glyphs.
        /// </summary>
        public void Draw(Graphics g, int width)
        {
            var picture = _picture is { } made && made.Width == Icon ? made : _picture = Redraw();
            g.DrawImageUnscaled(picture, Gap, Bounds.Top + ((Height - Icon) / 2));

            var left = (Gap * 2) + Icon;
            var line = Font.Height + 1;
            var top = Bounds.Top + ((Height - (line * 2)) / 2);
            using var bold = new Font(Font, FontStyle.Bold);
            const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, _headline, bold, new Rectangle(left, top, width - left - Gap, line), _color, Flags);
            TextRenderer.DrawText(g, _remote, Font, new Rectangle(left, top + line, width - left - Gap, line), Theme.Subtle, Flags);
        }

        private Bitmap Redraw()
        {
            _picture?.Dispose();
            return TrayIcons.Draw(_indicator, new Size(Icon, Icon));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _picture?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class TrayMenuRenderer(TrayMenu menu) : ToolStripRenderer
    {
        private int Inset => menu.LogicalToDeviceUnits(1);

        protected override void InitializeItem(ToolStripItem item)
        {
            base.InitializeItem(item);
            if (item is ToolStripMenuItem)
            {
                // Room around each line to point at, as Windows 11's menus have.
                item.Padding = new Padding(0, menu.LogicalToDeviceUnits(4), 0, menu.LogicalToDeviceUnits(4));
            }
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(menu.BackColor);
            menu._header.Draw(e.Graphics, menu.Width);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // No band behind the glyphs.
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Theme.CardBorder);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled)
            {
                return;
            }

            var bounds = new RectangleF(Inset + 0.5f, 0.5f, e.Item.Width - (Inset * 2) - 1, e.Item.Height - 1);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var highlight = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Highlight : Theme.Shade(Theme.Card, 0.18f));
            using var path = Card.RoundRectangle(bounds, menu.LogicalToDeviceUnits(4));
            e.Graphics.FillPath(highlight, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = ColorOf(e.Item);
            if (e.Item.Tag is string glyph && menu.Glyphs is { } glyphs)
            {
                var column = new Rectangle(0, 0, e.TextRectangle.Left, e.Item.Height);
                TextRenderer.DrawText(
                    e.Graphics, glyph, glyphs, column, e.TextColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            TextRenderer.DrawText(
                e.Graphics, e.Text, e.TextFont, new Rectangle(e.TextRectangle.Left, 0, e.Item.Width - e.TextRectangle.Left, e.Item.Height),
                e.TextColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Theme.CardBorder);
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 0, y, e.Item.Width, y);
        }

        private static Color ColorOf(ToolStripItem item) =>
            !item.Enabled ? SystemColors.GrayText
            : item.Selected && SystemInformation.HighContrast ? SystemColors.HighlightText
            : SystemColors.ControlText;
    }
}
