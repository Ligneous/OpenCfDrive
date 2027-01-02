#if SELECTION_TRIAL && !LIVE_LAB
using System.Diagnostics;
using ActivityKind = OpenCfDrive.Core.Control.ActivityKind;
using System.Security.Cryptography;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Lab;

namespace OpenCfDrive.App;

internal static class SelectedTrial
{
    private static void Require(bool condition) { if (!condition) throw new IOException(); }
    private static void Report(string result) =>
        File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!,result+"\n");

    // A separate hosted load run. Keep the fault trial's time limits and
    // assertions independent. Do work until the bounded workload completes.
    internal static async Task<int> Endurance()
    {
        if (!HostedVerifier.Hosted) return 2;
        var clock=Stopwatch.StartNew();
        using var timer=new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token=timer.Token;
        int cycles=0;
        long delivered=0;
        string step="create";
        try
        {
            const string key="Notes/caf\u00e9.txt", other="Media/silence-8192.wav";
            var library=new MixedLibrary(12,token);
            library.SavePair();
            var pair=MixedLibrary.SelectPair(library.Work);
            var db=library.Journal;
            var store=SqliteMetadataStore.OpenPrimary(db,db+".unused",()=>!File.Exists(db));
            var (plan,report)=await store.PreviewAdoptionAsync(pair.Root,MixedLibrary.Scope,pair,token,
                includeFile:k=>k==key || k==other);
            Require(!report.Partial && plan.Excluded>0);
            string ticket=SelectedSession.Approve(pair,plan,store);
            var cloud=new CloudPlaceholderService();
            var local=Path.Combine(library.Root,key);
            var peer=Path.Combine(library.Peer,key);
            var id=cloud.QueryState(local).FileId;
            string? area=null;
            const int sessions=32;
            for(int restart=0; restart<sessions; restart++)
            {
                step="reconnect";
                await using var session=await SelectedSession.Reconnect(ticket,token);
                await session.Start(token);
                if(restart==0)
                {
                    await session.EnableExchange();
                    area=session.Exchange ?? throw new IOException();
                }
                Require(area!=null && area==session.Exchange);
                var shared=Path.Combine(library.Root,area!);
                var opposite=Path.Combine(library.Peer,area!);
                for(int turn=0; turn<12; turn++)
                {
                    step="pause";
                    await session.Pause(true);
                    var version=RandomNumberGenerator.GetBytes(65537+cycles);
                    var localBody=RandomNumberGenerator.GetBytes(4096+cycles);
                    var inbound=RandomNumberGenerator.GetBytes(9000+cycles);
                    step="stage";
                    File.WriteAllBytes(peer,version);
                    File.WriteAllBytes(Path.Combine(shared,"notes.md"),localBody);
                    File.WriteAllBytes(Path.Combine(opposite,"data.csv"),inbound);
                    step="resume";
                    await session.Pause(false);
                    if(session.Failure is {} ex) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                    Require(session.Progress is { Blocked:false });
                    step="compare";
                    Require(cloud.QueryState(local) is { Partial:true } online && online.FileId==id);
                    Require(File.ReadAllBytes(local).SequenceEqual(version));
                    Require(File.ReadAllBytes(Path.Combine(shared,"data.csv")).SequenceEqual(inbound));
                    Require(File.ReadAllBytes(Path.Combine(opposite,"notes.md")).SequenceEqual(localBody));
                    while(store.GetByRemotePath(key)?.IsHydrated!=true) await Task.Delay(20,token);
                    if(turn%4==0)
                    {
                        step="release";
                        await session.Pin(key,true);
                        await session.Pin(key,false);
                        await session.Release(key);
                        Require(cloud.QueryState(local).Partial);
                        Require(File.ReadAllBytes(local).SequenceEqual(version));
                        while(store.GetByRemotePath(key)?.IsHydrated!=true) await Task.Delay(20,token);
                    }
                    step="receipt";
                    Require(store.GetConfig(SqliteMetadataStore.PeerIntent)=="" && store.SelectionPending().Count==0 &&
                        store.PendingHold()==null && store.Continuous(store.GetConfig("desktop-roots"),false).Queue.Count==0);
                    cycles++;
                }
                delivered+=session.Delivered;
                Report($"Endurance cycles {cycles}, opens {restart+1}, delivered {delivered}, elapsed {clock.ElapsedMilliseconds} ms, queue empty.");
                if (restart==sessions-1)
                {
                    step="restore";
                    await session.Detach(token);
                    Require(session.Detached && !SyncRootRegistrar.IsSyncRoot(library.Root) &&
                        cloud.QueryState(local).FileId==id && File.ReadAllBytes(local).SequenceEqual(File.ReadAllBytes(peer)));
                }
            }
            Report($"Endurance restored after {cycles} cycles in {clock.ElapsedMilliseconds} ms. Queue clear.");
            return 0;
        }
        catch(Exception ex)
        {
            Report($"Endurance stopped at {step} after {cycles} cycles in {clock.ElapsedMilliseconds} ms, {ex.GetType().Name} {ex.HResult:X8}. "+
                string.Join(" / ",new StackTrace(ex,true).GetFrames().Take(8).Select(f=>$"{f.GetMethod()?.Name}@{f.GetFileLineNumber()}")));
            return 5;
        }
    }

    internal static async Task<int> Run(string[] args)
    {
        if (!HostedVerifier.Hosted) return 2;
        using var timer=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token=timer.Token;
        string stage="plan";
        try
        {
            if (args is [_,var stop,var file])
            {
                stage=stop;
                await using var session=await SelectedSession.Reconnect(file,token);
                session.Checkpoint=point=>{
                    if (point!=stop) return;
                    Report($"Selection checkpoint {point}, {session.Hashed} verified hash bytes, {session.Delivered} CFAPI bytes.");
                    File.WriteAllText(file+".next",Environment.ProcessId.ToString());
                    File.Move(file+".next",file+"."+stop);
                    token.WaitHandle.WaitOne();
                    throw new TimeoutException();
                };
                await session.Start(token);
                Report($"Selection verified {session.Hashed} hash bytes, {session.Delivered} delivered on {stop}.");
                if (stop=="version")
                {
                    await File.AppendAllTextAsync(Path.Combine(session.Root,"Notes","caf\u00e9.txt")," revised"+new string('x',8192),token);
                    await session.Scan();
                }
                if (stop=="release")
                {
                    await session.Pin("Notes/caf\u00e9.txt",true);
                    await session.Pin("Notes/caf\u00e9.txt",false);
                    await session.Release("Notes/caf\u00e9.txt");
                }
                if (stop=="restore") await session.Detach(token);
                return 3;
            }
            var library=new MixedLibrary(12,token);
            library.SavePair();
            var opened=MixedLibrary.SelectPair(library.Work);
            var db=library.Journal;
            var store=SqliteMetadataStore.OpenPrimary(db,db+".unused",()=>!File.Exists(db));
            const string skip="Office/report.pdf", edit="Notes/caf\u00e9.txt", large="Media/silence-1048576.wav";
            string Local(string key)=>Path.Combine(library.Root,key);
            string Peer(string key)=>Path.Combine(library.Peer,key);
            var cloud=new CloudPlaceholderService();
            var ids=library.Originals.Keys.ToDictionary(k=>k,k=>cloud.QueryState(Local(k)).FileId);
            var (plan,scan)=await store.PreviewAdoptionAsync(opened.Root,MixedLibrary.Scope,opened,token,includeFile:k=>k!=skip);
            Require(!scan.Partial && plan.Excluded==7);
            var ticket=SelectedSession.Approve(opened,plan,store);
            async Task KillAt(string point)
            {
                stage=point;
                using var child=Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                    { UseShellExecute=false,ArgumentList={"--selection-trial",point,ticket} })!;
                while (!File.Exists(ticket+"."+point) && !child.HasExited) await Task.Delay(50,token);
                if (child.HasExited) Report($"Selection child exited before {point} with code {child.ExitCode}.");
                Require(!child.HasExited && File.ReadAllText(ticket+"."+point)==child.Id.ToString());
                Report($"Selection reached {point}.");
                child.Kill();
                await child.WaitForExitAsync(token);
                Require(child.ExitCode!=0);
            }
            int Count(ActivityKind kind) => store.Activities(250,kind:kind,state:ActivityState.Succeeded).Count;
            await KillAt("convert");
            await KillAt("handoff");
            Report($"Selection counts {Count(ActivityKind.Adopt)} adoption records, {plan.Header.Count} planned.");
            stage="attach";
            var selected=store.ReviewSelection(plan).Where(e=>!e.Directory).ToArray();
            Require(selected.Length==24 && Count(ActivityKind.Adopt)==plan.Header.Count &&
                Count(ActivityKind.Upload)==0 && Count(ActivityKind.Download)==0);
            var ops=store.Activities(250,kind:ActivityKind.Adopt).Select(e=>e.OperationId).ToHashSet();
            Require(ops.Count==plan.Header.Count);
            Task<SelectedSession> reopening;
            await using (var active=await SelectedSession.Reconnect(ticket,token))
            {
                await active.Start(token);
                Require(active.Progress is { Blocked:false } && active.Delivered==0);
                foreach(var e in selected)
                    Require(cloud.QueryState(Local(e.Path)) is { IsPlaceholder:true,Partial:false } s && s.FileId==ids[e.Path]);
                try { await using var duplicate=SelectedSession.Open(ticket); return 4; }
                catch (IOException) { }
                stage="edit";
                File.AppendAllText(Local("Review/local.txt")," protected");
                var excluded=File.ReadAllBytes(Local("Review/local.txt"));
                library.Originals["Review/local.txt"]=SHA256.HashData(excluded);
                File.AppendAllText(Local(edit)," saved");
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(15));
                while (Count(ActivityKind.Upload)==0) await Task.Delay(50,idle.Token);
                Require(!File.Exists(Peer("Review/local.txt")));
                Require(File.ReadAllText(Peer(edit))=="draft saved" && Count(ActivityKind.Upload)==1);
                await active.Pause(true);
                File.AppendAllText(Local(edit)," again");
                await active.Scan();
                Require(File.ReadAllText(Peer(edit))=="draft saved");
                // Start reacquisition while the genuine previous session owns the lease.
                reopening=SelectedSession.Reconnect(ticket,token);
                Require(!reopening.IsCompleted);
            }
            stage="resume";
            await using (var next=await reopening)
            {
                await next.Start(token);
                Require(next.Paused && Count(ActivityKind.Upload)==1);
                await next.Pause(false);
                Require(File.ReadAllText(Peer(edit))=="draft saved again" && Count(ActivityKind.Upload)==2);
                stage="release";
                await next.Pin(large,true);
                await next.Pin(large,false);
                await next.Release(large);
                Require(cloud.QueryState(Local(large)).Partial);
                stage="recall";
                Require(SHA256.HashData(File.ReadAllBytes(Local(large))).SequenceEqual(library.Originals[large]));
                while (next.Delivered==0) await Task.Delay(20,token);
                await next.Scan();
                Require(Count(ActivityKind.Upload)==2 && Count(ActivityKind.Release)==1);
                Report($"Selection CFAPI delivered {next.Delivered} synthetic bytes after explicit release.");
            }
            await KillAt("version");
            Require(Count(ActivityKind.Upload)==3 && store.SelectionPending().Count==1);
            await KillAt("release");
            Require(Count(ActivityKind.Upload)==3 && store.GetConfig("selected-release")!="");
            const string second="Media/silence-8192.wav";
            var replaced=new Dictionary<string,byte[]>();
            await using (var latest=await SelectedSession.Reconnect(ticket,token))
            {
                stage="current";
                await latest.Start(token);
                Require(File.ReadAllText(Local(edit))=="draft saved again revised"+new string('x',8192));
                Require(Count(ActivityKind.Release)==2 && store.SelectionPending().Count==0);
                async Task Replace(string key,bool office,bool bare=false)
                {
                    stage="sibling";
                    var data=RandomNumberGenerator.GetBytes(9001+replaced.Count);
                    string file=Local(key);
                    string tmp=bare ? Path.Combine(Path.GetDirectoryName(file)!,Guid.NewGuid().ToString("D")+".tmp")
                        : office ? Path.Combine(Path.GetDirectoryName(file)!,"~wrd"+Guid.NewGuid().ToString("N")+".tmp")
                        : file+"."+Guid.NewGuid().ToString("N")+".tmp";
                    File.WriteAllBytes(tmp,data);
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    while (!latest.ObservedTemporary(tmp)) await Task.Delay(20,timeout.Token);
                    var id=cloud.QueryState(tmp).FileId;
                    File.Move(tmp,file,true);
                    stage="atomic";
                    try
                    {
                        while (Count(ActivityKind.Upload)!=4+replaced.Count || store.SelectionPending().Count!=0)
                            await Task.Delay(50,timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        Report($"Selection editor phase {latest.EditorState}, commits {Count(ActivityKind.Upload)}, pending {store.SelectionPending().Count}.");
                        if (latest.Failure is {} error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                        throw;
                    }
                    await latest.Scan();
                    var state=cloud.QueryState(file);
                    Require(id!=ids[key] && state.IsPlaceholder && state.InSync && !state.Partial && state.FileId==id);
                    Require(File.ReadAllBytes(Peer(key)).SequenceEqual(data));
                    ids[key]=id;
                    replaced[key]=data;
                    stage="edited-release";
                    await latest.Pin(key,true);
                    await latest.Pin(key,false);
                    await latest.Release(key);
                    Require(cloud.QueryState(file).Partial && File.ReadAllBytes(file).SequenceEqual(data));
                    while (store.GetByRemotePath(key)?.IsHydrated!=true) await Task.Delay(20,timeout.Token);
                }
                await Replace(edit,false);
                await Replace(second,true);
                Require(Count(ActivityKind.Release)==4 && Count(ActivityKind.Upload)==5);
                Report($"Selection replacement readback {latest.Delivered} CFAPI bytes, five uploads and four releases.");
                await Replace(edit,false,true);
                Require(Count(ActivityKind.Release)==5 && Count(ActivityKind.Upload)==6);
            }
            // Interrupt after CfUpdatePlaceholder, before the new SQLite binding.
            // The same root must finish the switch without redelivering old bytes.
            replaced[second]=RandomNumberGenerator.GetBytes(12345);
            File.WriteAllBytes(Peer(second),replaced[second]);
            await KillAt("peer");
            Require(store.GetConfig(SqliteMetadataStore.PeerIntent)!="");
            stage="restart-peer";
            await using (var changed=await SelectedSession.Reconnect(ticket,token))
            {
                await changed.Start(token);
                Require(store.GetConfig(SqliteMetadataStore.PeerIntent)=="" && changed.Delivered==0);
                Require(cloud.QueryState(Local(second)) is { Partial:true, InSync:true } online &&
                    online.FileId==ids[second]);
                stage="multiple-peer";
                // One fully resident and one already online object change together.
                foreach (var key in new[]{edit,second})
                {
                    replaced[key]=RandomNumberGenerator.GetBytes(key==edit ? 70000 : 16397);
                    File.WriteAllBytes(Peer(key),replaced[key]);
                }
                await changed.Scan();
                if (changed.Failure is {} failure)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                Require(changed.Delivered==0 && Count(ActivityKind.Upload)==6);
                foreach (var key in new[]{edit,second})
                {
                    var now=cloud.QueryState(Local(key));
                    Require(now.Partial && now.InSync && now.FileId==ids[key]);
                    Require(File.ReadAllBytes(Local(key)).SequenceEqual(replaced[key]));
                    while (store.GetByRemotePath(key)?.IsHydrated!=true) await Task.Delay(20,token);
                }
                await changed.Scan();
                Require(store.GetConfig(SqliteMetadataStore.PeerIntent)=="" && changed.Progress is { Blocked:false });
                Report($"Selection recovered peer and rotated two files, {changed.Delivered} synthetic CFAPI bytes.");
                stage="pin-before-peer-change";
                await changed.Pin(edit,true);
                Require(((uint)File.GetAttributes(Local(edit))&0x80000)!=0);
            }
            replaced[edit]=RandomNumberGenerator.GetBytes(82937);
            File.WriteAllBytes(Peer(edit),replaced[edit]);
            await KillAt("repin");
            Require(store.GetConfig(SqliteMetadataStore.PeerIntent)=="" &&
                store.GetConfig(SqliteMetadataStore.PeerPin)!="");
            stage="recover-pin";
            await using (var resumed=await SelectedSession.Reconnect(ticket,token))
            {
                await resumed.Start(token);
                Require(store.GetConfig(SqliteMetadataStore.PeerPin)=="" &&
                    cloud.QueryState(Local(edit)) is { Partial:false, InSync:true } pinned &&
                    pinned.FileId==ids[edit] && (pinned.RawAttributes&0x80000)!=0 &&
                    File.ReadAllBytes(Local(edit)).SequenceEqual(replaced[edit]) && Count(ActivityKind.Upload)==6);
                await resumed.Pin(edit,false);
                Report("Selection recovered interrupted pin restoration with verified bytes and unchanged identity.");
            }
            stage="new-area";
            string area;
            var started=Stopwatch.StartNew();
            await using (var fresh=await SelectedSession.Reconnect(ticket,token))
            {
                await fresh.Start(token);
                Require(fresh.Exchange==null && Count(ActivityKind.Upload)==6);
                await fresh.EnableExchange();
                area=fresh.Exchange ?? throw new IOException();
                await fresh.Pause(true);
                Directory.CreateDirectory(Local(area+"/Projects/Notes"));
                Directory.CreateDirectory(Peer(area+"/Incoming"));
                File.WriteAllText(Local(area+"/Projects/Notes/one.md"),"note");
                File.WriteAllBytes(Peer(area+"/Incoming/empty.dat"),[]);
                File.WriteAllBytes(Peer(area+"/Incoming/photo.jpg"),RandomNumberGenerator.GetBytes(12345));
                await fresh.Scan();
                Require(!File.Exists(Local(area+"/Incoming/empty.dat")) && !Directory.Exists(Peer(area+"/Projects")));
                await fresh.Pause(false);
                if (fresh.Failure is {} fault) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
                Require(File.ReadAllText(Peer(area+"/Projects/Notes/one.md"))=="note" &&
                    File.ReadAllBytes(Local(area+"/Incoming/empty.dat")).Length==0 &&
                    File.ReadAllBytes(Local(area+"/Incoming/photo.jpg")).SequenceEqual(File.ReadAllBytes(Peer(area+"/Incoming/photo.jpg"))));
            }
            stage="exchange-resume";
            await using (var exchange=await SelectedSession.Reconnect(ticket,token))
            {
                await exchange.Start(token);
                Require(exchange.Exchange==area && Count(ActivityKind.Upload)==7);
                File.Move(Peer(area+"/Projects/Notes/one.md"),Peer(area+"/Incoming/moved.md"));
                await exchange.Scan();
                Require(File.ReadAllText(Local(area+"/Incoming/moved.md"))=="note" &&
                    !File.Exists(Local(area+"/Projects/Notes/one.md")) && Count(ActivityKind.Move)==1);
                stage="exchange-cycle";
                File.WriteAllText(Local(area+"/Incoming/~$document.docx"),"lock");
                File.WriteAllText(Local(area+"/Incoming/unsaved.tmp"),"transient");
                for (int i=0; i<12; i++)
                {
                    await exchange.Pause(true);
                    var data=RandomNumberGenerator.GetBytes(256+i);
                    var incoming=RandomNumberGenerator.GetBytes(1024+i);
                    File.WriteAllBytes(Local(area+"/Incoming/moved.md"),data);
                    File.WriteAllBytes(Peer(area+"/Incoming/photo.jpg"),incoming);
                    await exchange.Pause(false);
                    Require(File.ReadAllBytes(Peer(area+"/Incoming/moved.md")).SequenceEqual(data) &&
                        File.ReadAllBytes(Local(area+"/Incoming/photo.jpg")).SequenceEqual(incoming));
                }
                Require(!File.Exists(Peer(area+"/Incoming/~$document.docx")) &&
                    !File.Exists(Peer(area+"/Incoming/unsaved.tmp")));
                Require(!File.Exists(Peer("Review/local.txt")) && !File.Exists(Local("Review/remote.txt")) &&
                    store.Continuous(store.GetConfig("desktop-roots"),false).Queue.Count==0 && store.PendingHold()==null);
                Report($"Selection exchange 12 bidirectional cycles plus restart and move in {started.ElapsedMilliseconds} ms, queue empty.");
            }
            await KillAt("restore");
            stage="retire";
            await using (var finish=await SelectedSession.Reconnect(ticket,token))
            {
                await finish.Start(token);
                Require(finish.Detached && !SyncRootRegistrar.IsSyncRoot(library.Root));
            }
            Require(Count(ActivityKind.Detach)==24 && Count(ActivityKind.Upload)==6+1+12 &&
                File.ReadAllBytes(Local(area+"/Incoming/moved.md")).SequenceEqual(File.ReadAllBytes(Peer(area+"/Incoming/moved.md"))) &&
                ops.SetEquals(store.Activities(250,kind:ActivityKind.Adopt).Select(e=>e.OperationId)));
            foreach(var (key,original) in library.Originals)
            {
                var state=cloud.QueryState(Local(key));
                Require(state.FileId==ids[key] && !state.IsPlaceholder &&
                    (replaced.TryGetValue(key,out var saved) ? File.ReadAllBytes(Local(key)).SequenceEqual(saved) :
                        SHA256.HashData(File.ReadAllBytes(Local(key))).SequenceEqual(original)));
            }
            Require(!File.Exists(Local("Review/remote.txt")) && !File.Exists(Peer("Review/local.txt")));
            Report("Selection: 24 adopted once, 7 excluded, 0 initial transfers, 6 verified selected edits, 13 additional uploads, 24 restored. Six process kills recovered.");
            return 0;
        }
        catch(Exception ex)
        {
            Report($"Selection stopped at {stage}, {ex.GetType().Name}, {ex.HResult:X8}. " +
                string.Join(" / ",new StackTrace(ex,true).GetFrames().Take(9).Select(f=>$"{f.GetMethod()?.Name}@{f.GetFileLineNumber()}")));
            return 5;
        }
    }
}
#endif
