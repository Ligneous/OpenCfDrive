using System.Data;

internal sealed class InspectionWindow : Form
{
    private readonly Scope scope;
    private readonly TextBox local = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly ComboBox remote = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
    private readonly CheckBox consent = new() { Text = "Approve this pair for one scan", AutoSize = true };
    private readonly Button start = ActionButton("Inspect");
    private readonly Button pause = ActionButton("Pause");
    private readonly Button cancel = ActionButton("Cancel");
    private readonly Button export = ActionButton("Export JSONL");
    private readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Label position = new() { AutoSize = true, Padding = new(8) };
    private readonly ComboBox filter = new() { Width = 188, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox search = new() { Width = 255, PlaceholderText = "Search file or folder" };
    private readonly DataGridView grid = new() {
        Dock = DockStyle.Fill, BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
        ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        GridColor = Color.FromArgb(232,236,239), ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
    };
    private readonly System.Windows.Forms.Timer progress = new() { Interval = 300 };
    private readonly bool capture;
    private string? file;
    private Report? current;
    private CancellationTokenSource? cancelScan;
    private int offset;
    private bool busy;
    internal int Result { get; private set; }

    private static Button ActionButton(string text) => new() { Text = text, AutoSize = true, Padding = new(6,2,6,2), FlatStyle = FlatStyle.System };
    private static FlowLayoutPanel Bar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { AutoSize=true, Dock=DockStyle.Fill, Padding=new(0,3,0,3), MinimumSize=new Size(0,42) };
        bar.Controls.AddRange(controls);
        return bar;
    }

