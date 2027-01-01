using System.Diagnostics;
using System.Text;
using OpenCfDrive.Core.Storage;
using ActivityEvent = OpenCfDrive.Core.Control.ActivityEvent;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

internal static class NativeDesktop
{
    [STAThread]
    private static int Main(string[] args)
    {
#if SCOPED_RECALL
        return RecallEntry.Run(args);
#else
        try
        {
#if LIBRARY_LAB
            if (args is ["--inspection-host", var name, var parent])
                return InspectionChannel.Host(name, int.Parse(parent)).GetAwaiter().GetResult();
#if INSPECTION_CI
            if (args is ["--inspection-check", var mode, var endpoint])
                return InspectionCheck.Run(mode, endpoint).GetAwaiter().GetResult();
#endif
#endif
#if PORTABLE_CFAPI && !LIVE_LAB
#if SELECTION_TRIAL
            if (args is ["--selection-endurance"]) return SelectedTrial.Endurance().GetAwaiter().GetResult();
            if (args is ["--selection-trial", ..]) return SelectedTrial.Run(args).GetAwaiter().GetResult();
#endif
            if (args is ["--mixed-review"])
            {
                ApplicationConfiguration.Initialize();
                Theme.UseColorMode(SystemColorMode.System);
                Application.Run(new MixedReview());
                return 0;
            }
#endif
            if (args is ["--worker"]) return NativeWorker.Run().GetAwaiter().GetResult();
#if PORTABLE_CFAPI
            if (args is ["--reconnect"]) return NativeWorker.Run(reconnect: true, persistent: true).GetAwaiter().GetResult();
            if (args is ["--session"]) return NativeWorker.Run(persistent: true).GetAwaiter().GetResult();
#endif
#if HOSTED_NATIVE
            if (args is ["--verify-mixed"]) return HostedMixed.Run().GetAwaiter().GetResult();
            if (args is ["--verify-scale"]) return HostedScale.Run().GetAwaiter().GetResult();
            if (args is ["--verify-hosted"])
            {
                ApplicationConfiguration.Initialize();
                return HostedCycle.Verify().GetAwaiter().GetResult();
            }
#endif
            if (args.Length != 0) return 2;
            ApplicationConfiguration.Initialize();
            Theme.UseColorMode(SystemColorMode.System);
#if LIBRARY_LAB
            if (!SelectWorkspace()) return 0;
#endif
            using var window = new NativeSettings();
            Application.Run(window);
            return 0;
        }
#if PORTABLE_CFAPI
        catch (Exception fault)
        {
            if (Console.IsOutputRedirected && args is ["--worker"] or ["--reconnect"] or ["--session"])
            {
                var lines = new StackTrace(fault, true).GetFrames().Select(frame => frame.GetFileLineNumber())
                    .Where(line => line > 0).Take(5);
                Console.WriteLine($"startup-{fault.HResult}-{string.Join("-", lines)}");
            }
            return 1;
        }
#else
        catch { return 1; }
#endif
#endif
    }
#if LIBRARY_LAB
    private static bool ChooseLocation()
    {
        using var form = new Form { Text = "OpenCfDrive   /   Test workspace", ClientSize = new Size(680, 435),
            StartPosition = FormStartPosition.CenterScreen, BackColor = Theme.Page, AutoScaleMode = AutoScaleMode.Dpi,
            Font = new Font("Segoe UI", 10), MinimumSize = new Size(490, 355) };
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new(18), AutoScroll = true };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var local = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Enrolled folder", DropDownWidth = 750 };
        var remote = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Remote lab folder" };
        var choose = Theme.Button("Browse…");
        var open = Theme.Button("Open settings");
        local.SelectedIndexChanged += (_, _) =>
        {
            remote.Items.Clear();
            foreach (var r in LabLocation.Locations.Where(p => p.Local == (string?)local.SelectedItem))
                remote.Items.Add(r.Remote);
            if (remote.Items.Count > 0) remote.SelectedIndex = 0;
        };
        foreach (var path in LabLocation.Locations.Select(r => r.Local).Distinct()) local.Items.Add(path);
        local.SelectedIndex = 0;
        choose.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { InitialDirectory = (string)local.SelectedItem!,
                ShowNewFolderButton = false, Description = "Choose an enrolled test directory", UseDescriptionForTitle = true };
            if (dialog.ShowDialog(form) != DialogResult.OK) return;
            var index = local.FindStringExact(dialog.SelectedPath);
            if (index >= 0) local.SelectedIndex = index;
            else MessageBox.Show(form, "This directory is outside the approved experiment. No scan started.");
        };
        table.Controls.Add(Theme.Text("Existing folder   /   Keep files in place"));
        table.Controls.Add(local);
        table.Controls.Add(choose);
        table.Controls.Add(Theme.Text("Dedicated Koofr test account   /   Approved folder"));
        table.Controls.Add(remote);
        table.Controls.Add(Theme.Hint("A   Inspect     B   Adopt matches     C   Read on demand"));
        table.Controls.Add(Theme.Hint("D   Test creates and conditional edits only     E   Delete and move disabled"));
        table.Controls.Add(Theme.Text("Production access is off. Edits here can upload real test data."));
        var inspect = Theme.Button("Read-only preflight");
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        actions.Controls.AddRange([inspect, open]);
        inspect.Click += (_, _) =>
        {
            Environment.SetEnvironmentVariable("OCFD_ALPHA_LOCAL", (string)local.SelectedItem!);
            Environment.SetEnvironmentVariable("OCFD_TEST_SUBTREE", (string)remote.SelectedItem!);
            using var preview = new InspectionWindow();
            preview.ShowDialog(form);
        };
        table.Controls.Add(actions);
        form.Controls.Add(table);
        open.DialogResult = DialogResult.OK;
        form.AcceptButton = inspect;
        if (form.ShowDialog() != DialogResult.OK) return false;
        Environment.SetEnvironmentVariable("OCFD_ALPHA_LOCAL", (string)local.SelectedItem!);
        Environment.SetEnvironmentVariable("OCFD_TEST_SUBTREE", (string)remote.SelectedItem!);
        return LabLocation.Resolve() != null;
    }

    private static bool SelectWorkspace()
    {
        Environment.SetEnvironmentVariable("OCFD_TEST_SUBTREE", null);
        Environment.SetEnvironmentVariable("OCFD_ALPHA_LOCAL", null);
        if (LabLocation.Locations.Length != 0) return ChooseLocation();
        var root = Path.Combine(AppContext.BaseDirectory, "pairs");
        if (!Directory.Exists(root)) return true;
        using var dialog = new Form { Text = "OpenCfDrive   /   Test workspace", StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(540, 238), MinimumSize = new Size(440, 215), AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = Theme.Page, Font = new Font("Segoe UI", 10) };
        using var choice = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Paired test folder", DropDownWidth = 560 };
        choice.Items.Add("Workspace root");
        int count = 0;
        bool Visit(string path, int depth)
        {
            using var folder = new OpenCfDrive.Core.Migration.LocalInventory(Path.Combine(root, path), null);
            bool files = false;
            foreach (var item in folder.Children(path, default))
            {
                if (item.Snapshot == null || depth > 5 || ++count > 100) throw new IOException();
                if (item.Directory) files |= Visit(item.Path, depth + 1);
                else files = true;
            }
            if (path.Length > 0 && files) choice.Items.Add(path);
            return files;
        }
        Visit("", 1);
        choice.SelectedIndex = choice.Items.Count > 1 ? 1 : 0;
        var stack = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new(16) };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var existing = Path.Combine(AppContext.BaseDirectory, "Existing");
        using var source = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Existing local test root" };
        var direct = Directory.Exists(existing);
        if (direct)
        {
            dialog.ClientSize = new Size(590, 385);
            using var parent = new OpenCfDrive.Core.Migration.LocalInventory(existing, null);
            LabRoot.Outside(existing);
            foreach (var entry in parent.Children("", default))
                if (entry.Directory && OpenCfDrive.Core.Migration.MigrationPreflight.ValidName(entry.Path))
                    source.Items.Add(entry.Path);
            if (source.Items.Count == 0 || choice.Items.Count < 2) throw new IOException();
            source.SelectedIndex = 0;
            stack.Controls.Add(Theme.Text("Existing test folder   /   Convert in place"));
            stack.Controls.Add(Theme.Hint(existing));
            stack.Controls.Add(source);
            choice.Items.RemoveAt(0);
            choice.SelectedIndex = choice.Items.Count - 1;
        }
        stack.Controls.Add(Theme.Text("Choose a paired test folder"));
        stack.Controls.Add(Theme.Hint("Matches the same relative folder in the dedicated cloud lab. Reopen a saved session with its original selection."));
        stack.Controls.Add(choice);
        var open = Theme.Button("Open settings");
        open.DialogResult = DialogResult.OK;
        stack.Controls.Add(open);
        dialog.Controls.Add(stack);
        dialog.AcceptButton = open;
        if (dialog.ShowDialog() != DialogResult.OK) return false;
        if (direct)
            Environment.SetEnvironmentVariable("OCFD_ALPHA_LOCAL", (string)source.SelectedItem!);
        if (direct || choice.SelectedIndex > 0)
            Environment.SetEnvironmentVariable("OCFD_TEST_SUBTREE", (string)choice.SelectedItem!);
        return true;
    }
