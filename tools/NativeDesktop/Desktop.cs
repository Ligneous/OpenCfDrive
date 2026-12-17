using System.Diagnostics;
using System.Text;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

internal static class NativeDesktop
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--worker"]) return NativeWorker.Run().GetAwaiter().GetResult();
#if HOSTED_NATIVE
            if (args is ["--verify-hosted"])
            {
                ApplicationConfiguration.Initialize();
                return HostedCycle.Verify().GetAwaiter().GetResult();
            }
#endif
            if (args.Length != 0) return 2;
            ApplicationConfiguration.Initialize();
            using var window = new NativeSettings();
            Application.Run(window);
            return 0;
        }
        catch { return 1; }
    }
}

internal sealed class WorkerLink : IAsyncDisposable
{
    private readonly Process _worker;
    internal WorkerLink()
    {
        var file = Environment.ProcessPath!;
        if (Path.GetFileName(file) != "OpenCfDriveNativeLab.exe") throw new IOException();
        var info = new ProcessStartInfo(file, "--worker")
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

    internal async Task<string> Send(string command)
    {
        await _worker.StandardInput.WriteLineAsync(command);
        return await _worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(50)) ?? throw new IOException();
    }

    public async ValueTask DisposeAsync()
    {
        try { _worker.StandardInput.Close(); await _worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(50)); }
        finally { _worker.Dispose(); }
    }
}

internal sealed class NativeSettings : Form
{
    private readonly NotifyIcon _tray;
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ListView _recent = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        AccessibleName = "Recent native activity", HideSelection = false };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private readonly FlowLayoutPanel _buttons = new() { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
    private WorkerLink? _link;
    private bool _busy, _exiting;
    private long _latest;

    internal NativeSettings()
    {
        Text = "OpenCfDrive Native Lab    /    Settings";
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new(650, 510);
        ClientSize = new(760, 556);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(22), ColumnCount = 1, RowCount = 6 };
        grid.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var height in new[] { 46, 52, 48, 0, 38, -1 })
            grid.RowStyles.Add(height == -1 ? new(SizeType.Percent, 100) :
                height == 0 ? new(SizeType.AutoSize) : new(SizeType.Absolute, height));
        grid.Controls.Add(new Label { Text = "Koofr Native   /   Synthetic Lab", Font = new(Font.FontFamily, 17, FontStyle.Bold),
            Dock = DockStyle.Fill, AutoEllipsis = true });
        grid.Controls.Add(new Label { Text = "Three generated samples only. No account, rclone or background changes to your files. " +
            "Review leaves files resident. The scratch cycle changes an in-memory copy only.", Dock = DockStyle.Fill, AutoEllipsis = true });
        grid.Controls.Add(_status);
        grid.Controls.Add(_buttons);
        grid.Controls.Add(new Label { Text = "Recent activity", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
        grid.Controls.Add(_recent);
        Controls.Add(grid);
        _recent.Columns.Add("Time", 110);
        _recent.Columns.Add("Action", 125);
        _recent.Columns.Add("Status", 140);
        _recent.Columns.Add("Item", 280);
        _recent.Resize += (_, _) => _recent.Columns[3].Width = Math.Max(160, _recent.ClientSize.Width - 398);
        _tray = new NotifyIcon { Text = "OpenCfDrive Native Lab", Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath),
            ContextMenuStrip = new ContextMenuStrip(), Visible = true };
        _tray.DoubleClick += (_, _) => Restore();
        _tray.ContextMenuStrip.Items.Add("Settings and activity", null, (_, _) => Restore());
        _tray.ContextMenuStrip.Items.Add("All activity", null, (_, _) => History());
        _tray.ContextMenuStrip.Items.Add("Exit lab", null, (_, _) => Close());
        void ActionButton(string title, Action action)
        {
            var button = new Button { Text = title, AutoSize = true, Padding = new(6, 3, 6, 3) };
            button.Click += (_, _) => action();
            _buttons.Controls.Add(button);
        }
        ActionButton("Start worker", () => Run("start"));
        ActionButton("Stop", () => Run("stop"));
        ActionButton("1   Scan samples", () => Run("scan"));
        ActionButton("2   Review plan", () =>
        {
            if (MessageBox.Show(this, "Verify the selected synthetic files? This does not register a drive or enable sync.",
                Text, MessageBoxButtons.OKCancel) == DialogResult.OK) Run("approve");
        });
        ActionButton("Read 4 KiB", () => Run("range"));
        ActionButton("Run scratch cycle", () => Run("exercise"));
        ActionButton("All activity", History);
        ActionButton("Hide to tray", Hide);
        _status.Text = "Stopped • Start the independent worker to begin";
        _timer.Tick += (_, _) => { if (_link != null && !_busy) Run("status"); };
        _timer.Start();
    }

    private void Restore() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    private void History()
    {
        if (!File.Exists(NativeWorker.History)) { _status.Text = "Start the worker to initialize history"; return; }
        new ActivityHistoryForm(NativeWorker.History, NativeWorker.DirectoryPath).Show(this);
    }

    private async void Run(string command)
    {
        if (_busy || _exiting) return;
        _busy = true;
        _buttons.Enabled = false;
        try
        {
            if (command == "stop")
            {
                if (Interlocked.Exchange(ref _link, null) is { } old) await old.DisposeAsync();
                _status.Text = "Stopped • Activity retained";
                return;
            }
            if (command == "start") _link ??= new WorkerLink();
            if (_link == null) { _status.Text = "Start the worker first"; return; }
            if (command != "status") _status.Text = "Checking…";
            var result = await _link.Send(command);
            if (command != "status" || result.StartsWith("Paused")) _status.Text = result;
            _tray.Text = "Native Lab • " + _status.Text;
            var rows = await Task.Run(() => new SqliteMetadataStore(NativeWorker.History).Activities(25));
            if (rows.Count == 0 || rows[0].EventId == _latest) return;
            _latest = rows[0].EventId;
            _recent.BeginUpdate();
            _recent.Items.Clear();
            foreach (var e in rows)
                _recent.Items.Add(new ListViewItem(new[] { e.Time.LocalDateTime.ToShortTimeString(),
                    e.Kind.ToString(), e.State.ToString(), e.Target == null ? e.Path : e.Path + " → " + e.Target }));
            _recent.EndUpdate();
        }
        catch { _status.Text = "Paused • Check the worker and history. No automatic replay."; }
        finally { _busy = false; _buttons.Enabled = true; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _tray.Dispose(); }
        base.Dispose(disposing);
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_exiting) return;
        e.Cancel = true;
        if (_busy) { _status.Text = "Waiting for the active request • Close again after it finishes"; return; }
        _exiting = true;
        _timer.Dispose();
        _tray.Dispose();
        try { if (_link != null) await _link.DisposeAsync(); }
        catch { /* Closed pipe. Never repeat the request. */ }
        BeginInvoke(Close);
    }
}
