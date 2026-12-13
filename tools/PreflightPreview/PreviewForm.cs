using OpenCfDrive.App;
using OpenCfDrive.Core.Migration;

namespace PreflightPreview;

internal sealed class PreviewForm : Form
{
    private const int PageSize = 50;
    private static readonly string[] Categories =
        ["Identical", "Different", "Local only", "Remote only", "Conflict", "Unknown", "Paired folders"];
    private readonly ComboBox _library = Choice("Local library", "Working copy", "Archive");
    private readonly ComboBox _folder = Choice("Remote folder", "Sample / Documents", "Sample / Missing page", "Sample / Large catalog");
    private readonly ComboBox _filter = Choice("Finding", ["All findings", .. Categories]);
    private readonly TextBox _search = new() { AccessibleName = "Search preview", PlaceholderText = "Search paths or reasons", Dock = DockStyle.Fill };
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
    private PreflightReport? _report;
    private int _page;

    public PreviewForm()
    {
        Text = "Migration preflight • OpenCfDrive Preview";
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

        var heading = Theme.Text("Migration preflight");
        heading.Font = _title;
        Add(heading);
        Add(Theme.Hint("Read-only scan   ·   Synthetic samples only. No connection to a live account or changes to your files."));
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
        _grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _grid.DefaultCellStyle.Padding = new Padding(4, 3, 4, 3);
        foreach (var (label, width) in new[] { ("Finding", 18), ("Local path", 26), ("Remote path", 26), ("Reason", 30) })
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = label, FillWeight = width, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        Add(_grid, fill: true);
        Add(Bar((_pageInfo, 100), (_previous, 0), (_next, 0)));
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
        _report = null;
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
            var report = await Samples.ScanAsync((Library)_library.SelectedIndex, (Folder)_folder.SelectedIndex, latest, stop.Token);
            clock.Stop();
            Display(report);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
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

    internal void Display(PreflightReport report)
    {
        _report = report;
        var state = report.Cancelled ? "Cancelled" : report.Limited ? "Limit reached" : "Incomplete";
        _status.ForeColor = report.Partial ? Theme.Busy : SystemColors.ControlText;
        _status.Text = report.Partial
            ? $"{state} — partial totals only. Incomplete scopes {report.IncompleteScopes:N0} · Unscanned folders {report.UnscannedDirectories:N0}"
            : "Inventory complete. Review conflicts and unknowns before drawing conclusions.";
        _reuse.Text = $"Verified reusable   {report.ReusableBytes:N0} B";
        _totals.Text = Totals(report.LocalFiles, report.LocalDirectories, report.RemoteFiles,
            report.RemoteDirectories, report.BytesHashed);
        _counts.Text = string.Join("   ·   ", report.Counts.Select(x => $"{Categories[(int)x.Key]} {x.Value:N0}"));
        ShowPage(0);
    }

    internal void ShowPage(int page)
    {
        _grid.Rows.Clear();
        var query = _search.Text.Trim();
        bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var rows = _report?.Rows.Where(r =>
            (_filter.SelectedIndex == 0 || (int)r.Finding == _filter.SelectedIndex - 1) &&
            (Match(r.LocalPath) || Match(r.RemotePath) || Match(r.Reason.Replace('-', ' ')))).ToArray() ?? [];
        var last = Math.Max(0, (rows.Length - 1) / PageSize);
        _page = Math.Clamp(page, 0, last);
        static string PathLabel(string? path) => path switch { null => "—", "" => "(root)", _ => path };
        foreach (var row in rows.Skip(_page * PageSize).Take(PageSize))
            _grid.Rows.Add(Categories[(int)row.Finding], PathLabel(row.LocalPath), PathLabel(row.RemotePath), row.Reason.Replace('-', ' '));
        _previous.Enabled = _page > 0;
        _next.Enabled = _page < last;
        var scope = _report?.PreviewTruncated == true ? $"First {_report.Rows.Count:N0} of {_report.Entries:N0} only   ·   " : "";
        _pageInfo.Text = scope + $"{rows.Length:N0} matches   ·   Page {_page + 1} of {last + 1}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _title.Dispose();
            _heading.Dispose();
        }
        base.Dispose(disposing);
    }
}