#endif
}

internal sealed class WorkerLink : IAsyncDisposable
{
    private readonly Process _worker;
    internal WorkerLink(bool reconnect = false)
    {
        var file = Environment.ProcessPath!;
#if PORTABLE_CFAPI
        if (Path.GetFileName(file) != "OpenCfDriveCfLab.exe") throw new IOException();
        var mode = reconnect ? "--reconnect" : "--session";
#else
        if (Path.GetFileName(file) != "OpenCfDriveNativeLab.exe") throw new IOException();
        const string mode = "--worker";
#endif
        var info = new ProcessStartInfo(file, mode)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("RCLONE", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("OPENCFDRIVE", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        _worker = Process.Start(info) ?? throw new IOException();
    }

#if PORTABLE_CFAPI
    internal async Task Restore(string ticket)
    {
        await _worker.StandardInput.WriteLineAsync(ticket);
        if (await Send("reconnect") != "Reconnected") throw new IOException();
    }
#endif

    internal async Task<string> Send(string command)
    {
        await _worker.StandardInput.WriteLineAsync(command);
#if LIVE_LAB
        // Each independent inventory/readback has its own fixed deadline.
        // Don't abandon this command pipe while two such checks are in flight.
        var limit = TimeSpan.FromSeconds(310);
#else
        var limit = TimeSpan.FromSeconds(50);
#endif
        return await _worker.StandardOutput.ReadLineAsync().WaitAsync(limit) ?? throw new IOException();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _worker.StandardInput.Close();
#if LIBRARY_LAB
            // An explicit end must finish checking resident copies before
            // the root can be retired. Each broker call has its own deadline.
            await _worker.WaitForExitAsync();
#else
            await _worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(50));
#endif
            if (_worker.ExitCode != 0) throw new IOException();
        }
        finally { _worker.Dispose(); }
    }
}

