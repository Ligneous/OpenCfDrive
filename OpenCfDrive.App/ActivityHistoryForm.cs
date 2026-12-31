using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>A local, read-only view. Reviewing a line cannot repeat an operation.</summary>
public sealed class ActivityHistoryForm : Form
{
    private const int PageSize = 75;
    private readonly SqliteMetadataStore _store;
    private readonly string _root;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<Task<string?>>? ReviewedFolder { get; init; }
    private readonly TextBox _search = new() { PlaceholderText = "Search a name or path", AccessibleName = "Search paths", MaxLength = 4096, Dock = DockStyle.Fill, Margin = new(0, 7, 12, 4) };
    private readonly ComboBox _kind = Filter("All operations", Enum.GetNames<ActivityKind>());
    private const string Review = "Needs review";
    private readonly ComboBox _state = Filter("All states", [.. Enum.GetNames<ActivityState>(), Review]);
    private readonly ComboBox _order = Filter("Newest first", ["Oldest first"]);
    private readonly DateTimePicker _from = DateFilter("From");
    private readonly DateTimePicker _to = DateFilter("Through");
    private readonly Button _previous = Theme.Button("Previous");
    private readonly Button _next = Theme.Button("Next");
    private readonly Button _locate = Theme.Button("Show in folder");
    private readonly Button _apply = Theme.Button("Refresh");
    private readonly Label _status = Theme.Text();
    private readonly CheckBox _dates = new() { Text = "Date range", AutoSize = true, Margin = new(12, 7, 0, 0) };
    private readonly CheckBox _events = new() { Text = "Show every event", AutoSize = true, Margin = new(12, 7, 0, 0) };
    private readonly Button _timeline = Theme.Button("Timeline");
    private bool _showingOperation;
    private ActivityEvent? _operation;
    private ActivityEvent? _resultsCursor;
    private long? _selectedId;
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
    private readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 350 };

    public ActivityHistoryForm(string dbPath, string root)
    {
        _store = new(dbPath);
        _root = root;
        Text = "Activity history";
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Page;
        MinimumSize = new Size(750, 570);
        ClientSize = new Size(988, 686);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16), RowCount = 7,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) }
        };
        void Add(Control child, bool stretch = false)
        {
            var row = layout.RowStyles.Count;
            layout.RowStyles.Add(stretch ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(child, 0, row);
        }
        // WrapRow auto-sizes text boxes to their preferred minimum. Give the
        // path field a flexible column of its own, also at enlarged text sizes.
        var searchBar = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty,
            ColumnCount = 3, RowCount = 1, ColumnStyles =
            {
                new ColumnStyle(SizeType.AutoSize), new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize)
            }
        };
        var label = Theme.Text("Search");
        label.Margin = new Padding(0, 8, 10, 0);
        searchBar.Controls.Add(label, 0, 0);
        searchBar.Controls.Add(_search, 1, 0);
        searchBar.Controls.Add(_apply, 2, 0);
        Add(searchBar);
        Add(Theme.ButtonRow(_kind, _state, _order, _events, _dates));
        var dates = Theme.ButtonRow(Theme.Text("From"), _from, Theme.Text("Through"), _to);
        dates.Visible = false;
        _dates.CheckedChanged += (_, _) =>
        {
            dates.Visible = _dates.Checked;
            FiltersChanged(_dates, EventArgs.Empty);
        };
        Add(dates);
        Add(_grid, true);
        Add(_detail);
#if NATIVE_DESKTOP
        var retention = Theme.Button("Retention");
        retention.Click += (_, _) => Retention();
        Add(Theme.ButtonRow(_previous, _next, _timeline, _locate, retention));
#else
        Add(Theme.ButtonRow(_previous, _next, _timeline, _locate));
