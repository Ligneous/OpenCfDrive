using System.Runtime.InteropServices;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Lab;
using PreflightPreview;

namespace OpenCfDrive.App;

// Compiled only for disposable hosted CI. The distributed desktop build
// cannot parse a request to register a root or exercise the converter.
internal static class HostedCycle
{
    private static void Check(bool value) { if (!value) throw new IOException(); }

    private sealed class CatalogEpoch(Core.Backends.IRangeSource source) : Core.Backends.IRangeSource
    {
        private readonly object _gate = new();
        private bool _closed;
        public void Retire() { lock (_gate) _closed = true; }
        public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken token = default)
        {
            lock (_gate)
                return _closed ? Task.FromException<Stream>(new IOException()) :
                    source.OpenRangeAsync(path, offset, length, token);
        }
    }
    internal static async Task<int> Verify()
    {
        if (!HostedVerifier.Hosted || Directory.Exists(NativeWorker.DirectoryPath)) return 10;
        using (var form = new NativeSettings())
        {
            form.Show();
            Application.DoEvents();
            form.Hide();
        }
        return await Task.Run(async () =>
        {
            var stage = 11;
            try
            {
                await using (var link = new WorkerLink())
                {
                    foreach (var (op, prefix) in new[]
                    {
                        ("start", "Ready"), ("range", "Blocked"), ("scan", "Matched 3"), ("approve", "Verified 3"),
                        ("range", "Read "), ("exercise", "Scratch cycle"), ("cfapi", "Resident")
                    })
                    {
                        var receipt = await link.Send(op);
                        if (!receipt.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            if (op == "cfapi" && receipt.StartsWith("Blocked "))
                            {
                                var lines = receipt.Split(' ')[1].Split('-').Take(3).Select(x =>
                                    int.TryParse(x, out var n) && n is > 0 and < 1000 ? n : 999);
                                return 1_000_000_000 + lines.Aggregate(0, (value, n) => value * 1000 + n);
                            }
                            return stage;
                        }
                        stage++;
                    }
                }
                var history = new SqliteMetadataStore(NativeWorker.History);
                var first = history.Activities();
                Check(first.Count(x => x.Kind == ActivityKind.Upload && x.State == ActivityState.Succeeded) == 2);
                Check(first.Count(x => x.Kind == ActivityKind.RemoteDelete && x.State == ActivityState.Succeeded) == 2);
                Check(first.Count(x => x.Kind == ActivityKind.Adopt && x.State == ActivityState.Succeeded) == 3);
                Check(first.Any(x => x.Kind == ActivityKind.Release && x.Released > 0));
                stage++;
                await using (var restart = new WorkerLink())
                {
                    Check((await restart.Send("start")).StartsWith("Ready"));
                    Check((await restart.Send("exercise")).StartsWith("Blocked"));
                    Check(first.SequenceEqual(history.Activities()));
                    Check((await restart.Send("scan")).StartsWith("Matched 3"));
                    Check((await restart.Send("approve")).StartsWith("Verified 3"));
                    await VerifyAutomaticPair(history);
                    Check((await restart.Send("queue")).StartsWith("Queued"));
                    Check((await restart.Send("pause")).StartsWith("Paused by you"));
                }
                stage++;
                var pending = history.Activities(kind: ActivityKind.Upload, state: ActivityState.Queued)
                    .Single(e => e.Backend == SqliteMetadataStore.PairBackend);
                var local = Directory.GetFiles(NativeWorker.SamplesPath).Single();
                var original = File.ReadAllBytes(local);
                Check(Path.GetFileName(local) == pending.Path && original.Length == pending.Size);
                await using (var recovery = new WorkerLink())
                {
                    Check((await recovery.Send("start")).StartsWith("Paused by you"));
                    Check((await recovery.Send("sync")).StartsWith("Paused by you"));
                    Check((await recovery.Send("resume")).StartsWith("Ready"));
                    Check((await recovery.Send("sync")).StartsWith("Blocked"));
                    Check(Directory.GetFiles(NativeWorker.SamplesPath).Length == 1);
                    Check((await recovery.Send("scan")).StartsWith("Matched 3"));
                    Check((await recovery.Send("approve")).StartsWith("Verified 3"));
                    Check((await recovery.Send("sync")).StartsWith("Protected"));
                    Check((await recovery.Send("sync")).StartsWith("Ready"));
                }
                stage++;
                Check(File.ReadAllBytes(local).SequenceEqual(original));
                var copy = Directory.GetFiles(NativeWorker.SamplesPath, "sent-*.txt").Single();
                Check(File.ReadAllBytes(copy).SequenceEqual(original));
                Check(history.Activities(kind: ActivityKind.Upload, state: ActivityState.Succeeded)
                    .Count(e => e.OperationId == pending.OperationId) == 1);
                Check(history.GetConfig(SqliteMetadataStore.PairSlot) == "" && history.PendingHold() == null);
                return 0;
            }
            catch { return stage; }
        }).ConfigureAwait(false);
    }

    private static async Task VerifyAutomaticPair(SqliteMetadataStore history)
    {
        const string key = "watched.txt";
        var local = Path.Combine(NativeWorker.LocalPath, key);
        var remote = Path.Combine(NativeWorker.RemotePath, key);
        async Task AwaitReceipt(ActivityKind kind, string path, byte value)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!history.Activities(kind: kind, state: ActivityState.Succeeded)
                .Any(e => e.Backend == SqliteMetadataStore.ContinuousBackend && e.Path == key))
                await Task.Delay(100, deadline.Token);
            Check(File.ReadAllBytes(path).SequenceEqual(new byte[] { value }));
        }
        using (var stream = new FileStream(local, FileMode.CreateNew, FileAccess.Write)) stream.WriteByte(1);
        await AwaitReceipt(ActivityKind.Upload, remote, 1);
        using (var stream = new FileStream(remote, FileMode.Open, FileAccess.Write)) stream.WriteByte(2);
        await AwaitReceipt(ActivityKind.Download, local, 2);
    }

    private sealed class Omitted(Core.Migration.IRemoteInventory source) : Core.Migration.IRemoteInventory
    {
        public async Task<Core.Migration.InventoryListing> ListAsync(string directory, CancellationToken token)
        {
            var result = await source.ListAsync(directory, token);
            return result with { Items = result.Items.Where(item => item.Name != "original").ToArray() };
        }
    }

    internal static async Task Run(SqliteMetadataStore history, CancellationToken token)
    {
        await ConvertSample(history, true, token);
        await ConvertSample(history, false, token);
    }

    private static async Task ConvertSample(SqliteMetadataStore history, bool protectedOnly, CancellationToken token)
    {
        Check(HostedVerifier.Hosted);
        var work = Directory.CreateTempSubdirectory("native-hosted-");
        var root = work.CreateSubdirectory("LabLocal").FullName;
        var peer = work.CreateSubdirectory("LabRemote").FullName;
        var db = Path.Combine(work.FullName, "adoption.db");
        var cloud = new CloudPlaceholderService();
        using var catalog = new NativeSample();
        var backend = catalog.Backend;
        var store = SqliteMetadataStore.OpenPrimary(db, db + ".unused", () => !File.Exists(db));
        foreach (var (name, text) in NativeSample.Payloads())
        {
            using var file = new FileStream(Path.Combine(root, name), FileMode.CreateNew, FileAccess.Write);
            file.Write(Encoding.UTF8.GetBytes(text));
            using var mirror = new FileStream(Path.Combine(peer, name), FileMode.CreateNew, FileAccess.Write);
            mirror.Write(Encoding.UTF8.GetBytes(text));
        }
        var selection = new Core.Backends.ProtectedSample(backend);
        Core.Migration.IRemoteInventory inventory = protectedOnly ? selection : catalog;
        var scope = protectedOnly ? selection.Scope : catalog.Binding;
        var (plan, report) = await store.PreviewAdoptionAsync(root, scope, inventory, token);
        Check(protectedOnly ? plan.Excluded > 0 && plan.Header.Count == 1 && report.Partial :
            plan.Excluded == 0 && report.MatchedFiles == 3 && report.ReusableBytes == 65543);
        store.SaveAdoption(plan, plan.Approval);
        int conversions = 0;
        var target = new HostedVerifier(root, db, cloud, inventory, plan, () => conversions++) { Scope = scope };
        var registration = new CF_SYNC_REGISTRATION
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
            ProviderName = "Native Desktop Fixture", ProviderVersion = "1.0"
        };
        var policy = new CF_SYNC_POLICIES
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
            Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
            Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL }
        };
        Check(CloudPlaceholderService.RootIdentity(root) == plan.RootId && !SyncRootRegistrar.IsSyncRoot(root));
        Check(CfApi.Succeeded(CfApi.CfRegisterSyncRoot(root, ref registration, ref policy,
            CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT)));
        try
        {
            var epoch = new CatalogEpoch(backend);
            using var connection = new SyncRootConnection(store, epoch);
            Check(connection.Connect(root));
            if (protectedOnly)
            {
                var single = await store.AdoptAsync(root, plan.Approval, target, null, token);
                Check(single.Verified == 1 && single.Failed == 0 && conversions == 1);
                foreach (var (name, text) in NativeSample.Payloads())
                {
                    var local = Path.Combine(root, name);
                    Check(cloud.QueryState(local).IsPlaceholder == (name == "original"));
                    Check(File.ReadAllText(local) == text);
                }
                Check(store.GetPendingChanges().Count == 0 && backend.BytesReceived == 0);
                using var review = store.AcquireAdoption();
                try { await store.CheckHandoffAsync(root, plan.Approval, target, review, token); }
                catch (InvalidOperationException) { return; }
                throw new IOException("Excluded objects must block activation.");
            }
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var first = await store.AdoptAsync(root, plan.Approval, target, p =>
            {
                if (p.Verified == 1) interrupt.Cancel();
            }, interrupt.Token);
            Check(first.Cancelled && first.Verified == 1);
            var reopened = SqliteMetadataStore.ReopenAdoptedLab(db, store.ExpectedGeneration!);
            var final = await reopened.AdoptAsync(root, plan.Approval, target, null, token);
            Check(final.Verified == 3 && final.Failed == 0 && conversions == 3);
            using var ownership = SqliteMetadataStore.OwnRoot(root);
            using var lease = reopened.AcquireAdoption();
            var events = reopened.Activities();
            var drift = new HostedVerifier(root, db, cloud, new Omitted(inventory), plan,
                () => conversions++) { Scope = scope };
            var refused = false;
            try { await reopened.CheckHandoffAsync(root, plan.Approval, drift, lease, token); }
            catch (IOException e) when (e.Message == "Stale scope or remote.") { refused = true; }
            Check(refused && conversions == 3 && reopened.Count() == 3);
            await reopened.CheckHandoffAsync(root, plan.Approval, target, lease, token);
            // Exercise protected read-only scans. Never activate unrestricted sync.
            int scans = 0;
            await using (var scheduler = new SyncScheduler(async (_, ct) =>
            {
                await reopened.CheckHandoffAsync(root, plan.Approval, target, lease, ct);
                if (reopened.GetAll().All(row => row.IsPlaceholder && row.IsHydrated && row.InSync))
                    scans++;
            }, Timeout.InfiniteTimeSpan))
            {
                await scheduler.SyncNowAsync();
                await scheduler.SyncNowAsync();
            }
            Check(scans == 2 && conversions == 3 && reopened.Count() == 3 &&
                reopened.PendingHold() == null && events.SequenceEqual(reopened.Activities()));
            Check(backend.BytesReceived == 0 && reopened.GetPendingChanges().Count == 0);
            var admission = await NativeAdmission.ReviewAsync(reopened, backend, plan.Approval,
                target, lease, ownership, true, token);
            IReadOnlyList<ActivityEvent> settled;
            var incoming = Path.Combine(peer, "incoming.txt");
            var received = Path.Combine(root, "incoming.txt");
            using (var sync = CloudSyncEngine.OpenNativeLab(reopened, backend, () => { }, admission))
            {
                await using var runs = new SyncScheduler((_, ct) => sync.Run(ct), Timeout.InfiniteTimeSpan);
                await runs.SyncNowAsync();
                await runs.SyncNowAsync();
                Check(!admission.Initial && !sync.Progress.Blocked && backend.BytesReceived == 0 &&
                    events.SequenceEqual(reopened.Activities()));
                foreach (var row in reopened.Activities(kind: ActivityKind.Adopt))
                    history.RecordActivity(Guid.NewGuid().ToString("N"), "native-hosted", plan.RootId, row.Kind,
                        row.State, row.Path, size: row.Size, transferred: row.Transferred);
                const string key = "original";
                var path = Path.Combine(root, key);
                var pinned = await backend.StatAsync(key, token);
                var original = Encoding.UTF8.GetBytes(NativeSample.Payloads().Single(f => f.Name == key).Text);
                Check(File.ReadAllBytes(path).SequenceEqual(original) && backend.BytesReceived == 0);
                // The same attribute transitions Explorer uses. Confirm both
                // independently of the later explicit release and recall.
                foreach (var pin in new[] { true, false })
                {
                    var command = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "attrib.exe"))
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        ArgumentList = { pin ? "-U" : "-P", pin ? "+P" : "+U", path }
                    };
                    using var change = System.Diagnostics.Process.Start(command) ?? throw new IOException();
                    await change.WaitForExitAsync(token);
                    var attributes = (uint)File.GetAttributes(path);
                    Check(change.ExitCode == 0 && (attributes & 0x00180000) == (pin ? 0x00080000u : 0x00100000u));
                    Check(!cloud.QueryState(path).Partial && backend.BytesReceived == 0);
                    history.RecordActivity(Guid.NewGuid().ToString("N"), "native-hosted", plan.RootId,
                        pin ? ActivityKind.Pin : ActivityKind.Unpin, ActivityState.Succeeded, key);
                }
                var before = CloudPlaceholderService.GetOnDiskSize(path);
                Check(pinned.Size == original.Length && cloud.Dehydrate(path, pinned.Size) && cloud.QueryState(path).Partial);
                var after = CloudPlaceholderService.GetOnDiskSize(path);
                Check(after >= 0 && before > after);
                history.RecordActivity(Guid.NewGuid().ToString("N"), "native-hosted", plan.RootId, ActivityKind.Release,
                    ActivityState.Succeeded, key, released: before - after);
                var bytes = await Task.Run(() => File.ReadAllBytes(path), token).WaitAsync(token);
                Check(bytes.SequenceEqual(original) && backend.BytesReceived == original.Length && !cloud.QueryState(path).Partial);
                history.RecordActivity(Guid.NewGuid().ToString("N"), "native-hosted", plan.RootId, ActivityKind.Download,
                    ActivityState.Succeeded, key, size: original.Length, transferred: backend.BytesReceived);
                // Retire the immutable sample reader before mutating the resident branch.
                epoch.Retire();
                Check(connection.ActiveDownloads == 0);
                var edited = original.ToArray();
                edited[0] ^= 1;
                sync.Cancel();
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    writer.Write(edited);
                var counterpart = Path.Combine(peer, key);
                await runs.SyncNowAsync();
                Check(File.ReadAllBytes(counterpart).SequenceEqual(original));
                sync.Resume();
                await runs.SyncNowAsync();
                Check(!sync.Progress.Blocked && File.ReadAllBytes(counterpart).SequenceEqual(edited));
                using (var writer = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write))
                    writer.Write(edited);
                await runs.SyncNowAsync();
                Check(File.ReadAllBytes(received).SequenceEqual(edited));
                File.Move(incoming, incoming + ".moved");
                await runs.SyncNowAsync();
                Check(!File.Exists(received) && File.ReadAllBytes(received + ".moved").SequenceEqual(edited));
                File.Delete(incoming + ".moved");
                await runs.SyncNowAsync();
                Check(!File.Exists(received + ".moved") && !sync.Progress.Blocked);
                settled = reopened.Activities();
            }
            var resumed = SqliteMetadataStore.ReopenAdoptedLab(db, store.ExpectedGeneration!);
            var continuation = await NativeAdmission.ReviewAsync(resumed, backend, plan.Approval,
                target, lease, ownership, false, token);
            using var next = CloudSyncEngine.OpenNativeLab(resumed, backend, () => { }, continuation);
            await next.Run(token);
            Check(!next.Progress.Blocked && settled.SequenceEqual(resumed.Activities()));
            File.WriteAllText(received, "local");
            File.WriteAllText(incoming, "peer");
            await next.Run(token);
            Check(next.Progress.Blocked && File.ReadAllText(received) == "local" && File.ReadAllText(incoming) == "peer");
        }
        finally
        {
            Check(CloudPlaceholderService.RootIdentity(root) == plan.RootId);
            Check(CfApi.Succeeded(CfApi.CfUnregisterSyncRoot(root)));
            // Retain all data on this disposable runner, even on a failed assertion.
        }
    }
}
