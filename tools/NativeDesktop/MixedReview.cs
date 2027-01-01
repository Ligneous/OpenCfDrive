using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

internal sealed class MixedReview : Form
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Label _summary = new() { AutoSize=true, Padding=new(0,8,0,8) };
    private readonly Label _status = new() { AutoSize=true, Padding=new(0,6,0,6) };
    private readonly ListView _rows = new()
    {
        View=View.Details, FullRowSelect=true, Dock=DockStyle.Fill, CheckBoxes=true,
        HideSelection=false, MultiSelect=true, ShowItemToolTips=true
    };
    private readonly Button _save = new(){Text="Save selection",AutoSize=true,Enabled=false};
    private readonly Button _keep = new(){Text="Exclude highlighted",AutoSize=true,Enabled=false};
    private readonly TextBox _root = new(){ReadOnly=true,Dock=DockStyle.Fill,AccessibleName="Isolated sample location"};
    private MixedLibrary? _library;
    private bool _busy;
    private bool _sealed;
#if PORTABLE_CFAPI && !LIVE_LAB
    private SelectedSession? _active;
    private AdoptionPlan? _plan;
    private SqliteMetadataStore? _store;
    private readonly Button _start = new(){Text="Adopt and watch",Enabled=false,AutoSize=true};
    private readonly Button _pair = new(){Text="Choose lab pair",AutoSize=true};
    private readonly Button _open = new(){Text="Reconnect",AutoSize=true};
    private readonly Button _pause = new(){Text="Pause",AutoSize=true};
    private readonly Button _detach = new(){Text="Detach",AutoSize=true};
    private readonly System.Windows.Forms.Timer _poll = new(){Interval=750};
    private readonly NotifyIcon _icon=new(){Icon=SystemIcons.Application,Text="Native selection"};
    private bool _closing;
    private int _converted;
    private Control _actions = null!;
    private readonly Label _recent=new(){Dock=DockStyle.Top, AutoEllipsis=true, AccessibleName="Recent activity"};
    private readonly ContextMenuStrip _tray=new();
    private bool _reading;
    private async Task RefreshRecent(SelectedSession session)
    {
        if (_reading) return;
        _reading=true;
        try
        {
            var items=await Task.Run(()=>session.Store.Activities(limit:3,latestOnly:true));
            if(IsDisposed || _closing || _active!=session) return;
            static string Describe(OpenCfDrive.Core.Control.ActivityEvent e)
            {
                var label=e.Reason=="Hydrated" ? "CFAPI hydration" :
                    e.Reason?.StartsWith("Peer revision",StringComparison.Ordinal)==true ? "Peer revision" : e.Kind.ToString();
                var quantity=e.Released is >0 ? $"  {e.Released:N0} B freed" : e.Transferred is >0 ? $"  {e.Transferred:N0} B" : "";
                return $"{e.Time.LocalDateTime:t}    {label} / {e.State}{quantity}    {e.Path}";
            }
            _recent.Text=string.Join(Environment.NewLine,items.Select(Describe));
            var previous=_tray.Items.Cast<ToolStripItem>().ToArray();
            _tray.Items.Clear();
            foreach(var item in previous) item.Dispose();
            foreach(var item in items)
            {
                var line=Describe(item);
                _tray.Items.Add(line.Length>88?line[..85]+"...":line,null,(_,_)=>ShowHistory());
            }
            _tray.Items.Add(new ToolStripSeparator());
            _tray.Items.Add("Activity history",null,(_,_)=>ShowHistory());
            _tray.Items.Add(_pause.Text,null,(_,_)=>_pause.PerformClick());
        }
        catch { if (!IsDisposed) _recent.Text="Activity unavailable. Retain the journal."; }
        finally { _reading=false; }
    }

    private void ShowHistory()
    {
        if(_active is not {} s || _closing || _busy) return;
        using var view=new ActivityHistoryForm(s.Library.Journal,s.Root);
        view.ShowDialog(this);
    }