    internal InspectionWindow(Scope policy, bool captureMode)
    {
        scope = policy;
        capture = captureMode;
        Text = "OpenCfDrive    /    Native Inspection";
        Font = new Font("Segoe UI",10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(244,248,250);
        ForeColor = Color.FromArgb(25,48,64);
        ClientSize = new Size(1160,770);
        MinimumSize = new Size(740,540);
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=1, RowCount=9, Padding=new(19,14,19,12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        layout.AutoScroll=true;
        for (int i=0; i<9; i++) layout.RowStyles.Add(new RowStyle(i == 7 ? SizeType.Percent : SizeType.AutoSize,100));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Text="A    /    Read-only inspection", Font=new Font("Segoe UI Semibold",18),
            ForeColor=Color.FromArgb(0,100,92), AutoSize=true });
        layout.Controls.Add(new Label { Text="Metadata only     •     No cloud content     •     No synchronization     •     Production access locked",
            AutoSize=true, Padding=new(0,4,0,12) });
        local.Text = scope.Root;
        local.AccessibleName = "Enrolled local folder";
        remote.AccessibleName = "Enrolled cloud folder";
        remote.Items.Add(scope.Cloud);
        if (scope.Subfolder != null && scope.SubfolderId != null &&
            OpenCfDrive.Core.Migration.MigrationPreflight.ValidName(scope.Subfolder))
            remote.Items.Add(scope.Cloud + " / " + scope.Subfolder);
        remote.SelectedIndexChanged += (_,_) =>
        {
            consent.Checked = false;
            local.Text = remote.SelectedIndex == 0 ? scope.Root : Path.Combine(scope.Root,scope.Subfolder!);
            file = null;
            grid.DataSource=null;
            export.Enabled=false;
            status.Text="Pair changed. A fresh comparison is required.";
        };
        remote.SelectedIndex=0;
        var browse = ActionButton("Select local folder");
        browse.Click += (_,_) =>
        {
            using var dlg = new FolderBrowserDialog { InitialDirectory=scope.Root, ShowNewFolderButton=false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            consent.Checked = false;
            if (dlg.SelectedPath == scope.Root) remote.SelectedIndex=0;
            else if (remote.Items.Count == 2 && dlg.SelectedPath == Path.Combine(scope.Root,scope.Subfolder!))
                remote.SelectedIndex=1;
            else status.Text = "Folder outside the approved pair. Selection unchanged.";
        };
        layout.Controls.Add(local);
        layout.Controls.Add(Bar(browse,remote,consent,start,pause,cancel));
#if OFFLINE_INSPECTION
        layout.Controls.Add(new Label { AutoSize = true,
            Text="Offline mixed library    /    Synthetic metadata only    /    No account or network access",
            ForeColor=Color.FromArgb(136,79,6), Padding=new(0,4,0,5) });
#else
        var until = DateTimeOffset.FromUnixTimeSeconds(scope.Until);
        string mode = scope.Portable ? "Portable lab • test account • shared user" :
            $"Managed • {(scope.Fixture ? "synthetic" : "test account")} • broker SID • one permit ≤ {scope.Limit} requests";
        layout.Controls.Add(new Label { AutoSize = true, Text=$"{mode}    •    Ends {until.UtcDateTime:u}    •    Production A blocked",
            ForeColor=Color.FromArgb(136,79,6), Padding=new(0,4,0,5) });
#endif
        status.MinimumSize = new Size(0,32);
        layout.Controls.Add(status);
        filter.Items.AddRange(Report.States);
        filter.SelectedIndex=0;
        var find=ActionButton("Apply");
        var prev=ActionButton("Previous");
        var next=ActionButton("Next");
        layout.Controls.Add(Bar(search,filter,find,prev,position,next,export));
        layout.Controls.Add(grid);
        layout.Controls.Add(new Label { Text="Observed size and MD5 only. Incomplete coverage cannot prove deletion. Online and unsafe files remain unverified.",
            AutoSize=true, Padding=new(0,9,0,0) });
        grid.RowTemplate.Height = Font.Height + 13;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(14,103,109);
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(246,249,251);
        consent.CheckedChanged += (_,_) => start.Enabled = consent.Checked && cancelScan == null;
        remote.EnabledChanged += (_,_) => browse.Enabled = remote.Enabled;
        start.Enabled = pause.Enabled = cancel.Enabled = export.Enabled = false;
        start.Click += async (_,_) => { if (consent.Checked) await StartScan(); };
        cancel.Click += (_,_) => cancelScan?.Cancel();
        pause.Click += (_,_) =>
        {
            if (current == null) return;
            if (current.Running.IsSet) { current.Running.Reset(); pause.Text="Resume"; }
            else { current.Running.Set(); pause.Text="Pause"; }
        };
        progress.Tick += (_,_) =>
        {
            if (current != null) status.Text = $"{(current.Running.IsSet ? "Checking" : "Paused • in-flight observations may finish")}    {current.Count:N0} observations    {current.Bytes:N0} bytes hashed locally";
        };
        find.Click += async (_,_) => await Page(0);
        search.KeyDown += async (_,e) => { if(e.KeyCode==Keys.Enter) { e.SuppressKeyPress=true; await Page(0); } };
        prev.Click += async (_,_) => await Page(Math.Max(0,offset-100));
        next.Click += async (_,_) => await Page(offset+100);
        export.Click += async (_,_) =>
        {
            if (file == null || busy || cancelScan != null) return;
            var output = Path.Combine(Scan.Reports, $"export-{Guid.NewGuid():N}.jsonl");
            busy=true;
            try
            {
                await Task.Run(() => { using var db = new Report(file, default, false); db.Export(output); });
                status.Text = $"Saved locally in Reports   /   {Path.GetFileName(output)}";
            }
            catch { status.Text="Export incomplete. Review available disk space."; }
            finally { busy=false; }
        };
        FormClosing += (_,e) => { if (cancelScan != null || busy) { cancelScan?.Cancel(); e.Cancel=true; } };
        Shown += async (_,_) =>
        {
            ActiveControl=consent;
            file = Directory.EnumerateFiles(Scan.Reports,$"scan-{scope.Binding}-root-*.db").MaxBy(x => x);
            if (file != null)
            {
                await Page(0);
                if (scope.WitnessSid != null)
                {
                    consent.Enabled=false;
                    status.Text += "   •   Prior attempt retained. A new grant is required.";
                }
            }
            else status.Text="Review the enrolled folders before starting.";
            if (!capture) return;
            // Automated acceptance uses the independently issued scan grant directly.
            await StartScan();
            grid.ClearSelection();
            Refresh();
            using var bitmap = new Bitmap(Width,Height);
            DrawToBitmap(bitmap, new Rectangle(Point.Empty,Size));
            bitmap.Save(Path.Combine(Scan.Reports,"inspection.png"));
            Close();
        };
    }

    private async Task StartScan()
    {
        if (cancelScan != null || busy) return;
        cancelScan = new();
        consent.Checked = false;
        pause.Enabled=cancel.Enabled=true;
        export.Enabled=false;
        grid.DataSource=null;
        bool nested=remote.SelectedIndex==1;
        file=Scan.NewFile(scope.Binding,nested);
        remote.Enabled=consent.Enabled=false;
        search.Text="";
        filter.SelectedIndex=0;
        progress.Start();
        try
        {
            using var report = new Report(file,cancelScan.Token,true);
            current=report;
            await Task.Run(() => Scan.Compare(scope,report,cancelScan.Token,nested));
            Result=0;
        }
        catch (Exception e)
        {
            Result=1;
            status.Text="Incomplete. Evidence retained. Check grant, identity and connectivity before starting a fresh scan.";
            if (capture) File.AppendAllText(Path.Combine(Scan.Reports,"failure.txt"),e.GetType().Name + " " + e.TargetSite?.Name + Environment.NewLine);
        }
        finally
        {
            progress.Stop();
            current=null;
            cancelScan.Dispose();
            cancelScan=null;
            pause.Enabled=cancel.Enabled=false;
            pause.Text="Pause";
            consent.Checked=false;
            remote.Enabled=consent.Enabled=scope.WitnessSid==null;
            if (scope.WitnessSid!=null && Result!=0)
                status.Text="Incomplete. Retain this report and request an independent review. Never reuse a spent permit.";
        }
        if (Result==0) await Page(0);
    }

    private async Task Page(int index)
    {
        if (busy || cancelScan != null || file==null) return;
        busy=true;
        try
        {
            var type=filter.SelectedIndex;
            var term=search.Text;
            var page=await Task.Run(() =>
            {
                using var report = new Report(file, default, false);
                return (report.Summary, Table:report.Page(type,term,index));
            });
            if (page.Table.Rows.Count==0 && index!=0) return;
            offset=index;
            status.Text=page.Summary;
            position.Text=$"{index/100+1}";
            grid.DataSource=page.Table;
            grid.Columns[1].FillWeight=165;
            grid.Columns[2].FillWeight=165;
            grid.Columns[3].MinimumWidth=125;
            grid.Columns[4].MinimumWidth=125;
            export.Enabled=true;
        }
        catch { status.Text="Report unavailable. Keep the original and start a fresh inspection."; Result=1; }
        finally { busy=false; }
    }
}