internal sealed class NativeSettings : Form
{
    private readonly NotifyIcon _tray;
    private readonly TrayIcons _icons = new(SystemInformation.SmallIconSize);
    private readonly NativeActivityPanel _panel;
    private readonly Label _status = Theme.Text();
    private readonly Label _batch = Theme.Text();
    private readonly Label _current = new() { AutoEllipsis = true, Dock = DockStyle.Fill, UseMnemonic = false };
    private readonly ProgressBar _progress = new() { Maximum = 1000, Height = 6, Dock = DockStyle.Top, AccessibleName = "File progress" };
    private readonly ToolTip _tips = new();
    private readonly Button _scan = Theme.Button("Scan samples");
    private readonly Button _review = Theme.Button("Review plan");
    private readonly Button _pause = Theme.Button("Pause");
    private readonly Button _cancel = Theme.Button("Cancel transfer");
    private readonly Button _local = Theme.Button("Open folder");
    private readonly Button _remote = Theme.Button("Lab remote");
    private readonly Button _power = Theme.Button("Start worker");
    private readonly Button _diagnostics = Theme.Button("Diagnostics");
#if PORTABLE_CFAPI
    private readonly Button _free = Theme.Button("Free space ▾");
    private readonly ContextMenuStrip _release = new();
    private readonly Button _session = Theme.Button("Keep on exit");
    private bool _saved;
#endif
    private readonly ContextMenuStrip _tools = new();
    private readonly ListView _recent = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        AccessibleName = "Recent native activity", HideSelection = false, ShowItemToolTips = true };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 900 };
    private readonly SemaphoreSlim _io = new(1);
    private readonly Font _heading, _title;
    private long _lastRead;
    private WorkerLink? _link;
    private bool _busy, _exiting, _scanned, _reviewed;
    private IReadOnlyList<ActivityEvent> _rows = [];
    private ActivityHistoryForm? _history;
    private DesktopProgress? _snapshot;
    private string _scanSummary = "";

    internal NativeSettings(bool startWorker = true)
    {
        Text = "OpenCfDrive Native Lab    /    Settings";
        Font = new Font("Segoe UI", 10);
        _heading = Theme.Heading(Font);
        _title = Theme.Title(Font);
        BackColor = Theme.Page;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new(615, 530);
        ClientSize = new(828, 632);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(20, 6, 20, 12), ColumnCount = 1,
            AutoScroll = true, ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) } };
        void Add(Control c, bool fill = false)
        {
            var row = grid.RowStyles.Count;
            grid.RowCount = row + 1;
            grid.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(c, 0, row);
        }
#if PORTABLE_CFAPI
#if LIVE_LAB
        Text = "OpenCfDrive   /   Dedicated cloud lab";
        _remote.Text = "Check cloud";
        Add(Theme.Heading("Koofr Native   /   Live test account", _title));
#if LIBRARY_LAB
        _scan.Text = "Scan folder";
        Add(Theme.Hint(NativeWorker.Direct
            ? "Alpha • In-place sync. Edits upload to the test account. Exit keeps the root registered. Online files need the worker."
            : "Test data only • Files and edits upload automatically. Keep private files out."));
        if (NativeWorker.Direct) Add(Theme.Text("Local   /   " + NativeWorker.LocalPath));
        Add(Theme.Text("Paired folder   /   " + (Environment.GetEnvironmentVariable("OCFD_TEST_SUBTREE") ?? "Workspace root")));
#elif READ_ONLY_VISIT
        Add(Theme.Hint("Read-only cloud • Three selected samples. Local edits stay on this PC."));
#else
        Add(Theme.Hint("Closed sample library. Only the two approved note.txt edits can upload. Keep personal files out."));
#endif
#else
        Text = "OpenCfDrive Native CFAPI Lab    /    Settings";
        Add(Theme.Heading("Koofr Native   /   Temporary CFAPI Lab", _title));
        Add(Theme.Hint("Synthetic files only. Keep on exit lets this lab resume on the same PC. Keep personal files out."));
#endif
        Add(Theme.ButtonRow(_scan, _review, _local, _remote, _free));
#else
        Add(Theme.Heading("Koofr Native   /   Synthetic Lab", _title));
        Add(Theme.Hint("LabLocal ↔ LabRemote on this PC. Synthetic files only. No cloud writes or drive registration."));
        Add(Theme.ButtonRow(_scan, _review, _local, _remote));
