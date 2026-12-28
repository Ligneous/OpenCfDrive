using System.Diagnostics;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.App;

internal sealed class InspectionWindow : Form
{
    private readonly Button _scan = Theme.Button("Start inspection");
    private readonly Button _cancel = Theme.Button("Cancel");
    private readonly Button _pause = Theme.Button("Pause");
    private readonly Button _prev = Theme.Button("Previous");
    private readonly Button _next = Theme.Button("Next");
    private readonly Label _status = Theme.Text("Ready to compare ordinary files.");
    private readonly Label _page = Theme.Text();
    private readonly TextBox _rows = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        BackColor = Theme.Card, ForeColor = SystemColors.WindowText, WordWrap = false, ScrollBars = ScrollBars.Both,
        AccessibleName = "Observed paths and local comparison" };
    private readonly ManualResetEventSlim _running = new(true);
    private CancellationTokenSource? _stop;
    private ReportStore? _report;
    private long _index;

    internal InspectionWindow()
    {
        Text = "OpenCfDrive   /   Read-only inspection";
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(805, 570);
        MinimumSize = new Size(590, 410);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = Theme.PagePadding,
            ColumnCount = 1, RowCount = 7, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < layout.RowCount; i++)
            layout.RowStyles.Add(i == 5 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Theme.Heading("A    Compare without syncing", Font));
        layout.Controls.Add(Theme.Text("No cloud writes, downloads or registration. Online files are skipped."));
        layout.Controls.Add(Theme.Hint("Test account only. A match is an observation, never permission to adopt or delete."));
        layout.Controls.Add(Theme.ButtonRow(_scan, _pause, _cancel));
        layout.Controls.Add(_status);
        layout.Controls.Add(_rows);
        layout.Controls.Add(Theme.ButtonRow(_prev, _page, _next));
        Controls.Add(layout);
        Theme.FollowColorMode(this);
        _cancel.Enabled = _pause.Enabled = _prev.Enabled = _next.Enabled = false;
        _scan.Click += async (_, _) => await Scan();
        _cancel.Click += (_, _) => CancelScan();
        _pause.Click += (_, _) =>
        {
            if (_running.IsSet) { _running.Reset(); _pause.Text = "Continue"; }
            else { _running.Set(); _pause.Text = "Pause"; }
        };
        _prev.Click += (_, _) => Display(_index - 1);
        _next.Click += (_, _) => Display(_index + 1);
        FormClosing += (_, e) =>
        {
            if (_stop != null) { CancelScan(); e.Cancel = true; }
        };
        FormClosed += (_, _) => { _report?.Dispose(); _running.Dispose(); };
    }

    private void CancelScan()
    {
        _stop?.Cancel();
        _running.Set();
        _status.Text = "Stopping safely. A reserved read may still finish.";
    }

    private sealed class Updates(ManualResetEventSlim ready, CancellationToken token,
        IProgress<ScanProgress> notify) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress progress)
        {
            if (!token.IsCancellationRequested) ready.Wait(token);
            notify.Report(progress);
        }
    }

    private async Task Scan()
    {
        if (_stop != null) return;
        _scan.Enabled = _next.Enabled = _prev.Enabled = false;
        _cancel.Enabled = _pause.Enabled = true;
        _rows.Clear();
        _page.Text = "";
        _running.Set();
        _stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = _stop.Token;
        _status.Text = "Authenticating the broker and checking the approved inventory…";
        try
        {
            var selection = LabLocation.Resolve() ?? throw new IOException();
            using var root = new LocalInventory(selection.Local, null);
            if (LabLocation.Resolve() != selection) throw new IOException();
            var name = Guid.NewGuid().ToString("N");
            var info = InspectionChannel.StartInfo(Environment.ProcessPath!,
                $"--inspection-host {name} {Environment.ProcessId}");
            info.Environment["OCFD_ALPHA_LOCAL"] = selection.Local;
            info.Environment["OCFD_TEST_SUBTREE"] = selection.Remote;
            using var host = Process.Start(info) ?? throw new IOException();
            await using var reader = await InspectionChannel.Connect(name, host.Id, token);
            var before = await reader.Observe(token);
            // Check the actual peer. A successful exchange with the same user
            // is useful in the test lab but cannot prove a production boundary.
            var missing = NativeReadiness.Missing(new BackendFeatures(RangeSupport.MaySkipPrefix,
                VersionEvidence.ObservedMetadata, ConditionSupport.Unsupported),
                NativeReadiness.SeparatePrincipal(host), false, true);
            var barriers = NativeReadiness.Blocking(NativeTier.Inspect, missing);
            var remote = new InspectionChannel.Inventory(before);
            var excluded = before.Items.Where(i => i.Restricted).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
            _report?.Dispose();
            _report = new ReportStore();
            var progress = new Updates(_running, token, new Progress<ScanProgress>(p =>
            {
                if (_stop?.Token == token && !token.IsCancellationRequested)
                    _status.Text = $"{p.Entries:N0} rows   •   {p.BytesHashed:N0} local bytes compared";
            }));
            var summary = await MigrationPreflight.ScanAsync(selection.Local, remote, row =>
            {
                _running.Wait(token);
                _report.Append(row.RemotePath != null && excluded.Contains(row.RemotePath) && row.Finding != Finding.Conflict
                    ? row with { Finding = Finding.Unknown, Content = ContentEvidence.Unverified,
                        Reason = "restricted-object" } : row);
            }, progress, previewLimit: 0, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var after = await reader.Observe(token);
            if (before.Expires != after.Expires || before.WriteHold != after.WriteHold || !before.Items.SequenceEqual(after.Items) ||
                !root.Unchanged() || LabLocation.Resolve() != selection) throw new IOException();
            await reader.Finish(token);
            await host.WaitForExitAsync(token);
            if (host.ExitCode != 0 || summary.Cancelled) throw new IOException();
            _report.Finish(summary);
            _status.Text = $"{summary.MatchedFiles} matches   •   {summary.Entries} rows   •   " +
                $"{before.Requests + after.Requests} requests   •   {after.Remaining} left\n" +
                $"{excluded.Count} excluded   •   Incomplete evidence" +
                (after.WriteHold ? "   •   Writes held for deletion review" : "") + "\n" +
                (barriers.HasFlag(NativeBarrier.Principal) ? "Same-user broker. Production inspection is blocked." :
                    "Separate identity observed. Production access still disabled.");
            Display(0);
        }
        catch (Exception)
        {
            _status.Text = token.IsCancellationRequested ? "Stopped. Restart to revalidate both sides." :
                "Evidence unavailable or changed. Keep all files and review the connection and enrollment.";
            _rows.Clear();
            _next.Enabled = _prev.Enabled = false;
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            _cancel.Enabled = _pause.Enabled = false;
            _pause.Text = "Pause";
            _scan.Enabled = true;
        }
    }

    private void Display(long index)
    {
        const int size = 10;
        var page = _report!.Read(null, "", index, size);
        _index = page.Index;
        _rows.Lines = page.Rows.Select(row =>
        {
            var result = row.Finding == Finding.Conflict ? "Conflict" :
                row.Content == ContentEvidence.Match ? "Match" :
                row.Content == ContentEvidence.Mismatch ? "Different" :
                row.LocalDirectory == true || row.RemoteDirectory == true ? "Folder" : "Unverified";
            var why = row.Content == ContentEvidence.Unverified ? row.Reason : "MD5 and size • observed";
            return $"{result}    /    {row.LocalPath ?? row.RemotePath}    /    {why}";
        }).ToArray();
        _prev.Enabled = _index > 0;
        _next.Enabled = (_index + 1) * size < page.Total;
        _page.Text = $"Page {_index + 1} of {Math.Max(1, (page.Total + size - 1) / size)}";
    }
}
