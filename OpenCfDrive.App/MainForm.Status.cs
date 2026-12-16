using System.Globalization;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The Status page: how the drive is doing, in the notification area icon's
/// picture and words, with what can be done about it; the files that could
/// not be synced, and why; what the drive is and holds; and what it did
/// lately, in a list that takes the rest of the window.
/// </summary>
internal sealed partial class MainForm
{
    private readonly PictureBox _heroIcon = new() { SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 2, 16, 0) };
    private readonly Label _headline = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2), UseMnemonic = false };
    private readonly Label _headlineDetail = Theme.Text();
    private readonly Button _openFolder = Theme.Button("Open folder");
    private readonly Button _syncNow = Theme.Button(TrayApp.SyncNowText);
    private readonly Button _start = Theme.Button("Start syncing");
    private readonly Button _stop = Theme.Button("Stop syncing");
    private readonly Button _restart = Theme.Button("Restart");
    private readonly Button _setUp = Theme.Button("Choose a remote");
    private readonly Button _troubleshoot = Theme.Button("Troubleshoot");
    private readonly Card _updateBar = new(2, stretch: 0);
    private readonly Label _updateText = Theme.Text();
    private readonly Button _updateNow = Theme.Button("Restart and update");
    private readonly LinkLabel _folder = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3), UseMnemonic = false };
    private readonly Label _remote = Theme.Text();
    private readonly Label _storage = Theme.Text();
    private readonly Label _space = Theme.Text();
    private readonly Label _items = Theme.Text();
    private readonly Label _serverChecks = Theme.Text();
    private readonly Card _notSyncedCard = new() { Padding = new Padding(1, 4, 1, 4), Visible = false };
    private readonly TransferListBox _notSynced = new() { Dock = DockStyle.Fill, Margin = Padding.Empty, AccessibleName = "Files not synced" };

    private readonly Card _activityCard = new() { Padding = new Padding(1, 4, 1, 4) };
    private readonly ListView _activity = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true,
        BorderStyle = BorderStyle.None,
        Margin = Padding.Empty,
        AccessibleName = "Recent activity",
    };

    private TableLayoutPanel _statusColumn = null!;
    private Label _notSyncedHeading = null!;
    private (int Count, DateTimeOffset Last) _shownActivity = (-1, default);
    private bool _fittingActivity;

    /// <summary>The update's card: the card's colour with a touch of the accent, more of it on a dark card.</summary>
    private static Color UpdateBarColor => Theme.Blend(Theme.Card, Theme.Accent, Theme.Dark ? 0.16f : 0.08f);

    private Panel BuildStatusPage()
    {
        var (page, column) = Page();
        _statusColumn = column;

        _folder.LinkClicked += (_, _) => _app.OpenFolder();
        _openFolder.Click += (_, _) => _app.OpenFolder();
        _syncNow.Click += async (_, _) => await _app.SyncNowAsync();
        _start.Click += async (_, _) => await _app.StartAsync();
        _stop.Click += async (_, _) => await _app.StopAsync();
        _restart.Click += async (_, _) => await _app.RestartAsync();
        _setUp.Click += (_, _) => ShowSettingsPage();
        _troubleshoot.Click += (_, _) => ShowTroubleshootingPage();
        _updateNow.Click += async (_, _) => await _app.InstallUpdateAsync();

        // An update waiting to be installed, above everything else.
        _updateBar.BackColor = UpdateBarColor;
        _updateBar.AddRow(_updateText, _updateNow);
        _updateNow.Anchor = AnchorStyles.Right;
        _updateNow.Margin = new Padding(12, 0, 0, 0);
        _updateText.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _updateText.Dock = DockStyle.None;
        _updateBar.Margin = new Padding(0, 0, 0, 12);
        _updateBar.Visible = false;

        // How the drive is doing, and what can be done about it.
        _headline.Font = _titleFont;
        var hero = new Card(2) { Padding = new Padding(20, 16, 20, 14) };
        hero.AddRow(_heroIcon, _headline);
        hero.SetRowSpan(_heroIcon, 3);
        hero.AddRow(null, _headlineDetail);
        hero.AddRow(null, Theme.ButtonRow(_setUp, _openFolder, _syncNow, _start, _stop, _restart, _troubleshoot));
        _headlineDetail.Margin = new Padding(0, 0, 0, 6);

        var drive = new Card(2);
        drive.AddRow(Theme.Caption("Folder"), _folder);
        drive.AddRow(Theme.Caption("Remote"), _remote);
        drive.AddRow(Theme.Caption("Storage"), _storage);
        drive.AddRow(Theme.Caption("Space"), _space);
        drive.AddRow(Theme.Caption("Items"), _items);
        drive.AddRow(Theme.Caption("Server checks"), _serverChecks);

        // The files that could not be synced, while there are: which, what
        // went wrong, where, and when it is tried again; as the window at the
        // icon lists them. A click shows one in Explorer.
        _notSynced.Chosen += transfer => _app.ShowItem(transfer.Path);
        _notSynced.Measured += FitNotSynced;
        _notSyncedCard.AddRow(_notSynced);
        _notSyncedHeading = Heading("Not synced");
        _notSyncedHeading.Visible = false;

        _activity.Columns.Add("Time");
        _activity.Columns.Add("What happened");
        _activity.SizeChanged += (_, _) => FitActivityColumns();
        UseExplorerLook(_activity);
        _activityCard.AddRow(_activity);

        Add(column, _updateBar, hero, _notSyncedHeading, _notSyncedCard, Heading("Drive"), drive, Heading("Recent activity"), _activityCard);

        // The list takes the height the rest leaves, but keeps a few lines:
        // below that, the page scrolls.
        page.Resize += (_, _) => FitActivity();
        column.Layout += (_, _) => FitActivity();
        _statusPage = page;
        return page;
    }

    private void FitActivity()
    {
        if (_fittingActivity || !_statusPage.Visible)
        {
            return;
        }

        _fittingActivity = true;
        try
        {
            var rest = _statusColumn.Padding.Vertical + _activityCard.Margin.Vertical + _activityCard.Padding.Vertical;
            foreach (Control row in _statusColumn.Controls)
            {
                if (row != _activityCard && row.Visible)
                {
                    rest += row.Height + row.Margin.Vertical;
                }
            }

            var line = Font.Height + LogicalToDeviceUnits(4);
            var height = Math.Max(line * 7, _statusPage.ClientSize.Height - rest);
            if (Math.Abs(_activity.Height - height) > 1)
            {
                _activity.Height = height;
            }
        }
        finally
        {
            _fittingActivity = false;
        }
    }

    private void ShowStatus(DriveSnapshot snapshot)
    {
        var (health, headline, detail) = snapshot.Summary;
        if (_busy is not null)
        {
            (health, headline, detail) = (Health.Busy, _busy + "...", "One moment.");
        }

        _headline.Text = headline;
        _headline.ForeColor = ColorOf(health);
        _headlineDetail.Text = detail;

        var idle = _busy is null && !_app.Busy;
        var setUp = snapshot.Settings.HasRemote;

        // What can be done: choose a remote, fix what keeps it from starting, or start, stop and restart it.
        _setUp.Visible = !snapshot.Running && (!setUp || health == Health.Problem);
        _setUp.Text = setUp ? "Open Settings" : "Choose a remote";
        _openFolder.Visible = setUp || snapshot.Running;
        _openFolder.Enabled = Directory.Exists(snapshot.Settings.SyncRoot.Value);

        // Sync now, for a running drive; while the server is checked, it says so.
        _syncNow.Visible = snapshot.Running;
        _syncNow.Text = _app.Checking ? TrayApp.CheckingText : TrayApp.SyncNowText;
        _syncNow.Enabled = idle && !_app.Checking && snapshot.CanSyncNow;
        _start.Visible = setUp && !snapshot.Running;
        _start.Enabled = idle && snapshot.SettingsProblem is null;
        _stop.Visible = _restart.Visible = snapshot.Running;
        _stop.Enabled = _restart.Enabled = idle;
        _troubleshoot.Visible = setUp && health == Health.Problem;

        var root = snapshot.Status?.SyncRoot ?? snapshot.Settings.SyncRoot.Value;
        _folder.Text = root;
        _folder.LinkArea = Directory.Exists(root) ? new LinkArea(0, root.Length) : new LinkArea(0, 0);
        _remote.Text = setUp || snapshot.Status is not null ? snapshot.Remote : "None chosen yet";
        (_storage.Text, _space.Text) = snapshot.RemoteInfo is { } info
            ? (info.Kind ?? info.Problem ?? "-", info.Problem is null ? SpaceText(info) : "-")
            : snapshot.Rclone is { Usable: true } && (setUp || snapshot.Status is not null)
                ? ("Asking rclone...", "Asking the server...")
                : ("-", "-");
        _storage.ForeColor = snapshot.RemoteInfo?.Problem is null ? SystemColors.ControlText : Theme.Problem;
        _items.Text = ItemsText(snapshot.Status);
        _serverChecks.Text = ServerChecksText(snapshot.Status);

        ShowNotSynced(snapshot.Status?.NotSynced ?? []);
        ShowActivity(snapshot.Status?.RecentActivity ?? []);
    }

    /// <summary>Most files the list of those not synced shows before it scrolls.</summary>
    private const int NotSyncedShown = 3;

    /// <summary>
    /// The files that could not be synced, newest first, as the window at the
    /// icon lists them: the name, what went wrong in red, the folder and when
    /// it is tried again. Hidden while there are none.
    /// </summary>
    private void ShowNotSynced(IReadOnlyList<NotSyncedItem> items)
    {
        _notSyncedHeading.Visible = _notSyncedCard.Visible = items.Count > 0;
        _notSyncedHeading.Text = items.Count >= NotSyncedItem.Most ? $"Not synced: the latest {items.Count}" : "Not synced";
        _notSynced.ShowTransfers(null, items, headings: false);
        FitNotSynced();
    }

    /// <summary>
    /// As high as the first <see cref="NotSyncedShown"/> files; more scroll.
    /// Fitted again whenever the list measures its lines anew: narrower, a
    /// problem may take more lines (never fewer, so a page that gets a scroll
    /// bar for it keeps it, and this ends).
    /// </summary>
    private void FitNotSynced()
    {
        var height = Math.Max(1, _notSynced.HeightOfLines(NotSyncedShown));
        // Changing the docked list's bounds during a nested DPI layout can
        // leave the card using an earlier measurement. Size the row instead.
        var row = _notSyncedCard.RowStyles[0];
        if (row.SizeType != SizeType.Absolute || row.Height != height)
        {
            row.SizeType = SizeType.Absolute;
            row.Height = height;
        }
    }

    /// <summary>"1,234 items tracked; 49.6 MB downloaded since it started", or "-" while the service isn't running.</summary>
    private static string ItemsText(ServiceStatus? status) => status is null
        ? "-"
        : string.Format(
            CultureInfo.CurrentCulture,
            "{0:N0} {1} tracked; {2} downloaded since it started",
            status.ItemsTracked,
            status.ItemsTracked == 1 ? "item" : "items",
            FormatBytes(status.BytesDownloaded));

    /// <summary>
    /// "1,240 folders kept current; 37 to check in the next minute", or "-"
    /// while the service isn't running or has not looked at the server yet.
    /// The folders are those holding something on this PC; one that does not
    /// change on the server is checked less and less often.
    /// </summary>
    internal static string ServerChecksText(ServiceStatus? status) => status is not { FoldersKeptCurrent: > 0 }
        ? "-"
        : string.Format(
            CultureInfo.CurrentCulture,
            "{0:N0} {1} kept current; {2:N0} to check in the next minute",
            status.FoldersKeptCurrent,
            status.FoldersKeptCurrent == 1 ? "folder" : "folders",
            status.FoldersDueSoon);

    /// <summary>An update ready to install, offered at the top of the Status page.</summary>
    private void ShowUpdateBar(UpdateStatus status)
    {
        var ready = status.Stage == UpdateStage.Ready && status.Available is not null;
        _updateBar.Visible = ready;
        if (ready)
        {
            _updateText.Text = $"OpenCfDrive {GitHubReleases.Format(status.Available!)} is ready to install. " +
                               "Installing it restarts OpenCfDrive; syncing stops for the moment it takes.";
            _updateNow.Text = "Restart and update";
            _updateNow.Enabled = _busy is null && !_app.Busy;
        }
    }

    private void ShowActivity(IReadOnlyList<ActivityEntry> entries)
    {
        var shown = (entries.Count, entries.Count > 0 ? entries[^1].Time : default);
        if (shown == _shownActivity)
        {
            return;
        }

        _shownActivity = shown;
        _activity.BeginUpdate();
        _activity.Items.Clear();
        foreach (var entry in entries.Reverse())
        {
            var item = new ListViewItem([entry.Time.LocalDateTime.ToString("T", CultureInfo.CurrentCulture), entry.Message])
            {
                ToolTipText = entry.Message,
            };
            if (entry.Level is "Warning")
            {
                item.ForeColor = Theme.Busy;
            }
            else if (entry.Level is "Error" or "Critical")
            {
                item.ForeColor = Theme.Problem;
            }

            _activity.Items.Add(item);
        }

        if (entries.Count == 0)
        {
            _activity.Items.Add(new ListViewItem(["", "Nothing yet: uploads, downloads, deletes and problems show here."]) { ForeColor = Theme.Subtle });
        }

        _activity.EndUpdate();
        FitActivityColumns();
    }

    private void FitActivityColumns()
    {
        // The time as wide as a time is, and the rest of the visible width
        // for what happened: long lines end in "..." (their tooltip has all
        // of it) instead of adding a horizontal scroll bar.
        if (_activity.Columns.Count == 2)
        {
            var time = TextRenderer.MeasureText(DateTime.Now.ToString("T", CultureInfo.CurrentCulture), _activity.Font).Width + (Font.Height * 3 / 2);
            _activity.Columns[0].Width = time;
            var scrollBar = SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi);
            _activity.Columns[1].Width = Math.Max(Font.Height * 6, _activity.Width - time - scrollBar);
        }
    }
}
