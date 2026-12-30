using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Lab;
using PreflightPreview;

namespace OpenCfDrive.App;

internal static class HostedMixed
{
    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfRevertPlaceholder(SafeFileHandle file, uint flags, IntPtr overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint attributes, IntPtr template);

    private static void Require(bool value) { if (!value) throw new InvalidDataException(); }
    private sealed class Locks : IDisposable
    {
        private readonly Stack<SafeFileHandle> _held = new();
        internal SafeFileHandle Hold(SafeFileHandle h) { _held.Push(h); return h; }
        public void Dispose() { while (_held.TryPop(out var h)) h.Dispose(); }
    }

    internal static async Task<int> Run()
    {
        if (!HostedVerifier.Hosted) return 2;
        int stage = 10;
        try
        {
            var mixed = new MixedLibrary(1024, default);
            string root = mixed.Root;
            string db = mixed.Journal;
            var store = SqliteMetadataStore.OpenPrimary(db, db + ".unused", () => !File.Exists(db));
            string generation = store.ExpectedGeneration!;
            using var native = new NativeSample();
            var cloud = new CloudPlaceholderService();
            var ids = mixed.Originals.Keys.ToDictionary(k => k, k => cloud.QueryState(Path.Combine(root,k)).FileId);
            var (plan, scan) = await store.PreviewAdoptionAsync(root,MixedLibrary.Scope,mixed,default,
                includeFile: key => key != "Office/report.pdf");
            Require(!scan.Partial && plan.Excluded == 7 && scan.MatchedFiles == 1037 &&
                scan.Counts[Finding.Conflict] == 2 && scan.Counts[Finding.Unknown] == 1);
            store.SaveAdoption(plan,plan.Approval);
            var selected = store.ReviewSelection(plan).Where(e=>!e.Directory).Select(e=>e.Path).ToHashSet();
            Require(selected.Count == 1036 && !selected.Contains("Office/report.pdf") &&
                selected.All(p=>!p.StartsWith("Review/",StringComparison.Ordinal)));
            stage++;
            Guid registrationId = Guid.NewGuid(), provider = Guid.NewGuid();
            byte[] identity = Encoding.UTF8.GetBytes($"opencfdrive:{provider:D}:{registrationId:D}");
            var pin = GCHandle.Alloc(identity,GCHandleType.Pinned);
            try
            {
                var registration = new CF_SYNC_REGISTRATION { StructSize=(uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                    ProviderName="Native mixed library", ProviderVersion="1.0",
                    SyncRootIdentity=pin.AddrOfPinnedObject(), SyncRootIdentityLength=(uint)identity.Length };
                var policy = new CF_SYNC_POLICIES { StructSize=(uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                    Hydration=new() { Primary=(ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                    Population=new() { Primary=(ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL } };
                Require(CloudPlaceholderService.RootIdentity(root)==plan.RootId && !SyncRootRegistrar.IsSyncRoot(root));
                Require(CfApi.Succeeded(CfApi.CfRegisterSyncRoot(root, ref registration, ref policy,
                    CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT)));
            }
            finally { pin.Free(); }
            void CheckRoot() => Require(SyncRootRegistrar.RegistrationMatches(root,registrationId,provider));
            CheckRoot();
            stage++;
            int converted=0, reverted=0, callbacks=0;
            var target = new HostedVerifier(root,db,cloud,mixed,plan,()=>converted++){Scope=MixedLibrary.Scope};
            using (var connection = new SyncRootConnection(store,native.Backend))
            {
                connection.DownloadStarted += _ => Interlocked.Increment(ref callbacks);
                Require(connection.Connect(root));
                using var stop = new CancellationTokenSource();
                var interrupted = await store.AdoptAsync(root,plan.Approval,target,p=>{
                    if(p.Verified==131) stop.Cancel();
                },stop.Token);
                Require(interrupted is {Cancelled:true,Verified:131,Failed:0} && converted==131);
                stage++;
                store=SqliteMetadataStore.ReopenAdoptedLab(db,generation);
                CheckRoot();
                var complete=await store.AdoptAsync(root,plan.Approval,target,null,default);
                Require(complete.Verified==plan.Header.Count && complete.Failed==0 && converted==selected.Count);
                stage++;
                using (var lease=store.AcquireAdoption())
                {
                    try { await store.CheckHandoffAsync(root,plan.Approval,target,lease,default); return 30; }
                    catch (InvalidOperationException) { }
                }
                CheckAll(true);
                stage++;
                IDisposable Restore(AdoptionEntry file,bool started,bool done)
                {
                    var locks = new Locks();
                    try
                    {
                        var path=root;
                        string relative="";
                        foreach (var component in file.Path.Split('/')[..^1])
                        {
                            path=Path.Combine(path,component);
                            relative=relative==""?component:relative+"/"+component;
                            var parent=LocalInventory.Inspect(locks.Hold(LocalInventory.Open(path,true)),true);
                            var expected=store.FolderEvidence(relative).Stamp;
                            Require(parent.Volume==expected.Volume && parent.Id==expected.Id && parent.Created==expected.Created);
                        }
                        path=Path.Combine(root,file.Path);
                        var h=locks.Hold(CreateFileW(path,0x40080,FileShare.Read,IntPtr.Zero,FileMode.Open,0x00300000,IntPtr.Zero));
                        var state=cloud.QueryState(path);
                        var id=ids[file.Path];
                        Require(!h.IsInvalid && state.FileId==id && !state.Partial);
                        if (state.IsPlaceholder)
                        {
                            Require(!done && state.InSync && LocalInventory.InspectResident(h,id).Volume==file.Stamp.Volume &&
                                HostedVerifier.Resident(path,CloudPlaceholderService.BuildFileIdentity(file.Path),id,file.Stamp.Size));
                            CheckBytes(file.Path);
                            CheckRoot();
                            Require(CfRevertPlaceholder(h,0,IntPtr.Zero)==0);
                            if (++reverted==137) throw new OperationCanceledException();
                        }
                        else Require(started);
                        var restored=LocalInventory.Inspect(h,false);
                        Require(restored.Id==file.Stamp.Id && restored.Volume==file.Stamp.Volume);
                        CheckBytes(file.Path);
                        return locks;
                    }
                    catch { locks.Dispose(); throw; }
                }
                try { store.RetireSelection(root,plan,CheckRoot,Restore,default); return 31; }
                catch(OperationCanceledException) when (reverted==137) { }
                stage++;
                store=SqliteMetadataStore.ReopenAdoptedLab(db,generation);
                Require(store.RetireSelection(root,plan,CheckRoot,Restore,default)==selected.Count && reverted==selected.Count);
                stage++;
                CheckAll(false);
                Require(callbacks==0 && native.Backend.BytesReceived==0);
            }
            CheckRoot();
            Require(CfApi.CfUnregisterSyncRoot(root)==0);
            CheckAll(false);
            Require(!SyncRootRegistrar.IsSyncRoot(root));
            File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!,
                $"Mixed library: {converted} converted, {reverted} restored, {plan.Excluded} excluded, no content transfers. Both interrupted journals reopened.\n");
            return 0;

            void CheckBytes(string key)
            {
                using var input=File.OpenRead(Path.Combine(root,key));
                Require(SHA256.HashData(input).SequenceEqual(mixed.Originals[key]));
            }
            void CheckAll(bool adopted)
            {
                foreach (var key in mixed.Originals.Keys)
                {
                    var state=cloud.QueryState(Path.Combine(root,key));
                    Require(state.FileId==ids[key] && !state.Partial && state.IsPlaceholder==(adopted && selected.Contains(key)));
                    CheckBytes(key);
                }
                Require(!File.Exists(Path.Combine(root,"Review","remote.txt")));
            }
        }
        catch (Exception e)
        {
            var line=new System.Diagnostics.StackTrace(e,true).GetFrames().FirstOrDefault(f=>f.GetMethod()?.Module==typeof(HostedMixed).Module);
            File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!,
                $"Selection held at {stage}: {e.GetType().Name} {e.HResult:X8} line {line?.GetFileLineNumber()}\n");
            return stage;
        }
    }
}