#endif

    internal MixedReview()
    {
        Text="OpenCfDrive   /   Selective adoption";
        ClientSize=new Size(930,640);
        MinimumSize=new Size(660,480);
        AutoScaleMode=AutoScaleMode.Dpi;
        StartPosition=FormStartPosition.CenterParent;
        Font=new Font("Segoe UI",10);
        var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(18),ColumnCount=1,RowCount=7};
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        for(int i=0;i<7;i++) layout.RowStyles.Add(new RowStyle(i==4?SizeType.Percent:SizeType.AutoSize,100));
        layout.Controls.Add(new Label{Text="Review a mixed library",AutoSize=true,Font=new Font("Segoe UI Semibold",17)});
        layout.Controls.Add(new Label{Text="Synthetic Local and Cloud folders   /   Verified edits and peer updates. New files require a separate Exchange folder.",AutoSize=true});
        layout.Controls.Add(_summary);
        layout.Controls.Add(_root);
        _rows.BackColor=Theme.Card;
        _rows.ForeColor=SystemColors.WindowText;
        _rows.Columns.Add("Include   /   Finding",185);
        _rows.Columns.Add("Relative path",405);
        _rows.Columns.Add("Evidence",260);
        layout.Controls.Add(_rows);
        layout.Controls.Add(_status);
        var close=new Button{Text="Close",AutoSize=true};
        close.Click+=(_,_)=>Close();
        _keep.Click+=(_,_)=>{foreach(ListViewItem row in _rows.SelectedItems) row.Checked=false;};
        _save.Click+=async (_,_)=>await Save();
        _rows.ItemCheck+=(_,e)=>{
            if(_sealed || (_busy && _library != null) || _rows.Items[e.Index].Tag is not string) e.NewValue=e.CurrentValue;
        };
        _rows.ItemChecked+=(_,_)=>{if(!_busy && !_sealed) UpdateCount();};
#if PORTABLE_CFAPI && !LIVE_LAB
        var history=Theme.Button("History");
        history.Click+=(_,_)=>ShowHistory();
        _icon.ContextMenuStrip=_tray;
        _recent.Height=Font.Height*3+8;
        _recent.DoubleClick+=(_,_)=>ShowHistory();
        var folder=Theme.Button("Open folder");
        folder.Click+=(_,_)=>{if(_active is {} s) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(s.Root){UseShellExecute=true});};
        _pair.Click+=async (_,_)=>{
            if(_busy || _sealed) return;
            using var dialog=new FolderBrowserDialog { Description="Choose an unopened synthetic pair containing Local, Cloud and inventory.pair",UseDescriptionForTitle=true,ShowNewFolderButton=false,InitialDirectory=Path.GetTempPath() };
            if(dialog.ShowDialog(this)==DialogResult.OK) await Scan(dialog.SelectedPath);
        };
        _open.Click+=async (_,_)=>{
            if(_busy) return;
            using var dialog=new OpenFileDialog {Title="Open the saved workspace receipt", Filter="Selection receipt|resume.selection",InitialDirectory=Path.GetTempPath()};
            if(dialog.ShowDialog(this)==DialogResult.OK) await Connect(dialog.FileName);
        };
        _start.Click+=async (_,_)=>{
            if(MessageBox.Show(this,"Register only the generated Local folder, convert checked files and watch in-place edits? Cloud is a synthetic folder. Closing disconnects but retains the registration. Use Detach to restore ordinary files.",
                "Approve selected files",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)==DialogResult.OK)
                await Connect(null);
        };
        _pause.Click+=async (_,_)=>await Action(s=>s.Pause(!s.Paused));
        _detach.Click+=async (_,_)=>{
            if(MessageBox.Show(this,"Restore verified resident files and unregister this selection? Open online files first. Keep the workspace if review is required.",
                "Detach synthetic folder",MessageBoxButtons.OKCancel)==DialogResult.OK)
                await Action(s=>s.Detach(_cancel.Token));
        };
        Button Item(string caption,Func<SelectedSession,string,Task> change)
        {
            var b=Theme.Button(caption);
            b.Click+=async (_,_)=>{
                if (_rows.SelectedItems.Count==1 && _rows.SelectedItems[0] is { Checked:true, Tag:string key })
                    await Action(s=>change(s,key));
                else MessageBox.Show(this,"Highlight one checked file first.");
            };
            return b;
        }
        var exchange=Theme.Button("New files");
        exchange.Click+=async (_,_)=>{
            if (_active is not {} s || _busy) return;
            if (s.Exchange==null)
            {
                if (MessageBox.Show(this,"Add a fresh Exchange folder on each side? Only new synthetic files placed there will sync as ordinary files. Deletions stay on hold. Existing exclusions remain outside.",
                    "Add a separate sync area",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK)
                    return;
                await Action(active=>active.EnableExchange());
            }
            if (s.Exchange is {} name)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(s.Root,name)){UseShellExecute=true});
        };
        var dock=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1};
        _actions=Theme.ButtonRow(folder,exchange,history,_pause,Item("Pin",(s,k)=>s.Pin(k,true)),
            Item("Unpin",(s,k)=>s.Pin(k,false)),Item("Free space",(s,k)=>s.Release(k)),_detach);
        _actions.Visible=false;
        dock.Controls.Add(_actions);
        _recent.Visible=false;
        dock.Controls.Add(_recent);
        dock.Controls.Add(Theme.ButtonRow(_pair,_save,_keep,_start,_open,close));
        layout.Controls.Add(dock);
        _poll.Tick+=(_,_)=>UpdateStatus();
        _icon.MouseClick+=(_,e)=>{if(e.Button!=MouseButtons.Left)return;Show();WindowState=FormWindowState.Normal;Activate();};
        FormClosing+=async (_,e)=>{
            if(_busy || _active==null || _closing) return;
            e.Cancel=true;
            _busy=true;
            _poll.Stop();
            _icon.Visible=false;
            await Task.Run(async ()=>await _active.DisposeAsync());
            _active=null;
            _busy=false;
            _closing=true;
            BeginInvoke(Close);
        };
        FormClosed+=(_,_)=>{_icon.Dispose();_tray.Dispose();_poll.Dispose();};
