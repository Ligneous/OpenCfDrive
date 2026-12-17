using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>A local, read-only view. Reviewing a line cannot repeat an operation.</summary>
public sealed class ActivityHistoryForm : Form
{
    private const int PageSize = 75;
    private readonly SqliteMetadataStore _store;
    private readonly string _root;
    private readonly TextBox _search = new() { PlaceholderText = "Search a name or path", AccessibleName = "Search paths", MaxLength = 4096, Width = 235 };
    private readonly ComboBox _kind = Filter("All operations", Enum.GetNames<ActivityKind>());
    private readonly ComboBox _state = Filter("All states", Enum.GetNames<ActivityState>());
    private readonly ComboBox _order = Filter("Newest first", ["Oldest first"]);
    private readonly DateTimePicker _from = DateFilter("From");
    private readonly DateTimePicker _to = DateFilter("Through");
    private readonly Button _previous = Theme.Button("Previous");
    private readonly Button _next = Theme.Button("Next");
    private readonly Button _locate = Theme.Button("Show in folder");
    private readonly Button _apply = Theme.Button("Refresh");
    private readonly Label _status = Theme.Text();
    private readonly DataGridView _grid = new()
    {
        AccessibleName = "Activity events", AutoGenerateColumns = false, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, ReadOnly = true,
        Dock = DockStyle.Fill, RowHeadersVisible = false, MultiSelect = false, BorderStyle = BorderStyle.None,
        BackgroundColor = Theme.Card, GridColor = Theme.CardBorder, EnableHeadersVisualStyles = false,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly TextBox _detail = new()
    {
        AccessibleName = "Selected event", Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, BackColor = Theme.Page
    };

    private readonly Stack<ActivityEvent?> _previousPages = new();
    private ActivityEvent? _cursor;
    private ActivityEvent? _last;
    private CancellationTokenSource? _reading;

    public ActivityHistoryForm(string dbPath, string root)
    {
        _store = new(dbPath);
        _root = root;
        Text = "Activity history";
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Page;
        MinimumSize = new Size(720, 530);
        ClientSize = new Size(940, 640);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16), RowCount = 6,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) }
        };
        void Add(Control child, bool stretch = false)
        {
            var row = layout.RowStyles.Count;
            layout.RowStyles.Add(stretch ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(child, 0, row);
        }
        Add(Theme.ButtonRow(_search, _kind, _state, _order));
        Add(Theme.ButtonRow(Theme.Text("From"), _from, Theme.Text("Through"), _to, _apply));
        Add(_grid, true);
        Add(_detail);
        Add(Theme.ButtonRow(_previous, _next, _locate));
        Add(_status);
        Controls.Add(layout);

        foreach (var (name, weight) in new[] { ("Time", 21), ("Operation", 15), ("State", 15), ("Path", 49) })
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = name, FillWeight = weight, MinimumWidth = 85,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = SystemColors.ControlText;
        _grid.SelectionChanged += (_, _) => DescribeSelection();
        _locate.Click += (_, _) => ShowLocation();

        _previous.Click += async (_, _) => await ReadPageAsync(_previousPages.Pop());
        _next.Click += async (_, _) =>
        {
            _previousPages.Push(_cursor);
            await ReadPageAsync(_last);
        };
        _apply.Click += async (_, _) => await RefreshResultsAsync();
        foreach (var combo in new[] { _kind, _state, _order }) combo.SelectedIndexChanged += FiltersChanged;
        _search.TextChanged += FiltersChanged;
        _from.ValueChanged += FiltersChanged;
        _to.ValueChanged += FiltersChanged;
        AcceptButton = _apply;
        Shown += async (_, _) =>
        {
            FitRows();
            await RefreshResultsAsync();
        };
        FontChanged += (_, _) => FitRows();
        DpiChanged += (_, _) => FitRows();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    private static ComboBox Filter(string label, string[] choices)
    {
        var filter = new ComboBox { AccessibleName = label, DropDownStyle = ComboBoxStyle.DropDownList, Width = 145 };
        filter.Items.Add(label);
        filter.Items.AddRange(choices);
        filter.SelectedIndex = 0;
        return filter;
    }

    private static DateTimePicker DateFilter(string label) => new()
    {
        AccessibleName = label, Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 150
    };

    private void FitRows()
    {
        _detail.Height = Font.Height * 4;
        _grid.RowTemplate.Height = Font.Height * 2;
        foreach (DataGridViewRow row in _grid.Rows) row.Height = _grid.RowTemplate.Height;
    }

    private (string Search, int Kind, int State, int Order, DateTime? From, DateTime? To) Filters() =>
        (_search.Text, _kind.SelectedIndex, _state.SelectedIndex, _order.SelectedIndex,
            _from.Checked ? _from.Value.Date : null, _to.Checked ? _to.Value.Date : null);

    private (string Search, int Kind, int State, int Order, DateTime? From, DateTime? To) _applied;
    internal bool Reading => _reading != null;

    private void FiltersChanged(object? sender, EventArgs e)
    {
        // A date picker can also notify on focus or handle recreation.
        if (Filters() == _applied) return;
        _reading?.Cancel();
        _next.Enabled = _previous.Enabled = false;
        _status.Text = "Press Enter or Refresh to apply filters.";
    }

    private Task RefreshResultsAsync()
    {
        _previousPages.Clear();
        return ReadPageAsync(null);
    }

    private async Task ReadPageAsync(ActivityEvent? after)
    {
        _reading?.Cancel();
        using var reading = new CancellationTokenSource();
        _reading = reading;
        _next.Enabled = _previous.Enabled = _locate.Enabled = false;
        _status.Text = "Reading local history…";
        _grid.Rows.Clear();
        _cursor = after;
        _applied = Filters();
        var kind = _kind.SelectedIndex == 0 ? (ActivityKind?)null : Enum.Parse<ActivityKind>(_kind.Text);
        var state = _state.SelectedIndex == 0 ? (ActivityState?)null : Enum.Parse<ActivityState>(_state.Text);
        var search = _search.Text;
        var oldest = _order.SelectedIndex > 0;
        DateTimeOffset? start = _from.Checked ? _from.Value.Date : null;
        DateTimeOffset? end = _to.Checked ? _to.Value.Date.AddDays(1) : null;
        try
        {
            var items = await Task.Run(() => _store.Activities(PageSize + 1, search, kind, state, start, end,
                after, oldest, cancellationToken: reading.Token), reading.Token);
            if (reading.IsCancellationRequested || IsDisposed) return;
            foreach (var entry in items.Take(PageSize))
            {
                var row = _grid.Rows[_grid.Rows.Add(entry.Time.LocalDateTime.ToString("g"), entry.Kind.ToString(),
                    entry.State.ToString(), entry.Target is null ? entry.Path : $"{entry.Path} → {entry.Target}")];
                row.Tag = entry;
                if (entry.State is ActivityState.Unknown or ActivityState.Blocked or ActivityState.Failed)
                    row.Cells[2].Style.ForeColor = Theme.Problem;
            }
            _last = items.Take(PageSize).LastOrDefault();
            _next.Enabled = items.Count > PageSize;
            _previous.Enabled = _previousPages.Count > 0;
            _status.Text = items.Count == 0 ? "No matching local events." :
                $"Page {_previousPages.Count + 1}   ·   {_grid.Rows.Count} events   ·   Local time";
            DescribeSelection();
        }
        catch (Exception ex) when (reading.IsCancellationRequested || ex is Microsoft.Data.Sqlite.SqliteException
            or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        {
            if (!reading.IsCancellationRequested && !IsDisposed)
                _status.Text = "History unavailable. Check the service and state database.";
        }
        finally
        {
            if (ReferenceEquals(_reading, reading)) _reading = null;
        }
    }

    private ActivityEvent? Selected => _grid.CurrentRow?.Tag as ActivityEvent;
    private void DescribeSelection()
    {
        static string Bytes(long? n) => n.HasValue ? $"{n:N0} B" : "—";
        var entry = Selected;
        _detail.Text = entry == null ? "" : string.Join(Environment.NewLine,
            $"{entry.Time.LocalDateTime:G}   ·   {entry.Source}   ·   {entry.Backend}   ·   {entry.Kind} / {entry.State}",
            entry.Target == null ? entry.Path : $"{entry.Path} → {entry.Target}",
            $"Size {Bytes(entry.Size)}   ·   Transferred {Bytes(entry.Transferred)}   ·   Released {Bytes(entry.Released)}",
            $"Event {entry.EventId}   ·   Operation {entry.OperationId}   {entry.Reason}");
        _locate.Enabled = entry != null && entry.Backend == "rclone" && entry.Kind is not (ActivityKind.LocalDelete or ActivityKind.RemoteDelete)
            && !string.IsNullOrWhiteSpace(entry.Path);
    }

    private void ShowLocation()
    {
        if (Selected is not { } entry || !_locate.Enabled) return;
        try
        {
            var relative = (entry.Target ?? entry.Path).TrimEnd('/');
            if (!Path.IsPathFullyQualified(_root) || _root.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException();
            var local = _root;
            foreach (var part in relative.Split('/'))
            {
                if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException();
                local = Path.Combine(local, part);
                if ((File.GetAttributes(local) & FileAttributes.ReparsePoint) != 0 &&
                    new FileInfo(local).LinkTarget != null) throw new IOException();
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{local}\"")
                { UseShellExecute = false })?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            _status.Text = "The item is missing or its location cannot be opened safely.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reading?.Cancel();
        base.Dispose(disposing);
    }
}