#endif
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Theme.Card,
            Margin = new Padding(0, 8, 0, 0), Padding = new Padding(14, 9, 14, 9), ColumnCount = 1,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) } };
        _status.Font = _heading;
        _current.MinimumSize = new Size(0, Font.Height + 8);
        _current.Margin = new Padding(0, 2, 0, 3);
        _batch.ForeColor = Theme.Subtle;
        _progress.Margin = new Padding(0, 4, 0, 4);
        card.Controls.Add(_status);
        card.Controls.Add(_current);
        card.Controls.Add(_progress);
        card.Controls.Add(_batch);
        Add(card);
#if PORTABLE_CFAPI
#if !LIVE_LAB
        var mixed = Theme.Button("Mixed library");
        mixed.Click += (_, _) => { using var window = new MixedReview(); window.ShowDialog(this); };
        Add(Theme.ButtonRow(_pause, _cancel, _power, _session, mixed, _diagnostics));
#else
        Add(Theme.ButtonRow(_pause, _cancel, _power, _session, _diagnostics));
#endif
        _release.Items.Add("Free space on " + PreflightPreview.NativeSample.Primary, null, (_, _) => Run("release"));
        _release.Items.Add("Free space on matched files", null, (_, _) => Run("free-samples"));
        _free.Click += (_, _) => _release.Show(_free, new Point(0, _free.Height));
        _session.Click += (_, _) =>
        {
            var message = _saved
                ? "Stop monitoring, revoke automatic recovery and restore resident files. Both folders stay on disk."
                : "Keep this temporary root registered after exit? On the next launch, review checks run automatically. Changes in both lab folders can sync again. Use End session before removing the app.";
            if (MessageBox.Show(this, message, _saved ? "End this lab session" : "Continue after exit",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                == DialogResult.OK) Run(_saved ? "revoke" : "persist");
        };
#else
        Add(Theme.ButtonRow(_pause, _cancel, _power, _diagnostics));
#endif
        var history = Theme.Button("All activity");
        var hide = Theme.Button("Hide to tray");
        var bar = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize) } };
        bar.Controls.Add(Theme.Heading("Recent activity", _heading));
        var panel = Theme.Button("Sync panel");
        bar.Controls.Add(Theme.ButtonRow(panel, history, hide));
        Add(bar);
        _recent.MinimumSize = new Size(0, Font.Height * 6);
        _recent.BorderStyle = BorderStyle.None;
        _recent.BackColor = Theme.Card;
        _recent.ForeColor = SystemColors.WindowText;
        _recent.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        Add(_recent, true);
        Controls.Add(grid);
        _recent.Columns.Add("Time", 100);
        _recent.Columns.Add("Action", 130);
        _recent.Columns.Add("Status", 130);
        _recent.Columns.Add("Item", 315);
        _recent.Resize += (_, _) => FitColumns();
        DpiChanged += (_, _) => FitColumns();
        _recent.ItemActivate += (_, _) => History(_recent.SelectedItems.Count == 1 ? _recent.SelectedItems[0].Tag as ActivityEvent : null);
        _panel = new NativeActivityPanel(op =>
        {
            if (op == "settings") Restore();
            else if (op == "history") History();
            else if (op == "review") History(review: true);
            else Run(op);
        }, entry => History(entry));
        panel.Click += (_, _) => _panel.Toggle(Cursor.Position);
        _tray = new NotifyIcon { Text = "OpenCfDrive Native Lab", Icon = _icons.For(DriveIndicator.Paused),
            ContextMenuStrip = new ContextMenuStrip(), Visible = startWorker };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || _exiting) return;
            RefreshPanel();
            _panel.Toggle(Cursor.Position);
        };
        var menu = _tray.ContextMenuStrip.Items;
        menu.Add("Open folder", null, (_, _) => Run("local"));
        menu.Add("All activity", null, (_, _) => History());
        menu.Add("Review issues", null, (_, _) => History(review: true));
        var pauseItem = menu.Add("Pause", null, (_, _) => Run(IsPaused ? "resume" : "pause"));
        _tray.ContextMenuStrip.Opening += (_, _) =>
        {
            menu[0].Enabled = _local.Enabled;
            pauseItem.Enabled = _pause.Enabled;
            pauseItem.Text = _pause.Text;
        };
#if LIBRARY_LAB
        if (NativeWorker.Direct)
            menu.Add("Review replaced file", null, (_, _) => { Restore(); Run("inspect-save"); });
#endif
        menu.Add("Settings", null, (_, _) => Restore());
        menu.Add("Exit lab", null, (_, _) =>
        {
#if LIBRARY_LAB
            _quit = true;
#endif
            Close();
        });
        _power.Click += (_, _) => Run(_link == null ? "start" : "stop");
        _pause.Click += (_, _) => Run(IsPaused ? "resume" : "pause");
        _cancel.Click += (_, _) => Run("cancel");
        _tips.SetToolTip(_cancel, "Stop copying before commit and pause. Pending items are retained.");
        _scan.Click += (_, _) => Run("scan");
        _review.Click += (_, _) =>
        {
            if (!_scanned || _busy || _exiting) return;
            using var plan = new NativePlan(_scanSummary);
            if (plan.ShowDialog(this) == DialogResult.OK && _scanned && !IsPaused) Run("approve");
        };
        _local.Click += (_, _) => Run("local");
        _remote.Click += (_, _) => Run("remote");
        history.Click += (_, _) => History();
