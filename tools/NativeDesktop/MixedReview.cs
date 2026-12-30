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
        layout.Controls.Add(new Label{Text="Synthetic folders only   /   Plan preview   /   No registration or file transfers",AutoSize=true});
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
        layout.Controls.Add(Theme.ButtonRow(_save,_keep,close));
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

    private async Task Scan()
    {
        _busy=true;
        _summary.Text="Creating an isolated pair and hashing regular local files...";
        try
        {
            var token=_cancel.Token;
            var library=await Task.Run(()=>new MixedLibrary(128,token));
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
                // A preview cannot sign a conversion, enable sync or alter an existing journal.
                return plan;
            });
            _status.Text=$"Saved preview   /   {chosen.Count:N0} files   /   {plan.Excluded:N0} excluded   /   No files converted";
        }
        catch { _status.Text="Selection changed or cancelled. Keep the files. No conversion was authorized."; }
        finally { _busy=false;_sealed=true; }
    }
}
