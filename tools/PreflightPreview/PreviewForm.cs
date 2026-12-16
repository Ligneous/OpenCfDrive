using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.App;
using OpenCfDrive.Core.Migration;

namespace PreflightPreview;

internal sealed class PreviewForm : Form
{
    private const int PageSize = 50;
    private static readonly string[] Categories =
        ["Identical", "Different", "Local only", "Remote only", "Conflict", "Unknown", "Paired folders"];
    private readonly ComboBox _library = Choice("Local library", "Working copy", "Archive");
    private readonly ComboBox _folder = Choice("Remote folder", "Sample / Documents", "Sample / Missing page", "Sample / Large catalog", "Sample / Unverified list", "Sample / Matched library", "rclone / Synthetic mapping", "Koofr Native / Synthetic Lab");
    private readonly ComboBox _filter = Choice("Finding", ["All findings", .. Categories]);
    private readonly TextBox _search = new() { AccessibleName = "Search all findings", PlaceholderText = "Search paths or reasons", Dock = DockStyle.Fill };
    private readonly Button _start = Theme.Button("Start scan");
    private readonly Button _cancel = Theme.Button("Cancel");
    private readonly Button _previous = Theme.Button("Previous");
    private readonly Button _next = Theme.Button("Next");
    private readonly Label _status = Theme.Text();
    private readonly Label _reuse = Theme.Text();
    private readonly Label _totals = Theme.Text();
    private readonly Label _counts = Theme.Text();
    private readonly Label _pageInfo = Theme.Text();
    private readonly ProgressBar _busy = new() { Dock = DockStyle.Fill, Height = 5, Margin = new Padding(0, 6, 0, 6) };
    private readonly DataGridView _grid = new()
    {
        AccessibleName = "Inventory findings", Dock = DockStyle.Fill, ReadOnly = true,
        BackgroundColor = Theme.Card, BorderStyle = BorderStyle.None, GridColor = Theme.CardBorder,
        RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowTemplate = { Height = 29 }, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable, Margin = Padding.Empty
    };
    private readonly Font _title = Theme.Title(SystemFonts.MessageBoxFont!);
    private readonly Font _heading = Theme.Heading(SystemFonts.MessageBoxFont!);
    private CancellationTokenSource? _active;
    private bool _closing;
    private readonly Button _export = Theme.Button("Export JSON");
    private ReportStore? _store;
    private AdoptionSession? _session;
    private readonly Button _confirm = Theme.Button("Review adoption");
    private readonly Button _read = Theme.Button("Read sample range");
    private readonly Button _sync = Theme.Button("Review sync start");
    private readonly Label _outcome = Theme.Text();
    private long _page;
    private long _request;
    internal Task PageReady { get; private set; } = Task.CompletedTask;

    public PreviewForm()
    {
        Text = "Adoption wizard • OpenCfDrive Lab";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(980, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Page;
        AutoScroll = true;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = Theme.PagePadding, ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control control, bool fill = false)
        {
            layout.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, layout.RowCount++);
        }

