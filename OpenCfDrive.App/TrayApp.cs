using System.Diagnostics;
using Microsoft.Win32;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The icon in the notification area (behind the arrow next to the clock,
/// unless the user pins it to the taskbar), its menu, and the window it opens.
/// </summary>
internal sealed class TrayApp : ApplicationContext, IDriveApp
{
    private static readonly TimeSpan VisibleRefresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HiddenRefresh = TimeSpan.FromSeconds(15);

    /// <summary>How often the files are asked for while their window is open: of the service, and by it of rclone; never of the server.</summary>
    private static readonly TimeSpan TransfersRefresh = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long an offline drive is given to say that the server answers
    /// again, after a "Sync now" had it try: a little more than the service
    /// gives the server's check (a request for one name).
    /// </summary>
    private static readonly TimeSpan BackOnlineWait = ServerConnection.CheckTimeout + TimeSpan.FromSeconds(2);

    private readonly SingleInstance _instance;
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _tray;
    private readonly TrayMenu _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly System.Windows.Forms.Timer _transfersTimer = new() { Interval = (int)TransfersRefresh.TotalMilliseconds };
    private readonly ProblemNotifier _problems = new();
    private readonly WindowsNotifications _notifications = WindowsNotifications.Create();
    private readonly TrayIcons _icons = new(SystemInformation.SmallIconSize);
    private readonly CancellationTokenSource _closing = new();
    private readonly UpdateNotifier _updateNotices;
    private readonly ServiceRestarts _restarts = new();
    private readonly ServiceWatch _service = new();
    private int _serviceLookedAt;
    private string? _stateTold;
    private DriveIndicator? _indicatorShown;
    private MainForm? _window;
    private TrayFlyout? _flyout;
    private bool _readingTransfers;
    private Action? _balloonClicked;
    private bool _watching;
    private bool _busy;
    private bool _checking;
    private int _actions;
    private bool _exiting;
    private bool _followingColors;

    public TrayApp(SingleInstance instance, bool showWindow)
    {
        _instance = instance;

        _menu.OpenFolder.Click += (_, _) => OpenFolder();
        _menu.OpenWindow.Click += (_, _) => ShowWindow();
        _menu.NotSynced.Click += (_, _) => ShowStatus();
        _menu.SyncNow.Click += async (_, _) => await SyncNowAsync();
        _menu.Start.Click += async (_, _) => await StartAsync();
        _menu.Stop.Click += async (_, _) => await StopAsync();
        _menu.Restart.Click += async (_, _) => await RestartAsync();
        _menu.OpenLog.Click += (_, _) => OpenLog();
        _menu.InstallUpdate.Click += async (_, _) => await InstallUpdateAsync();
        _menu.Exit.Click += (_, _) => Exit();
        _menu.Opening += (_, _) => UpdateMenu();

        // Creating the menu installed the UI thread's synchronization context.
        _ui = SynchronizationContext.Current!;

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Small,
            Text = "OpenCfDrive",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleFlyout();
            }
        };
        _tray.BalloonTipClicked += (_, _) => (_balloonClicked ?? (() => ShowWindow(settings: !(Monitor.Latest?.Settings.HasRemote ?? false))))();

        _instance.OnSignal(_instance.ShowRequested, () => _ui.Post(_ => ShowWindow(), null));
        _instance.OnSignal(_instance.QuitRequested, () => _ui.Post(_ => Exit(), null));

        // Only the copy the installer put in place updates itself: the MSI
        // installs there, not over a build someone runs from elsewhere.
        Updates = new Updater(
            AppVersion.Current,
            AppVersion.UpdateRepository,
            Updater.DefaultFolder,
            automatic: () => DriveSettingsFile.Load().CheckForUpdates != false,
            unavailable: SignInStartup.IsInstalledCopy
                ? null
                : $"Only the installed copy updates itself; this one runs from {Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}.");
        _updateNotices = new UpdateNotifier(Updates.Status.Stage);
        Updates.Changed += status => _ui.Post(_ => OnUpdateChanged(status), null);

        Monitor.Updated += OnUpdated;
        Monitor.Pulsed += ShowOnTray;
        _service.Ended += exitCode => _ui.Post(async _ => await OnServiceEndedAsync(exitCode), null);
        _timer.Interval = (int)HiddenRefresh.TotalMilliseconds;
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _transfersTimer.Tick += async (_, _) => await RefreshTransfersAsync();

        // Windows' app mode turned light or dark (or high contrast on or off).
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

        _ui.Post(async _ => await StartupAsync(showWindow), null);
    }

    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => _ui.Post(_ => FollowColorMode(), null);

    /// <summary>
    /// Light or dark again as Windows' app mode is now, or as
    /// <paramref name="mode"/> asks (a choice just saved), at once, as
    /// OneDrive does: the window as it is, the flyout and the menu at their
    /// next opening. A mode chosen as always light or always dark stays so.
    /// </summary>
    private void FollowColorMode(SystemColorMode? mode = null)
    {
        // Setting the colours tells the app's windows, which may call back here.
        if (_exiting || _followingColors)
        {
            return;
        }

        _followingColors = true;
        try
        {
            if (!Theme.UseColorMode(mode ?? Theme.Mode))
            {
                return;
            }

            CloseFlyout();
            _menu.Close();
            if (_window is { IsDisposed: false } window)
            {
                window.FollowColorMode();
            }
        }
        finally
        {
            _followingColors = false;
        }
    }

    public DriveMonitor Monitor { get; } = new();

    public Updater Updates { get; }

    public bool Busy => _busy;

    public bool Checking => _checking;

    /// <summary>What "Sync now" is called, in the menu and on the window's button.</summary>
    public const string SyncNowText = "Sync now";

    /// <summary>What it says instead while the service looks at the server.</summary>
    public const string CheckingText = "Checking the server...";

    public DriveSnapshot? Latest => Monitor.Latest;

    public Version CurrentVersion => Updates.Current;

    public UpdateStatus UpdateStatus => Updates.Status;

    public Task CheckForUpdatesAsync() => Updates.CheckNowAsync();

    private async Task StartupAsync(bool showWindow)
    {
        ApplyDefaultSignInStartup();
        await RefreshAsync(probeRclone: true);

        var latest = Monitor.Latest!;
        if (latest.SettingsProblem is null && latest.Settings.HasRemote && !latest.Running)
        {
            await StartAsync();
        }

        if (showWindow)
        {
            ShowWindow(settings: !latest.Settings.HasRemote);
        }
        else if (!latest.Settings.HasRemote)
        {
            ShowBalloon("OpenCfDrive is not set up", "Click here to choose your rclone remote.", ToolTipIcon.Info);
        }

        // After the drive: what an earlier update left, then the checks.
        Updates.Start();
    }

    /// <summary>
    /// The installed app starts at sign-in unless the user turned that off.
    /// Decided once, on its first start; a build someone runs from the
    /// repository never adds itself.
    /// </summary>
    private static void ApplyDefaultSignInStartup()
    {
        try
        {
            var saved = DriveSettingsFile.Load();
            if (saved.StartAtSignIn is null && SignInStartup.IsInstalledCopy)
            {
                SignInStartup.Enable();
                DriveSettingsFile.Save(saved with { StartAtSignIn = true });
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The window shows the settings problem.
        }
    }

    public async Task RefreshAsync(bool probeRclone = false)
    {
        // The files that could not be synced come with the status: read as
        // often while the window at the icon shows them.
        var visible = _window is { Visible: true };
        _timer.Interval = (int)(visible || _flyout is { IsDisposed: false, Visible: true } ? VisibleRefresh : HiddenRefresh).TotalMilliseconds;
        try
        {
            await Monitor.RefreshAsync(
                rcloneMaxAge: probeRclone ? TimeSpan.Zero : visible ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(1),
                remoteMaxAge: probeRclone ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Refresh failed: {ex}");
        }
    }

    private void OnUpdated(DriveSnapshot snapshot)
    {
        ShowOnTray(snapshot);
        _window?.ShowSnapshot(snapshot);
        NotifyProblems(snapshot);
        Watch(snapshot);
        Follow(snapshot);
    }

    /// <summary>
    /// Follows a running service the app did not start itself (it was
    /// running before the app), to learn how it ends; one the app starts is
    /// followed from its start (<see cref="StartServiceAsync"/>).
    /// </summary>
    private void Follow(DriveSnapshot snapshot)
    {
        if (_exiting || snapshot.Status is not { } status ||
            status.ProcessId == _service.ProcessId || status.ProcessId == _serviceLookedAt)
        {
            return;
        }

        _serviceLookedAt = status.ProcessId;
        if (SyncService.Open(status.ProcessId) is { } process)
        {
            _service.Follow(process);
        }
    }

    /// <summary>Starts the drive's service, and follows it once it runs.</summary>
    private Task<string?> StartServiceAsync(string syncRoot) => SyncService.StartAsync(syncRoot, _service.Follow);

    /// <summary>
    /// The service ended. A crash (see <see cref="ServiceRestarts.IsCrash"/>)
    /// starts it again and says so, unless it keeps crashing. A stop someone
    /// asked for is left alone, as is any end during the app's own start,
    /// stop or save, which starts the service again itself where it should.
    /// </summary>
    private async Task OnServiceEndedAsync(int exitCode)
    {
        _serviceLookedAt = 0;
        if (_exiting || _busy || !ServiceRestarts.IsCrash(exitCode) ||
            Monitor.Latest is not { SettingsProblem: null, Settings.HasRemote: true } latest)
        {
            return;
        }

        var crash = ServiceRestarts.Describe(exitCode);
        if (!_restarts.TryRestart(DateTime.UtcNow))
        {
            CrashLog.Write($"The sync service crashed ({crash}). Not started again: it crashed {ServiceRestarts.MaxRestarts} times within an hour before.");
            ShowBalloon(
                "OpenCfDrive: the sync service keeps crashing",
                $"It crashed again ({crash}), so it was left stopped. Start it again from the menu.",
                ToolTipIcon.Warning,
                ShowStatus);
            await RefreshAsync();
            return;
        }

        CrashLog.Write($"The sync service crashed ({crash}). Starting it again.");
        ShowBalloon(
            "OpenCfDrive: syncing started again",
            $"The sync service crashed ({crash}) and was started again.",
            ToolTipIcon.Warning,
            ShowStatus);
        await RunAsync("Starting again", () => StartServiceAsync(latest.Settings.SyncRoot.Value));
    }

    /// <summary>
    /// The icon for the drive's state (see <see cref="TrayIcons"/>), and a
    /// tooltip with the headline and, while it syncs, is offline or has
    /// files it could not sync, what it is doing. During a "Sync now", that
    /// it is checking the server.
    /// </summary>
    private void ShowOnTray(DriveSnapshot snapshot)
    {
        var indicator = snapshot.Indicator;
        if (indicator != _indicatorShown)
        {
            _tray.Icon = _icons.For(indicator);
            _indicatorShown = indicator;
        }

        var (_, headline, _) = snapshot.Summary;
        var text = $"OpenCfDrive: {headline}";
        if (_checking)
        {
            text += "\n" + CheckingText;
        }
        else if (indicator == DriveIndicator.Warning && snapshot.Status?.NotSynced is { Count: > 0 })
        {
            text += "\nClick to see which, and what went wrong.";
        }
        else if (indicator is DriveIndicator.Syncing or DriveIndicator.Offline or DriveIndicator.Warning &&
                 snapshot.Status?.Activity?.Describe() is { Length: > 0 } doing)
        {
            text += "\n" + doing;
        }

        if (_flyout is { IsDisposed: false, Visible: true } flyout)
        {
            flyout.ShowSnapshot(snapshot);
        }

        // Windows takes 127 characters.
        _tray.Text = text.Length <= 127 ? text : text[..126] + "…";
    }

    /// <summary>
    /// While the service runs, it tells the app each change as it happens
    /// (see <see cref="ServiceControl.WatchAsync"/>), so the icon shows
    /// syncing when it starts and stops, not at the next refresh. Once the
    /// service ends, the app looks again at once, and watches the next one;
    /// one that does not answer is tried again at the next refresh.
    /// </summary>
    private void Watch(DriveSnapshot snapshot)
    {
        if (_watching || _exiting || snapshot.Status is null)
        {
            return;
        }

        _watching = true;
        _ = WatchAsync(snapshot.Settings.SyncRoot.Value);
    }

    private async Task WatchAsync(string syncRoot)
    {
        bool heard;
        try
        {
            heard = await ServiceControl.WatchAsync(
                syncRoot, pulse => _ui.Post(_ => OnPulse(pulse), null), TimeSpan.FromSeconds(2), _closing.Token);
        }
        finally
        {
            _watching = false;
        }

        if (heard && !_exiting)
        {
            await RefreshAsync();
        }
    }

    /// <summary>
    /// A change the service told: the icon follows at once. A new state, a
    /// new sync problem, or another number of files not synced also reads the
    /// whole status, which says more (which files, and why) and notifies the
    /// user.
    /// </summary>
    private void OnPulse(ServicePulse pulse)
    {
        if (_exiting)
        {
            return;
        }

        var before = Monitor.Latest?.Status;
        Monitor.Apply(pulse);
        if (before is not null && before.ProcessId == pulse.ProcessId &&
            (pulse.State != before.State || pulse.ProblemsReported != before.ProblemsReported ||
             pulse.Activity.Failing != (before.Activity?.Failing ?? 0)))
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// Tells the user about every failure: the drive itself in trouble or
    /// offline (once per new state), and each file or folder that could not
    /// be synced (see <see cref="ProblemNotifier"/>). Clicking opens the
    /// Status page, which lists the files not synced and the activity.
    /// </summary>
    private void NotifyProblems(DriveSnapshot snapshot)
    {
        if (_exiting)
        {
            return;
        }

        var (health, headline, detail) = snapshot.Summary;
        var troubled = health == Health.Problem || snapshot.Status?.State == ServiceState.Offline;
        if (!troubled)
        {
            _stateTold = null;
        }
        else if (headline != _stateTold)
        {
            _stateTold = headline;
            ShowBalloon($"OpenCfDrive: {headline}", detail, ToolTipIcon.Warning, ShowStatus);
            return;
        }

        if (_problems.Next(snapshot.Status) is { } notice)
        {
            ShowBalloon(notice.Title, notice.Text, ToolTipIcon.Warning, ShowStatus);
        }
    }

    private void UpdateMenu() => _menu.Show(Monitor.Latest, Updates.Status, _busy, _checking);

    private void OnUpdateChanged(UpdateStatus status)
    {
        if (_exiting)
        {
            return;
        }

        _window?.ShowUpdate(status);

        // A download ready to install, or a version out that could not be
        // downloaded (see UpdateNotifier for when each is said).
        if (_updateNotices.Next(status) is { } notice)
        {
            ShowBalloon(
                notice.Title,
                notice.Text,
                ToolTipIcon.Info,
                notice.Install
                    ? async () => await InstallUpdateAsync(ask: true)
                    : notice.Page is { } page ? () => Open(page) : null);
        }
    }

    public void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowProblem($"{target} could not be opened: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops syncing, so nothing the installer replaces is in use, starts the
    /// downloaded installer and exits; the installer opens the app again,
    /// which starts syncing.
    /// </summary>
    public async Task InstallUpdateAsync(bool ask = false)
    {
        var status = Updates.Status;
        if (status.Stage != UpdateStage.Ready || status.Available is not { } version)
        {
            return;
        }

        if (ask && MessageBox.Show(
                $"Install OpenCfDrive {GitHubReleases.Format(version)} now?\n\nOpenCfDrive closes, stops syncing for the moment " +
                "the installer takes, and opens again.",
                "Update OpenCfDrive",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information) != DialogResult.OK)
        {
            return;
        }

        if (Monitor.Latest is { Running: true } latest &&
            await RunAsync("Stopping syncing for the update", () => SyncService.StopAsync(latest.Settings.SyncRoot.Value)) is not null)
        {
            return;
        }

        if (Updates.BeginInstall() is not { } installer)
        {
            ShowProblem("The downloaded update is gone; check for updates again.");
            return;
        }

        try
        {
            Process.Start(Updater.InstallCommand(installer, Updates.InstallLog, Environment.ProcessPath!))?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowProblem($"The installer could not be started: {ex.Message}");
            return;
        }

        Exit();
    }

    /// <summary>
    /// The click on the icon: the window of the drive's files, or away with
    /// it. Without a remote there is nothing to show yet: the app's window,
    /// to choose one.
    /// </summary>
    private void ToggleFlyout()
    {
        if (Monitor.Latest is { Settings.HasRemote: false })
        {
            ShowWindow(settings: true);
            return;
        }

        // The press that comes before the click already took it away.
        if (_flyout is { IsDisposed: false } before &&
            (before.Visible || Environment.TickCount64 - before.HiddenAt < SystemInformation.DoubleClickTime))
        {
            before.Hide();
            CloseFlyout();
            return;
        }

        CloseFlyout();
        var flyout = _flyout = new TrayFlyout(this);
        flyout.VisibleChanged += (_, _) => _transfersTimer.Enabled = flyout.Visible;
        if (Monitor.Latest is { } latest)
        {
            flyout.ShowSnapshot(latest);
        }

        flyout.PlaceNear(Cursor.Position);
        flyout.Show();
        flyout.Activate();
        _ = RefreshTransfersAsync();
        _ = RefreshAsync(); // the files not synced, as they are now
    }

    private void CloseFlyout()
    {
        _transfersTimer.Stop();
        _flyout?.Dispose();
        _flyout = null;
    }

    private async Task RefreshTransfersAsync()
    {
        if (_readingTransfers || _flyout is not { IsDisposed: false, Visible: true } flyout || Monitor.Latest is not { } latest)
        {
            return;
        }

        _readingTransfers = true;
        try
        {
            var transfers = latest.Running
                ? await ServiceControl.GetTransfersAsync(latest.Settings.SyncRoot.Value, TimeSpan.FromSeconds(5), _closing.Token)
                : null;
            if (flyout is { IsDisposed: false, Visible: true })
            {
                flyout.ShowTransfers(transfers);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
        finally
        {
            _readingTransfers = false;
        }
    }

    public void ShowItem(string path)
    {
        if (Monitor.Latest?.Settings.SyncRoot.Value is not { } root)
        {
            return;
        }

        var local = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(local) || Directory.Exists(local))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{local}\"") { UseShellExecute = false })?.Dispose();
        }
        else if (Path.GetDirectoryName(local) is { } folder && Directory.Exists(folder))
        {
            Open(folder); // renamed or deleted since
        }
        else
        {
            OpenFolder();
        }
    }

    /// <summary>The window's Status page: how the drive is doing, which files could not be synced and why.</summary>
    public void ShowStatus()
    {
        ShowWindow();
        _window?.ShowStatusPage();
    }

    public void ShowWindow(bool settings = false)
    {
        if (_window is null || _window.IsDisposed)
        {
            _window = new MainForm(this);
            _window.VisibleChanged += async (_, _) => await RefreshAsync(probeRclone: _window.Visible);
        }

        // The first time, where the icon was clicked.
        _window.PlaceOn(Screen.FromPoint(Cursor.Position));

        if (Monitor.Latest is { } latest)
        {
            _window.ShowSnapshot(latest);
        }

        _window.ShowUpdate(Updates.Status);
        if (settings)
        {
            _window.ShowSettingsPage();
        }

        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized)
        {
            _window.WindowState = FormWindowState.Normal;
        }

        _window.Activate();
    }

    public async Task StartAsync()
    {
        var latest = Monitor.Latest;
        if (latest is null)
        {
            return;
        }

        await RunAsync("Starting", () => StartServiceAsync(latest.Settings.SyncRoot.Value));
    }

    public async Task StopAsync()
    {
        var latest = Monitor.Latest;
        if (latest is null)
        {
            return;
        }

        await RunAsync("Stopping", () => SyncService.StopAsync(latest.Settings.SyncRoot.Value));
    }

    public async Task RestartAsync()
    {
        var latest = Monitor.Latest;
        if (latest is null)
        {
            return;
        }

        var root = latest.Settings.SyncRoot.Value;
        await RunAsync("Restarting", async () => await SyncService.StopAsync(root) ?? await StartServiceAsync(root));
    }

    /// <summary>
    /// "Sync now": the service looks at the server at once, at every folder
    /// it keeps current, without waiting for each one's turn. Meanwhile the
    /// icon's tooltip, its menu and the window's button say that it is
    /// checking; syncing can still be stopped. A run that did not finish is
    /// told. So is a drive that is offline afterwards (the server cannot be
    /// reached), in the notification a drive going offline always gets.
    /// </summary>
    public async Task SyncNowAsync()
    {
        if (_busy || _checking || Monitor.Latest is not { CanSyncNow: true } latest)
        {
            return;
        }

        var root = latest.Settings.SyncRoot.Value;
        var wasOffline = latest.Status?.State == ServiceState.Offline;
        var (actions, told) = (_actions, _stateTold);
        ShowChecking(true);
        bool finished;
        try
        {
            finished = await ServiceControl.RequestSyncAsync(root, ServiceControl.SyncRequestTimeout);

            // Offline, the run only has the service try the server again,
            // and is answered before the server is: whether it answers shows
            // when the service says the drive is back online.
            if (finished && wasOffline)
            {
                await BackOnlineAsync(BackOnlineWait);
            }
        }
        finally
        {
            ShowChecking(false);
        }

        if (_exiting)
        {
            return;
        }

        // The user asked, so a drive in trouble is told again, even one that
        // was offline before; not twice, when this run's result was told as
        // it came.
        if (finished && _stateTold == told)
        {
            _stateTold = null;
        }

        await RefreshAsync();

        // A start, stop or save meanwhile ends the run: the user's own doing.
        if (!finished && _actions == actions)
        {
            ShowProblem(ServiceControl.IsRunning(root)
                ? "OpenCfDrive could not finish checking the server: the sync run failed or took too long. The log may say why."
                : "OpenCfDrive could not check the server: the sync service stopped.");
        }
    }

    /// <summary>
    /// Waits until the service says its drive is no longer offline (it tells
    /// a watching app each change); false if it has not within
    /// <paramref name="wait"/>.
    /// </summary>
    private async Task<bool> BackOnlineAsync(TimeSpan wait)
    {
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(DriveSnapshot snapshot)
        {
            if (snapshot.Status?.State != ServiceState.Offline)
            {
                back.TrySetResult();
            }
        }

        Monitor.Pulsed += Look;
        Monitor.Updated += Look;
        try
        {
            if (Monitor.Latest is { } latest)
            {
                Look(latest);
            }

            await back.Task.WaitAsync(wait, _closing.Token);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            Monitor.Pulsed -= Look;
            Monitor.Updated -= Look;
        }
    }

    /// <summary>Marks a "Sync now" under way (or over): the icon's tooltip and the window say so.</summary>
    private void ShowChecking(bool checking)
    {
        _checking = checking;
        if (!_exiting && Monitor.Latest is { } latest)
        {
            ShowOnTray(latest);
            _window?.ShowSnapshot(latest);
        }
    }

    /// <summary>
    /// Saves new settings and carries them out: a moved drive is unregistered
    /// from its old folder (left as an ordinary folder), and a running service
    /// restarts with them. Returns why it could not, or null.
    /// </summary>
    public async Task<string?> ApplySettingsAsync(DriveSettings settings, DriveChange change)
    {
        var before = Monitor.Latest!.Settings;
        var after = DriveSettingsFile.Resolve(settings);
        var syncChanged =
            !string.Equals(before.SyncRoot.Value, after.SyncRoot.Value, StringComparison.OrdinalIgnoreCase) ||
            before.Remote.Value != after.Remote.Value ||
            before.ManageRclone != after.ManageRclone ||
            (after.ManageRclone
                ? before.RclonePath != after.RclonePath || before.RcloneConfig != after.RcloneConfig
                : before.RcUrl.Value != after.RcUrl.Value || before.RcUser != after.RcUser || before.RcPassword != after.RcPassword);

        return await RunAsync("Applying the settings", async () =>
        {
            if (syncChanged && await SyncService.StopAsync(before.SyncRoot.Value) is { } notStopped)
            {
                return notStopped;
            }

            if (syncChanged && (!CanSwitch(before.SyncRoot.Value) || !CanSwitch(after.SyncRoot.Value)))
                return "Sync settings cannot change while a journal is missing, unreadable or has pending work.";

            static bool CanSwitch(string root) => SqliteMetadataStore.MayChangeDrive(
                SyncStatePaths.DatabasePath(root), SyncStatePaths.FallbackDatabasePath(root));

            // First, while nothing else has changed yet: the state of a folder
            // that held another remote's drive no longer applies.
            if (change.DiscardOldState)
            {
                var state = SyncStatePaths.DatabasePath(after.SyncRoot.Value);
                if (!SqliteMetadataStore.CanDiscardState(state))
                    return "Cannot discard previous sync state. Check pending operations and database access first.";
                SqliteMetadataStore.DiscardSettled(state);
            }

            if (change.OldSyncRootToUnregister is { } oldRoot && SyncRootRegistrar.IsSyncRoot(oldRoot))
            {
                var result = await Task.Run(() => new SyncRootRegistrar().Unregister(oldRoot));
                if (!result.Success)
                {
                    return $"The old drive folder could not be unregistered: {result.Message}";
                }
            }

            DriveSettingsFile.Save(settings);
            FollowColorMode(Theme.ModeFor(settings.Theme));
            if (settings.StartAtSignIn == true)
            {
                SignInStartup.Enable();
            }
            else
            {
                SignInStartup.Disable();
            }

            return syncChanged && after.HasRemote
                ? await StartServiceAsync(after.SyncRoot.Value)
                : null;
        }, report: false);
    }

    /// <summary>
    /// Downloads rclone from rclone.org into OpenCfDrive's own folder (it is
    /// used when none was chosen and none is on PATH), then lets a service
    /// that was missing it start again. Returns why it failed, or null.
    /// </summary>
    public async Task<string?> DownloadRcloneAsync(IProgress<string> progress)
    {
        return await RunAsync("Downloading rclone", async () =>
        {
            try
            {
                await RcloneDownloader.DownloadAsync(RcloneLocator.DownloadFolder, progress);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException
                                           or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return $"rclone could not be downloaded: {ex.Message}";
            }

            var latest = Monitor.Latest;
            if (latest is null || !latest.Settings.HasRemote || !latest.Settings.ManageRclone)
            {
                return null;
            }

            var root = latest.Settings.SyncRoot.Value;
            return latest.Status?.Rclone?.State is "NotFound" or "Failed"
                ? await SyncService.StopAsync(root) ?? await StartServiceAsync(root)
                : latest.Running ? null : await StartServiceAsync(root);
        }, report: false);
    }

    /// <summary>The log of the rclone the service runs: where it writes, or where it would.</summary>
    public static string RcloneLogPath(DriveSnapshot? snapshot) =>
        snapshot?.Status?.Rclone?.LogPath is { Length: > 0 } log
            ? log
            : Path.Combine(Path.GetDirectoryName(SyncStatePaths.StateRoot)!, "logs", "rclone.log");

    public void OpenRcloneLog()
    {
        var log = RcloneLogPath(Monitor.Latest);
        if (File.Exists(log))
        {
            Process.Start(new ProcessStartInfo(log) { UseShellExecute = true })?.Dispose();
        }
        else
        {
            ShowProblem($"There is no rclone log yet ({log}).");
        }
    }

    /// <summary>Runs one start, stop or save at a time; returns why it failed, or null.</summary>
    private async Task<string?> RunAsync(string what, Func<Task<string?>> action, bool report = true)
    {
        if (_busy)
        {
            return "OpenCfDrive is busy with something else; try again in a moment.";
        }

        _busy = true;
        _actions++;
        _window?.ShowBusy(what);
        string? problem;
        try
        {
            problem = await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            problem = ex.Message;
        }
        finally
        {
            _busy = false;
        }

        await RefreshAsync(probeRclone: true);
        _window?.ShowBusy(null);
        if (problem is not null && report)
        {
            ShowProblem(problem);
        }

        return problem;
    }

    public void ShowProblem(string problem)
    {
        if (_window is { Visible: true })
        {
            MessageBox.Show(_window, problem, "OpenCfDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            ShowBalloon("OpenCfDrive", problem, ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// A Windows notification (kept in the notification centre); clicking it
    /// runs <paramref name="clicked"/>, or opens the window. Where Windows
    /// refuses one, the tray icon's balloon.
    /// </summary>
    private void ShowBalloon(string title, string text, ToolTipIcon icon, Action? clicked = null)
    {
        var onClick = clicked ?? (() => ShowWindow(settings: !(Monitor.Latest?.Settings.HasRemote ?? false)));
        if (_notifications.Show(title, text, () => _ui.Post(_ => onClick(), null)))
        {
            return;
        }

        _balloonClicked = clicked;

        // What Windows takes: 63 characters of title, 255 of text.
        title = title.Length <= 63 ? title : title[..62] + "…";
        text = string.IsNullOrWhiteSpace(text) ? " " : text.Length <= 255 ? text : text[..254] + "…";
        _tray.ShowBalloonTip(10_000, title, text, icon);
    }

    public void OpenFolder()
    {
        var root = Monitor.Latest?.Settings.SyncRoot.Value;
        if (root is not null && Directory.Exists(root))
        {
            Process.Start(new ProcessStartInfo(root) { UseShellExecute = true })?.Dispose();
        }
    }

    /// <summary>The service's log file: where the running service writes, or where it would.</summary>
    public static string LogPath(DriveSnapshot? snapshot) =>
        string.IsNullOrEmpty(snapshot?.Status?.LogPath)
            ? Path.Combine(Path.GetDirectoryName(SyncStatePaths.StateRoot)!, "logs", "OpenCfDrive.log")
            : snapshot.Status.LogPath;

    public void OpenLog()
    {
        var log = LogPath(Monitor.Latest);
        if (File.Exists(log))
        {
            Process.Start(new ProcessStartInfo(log) { UseShellExecute = true })?.Dispose();
        }
        else
        {
            ShowProblem($"There is no log yet ({log}).");
        }
    }

    private void Exit()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        _closing.Cancel();
        _timer.Stop();
        _service.Dispose();
        Updates.Dispose();
        _window?.CloseForExit();
        _tray.Visible = false;
        _tray.Dispose();
        _icons.Dispose();
        CloseFlyout();
        _transfersTimer.Dispose();
        _menu.Dispose();
        ExitThread();
    }
}