#endif
        Add(_status);
        Controls.Add(layout);

        foreach (var (name, weight) in new[] { ("Time", 21), ("Operation", 15), ("State", 15), ("Path", 49) })
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = name, FillWeight = weight, MinimumWidth = 85,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        _grid.DefaultCellStyle.BackColor = Theme.Card;
        _grid.DefaultCellStyle.ForeColor = SystemColors.WindowText;
        _grid.DefaultCellStyle.SelectionBackColor = SystemInformation.HighContrast ? SystemColors.Highlight : Theme.Selected;
        _grid.DefaultCellStyle.SelectionForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : SystemColors.WindowText;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Page;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = SystemColors.ControlText;
        _grid.SelectionChanged += (_, _) => DescribeSelection();
        _locate.Click += async (_, _) => await ShowLocationAsync();
        _timeline.Click += async (_, _) =>
        {
            if (_reading != null) return;
            if (_showingOperation) await BackAsync();
            else if (Selected is { } entry) await ShowOperationAsync(entry);
        };
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && !_showingOperation) _timeline.PerformClick(); };
        _events.CheckedChanged += FiltersChanged;

        _previous.Click += async (_, _) => await ReadPageAsync(_previousPages.Pop());
        _next.Click += async (_, _) =>
        {
            _previousPages.Push(_cursor);
            await ReadPageAsync(_last);
        };
        _apply.Click += async (_, _) => await RefreshViewAsync();
        foreach (var combo in new[] { _kind, _state, _order }) combo.SelectedIndexChanged += FiltersChanged;
        _search.TextChanged += (_, _) =>
        {
            FiltersChanged(_search, EventArgs.Empty);
            _searchDelay.Stop();
            _searchDelay.Start();
        };
        _searchDelay.Tick += async (_, _) =>
        {
            _searchDelay.Stop();
            await RefreshResultsAsync();
        };
        _from.ValueChanged += FiltersChanged;
        _to.ValueChanged += FiltersChanged;
        AcceptButton = _apply;
        Shown += async (_, _) =>
        {
            FitRows();
            if (!_showingOperation && !Reading && _grid.RowCount == 0) await RefreshResultsAsync();
        };
        FontChanged += (_, _) => FitRows();
        DpiChanged += (_, _) => FitRows();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

#if NATIVE_DESKTOP
    private void Retention()
    {
        using var dialog = new Form
        {
            Text = "Activity retention", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, BackColor = Theme.Page, Padding = new(16)
        };
        var form = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
        var age = Filter("Keep indefinitely", ["Review after 30 days", "Review after 90 days", "Review after 365 days"]);
        var capacity = Filter("No size reminder", ["Review at 100 MiB", "Review at 500 MiB", "Review at 1 GiB"]);
        void FitReviewChoices()
        {
            foreach (var c in new[] { age, capacity })
                c.Width = c.Items.Cast<string>().Max(s => TextRenderer.MeasureText(s, c.Font).Width) + c.Font.Height * 2;
        }
        dialog.Shown += (_, _) => FitReviewChoices();
        dialog.DpiChanged += (_, _) => dialog.BeginInvoke(FitReviewChoices);
        dialog.FontChanged += (_, _) => FitReviewChoices();
        var save = Theme.Button("Save");
        var cancel = Theme.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        save.DialogResult = DialogResult.OK;
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        dialog.Controls.Add(form);
        form.Controls.Add(Theme.Hint("Review thresholds only. Nothing is deleted."));
        form.Controls.Add(Theme.ButtonRow(age, capacity));
        var status = Theme.Text();
        form.Controls.Add(status);
        form.Controls.Add(Theme.Hint("Pending operations and recovery evidence remain protected."));
        form.Controls.Add(Theme.ButtonRow(save, cancel));
        try
        {
            if (_store.GetConfig("history-review").Split('/') is [var a, var b] &&
                int.TryParse(a, out int i) && int.TryParse(b, out int j) && i is >= 0 and < 4 && j is >= 0 and < 4)
                (age.SelectedIndex, capacity.SelectedIndex) = (i, j);
            var size = new FileInfo(_store.DbPath).Length;
            var first = _store.OldestActivity();
            void RefreshReview()
            {
                var days = new[] { 0, 30, 90, 365 }[age.SelectedIndex];
                var mib = new[] { 0, 100, 500, 1024 }[capacity.SelectedIndex];
                var over = days > 0 && first < DateTimeOffset.UtcNow.AddDays(-days) ||
                           mib > 0 && size >= ((long)mib << 20);
                status.Text = $"Shared database   {MainForm.FormatBytes(size)}" + (over ? "   •   Review due" : "");
            }
            age.SelectedIndexChanged += (_, _) => RefreshReview();
            capacity.SelectedIndexChanged += (_, _) => RefreshReview();
            RefreshReview();
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _store.SetConfig("history-review", $"{age.SelectedIndex}/{capacity.SelectedIndex}");
        }
        catch { _status.Text = "History policy unavailable. All records retained."; }
    }