#else
        layout.Controls.Add(Theme.ButtonRow(_save,_keep,close));
#endif
        Controls.Add(layout);
        FormClosing+=(_,e)=>{if (_busy){_cancel.Cancel();e.Cancel=true;_status.Text="Stopping safely...";}};
        FormClosed+=(_,_)=>_cancel.Dispose();
        Shown+=async (_,_)=>await Scan();
    }

    private void UpdateCount()
    {
        _status.Text=$"{_rows.CheckedItems.Count:N0} selected   /   Uncheck any match to keep it outside the plan.";
        _save.Enabled=_rows.CheckedItems.Count>0;
    }

    private async Task Scan(string? folder=null)
    {
        _busy=true;
#if PORTABLE_CFAPI && !LIVE_LAB
        _pair.Enabled=_open.Enabled=false;
        _save.Enabled=_keep.Enabled=false;
        _library=null;
        _rows.Items.Clear();
#endif
        _summary.Text="Creating an isolated pair and hashing regular local files...";
        try
        {
            var token=_cancel.Token;
            var library=await Task.Run(()=>{
#if PORTABLE_CFAPI && !LIVE_LAB
                if (folder!=null) return MixedLibrary.SelectPair(folder);
#endif
                var made=new MixedLibrary(128,token);
#if PORTABLE_CFAPI && !LIVE_LAB
                made.SavePair();
#endif
                return made;
            });
            var rows=new List<PreflightRow>();
            var report=await MigrationPreflight.ScanAsync(library.Root,library,rows.Add,cancellationToken:token);
            if(report.Partial) throw new IOException();
            _root.Text=library.Work;
            _summary.Text=$"{report.MatchedFiles:N0} matches   /   {report.Counts[Finding.Different]} different   /   " +
                $"{report.Counts[Finding.Conflict]} conflicts   /   {report.Counts[Finding.Unknown]} unverified   /   {report.LocalDirectories} folders";
            _rows.BeginUpdate();
            foreach(var row in rows.OrderBy(x=>x.Finding==Finding.Identical?2:x.Finding==Finding.Directory?1:0))
            {
                var eligible=row.Finding==Finding.Identical && row.Content==ContentEvidence.Match && row.Scope==ScopeEvidence.Complete;
                var path=row.LocalPath??row.RemotePath??"";
                var item=new ListViewItem(new[]{row.Finding.ToString(),path,row.Reason})
                {
                    Tag=eligible?path:null, Checked=eligible, ToolTipText=path,
                    ForeColor=eligible?SystemColors.WindowText:Theme.Subtle
                };
                _rows.Items.Add(item);
            }
            _rows.EndUpdate();
            _library=library;
            _busy=false;
            _keep.Enabled=true;
            UpdateCount();
        }
        catch { _busy=false;_summary.Text="Incomplete scan. Nothing approved. Close to start a fresh pair."; }
#if PORTABLE_CFAPI && !LIVE_LAB
        finally { _pair.Enabled=_open.Enabled=true; }
#endif
    }

    private async Task Save()
    {
        if(_library is not {} library || _busy || _sealed) return;
        var chosen=_rows.CheckedItems.Cast<ListViewItem>().Select(x=>(string)x.Tag!).ToHashSet(StringComparer.Ordinal);
        if(chosen.Count==0) return;
        _busy=true;
        _save.Enabled=_keep.Enabled=false;
        _status.Text="Rechecking selected files...";
        try
        {
            var token=_cancel.Token;
            var plan=await Task.Run(async () =>
            {
                var store=SqliteMetadataStore.OpenPrimary(library.Journal,library.Journal+".unused",()=>!File.Exists(library.Journal));
                var (plan,preview)=await store.PreviewAdoptionAsync(library.Root,MixedLibrary.Scope,library,token,
                    includeFile: chosen.Contains);
                if(preview.Partial || plan.Header.Count!=chosen.Count+preview.Counts[Finding.Directory])
                    throw new IOException();
#if PORTABLE_CFAPI && !LIVE_LAB
                _store=store;
#endif
                // A preview cannot sign a conversion, enable sync or alter an existing journal.
                return plan;
            });
#if PORTABLE_CFAPI && !LIVE_LAB
            _plan=plan;
            _pair.Enabled=false;
            _start.Enabled=true;
#endif
            _status.Text=$"Saved preview   /   {chosen.Count:N0} files   /   {plan.Excluded:N0} excluded   /   No files converted";
        }
        catch { _status.Text="Selection changed or cancelled. Keep the files. No conversion was authorized."; }
        finally { _busy=false;_sealed=true; }
    }