        var heading = Theme.Text("Adopt a library  /  Synthetic rehearsal");
        heading.Font = _title;
        Add(heading);
        Add(Theme.Hint("1  Compare samples     2  Confirm matched files     3  Review sync separately. No conversion, eviction or network access."));
        Add(Bar((Theme.Text("Local library"), 0), (_library, 40), (Theme.Text("Remote folder"), 0),
            (_folder, 60), (_start, 0), (_cancel, 0)));
        Add(_busy);
        Add(_status);
        _reuse.Font = _heading;
        var summary = Bar((_reuse, 100));
        summary.BackColor = Theme.Card;
        summary.Padding = Theme.CardPadding;
        summary.RowCount = 3;
        summary.Controls.Add(_totals, 0, 1);
        summary.Controls.Add(_counts, 0, 2);
        Add(summary);
        Add(Bar((_filter, 35), (Theme.Text("Search"), 0), (_search, 65)));
        _grid.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex != 0 || e.Value is not string finding || SystemInformation.HighContrast) return;
            e.CellStyle!.ForeColor = finding switch
            {
                "Identical" => Theme.Good,
                "Conflict" => Theme.Problem,
                "Different" or "Unknown" => Theme.Busy,
                _ => SystemColors.WindowText
            };
        };
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = SystemColors.ControlText;
        _grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _grid.DefaultCellStyle.Padding = new Padding(4, 3, 4, 3);
        foreach (var (label, width) in new[] { ("Finding", 18), ("Local path", 26), ("Remote path", 26), ("Content", 16), ("Scope", 16), ("Reason", 24) })
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = label, FillWeight = width, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || _grid.Rows[e.RowIndex].Tag is not Finding finding) return;
            MessageBox.Show(this, NextStep(finding) + "\nBoth versions stay unchanged. Scan again after resolving the issue.",
                "Review this item", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        _grid.AccessibleDescription = "Double-click a finding for safe next steps.";
        Add(_grid, fill: true);
        Add(Bar((_pageInfo, 100), (_export, 0), (_previous, 0), (_next, 0)));
        Add(Bar((_outcome, 100), (_confirm, 0), (_read, 0), (_sync, 0)));
        _read.Click += async (_, _) => await ReadSampleAsync();
        _confirm.Click += async (_, _) =>
        {
            if (_session is not { } selected) return;
            var message = $"Recheck {selected.Count:N0} matched files in {_library.Text} against {_folder.Text}?\n" +
                $"Leave {selected.Excluded:N0} other findings untouched. All files remain local. No sync will start.";
            if (MessageBox.Show(this, message, "Confirm sample selection", MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) == DialogResult.OK)
                await RehearseAsync();
        };
        _sync.Click += (_, _) => MessageBox.Show(this, ReviewMessage, "Sync start review", MessageBoxButtons.OK, MessageBoxIcon.Information);
        Controls.Add(layout);
        Load += (_, _) => FitLayout(layout, initial: true);
        DpiChanged += (_, _) => BeginInvoke(() => FitLayout(layout, initial: false));
        _cancel.Enabled = false;
        _library.SelectedIndexChanged += (_, _) => ResetResults();
        _folder.SelectedIndexChanged += (_, _) => ResetResults();
        _filter.SelectedIndexChanged += (_, _) => ShowPage(0);
        _search.TextChanged += (_, _) => ShowPage(0);
        _next.Click += (_, _) => ShowPage(_page + 1);
        _previous.Click += (_, _) => ShowPage(_page - 1);
        _start.Click += async (_, _) => await ScanAsync();
        _export.Click += (_, _) => Export();
        _cancel.Click += (_, _) => CancelScan();
        ResetResults();
    }

    private void FitLayout(TableLayoutPanel layout, bool initial)
    {
        // Form.MinimumSize is in device pixels. Keep a scrollable content floor
        // when the desktop cannot fit both the summary and the results grid.
        var available = Screen.FromControl(this).WorkingArea.Size;
        Size Fit(Size size) => new(Math.Min(size.Width, available.Width), Math.Min(size.Height, available.Height));
        var content = LogicalToDeviceUnits(new Size(840, 610));
        layout.MinimumSize = AutoScrollMinSize = content;
        MinimumSize = Fit(SizeFromClientSize(content));
        if (initial) Size = Fit(SizeFromClientSize(LogicalToDeviceUnits(new Size(980, 700))));
    }

    private static ComboBox Choice(string label, params string[] entries)
    {
        var box = new ComboBox { AccessibleName = label, DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        box.Items.AddRange(entries);
        box.SelectedIndex = 0;
        return box;
    }

    private static TableLayoutPanel Bar(params (Control Control, int Weight)[] cells)
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 5, 0, 5), ColumnCount = cells.Length, RowCount = 1
        };
        foreach (var (control, weight) in cells)
        {
            bar.ColumnStyles.Add(weight == 0 ? new ColumnStyle(SizeType.AutoSize) : new ColumnStyle(SizeType.Percent, weight));
            if (control is Label label) label.TextAlign = ContentAlignment.MiddleLeft;
            bar.Controls.Add(control);
        }
        return bar;
    }

    private void ResetResults()
    {
        Interlocked.Increment(ref _request);
        _export.Enabled = _read.Enabled = _confirm.Enabled = _sync.Enabled = false;
        _outcome.Text = "Choose a sample pair, then start the read-only scan.";
        _confirm.Text = "Review adoption";
        ReleaseSample();
        if (_store is { } old)
        {
            _store = null;
            lock (old) old.Dispose();
        }
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = "Choose two samples to compare.";
        _reuse.Text = "Verified reusable   —";
        _totals.Text = "File, folder and byte totals will appear here.";
        _counts.Text = "No scan results yet.";
        _search.Clear();
        _filter.SelectedIndex = 0;
        ShowPage(0);
    }

    private sealed class Latest : IProgress<ScanProgress>
    {
        public ScanProgress? Value;
        public void Report(ScanProgress value) => Interlocked.Exchange(ref Value, value);
    }

    private static string Totals(long files, long folders, long remoteFiles, long remoteFolders, long hashed) =>
        $"Local   {files:N0} files / {folders:N0} folders     ·     Remote   {remoteFiles:N0} files / {remoteFolders:N0} folders     ·     Hashed   {hashed:N0} B";

    internal async Task ScanAsync()
    {
        if (_active != null) return;
        ResetResults();
        using var stop = new CancellationTokenSource();
        _active = stop;
        _start.Enabled = _library.Enabled = _folder.Enabled = false;
        _cancel.Enabled = true;
        _busy.Style = ProgressBarStyle.Marquee;
        _status.Text = "Scanning samples…";
        _counts.Text = "Comparing metadata and local hashes…";
        var latest = new Latest();
        using var clock = new System.Windows.Forms.Timer { Interval = 100 };
        clock.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref latest.Value, null) is { } p)
                _totals.Text = Totals(p.LocalFiles, p.LocalDirectories, p.RemoteFiles, p.RemoteDirectories, p.BytesHashed);
        };
        clock.Start();
        try
        {
            _store = new ReportStore();
            var library = (Library)_library.SelectedIndex;
            var folder = (Folder)_folder.SelectedIndex;
            PreflightReport report;
            if (folder is Folder.Ready or Folder.Documents or Folder.Koofr or Folder.Native)
            {
                _session = new AdoptionSession(library, folder);
                report = await _session.ScanAsync(_store, latest, stop.Token);
                _confirm.Enabled = _session.Count > 0;
                _outcome.Text = $"Ready to review {_session.Count:N0} files. Excluded {_session.Excluded:N0}.";
            }
            else
            {
                report = await Samples.ScanAsync(library, folder, latest, stop.Token, _store.Append);
                _outcome.Text = "Report only. Choose Documents, Matched library or Synthetic object checks to rehearse.";
            }
            _store.Finish(report);
            clock.Stop();
            Display(report);
            await PageReady;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ResetResults();
            _status.Text = "Cancelled. Scan again before reviewing.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SqliteException or InvalidOperationException)
        {
            ResetResults();
            _status.ForeColor = Theme.Problem;
            _status.Text = "Sample unavailable. No complete result. Check temporary storage and retry.";
        }
        finally
        {
            _active = null;
            _start.Enabled = _library.Enabled = _folder.Enabled = true;
            _cancel.Enabled = false;
            _busy.Style = ProgressBarStyle.Blocks;
            if (_closing) Close();
        }
    }

    internal string ReviewMessage { get; private set; } = "Sync blocked. Recheck the sample.";
    internal async Task ReadSampleAsync()
    {
        if (!_read.Enabled || _active != null || _session?.Native is not { } sample) return;
        using var stop = new CancellationTokenSource();
        _active = stop;
        _start.Enabled = _library.Enabled = _folder.Enabled = _confirm.Enabled = _sync.Enabled = _read.Enabled = false;
        _cancel.Enabled = true;
        try
        {
            await Task.Run(() => sample.CheckRangeAsync(stop.Token));
            _status.Text = "Verified 4096 sample bytes at offset 123. No sync or file conversion.";
            _read.Enabled = _sync.Enabled = true;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            _status.Text = "Read stopped. Recheck the sample before continuing.";
        }
        finally
        {
            _active = null;
            _cancel.Enabled = false;
            _start.Enabled = _library.Enabled = _folder.Enabled = _confirm.Enabled = true;
            if (_closing) Close();
        }
    }

    internal async Task RehearseAsync()
    {
        if (_active != null || _session is not { } session) return;
        using var stop = new CancellationTokenSource();
        _active = stop;
        _start.Enabled = _library.Enabled = _folder.Enabled = _confirm.Enabled = _sync.Enabled = _read.Enabled = false;
        _cancel.Enabled = true;
        _busy.Maximum = session.Count;
        _busy.Value = 0;
        AdoptionProgress? last = null;
        void PaintStatus()
        {
            if (Volatile.Read(ref last) is not { } p) return;
            _busy.Value = p.Processed;
            _outcome.Text = $"Verified {p.Verified:N0}   Failed {p.Failed:N0}   Pending {session.Count - p.Processed:N0}";
        }
        using var clock = new System.Windows.Forms.Timer { Interval = 80 };
        clock.Tick += (_, _) => PaintStatus();
        clock.Start();
        try
        {
            var result = await Task.Run(() => session.RehearseAsync(p => Volatile.Write(ref last, p), stop.Token));
            PaintStatus();
            _status.Text = $"Rehearsal complete. Verified {result.VerifiedBytes:N0} bytes. No file converted.";
            ReviewMessage = $"Excluded {session.Excluded:N0} findings. Failed {result.Failed:N0}. Sync remains blocked.\n" +
                "Local-only files could upload. Remote-only files could create placeholders. Resolve differences and unknowns first. " +
                "A fresh ownership check, all native receipts and separate approval are required.";
            _read.Enabled = session.Native != null && result.Failed == 0 && result.Verified == session.Count;
            _sync.Enabled = true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            PaintStatus();
            _status.Text = "Cancelled. Recheck the entire selection before continuing.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
        {
            _status.Text = "Evidence changed. Keep paused and rescan.";
        }
        finally
        {
            clock.Stop();
            _active = null;
            _cancel.Enabled = false;
            _confirm.Text = "Recheck selection";
            _start.Enabled = _library.Enabled = _folder.Enabled = _confirm.Enabled = true;
            if (_closing) Close();
        }
    }

    private void ReleaseSample()
    {
        try { _session?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            _outcome.Text = "A temporary sample remains. Check private test storage.";
        }
        _session = null;
    }

    internal void CancelScan()
    {
        if (_active == null) return;
        _cancel.Enabled = false;
        _status.Text = "Cancelling…";
        _active.Cancel();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_active != null)
        {
            _closing = true;
            e.Cancel = true;
            CancelScan();
        }
        base.OnFormClosing(e);
    }

    private void Display(PreflightReport report)
    {
        _export.Enabled = true;
        var state = report.Cancelled ? "Cancelled" : report.Limited ? "Limit reached" : "Incomplete";
        _status.ForeColor = report.Partial ? Theme.Busy : SystemColors.ControlText;
        _status.Text = report.Partial
            ? $"{state} — partial totals only. Incomplete scopes {report.IncompleteScopes:N0} · Unscanned folders {report.UnscannedDirectories:N0}"
            : "Lists complete. Review unresolved files. No action is authorized.";
        _reuse.Text = $"Verified reusable   {report.ReusableBytes:N0} B    ·    Matched   {report.MatchedFiles:N0} files / {report.MatchedBytes:N0} B    ·    Uncertain local   {report.UncertainLocalBytes:N0} B";
        _totals.Text = Totals(report.LocalFiles, report.LocalDirectories, report.RemoteFiles,
            report.RemoteDirectories, report.BytesHashed) +
            $"     ·     Known local / remote   {report.LocalBytes:N0} / {report.RemoteBytes:N0} B";
        _counts.Text = string.Join("   ·   ", report.Counts.Select(x => $"{Categories[(int)x.Key]} {x.Value:N0}"));
        ShowPage(0);
    }

    internal void ShowPage(long page) => PageReady = LoadPageAsync(page);

    private async Task LoadPageAsync(long page)
    {
        var request = Interlocked.Increment(ref _request);
        _grid.Rows.Clear();
        _previous.Enabled = _next.Enabled = false;
        _pageInfo.Text = "";
        if (_active != null && !_export.Enabled || _store is not { } store) return;
        var query = _search.Text;
        Finding? category = _filter.SelectedIndex == 0 ? null : (Finding)(_filter.SelectedIndex - 1);
        _pageInfo.Text = "Searching all findings…";
        ReportStore.Page? results;
        try
        {
            results = await Task.Run(() =>
            {
                lock (store)
                    return request == Volatile.Read(ref _request) ? store.Read(category, query, page, PageSize) : null;
            });
        }
        catch (SqliteException)
        {
            if (_request == request) _pageInfo.Text = "Report unavailable.";
            return;
        }
        if (request != _request || results == null || IsDisposed) return;
        _page = results.Index;
        static string PathLabel(string? path) => path switch { null => "—", "" => "(root)", _ => path };
        var rows = results.Rows.Select(row =>
        {
            var item = new DataGridViewRow();
            item.Tag = row.Finding;
            item.CreateCells(_grid, Categories[(int)row.Finding], PathLabel(row.LocalPath), PathLabel(row.RemotePath),
                row.Content, row.Scope, row.Reason.Replace('-', ' '));
            return item;
        }).ToArray();
        if (rows.Length > 0) _grid.Rows.AddRange(rows);
        var last = Math.Max(0, (results.Total - 1) / PageSize);
        _previous.Enabled = _page > 0;
        _next.Enabled = _page < last;
        _pageInfo.Text = $"{results.Total:N0} matches   ·   Page {_page + 1} of {last + 1}";
    }

    internal static string NextStep(Finding finding) => finding switch
    {
        Finding.LocalOnly => "Keep this copy. Check the remote scope. Upload requires a separate decision.",
        Finding.RemoteOnly => "Keep the remote copy. Review placeholder creation separately.",
        Finding.Different => "Preserve both versions independently and compare content before choosing.",
        Finding.Conflict => "Check the spelling, case, Unicode and file type on both sides.",
        Finding.Unknown => "Verify access, listing completeness and same-algorithm content evidence.",
        _ => "Review the matched scope. A match does not start synchronization."
    };

    private void Export()
    {
        if (_store is not { } store) return;
        using var dialog = new SaveFileDialog
        {
            Title = "Save all sample findings including paths and hashes in a private, unsynced folder",
            Filter = "JSON report|*.json", FileName = "sample-preflight.json", RestoreDirectory = true,
            AddExtension = true, AddToRecent = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            lock (store) store.ExportFile(dialog.FileName);
            _pageInfo.Text = "All sample findings saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _pageInfo.Text = "Export failed. Check for a .partial file and choose a new destination.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _request);
            ReleaseSample();
            if (_store is { } store) lock (store) store.Dispose();
            _title.Dispose();
            _heading.Dispose();
        }
        base.Dispose(disposing);
    }
}