#endif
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
        _detail.Height = Font.Height * 5;
        foreach (var c in new[] { _kind, _state, _order })
            c.Width = c.Items.Cast<string>().Max(s => TextRenderer.MeasureText(s, c.Font).Width) + Font.Height * 2;
        foreach (var d in new[] { _from, _to })
            d.Width = Math.Max(Font.Height * 9, TextRenderer.MeasureText(d.Text, d.Font).Width + Font.Height * 4);
        _grid.Columns[0].MinimumWidth = TextRenderer.MeasureText(DateTime.Now.ToString("g"), Font).Width + 12;
        _grid.Columns[1].MinimumWidth = TextRenderer.MeasureText("RemoteDelete", Font).Width + 12;
        _grid.Columns[2].MinimumWidth = TextRenderer.MeasureText("Acknowledged", Font).Width + 12;
        _grid.Columns[3].MinimumWidth = Font.Height * 7;
        _grid.RowTemplate.Height = Font.Height * 2;
        foreach (DataGridViewRow row in _grid.Rows) row.Height = _grid.RowTemplate.Height;
    }

    private (string Search, int Kind, int State, int Order, DateTime? From, DateTime? To, bool All) Filters() =>
        (_search.Text, _kind.SelectedIndex, _state.SelectedIndex, _order.SelectedIndex,
            _dates.Checked && _from.Checked ? _from.Value.Date : null,
            _dates.Checked && _to.Checked ? _to.Value.Date : null, _events.Checked);

    private (string Search, int Kind, int State, int Order, DateTime? From, DateTime? To, bool All) _applied;
    internal bool Reading => _reading != null;

    internal Task ShowOperationAsync(ActivityEvent entry)
    {
        _searchDelay.Stop();
        if (!_showingOperation)
        {
            _resultsCursor = _cursor;
            _selectedId = Selected?.EventId;
        }
        _showingOperation = true;
        _operation = entry;
        return ReadPageAsync(null);
    }

    private Task BackAsync()
    {
        if (Filters() != _applied) return RefreshResultsAsync();
        _showingOperation = false;
        _operation = null;
        return ReadPageAsync(_resultsCursor, _selectedId);
    }

    internal Task ShowAllAsync() => ResetAsync(false);
    internal Task ShowReviewAsync() => ResetAsync(true);

    private Task ResetAsync(bool review)
    {
        _search.Clear();
        _kind.SelectedIndex = _order.SelectedIndex = 0;
        _state.SelectedIndex = review ? _state.Items.IndexOf(Review) : 0;
        _dates.Checked = _events.Checked = false;
        return RefreshResultsAsync();
    }

    internal void NotifyChanges()
    {
        if (IsDisposed || !Visible || Reading || _searchDelay.Enabled || Filters() != _applied) return;
        // Refresh an unfiltered first page only. Keep readers in place on a
        // timeline, on older pages and while inspecting a selected operation.
        if (_showingOperation || _cursor != null ||
            _applied is not ("", 0, 0, 0, null, null, false) ||
            _grid.CurrentRow?.Index > 0 || _grid.FirstDisplayedScrollingRowIndex > 0)
        {
            _status.Text = "Activity changed. Refresh to see the latest results.";
            return;
        }
        _ = ReadPageAsync(null);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && _showingOperation && !Reading) { _ = BackAsync(); return true; }
        if (keyData == Keys.F5) { _ = RefreshViewAsync(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void FiltersChanged(object? sender, EventArgs e)
    {
        // A date picker can also notify on focus or handle recreation.
        if (Filters() == _applied) return;
        _reading?.Cancel();
        _next.Enabled = _previous.Enabled = false;
        _status.Text = "Press Enter or Refresh to apply filters.";
    }

    // Refresh the operation in place while waiting for a receipt. A filter
    // change still returns to the results and applies the new criteria.
    private Task RefreshViewAsync() =>
        _showingOperation && Filters() == _applied
            ? ReadPageAsync(null, Selected?.EventId)
            : RefreshResultsAsync();

    private Task RefreshResultsAsync()
    {
        _searchDelay.Stop();
        _showingOperation = false;
        _operation = null;
        _previousPages.Clear();
        return ReadPageAsync(null);
    }

    private async Task ReadPageAsync(ActivityEvent? after, long? selectId = null)
    {
        _reading?.Cancel();
        using var reading = new CancellationTokenSource();
        _reading = reading;
        _next.Enabled = _previous.Enabled = _locate.Enabled = _timeline.Enabled = false;
        _timeline.Text = _showingOperation ? "Back to results" : "Timeline";
        _status.Text = "Reading local history…";
        _grid.Rows.Clear();
        _cursor = after;
        _applied = Filters();
        var kind = _kind.SelectedIndex == 0 ? (ActivityKind?)null : Enum.Parse<ActivityKind>(_kind.Text);
        var review = _state.Text == Review;
        var state = _state.SelectedIndex == 0 || review ? (ActivityState?)null : Enum.Parse<ActivityState>(_state.Text);
        var search = _search.Text;
        var oldest = _order.SelectedIndex > 0;
        DateTimeOffset? start = _applied.From;
        DateTimeOffset? end = _applied.To?.AddDays(1);
        try
        {
            var all = _events.Checked;
            var operation = _operation;
            var items = await Task.Run(() => operation == null
                ? _store.Activities(PageSize + 1, search, kind, state, start, end,
                    after, oldest, cancellationToken: reading.Token, latestOnly: !all, reviewOnly: review)
                : _store.Activities(PageSize, oldest: true, operation: operation, cancellationToken: reading.Token),
                reading.Token);
            if (reading.IsCancellationRequested || IsDisposed) return;
            foreach (var entry in items.Take(PageSize))
            {
                var row = _grid.Rows[_grid.Rows.Add(entry.Time.LocalDateTime.ToString("g"), ActionLabel(entry),
                    entry.State.ToString(), entry.Target is null ? entry.Path : $"{entry.Path} → {entry.Target}")];
                row.Tag = entry;
                row.Cells[3].ToolTipText = (string)row.Cells[3].Value!;
                if (selectId == entry.EventId) _grid.CurrentCell = row.Cells[0];
                if (!SystemInformation.HighContrast)
                {
                    var color = entry.State switch
                    {
                        ActivityState.Unknown or ActivityState.Blocked or ActivityState.Failed => Theme.Problem,
                        ActivityState.Succeeded => Theme.Good,
                        _ => Theme.Busy
                    };
                    row.Cells[2].Style.ForeColor = row.Cells[2].Style.SelectionForeColor = color;
                }
            }
            _last = items.Take(PageSize).LastOrDefault();
            _next.Enabled = items.Count > PageSize;
            _previous.Enabled = !_showingOperation && _previousPages.Count > 0;
            _timeline.Enabled = _showingOperation || items.Count != 0;
            _status.Text = items.Count == 0 ? "No matching local events." :
                _showingOperation ? $"Operation timeline   ·   Latest recorded state: {items[^1].State}   ·   Local time" :
                review ? $"Page {_previousPages.Count + 1}   ·   Review recorded issues. Use the worker for current status." :
                $"Page {_previousPages.Count + 1}   ·   {_grid.Rows.Count} {(all ? "events" : "operations")}   ·   Local time";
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
    private static string ActionLabel(ActivityEvent entry) => entry switch
    {
        { Backend: "native-desktop", Kind: ActivityKind.Download, Reason: "Hydrated" or "Verified range only" } => "CFAPI recall",
        { Backend: "native-desktop", Kind: ActivityKind.Review, Reason: "Editor replacement and revision verified" } => "Editor save",
        { Backend: "native-desktop", Kind: ActivityKind.Review, Reason: "New resident revision verified" } => "Revision",
        _ => entry.Kind.ToString()
    };

    internal static string Guidance(ActivityEvent entry) => entry.State switch
    {
        ActivityState.Unknown => "Result unknown. Keep both copies. Do not repeat the operation until its result is verified.",
        ActivityState.Acknowledged when entry.Kind is ActivityKind.RemoteDelete or ActivityKind.LocalDelete =>
            "Receipt only. Deletion is unconfirmed. Check the timeline before taking action.",
        ActivityState.Acknowledged => "Receipt only. Final state has not been confirmed.",
        ActivityState.Blocked when entry.Kind == ActivityKind.Conflict =>
            "Keep both versions. Save copies outside the synced folders and compare them before resolving the conflict.",
        ActivityState.Blocked => "Operation blocked. Inspect the evidence before continuing.",
        ActivityState.Failed => "Attempt failed. Check the timeline for the last confirmed state.",
        ActivityState.Waiting => "Waiting for review or a required condition.",
        ActivityState.Queued or ActivityState.Running when entry.Kind is ActivityKind.LocalDelete or ActivityKind.RemoteDelete =>
            "Deletion requested. This event does not confirm removal.",
        ActivityState.Succeeded when entry.Kind == ActivityKind.Pin =>
            "Pin setting applied. Check download activity for actual transfers.",
        ActivityState.Succeeded when entry.Kind == ActivityKind.Unpin =>
            "Pin removed. This does not confirm that space was released.",
        ActivityState.Succeeded when entry.Kind == ActivityKind.Release && entry.Released == null =>
            "Space released was not measured. File size is not a measurement of reclaimed space.",
        ActivityState.Succeeded when entry is { Kind: ActivityKind.Download, Backend: "native-desktop", Reason: "Hydrated" } =>
            "Bytes delivered to Windows include verified cache hits. This count does not measure network traffic.",
        ActivityState.Succeeded when entry.Kind == ActivityKind.Detach =>
            "Restored as an ordinary resident file. Other items may still need review.",
        ActivityState.Running when entry.Kind == ActivityKind.Detach =>
            "Restoration pending. Keep local data and the registration until recovery finishes.",
        ActivityState.Succeeded when entry.Kind == ActivityKind.Adopt =>
            "Existing file adopted. Adoption alone does not authorize syncing the entire folder.",
        _ => ""
    };

    private void DescribeSelection()
    {
        static string Bytes(long? n) => n.HasValue ? $"{n:N0} B" : "—";
        var entry = Selected;
        _detail.AccessibleDescription = entry == null ? "" : Guidance(entry);
        _detail.Text = entry == null ? "" : string.Join(Environment.NewLine, new[]
        {
            $"{entry.Time.LocalDateTime:G}   ·   {entry.Source}   ·   {entry.Backend}   ·   {ActionLabel(entry)} / {entry.State}",
            entry.Target == null ? entry.Path : $"{entry.Path} → {entry.Target}",
            Guidance(entry),
            entry.Reason ?? "",
            $"Size {Bytes(entry.Size)}   ·   Transferred {Bytes(entry.Transferred)}   ·   Released {Bytes(entry.Released)}",
            $"Event {entry.EventId}   ·   Operation {entry.OperationId}",
            entry.Related == null ? "" : $"Related {entry.Related}"
        }.Where(line => line.Length > 0));
        _locate.Enabled = LocationTarget(entry, ReviewedFolder != null) != null;
    }

    internal static string? LocationTarget(ActivityEvent? entry, bool lab)
    {
        if (entry is not { State: ActivityState.Succeeded } ||
            entry.Backend != (lab ? "NativeContinuous" : "rclone")) return null;
        var relative = entry.Kind switch
        {
            ActivityKind.Move or ActivityKind.Rename or ActivityKind.Conflict => entry.Target,
            ActivityKind.LocalAdd or ActivityKind.Download or ActivityKind.Upload or ActivityKind.Adopt or
                ActivityKind.Pin or ActivityKind.Unpin or ActivityKind.Release or ActivityKind.RemoteAdd => entry.Path,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(relative)) return null;
        if (relative.EndsWith('/')) relative = relative[..^1];
        foreach (var part in relative.Split('/'))
            if (part.Length is 0 or > 255 || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return relative;
    }

    private async Task ShowLocationAsync()
    {
        if (Selected is not { } entry || !_locate.Enabled) return;
        try
        {
            var lab = ReviewedFolder;
            if (LocationTarget(entry, lab != null) is not { } relative) return;
            var local = lab == null ? _root : await lab() ?? throw new IOException();
            if (IsDisposed || Selected != entry) return;
            if (local != _root) throw new IOException();
            if (!Path.IsPathFullyQualified(local) || local.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException();
            if (lab != null && (File.GetAttributes(local) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            foreach (var part in relative.Split('/'))
            {
                local = Path.Combine(local, part);
                if ((File.GetAttributes(local) & FileAttributes.ReparsePoint) != 0 &&
                    (lab != null || new FileInfo(local).LinkTarget != null)) throw new IOException();
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{local}\"")
                { UseShellExecute = false })?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (!IsDisposed) _status.Text = "The item is missing or its location cannot be opened safely.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchDelay.Dispose();
            _reading?.Cancel();
        }
        base.Dispose(disposing);
    }
}