#if LIBRARY_LAB
        if (NativeWorker.Direct)
        {
            hide.Text = "Exit lab";
            hide.Click += (_, _) => { _quit = true; Close(); };
        }
        else
#endif
        hide.Click += (_, _) => Hide();
        void Diagnostic(string label, string command) => _tools.Items.Add(label, null, (_, _) => Run(command));
#if !LIVE_LAB
        Diagnostic("Read 4 KiB", "range");
#endif
#if PORTABLE_CFAPI
        Diagnostic("Release and recall original", "recall");
        Diagnostic("Restart worker on this root", "restart");
#if !LIVE_LAB
        _tools.Items.Add("Review mirror change to original", null, (_, _) =>
        {
            if (MessageBox.Show(this, "Apply the current synthetic mirror version of original? Only unchanged resident content can be replaced. The previous bytes are retained in the lab vault.",
                "Review remote change", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.OK) Run("revision");
        });
#endif
#else
        Diagnostic("Run scratch cycle", "exercise");
        Diagnostic("Queue local edit", "queue");
        Diagnostic("Sync pair", "sync");
        Diagnostic("Open samples", "folder");
#endif
        _diagnostics.Click += (_, _) => _tools.Show(_diagnostics, new Point(0, _diagnostics.Height));
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        _status.Text = "Worker stopped";
        RefreshPanel();
        _timer.Tick += async (_, _) => await PollAsync();
        Shown += (_, _) =>
        {
            FitColumns();
#if !HOSTED_NATIVE
            if (startWorker) Run("start");
#endif
            _timer.Start();
        };
    }

    private void FitColumns()
    {
        var first = _recent.Columns;
        first[0].Width = TextRenderer.MeasureText(DateTime.Now.ToShortTimeString(), Font).Width + 24;
        first[1].Width = TextRenderer.MeasureText("RemoteDelete", Font).Width + 24;
        first[2].Width = TextRenderer.MeasureText("Acknowledged", Font).Width + 24;
        first[3].Width = Math.Max(LogicalToDeviceUnits(160), _recent.ClientSize.Width - first[0].Width - first[1].Width - first[2].Width - 8);
    }

    private bool IsPaused => _link != null && !NativeActivityPanel.NeedsAttention(_status.Text, _snapshot) &&
        (_snapshot?.Paused == true || _status.Text.StartsWith("Paused by you", StringComparison.Ordinal));

    private void Restore() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    private void History(ActivityEvent? entry = null, bool review = false)
    {
        if (!File.Exists(NativeWorker.History)) { _status.Text = "Start the worker to initialize history"; return; }
        if (_history == null || _history.IsDisposed)
            _history = new ActivityHistoryForm(NativeWorker.History, NativeWorker.LocalPath) { ReviewedFolder = LocateAsync };
        _history.Show();
        if (_history.WindowState == FormWindowState.Minimized) _history.WindowState = FormWindowState.Normal;
        _history.Activate();
        if (entry != null) _ = _history.ShowOperationAsync(entry);
        else if (review) _ = _history.ShowReviewAsync();
        else _ = _history.ShowAllAsync();
    }

    private async Task<string?> LocateAsync()
    {
        await _io.WaitAsync();
        try
        {
            if (_exiting || !_reviewed || _link == null) return null;
            return await _link.Send("local") == "Open local" ? NativeWorker.LocalPath : null;
        }
        catch { await DisconnectAsync(); return null; }
        finally { _io.Release(); }
    }

    private void RefreshPanel()
    {
        if (_exiting) return;
        var message = _status.Text;
        var p = _snapshot;
        var on = _link != null;
        var blocked = NativeActivityPanel.NeedsAttention(message, p);
        var moving = on && p is { Active: true } && !blocked && !IsPaused;
        _tray.Icon = _icons.For(!on ? DriveIndicator.Paused : blocked ? DriveIndicator.Problem :
            IsPaused ? DriveIndicator.Paused : moving || _busy ? DriveIndicator.Syncing :
            !_reviewed ? DriveIndicator.NotSetUp : p?.Remaining > 0 ? DriveIndicator.Warning : DriveIndicator.UpToDate);
        var caption = "Native Lab • " + message;
        _tray.Text = caption.Length > 120 ? caption[..119] + "…" : caption;
        _pause.Text = IsPaused ? "Resume" : "Pause";
        _pause.Enabled = on && !_busy;
        _power.Text = on ? "Stop worker" : "Start worker";
        _power.Enabled = !_busy;
        _scan.Enabled = on && !_reviewed && !_busy && !IsPaused;
        _review.Enabled = _scanned && !_reviewed && on && !_busy && !IsPaused && !blocked;
        _remote.Enabled = _local.Enabled = on && _reviewed && !_busy && !IsPaused;
#if PORTABLE_CFAPI
        _free.Enabled = _local.Enabled && !blocked;
        _session.Enabled = on && _reviewed && !_busy && (_saved || !blocked);
        _session.Text = _saved ? "End session" : "Keep on exit";
        _diagnostics.Enabled = _local.Enabled && !IsPaused;
#else
        _diagnostics.Enabled = _local.Enabled && !blocked && !IsPaused;
#endif
        _cancel.Visible = moving;
        _cancel.Enabled = !_busy && moving;
        _current.Visible = _progress.Visible = moving;
        if (moving && p != null)
        {
            _current.Text = $"{(p.Upload ? "↑ Upload" : "↓ Download")}   {p.Path}";
            _tips.SetToolTip(_current, p.Path);
            _progress.Value = p.Size > 0 ? (int)Math.Clamp((double)p.Done / p.Size * _progress.Maximum, 0, _progress.Maximum) : 0;
        }
        var summary = on && !blocked && !IsPaused ? NativeActivityPanel.BatchSummary(p) : "";
        _batch.Text = moving && p != null ? $"{MainForm.FormatBytes(p.Done)} of {MainForm.FormatBytes(p.Size)}" +
            (p.Speed > 0 ? $"  ·  {MainForm.FormatBytes(p.Speed)}/s" : "") + Environment.NewLine + summary :
            summary.Length > 0 ? summary :
            blocked ? "Keep both copies. Use Review issues in the tray menu before continuing." :
            !on ? "Start the worker to review the sample catalog." :
            IsPaused ? "Pending items are retained. Resume to continue." :
            p is { RecoverySlots: int slots, RecoveryBytes: long bytes } ?
                $"Recovery reserve available at last check: {slots:N0} entries, {MainForm.FormatBytes(bytes)}" :
#if LIVE_LAB
            _reviewed ? "Local changes are monitored. Check cloud for a fresh, budgeted inventory." :
#else
            _reviewed ? "Changes in the two lab folders are monitored automatically." :
#endif
            _scanned ? "Review the matched originals before starting the lab." : "Scan the generated catalog to begin.";
        _panel.Display(message, _rows, on, _busy, p, _reviewed);
    }

    private async Task PollAsync()
    {
        if (_busy || _exiting || _link == null || !_io.Wait(0)) return;
        try
        {
            var value = await _link.Send("progress");
            if (_exiting) return;
            var next = System.Text.Json.JsonSerializer.Deserialize<DesktopProgress>(value) ?? throw new IOException();
            var refresh = _snapshot != next;
            if (refresh)
            {
                _snapshot = next;
                if (_reviewed || next.Paused || next.Blocked) _status.Text = next.Status;
                RefreshPanel();
            }
            // Avoid repeated database reads for each sampled buffer.
            _timer.Interval = next.Active ? 250 : _reviewed ? 750 : 2000;
            if (Environment.TickCount64 - _lastRead >= (refresh ? 600 : 2500)) await LoadActivityAsync();
        }
        catch { await DisconnectAsync(); }
        finally { _io.Release(); }
    }

    private async Task LoadActivityAsync()
    {
        var rows = await Task.Run(() => new SqliteMetadataStore(NativeWorker.History).Activities(25, latestOnly: true));
        _lastRead = Environment.TickCount64;
        ShowRecent(rows);
    }

    internal void ShowRecent(IReadOnlyList<ActivityEvent> rows)
    {
        if (_exiting || _rows.SequenceEqual(rows)) return;
        _rows = rows;
        _recent.BeginUpdate();
        try
        {
            _recent.Items.Clear();
            foreach (var e in rows)
            {
                var path = e.Target == null ? e.Path : e.Path + " → " + e.Target;
                var item = new ListViewItem(new[] { e.Time.LocalDateTime.ToShortTimeString(),
                    e.Kind.ToString(), e.State.ToString(), path }) { Tag = e, ToolTipText = path };
                if (!SystemInformation.HighContrast)
                {
                    item.UseItemStyleForSubItems = false;
                    item.SubItems[2].ForeColor = e.State switch
                    {
                        ActivityState.Blocked or ActivityState.Unknown or ActivityState.Failed => Theme.Problem,
                        ActivityState.Succeeded => Theme.Good,
                        _ => Theme.Busy
                    };
                }
                _recent.Items.Add(item);
            }
        }
        finally { _recent.EndUpdate(); }
        _history?.NotifyChanges();
        RefreshPanel();
    }

    private async Task DisconnectAsync()
    {
        _reviewed = _scanned = false;
        _snapshot = null;
        if (Interlocked.Exchange(ref _link, null) is { } old)
        {
            try { await old.DisposeAsync(); }
            catch
            {
#if PORTABLE_CFAPI
                MessageBox.Show("Cleanup could not be confirmed. Keep the lab files and request review. Do not unregister manually.",
                    "Temporary root requires review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
#endif
            }
        }
        if (!_exiting)
        {
            _status.Text = "Paused • Check the worker and history. No automatic replay.";
            RefreshPanel();
        }
    }

    private async void Run(string command)
    {
        if (_busy || _exiting) return;
        _busy = true;
        await _io.WaitAsync();
        try
        {
            if (_exiting) return;
#if PORTABLE_CFAPI
            if (command == "revoke" && _link != null && _saved)
            {
                var reply = await _link.Send(command);
                if (reply != "Revoked") { _status.Text = reply; return; }
                var closing = _link;
                _link = null;
                _reviewed = _scanned = false;
                _snapshot = null;
                try { await closing.DisposeAsync(); }
                catch
                {
                    MessageBox.Show(this, "Approval ended. Cleanup is not confirmed. Keep both folders and the database for review.",
                        "Cleanup needs attention", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    throw;
                }
                _saved = false;
                _status.Text = "Ended • Files retained locally";
                return;
            }
            if (command == "restart" && _link != null && _reviewed)
            {
                var ticket = _saved ? null : await _link.Send("detach");
                if (ticket is { Length: < 64 }) throw new IOException();
                await _link.DisposeAsync();
                _link = new WorkerLink(ticket != null);
                if (ticket == null)
                {
                    if (await _link.Send("reconnect") != "Reconnected") throw new IOException();
                }
                else await _link.Restore(ticket);
                _status.Text = "Reconnected to the same temporary root";
                return;
            }
#endif
            if (command == "stop")
            {
                await DisconnectAsync();
                _status.Text = "Stopped • Activity retained";
                return;
            }
            if (command == "start" && _link == null)
            {
                _link = new WorkerLink();
#if PORTABLE_CFAPI
                _history?.Dispose();
                _history = null;
                var session = await _link.Send("session");
                if (session is not ("Restore" or "New")) throw new IOException();
                _saved = session == "Restore";
                if (_saved)
                {
                    var resumed = await _link.Send("reconnect");
#if LIBRARY_LAB
                    if (resumed == "Review upload")
                    {
                        if (MessageBox.Show(this,
                            "An upload was interrupted. Check its receipt and read back the test file without resending it? " +
                            "Keep this folder and both copies until verification succeeds.",
                            "Upload needs verification", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes ||
                            await _link.Send("review-receipt") != "Reviewed • Independently confirmed")
                        {
                            _status.Text = "Paused • Unconfirmed upload. Keep both copies.";
                            return;
                        }
                        resumed = await _link.Send("reconnect");
                    }
                    if (resumed == "Disconnecting")
                    {
                        var retiring = _link;
                        _link = null;
                        await retiring.DisposeAsync();
                        _saved = false;
                        _status.Text = "Recovery complete • Files retained. Root disconnected.";
                        return;
                    }
#endif
                    if (resumed != "Reconnected") throw new IOException();
                    _reviewed = true;
                }
                NativeWorker.Attach(await _link.Send("workspace"));
                if (_saved) command = "status";
#endif
            }
            if (_link == null) { _status.Text = "Start the worker first"; return; }
            _status.Text = "Checking…";
            _snapshot = null;
            RefreshPanel();
            var result = await _link.Send(command);
#if LIBRARY_LAB
            if (command == "inspect-save" && result.StartsWith("Replace ", StringComparison.Ordinal))
            {
                if (MessageBox.Show(this, result + "\nA new file replaced the original. Allow this exact local copy to replace the previously verified test version?",
                    "Review file identity change", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                result = await _link.Send("accept-save");
            }
#endif
#if PORTABLE_CFAPI
            if (command == "persist" && result.StartsWith("Saved • ", StringComparison.Ordinal)) _saved = true;
#endif
            if (_exiting) return;
            _status.Text = result;
            if (command == "scan")
            {
                _reviewed = false;
                _scanned = result.StartsWith($"Matched {PreflightPreview.NativeSample.Payloads().Length} • Excluded 0 • ", StringComparison.Ordinal);
                _scanSummary = result;
#if LIBRARY_LAB
                if (NativeWorker.Direct && !_scanned && result.StartsWith("Review required", StringComparison.Ordinal))
                {

                    using var review = new Form { Text = result, Size = new Size(700, 430), StartPosition = FormStartPosition.CenterParent };
                    var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1 };
                    panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    NativePlan.AddPages(panel);
                    review.Controls.Add(panel);
                    review.ShowDialog(this);
                }
#endif
            }
            if (command == "approve")
            {
                _scanned = false;
                _reviewed = result.StartsWith($"Verified {PreflightPreview.NativeSample.Payloads().Length}", StringComparison.Ordinal);
#if LIBRARY_LAB
                if (NativeWorker.Direct && _reviewed) _saved = true;
#endif
            }
            var folder = (command, result) switch
            {
                ("folder", "Open samples") => NativeWorker.SamplesPath,
                ("local", "Open local") => NativeWorker.LocalPath,
                ("remote", "Open remote") => NativeWorker.RemotePath,
                _ => null
            };
            if (folder != null)
            {
#if PORTABLE_CFAPI
                if (command == "local")
                {
                    if (OpenCfDrive.Core.CloudFiles.CloudPlaceholderService.RootIdentity(folder) == null ||
                        !OpenCfDrive.Core.CloudFiles.SyncRootRegistrar.IsSyncRoot(folder)) throw new IOException();
                }
                else
#endif
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                using var explorer = Process.Start(new ProcessStartInfo("explorer.exe")
                    { UseShellExecute = false, ArgumentList = { folder } });
            }
            await LoadActivityAsync();
        }
        catch { await DisconnectAsync(); }
        finally { _io.Release(); _busy = false; RefreshPanel(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _history?.Dispose();
            _panel.Dispose();
            _tools.Dispose();
#if PORTABLE_CFAPI
            _release.Dispose();
#endif
            _tips.Dispose();
            _icons.Dispose();
            _heading.Dispose();
            _title.Dispose();
        }
        base.Dispose(disposing);
    }

#if LIBRARY_LAB
    private bool _quit;
#endif
    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
#if LIBRARY_LAB
        if (NativeWorker.Direct && !_quit && !_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
#endif
        if (_exiting) { e.Cancel = _link != null; return; }
        e.Cancel = true;
        _exiting = true;
        _timer.Stop();
        _tray.Visible = false;
        _status.Text = "Finishing the current operation…";
        await _io.WaitAsync();
        try { await DisconnectAsync(); }
        finally { _io.Release(); }
        if (!IsDisposed) BeginInvoke(Close);
    }
}

// A portable plan reviews the generated catalog only. No credential, real
// directory or permanent approval can be selected in this dialog.
internal sealed class NativePlan : Form
{
    private readonly Font _title;
    private readonly Font _heading;

#if LIBRARY_LAB
    internal static void AddPages(TableLayoutPanel panel)
    {
        var output = new TextBox { Dock = DockStyle.Top, Height = 155, ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Theme.Card, ForeColor = panel.ForeColor,
            AccessibleName = "File and directory findings" };
        var prev = Theme.Button("Previous");
        var next = Theme.Button("Next");
        var label = Theme.Text("");
        int page = 0;
        string FileAt(int index) => Path.Combine(NativeWorker.DirectoryPath, $"findings-{index}.txt");
        void ShowPage()
        {
            using var file = OpenCfDrive.Core.Migration.LocalInventory.Open(FileAt(page), false);
            if (OpenCfDrive.Core.Migration.LocalInventory.Inspect(file, false).Size > 262144) throw new IOException();
            output.Text = File.ReadAllText(FileAt(page));
            label.Text = $"Page {page + 1}";
            prev.Enabled = page > 0;
            next.Enabled = File.Exists(FileAt(page + 1));
        }
        prev.Click += (_, _) => { page--; ShowPage(); };
        next.Click += (_, _) => { page++; ShowPage(); };
        panel.Controls.Add(output);
        panel.Controls.Add(Theme.ButtonRow(prev, label, next));
        ShowPage();
    }
#endif
    internal NativePlan(string scan)
    {
        Text = "Review adoption plan";
        Font = new Font("Segoe UI", 10);
        _title = Theme.Title(Font);
        _heading = Theme.Heading(Font);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Page;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(656, 478);
        MinimumSize = new Size(510, 392);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new(20, 6, 20, 16),
            ColumnCount = 1, ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) } };
        body.Controls.Add(Theme.Heading("Keep existing content", _title));
        body.Controls.Add(Theme.Text(scan, Theme.Good));
        var files = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, AutoSize = true,
            BackColor = Theme.Card, Padding = new(12, 8, 12, 8), Margin = new(0, 8, 0, 0),
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize),
                new ColumnStyle(SizeType.AutoSize) } };
        foreach (var row in PreflightPreview.NativeSample.Payloads())
        {
            files.Controls.Add(Theme.Text(row.Name));
            var bytes = Theme.Text($"{PreflightPreview.NativeSample.Body(row.Text).Length:N0} B");
            bytes.Margin = new(20, 3, 20, 3);
            bytes.TextAlign = ContentAlignment.MiddleRight;
            files.Controls.Add(bytes);
            files.Controls.Add(Theme.Text("Matched", Theme.Good));
        }