#if PORTABLE_CFAPI && !LIVE_LAB
    private async Task Connect(string? receipt)
    {
        if (_busy || _active!=null) return;
        _busy=_sealed=true;
        _pair.Enabled=_open.Enabled=_start.Enabled=_save.Enabled=_keep.Enabled=false;
        _poll.Start();
        try
        {
            receipt ??= SelectedSession.Approve(_library!,_plan!,_store!);
            _root.Text=receipt;
            _active=await SelectedSession.Reconnect(receipt,_cancel.Token);
            _active.Converted=n=>Volatile.Write(ref _converted,n);
            _summary.Text="Rechecking saved identities and connecting...";
            await Task.Run(()=>_active.Start(_cancel.Token));
            _rows.BeginUpdate();
            _rows.Items.Clear();
            _sealed=false;
            _library=null;
            foreach(var item in _active.Selection)
                _rows.Items.Add(new ListViewItem(new[]{"Selected",item.Path,"Identity bound"}){Tag=item.Path,Checked=true});
            _sealed=true;
            _rows.EndUpdate();
            _actions.Visible=!_active.Detached;
            _pair.Visible=_save.Visible=_keep.Visible=_start.Visible=_open.Visible=false;
            _recent.Visible=_icon.Visible=!_active.Detached;
            _summary.Text=_active.Detached?"Detached. Local files retained.":
                "Close disconnects and retains the root. Reconnect with this receipt. Detach restores local files.";
            _root.Text=receipt;
        }
        catch
        {
            _poll.Stop();
            _summary.Text="Connection held. Keep the workspace and receipt. Close and reconnect after review.";
            _status.Text="Check for an open session, changed path, pending operation or registration mismatch.";
        }
        finally { _busy=false; }
    }

    private async Task Action(Func<SelectedSession,Task> run)
    {
        if(_busy || _active==null) return;
        _busy=true;
        _actions.Enabled=false;
        try
        {
            await Task.Run(()=>run(_active));
            if(_active.Detached)
            {
                _recent.Visible=_actions.Visible=_icon.Visible=false;
                _summary.Text="Detached. Registration removed and local files retained.";
            }
        }
        catch
        {
            MessageBox.Show(this,"Operation held. Verify the file is selected, unchanged, unpinned and fully resident. Keep both copies. If detaching was interrupted, close and reconnect using the receipt.");
        }
        finally { _busy=false;_actions.Enabled=true; }
    }

    private void UpdateStatus()
    {
        if (_busy) { _status.Text=$"Working   /   {Volatile.Read(ref _converted)} files converted this run"; return; }
        if (_active is not {} s) return;
        try
        {
            if (s.Detached) { _status.Text="All selected files restored"; _poll.Stop(); return; }
            if(!_tray.Visible) _=RefreshRecent(s);
            var p=s.Progress;
            _pause.Text=s.Paused?"Resume":"Pause";
            var state=s.Paused?"Paused":p?.Status??"Review required";
            if (p is { Blocked:false } && s.Exchange!=null) state+="  /  Exchange enabled";
            var caption="Native selection  /  "+state;
            _icon.Text=caption[..Math.Min(63,caption.Length)];
            _status.Text=p is { Active:true } ? $"{state}   {p.Done:N0}/{p.Size:N0} B   /   {(p.Speed>0 ? $"{p.Speed:N0} B/s  ~{Math.Ceiling((double)p.RemainingBytes/p.Speed):N0}s" : "Measuring")}   /   {p.Remaining} left ({p.RemainingBytes:N0} B)   /   {p.Path}" :
                $"{state}   /   Synthetic CFAPI delivery {Interlocked.Read(ref s.Delivered):N0} B   /   Network 0 B";
        }
        catch { _status.Text="Unable to verify the selection journal. Preserve both folders."; }
    }
#endif
}
