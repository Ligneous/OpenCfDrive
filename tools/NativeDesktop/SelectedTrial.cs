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
                await using var session=SelectedSession.Open(file);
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
            await using (var active=SelectedSession.Open(ticket))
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
            }
            stage="resume";
            await using (var next=SelectedSession.Open(ticket))
            {
                await next.Start(token);
                Require(next.Paused && Count(ActivityKind.Upload)==1);
                await next.Pause(false);
                Require(File.ReadAllText(Peer(edit))=="draft saved again" && Count(ActivityKind.Upload)==2);
                stage="release";
                await next.Pin(large,true);
                await next.Pin(large,false);
                next.Release(large);
                Require(cloud.QueryState(Local(large)).Partial);
                stage="recall";
                Require(SHA256.HashData(File.ReadAllBytes(Local(large))).SequenceEqual(library.Originals[large]));
                while (next.Delivered==0) await Task.Delay(20,token);
                await next.Scan();
                Require(Count(ActivityKind.Upload)==2 && Count(ActivityKind.Release)==1);
                Report($"Selection CFAPI delivered {next.Delivered} synthetic bytes after explicit release.");
            }
            await KillAt("restore");
            stage="retire";
            await using (var finish=SelectedSession.Open(ticket))
            {
                await finish.Start(token);
                Require(finish.Detached && !SyncRootRegistrar.IsSyncRoot(library.Root));
            }
            Require(Count(ActivityKind.Detach)==24 && Count(ActivityKind.Upload)==2 &&
                ops.SetEquals(store.Activities(250,kind:ActivityKind.Adopt).Select(e=>e.OperationId)));
            foreach(var (key,original) in library.Originals)
            {
                var state=cloud.QueryState(Local(key));
                Require(state.FileId==ids[key] && !state.IsPlaceholder &&
                    (key==edit ? File.ReadAllText(Local(key))=="draft saved again" :
                        SHA256.HashData(File.ReadAllBytes(Local(key))).SequenceEqual(original)));
            }
            Require(!File.Exists(Local("Review/remote.txt")) && !File.Exists(Peer("Review/local.txt")));
            Report("Selection: 24 adopted once, 7 excluded, 0 initial transfers, 2 verified edits, 24 restored. Three process kills recovered.");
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
