using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Lab;
using PreflightPreview;

namespace OpenCfDrive.App;

// A generated, immutable fixture. No tree-revision claim is made for a network service.
internal static class HostedScale
{
    private sealed class Frozen(CloudItem[] rows) : IRevisionInventory
    {
        public string Revision { get; } = Guid.NewGuid().ToString("N");
        public Task<InventoryListing> ListAsync(string directory, CancellationToken token)
            => directory switch
            {
                "" => Task.FromResult(new InventoryListing(rows, true)),
                "empty-folder" => Task.FromResult(new InventoryListing([], true)),
                _ => throw new IOException()
            };
    }

    private static void Check(bool ok) { if (!ok) throw new IOException(); }

    internal static async Task<int> Run()
    {
        if (!HostedVerifier.Hosted) return 2;
        var stage = 10;
        try
        {
            var work = Directory.CreateTempSubdirectory("native-scale-");
            var root = work.CreateSubdirectory("LabLocal").FullName;
            var peer = work.CreateSubdirectory("LabRemote").FullName;
            var db = Path.Combine(work.FullName, "journal.db");
            var store = SqliteMetadataStore.OpenPrimary(db, db + ".unused", () => !File.Exists(db));
            using var catalog = new NativeSample();
            var rows = new List<CloudItem>();
            var ids = new Dictionary<string, long>();
            var cloud = new CloudPlaceholderService();
            for (int i = -2; i < 1001; i++)
            {
                var name = i switch { -2 => "empty", -1 => "original", _ => $"entry-{i:D6}" };
                var bytes = Encoding.UTF8.GetBytes(i switch { -2 => "", -1 => "fixture-a", _ => name });
                rows.Add(new CloudItem { Name = name, Path = name, Size = bytes.Length,
                    Hash = "md5:" + Convert.ToHexStringLower(MD5.HashData(bytes)),
                    ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(1700000000125 + i) });
                foreach (var dir in new[] { root, peer })
                {
                    using var f = new FileStream(Path.Combine(dir, name), FileMode.CreateNew);
                    f.Write(bytes);
                }
                ids.Add(name, cloud.QueryState(Path.Combine(root, name)).FileId);
            }
            foreach (var dir in new[] { root, peer })
                Directory.CreateDirectory(Path.Combine(dir, "empty-folder"));
            var folderId = cloud.QueryState(Path.Combine(root, "empty-folder")).FileId;
            rows.Add(new CloudItem { Path = "empty-folder", Name = "empty-folder", IsDirectory = true });
            var inventory = new Frozen(rows.ToArray());
            var timer = Stopwatch.StartNew();
            var (plan, scan) = await store.PreviewAdoptionAsync(root, catalog.Binding, inventory, default);
            Check(scan.ReusableBytes == 12021 && scan.MatchedFiles == 1003 && plan.Excluded == 0);
            store.SaveAdoption(plan, plan.Approval);
            stage++;
            var registration = new CF_SYNC_REGISTRATION { StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = "Native Scale Fixture", ProviderVersion = "1.0" };
            var policy = new CF_SYNC_POLICIES { StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL } };
            Check(CloudPlaceholderService.RootIdentity(root) == plan.RootId && !SyncRootRegistrar.IsSyncRoot(root));
            Check(CfApi.Succeeded(CfApi.CfRegisterSyncRoot(root, ref registration, ref policy,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT)));
            try
            {
                var converted = 0;
                var fetches = 0;
                var target = new HostedVerifier(root, db, cloud, inventory, plan, () => converted++) { Scope = catalog.Binding };
                using var connection = new SyncRootConnection(store, catalog.Backend);
                connection.DownloadStarted += _ => Interlocked.Increment(ref fetches);
                Check(connection.Connect(root));
                stage++;
                var done = await store.AdoptAsync(root, plan.Approval, target, null, default);
                Check(done.Verified == 1004 && done.Failed == 0 && converted == 1003);
                var files = store.GetAll().Where(row => !row.IsDirectory).ToArray();
                Check(files.Length == 1003 && files.All(r => ids[r.RemotePath] == r.FileId && r.IsHydrated && r.InSync));
                Check(folderId != 0 && store.GetByRemotePath("empty-folder/") is
                    { IsDirectory: true, InSync: true, IsPlaceholder: false } directory && directory.FileId == folderId);
                stage++;
                using var ownership = SqliteMetadataStore.OwnRoot(root);
                using var lease = store.AcquireAdoption();
                var proof = await NativeAdmission.ReviewAsync(store, catalog.Backend, plan.Approval, target,
                    lease, ownership, true, default);
                using var sync = CloudSyncEngine.OpenNativeLab(store, catalog.Backend, () => { }, proof);
                stage++;
                await sync.Run(default);
                await sync.Run(default);
                Check(!proof.Initial && !sync.Progress.Blocked && fetches == 0 &&
                    catalog.Backend.BytesReceived == 0 && store.Activities(kind: Core.Control.ActivityKind.Upload).Count == 0 &&
                    store.Activities(kind: Core.Control.ActivityKind.Download).Count == 0);
                File.WriteAllText(Path.Combine(root, "after.txt"), "after");
                await sync.Run(default);
                Check(File.ReadAllText(Path.Combine(peer, "after.txt")) == "after");
                File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!),
                    $"Native frozen fixture: 1003 files, one empty folder, 12021 bytes, zero initial transfers; including edit {timer.ElapsedMilliseconds} ms.\n");
            }
            finally
            {
                Check(CloudPlaceholderService.RootIdentity(root) == plan.RootId);
                Check(CfApi.Succeeded(CfApi.CfUnregisterSyncRoot(root)));
            }
            return 0;
        }
        catch { return stage; }
    }
}