#if LIBRARY_LAB
        if (NativeWorker.Direct) AddPages(body);
        else
#endif
        body.Controls.Add(files);
        body.Controls.Add(Theme.Heading("Start the isolated lab", _heading));
#if PORTABLE_CFAPI
#if LIBRARY_LAB
        if (NativeWorker.Direct)
            body.Controls.Add(Theme.Text("Register the selected folder in place. Exit preserves registration. End session recalls offline files and disconnects after verification."));
        else
#endif
        body.Controls.Add(Theme.Text("Register a temporary Windows sync root and convert the matched files in place. A normal exit ends the session unless you select Keep on exit. Files stay on disk."));
#if LIVE_LAB
#if LIBRARY_LAB
        body.Controls.Add(Theme.Text(NativeWorker.Direct ? "Real test account • Files here can upload automatically. Confirm the selected location before continuing. " + NativeWorker.LocalPath : "Real test account • Working copies are converted in the lab root. Source samples are preserved. New files and edits upload automatically."));
#elif READ_ONLY_VISIT
        body.Controls.Add(Theme.Text("Read-only visit. Two remote items are outside this selection. Changes stay local. Keep personal data outside the lab."));
#else
        body.Controls.Add(Theme.Text("Connect the dedicated test account. The broker only accepts note.txt containing first-sync and then second-sync. No other writes."));
#endif
#else
        body.Controls.Add(Theme.Text("Changes in LabLocal and LabRemote on this PC can affect both folders. Only use synthetic files."));
#endif
#else
        body.Controls.Add(Theme.Text("Recheck these samples without uploading or downloading them. This rehearsal does not convert files or register a drive."));
        body.Controls.Add(Theme.Text("Changes in LabLocal and LabRemote on this PC can affect both folders. Only use synthetic files. Approval ends when the worker stops."));
#endif
        var cancel = Theme.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        var confirm = Theme.Button("Verify and start lab");
        confirm.DialogResult = DialogResult.OK;
        body.Controls.Add(Theme.ButtonRow(confirm, cancel));
        Controls.Add(body);
        CancelButton = cancel;
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Shown += (_, _) => body.AutoScrollPosition = Point.Empty;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _title.Dispose(); _heading.Dispose(); }
        base.Dispose(disposing);
    }
}
