using OpenCfDrive.App;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;
using PreflightPreview;

namespace OpenCfDrive.Tests;

public sealed class ContinuousTests : IDisposable
{
    private readonly DirectoryInfo _lab = Directory.CreateTempSubdirectory("continuous-contract-");

    [Fact]
    public void RecoveryQuotaIsNotAFileSharingError()
    {
        using var files = new ContinuousFiles(_lab.FullName, true);
        var saved = Path.Combine(Vault, Guid.NewGuid().ToString("N") + ".saved");
        File.WriteAllText(saved, "previous");
        files.Check(4095, (512L << 20) - 8);
        Assert.Equal((0, 0L), files.Headroom);
        Assert.Throws<ContinuousFiles.RetentionLimit>(() => files.Check(4096));
        Assert.Throws<ContinuousFiles.RetentionLimit>(() => files.Check(0, (512L << 20) - 7));
        Assert.Null(files.Headroom);
        files.Check();
        Assert.Equal((4095, (512L << 20) - 8), files.Headroom);
        Assert.Equal("previous", File.ReadAllText(saved));
        Assert.Empty(Directory.GetFileSystemEntries(files.Local));
        Assert.Empty(Directory.GetFileSystemEntries(files.Remote));
    }

    [Fact]
    public async Task BusySnapshotDropsPartialObservationsAndRechecksIdentity()
    {
        using var files = new ContinuousFiles(_lab.FullName, true);
        string path = Path.Combine(files.Local, "editing.txt");
        File.WriteAllText(path, "draft");
        using (var blocked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<OpenCfDrive.Core.Migration.LocalInventory.BusyFile>(
                () => files.Snapshot(files.Local, default));
        }
        Task<Dictionary<string, ContinuousFiles.Node>> scan;
        using (var blocked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            scan = files.Snapshot(files.Local, default);
            Assert.False(scan.IsCompleted);
            blocked.Write("revised"u8);
        }
        var snapshot = await scan;
        Assert.Equal("revised", File.ReadAllText(path));
        Assert.Equal(7, snapshot["editing.txt"].Size);
        Assert.Empty(Directory.GetFileSystemEntries(files.Remote));
    }
    [Fact]
    public void AtomicSaveCorrelationRequiresAnUnambiguousSiblingName()
    {
        var nonce = Guid.NewGuid().ToString("N");
        Assert.Equal("draft.md", ContinuousSync.SaveDestination($"draft.md.{nonce}.tmp"));
        Assert.Equal("文本.txt", ContinuousSync.SaveDestination($"文本.txt.{nonce}.tmp"));
        foreach (var name in new[] { "draft.md.tmp", "other", $"../test.{nonce}.tmp", $"draft.{nonce}.tmpx" })
            Assert.Null(ContinuousSync.SaveDestination(name));
    }

    [Fact]
    public void EvenStrongBackendEvidenceCannotElevateTheDesktop()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.False(NativeReadiness.SeparatePrincipal(self));
        var blocked = NativeReadiness.Missing(new(default, default, default), false, false, true);
        foreach (var reason in Enum.GetValues<NativeBarrier>()) Assert.True(blocked.HasFlag(reason));
        var missing = NativeReadiness.Missing(new(default,
            OpenCfDrive.Core.Backends.VersionEvidence.ImmutableRevision,
            OpenCfDrive.Core.Backends.ConditionSupport.VerifiedAtomic), true, true, false);
        Assert.True(missing.HasFlag(NativeBarrier.Egress | NativeBarrier.IpcPolicy | NativeBarrier.Inventory |
            NativeBarrier.AntiRollback | NativeBarrier.Deployment | NativeBarrier.SoleCopy | NativeBarrier.ChangeFeed));
    }

    [Fact]
    public void MissingMoveOrListingProofDoesNotGrantOrPreventInspection()
    {
        var missing = NativeBarrier.Inventory | NativeBarrier.ConditionalWrite | NativeBarrier.ImmutableRead;
        Assert.Equal((NativeBarrier)0, NativeReadiness.Blocking(NativeTier.Inspect, missing));
        Assert.Equal((NativeBarrier)0, NativeReadiness.Blocking(NativeTier.Adopt, missing));
        Assert.Equal(NativeBarrier.ImmutableRead, NativeReadiness.Blocking(NativeTier.Hydrate, missing));
        Assert.Equal(NativeBarrier.ConditionalWrite, NativeReadiness.Blocking(NativeTier.Edit, missing));
        Assert.Equal(missing, NativeReadiness.Blocking(NativeTier.Bidirectional, missing));
        foreach (var tier in Enum.GetValues<NativeTier>())
            Assert.Equal(NativeBarrier.Principal, NativeReadiness.Blocking(tier, NativeBarrier.Principal));
    }

    [Theory]
    [InlineData("Register", false, false, "Register")]
    [InlineData("Register", true, false, "Convert")]
    [InlineData("Convert", true, false, "Convert")]
    [InlineData("Convert", true, true, "Attach")]
    [InlineData("Attached", true, true, "Attach")]
    [InlineData("Attached", false, true, "Hold")]
    [InlineData("Recall", true, true, "Recall")]
    [InlineData("Retire", true, true, "Retire")]
    [InlineData("Retire", false, true, "Hold")]
    [InlineData("Unregister", false, true, "VerifyOutside")]
    [InlineData("Unregister", true, true, "Retire")]
    [InlineData("Unknown", true, true, "Hold")]
    public void DurableRecoveryNeedsContinuousOwnership(string phase, bool registered, bool activated, string expected)
    {
        Assert.Equal(expected, NativeLifecycle.Decide(phase, registered, !registered, activated, true, false).ToString());
        Assert.Equal(NativeRecovery.Hold, NativeLifecycle.Decide(phase, registered, !registered, activated, false, false));
        Assert.Equal(NativeRecovery.Hold, NativeLifecycle.Decide(phase, registered, !registered, activated, true, true));
        Assert.Equal(NativeRecovery.Hold, NativeLifecycle.Decide(phase, false, false, activated, true, false));
    }

    [Fact]
    public void ReusedIdentifierRequiresTheSameVolumeAndBirthTime()
    {
        var stamp = new Core.Migration.LocalInventory.Stamp(2, 3, 4, 5, 6);
        Assert.True(ContinuousSync.SameObject(stamp, stamp with { Size = 20, WriteTime = 12 }));
        Assert.False(ContinuousSync.SameObject(stamp, stamp with { Id = 7 }));
        Assert.False(ContinuousSync.SameObject(stamp, stamp with { Volume = 7 }));
        Assert.False(ContinuousSync.SameObject(stamp, stamp with { Created = 7 }));
        Assert.False(ContinuousSync.SameObject(default, default));
    }

    private string History => Path.Combine(_lab.FullName, "history.db");
    private string Local => Path.Combine(_lab.FullName, "LabLocal");
    private string Remote => Path.Combine(_lab.FullName, "LabRemote");
    private string Vault => Path.Combine(_lab.FullName, "LabVault");
    private SqliteMetadataStore Open()
    {
        var store = SqliteMetadataStore.OpenPrimary(History, History + ".unused",
            () => !_lab.EnumerateFileSystemInfos().Any());
        using var sample = new NativeSample();
        Assert.True(store.BindScope(sample.Binding));
        return store;
    }

    private static async Task Sync(ContinuousSync sync)
    {
        await sync.Run(default);
        Assert.False(sync.Progress.Blocked, sync.Progress.Status);
        Assert.False(sync.Progress.Paused);
    }

    private static async Task Until(Func<bool> success)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!success()) await Task.Delay(50, timeout.Token);
    }

    [Fact]
    public void IndependentArrivalBindingsAreRequiredEvenForEmptyNestedMembers()
    {
        var store = Open();
        var stamp = DateTimeOffset.UtcNow;
        var scope = store.GetBinding();
        foreach (var (key, size) in new[] { ("a/photo.png", 9), ("b/photo.png", 0) })
        {
            store.UpsertFile(key, ContinuousFiles.Full(Local, key), key, size + 42, true, false,
                size, stamp, true, size, stamp.UtcDateTime, "digest");
            var row = store.GetByRemotePath(key)!;
            Assert.Throws<InvalidOperationException>(() =>
                store.ObserveLabResidency(row, scope, 0, false, 0, arrival: true));
            Assert.True(store.BindEvidence(NativeAdmission.ArrivalKey(key), "sealed"));
            store.ObserveLabResidency(row, scope, 0, false, 0, arrival: true);
            if (size > 0) store.ObserveLabResidency(row, scope, size, true);
        }
        var reopened = Open();
        Assert.Equal(2, reopened.Activities(kind: ActivityKind.RemoteAdd).Count);
        Assert.Single(reopened.Activities(kind: ActivityKind.Download));
        Assert.Empty(reopened.Activities(kind: ActivityKind.Release));
    }

    [Fact]
    public void ReplacingAPartialVersionStartsAnIndependentHydration()
    {
        var db = Open();
        var scope = db.GetBinding();
        var time = DateTimeOffset.UtcNow;
        FileRecord Version(long size, string hash)
        {
            db.UpsertFile("sample", Path.Combine(Local, "sample"), "sample", 42, true, false, size, time,
                true, size, time.UtcDateTime, hash);
            db.MarkDehydrated("sample");
            return db.GetByRemotePath("sample")!;
        }
        var old = Version(10, "prior");
        db.ObserveLabResidency(old, scope, 0, false, 8);
        db.ObserveLabResidency(old, scope, 5, false);
        var next = Version(11, "next");
        db.SetConfig(NativeRevision.Pending, "switch");
        Assert.Throws<InvalidOperationException>(() => db.ArmRevisionRead(old, scope, "switch"));
        Assert.Throws<InvalidOperationException>(() => db.ArmRevisionRead(next, scope, "other"));
        db.ArmRevisionRead(next, scope, "switch");
        Assert.Throws<InvalidOperationException>(() => db.ObserveLabResidency(old, scope, 5, true));
        db.ObserveLabResidency(next, scope, 11, true);
        var reopened = Open();
        var completed = Assert.Single(reopened.Activities(kind: ActivityKind.Download, state: ActivityState.Succeeded));
        Assert.Equal(11, completed.Transferred);
        Assert.Single(reopened.Activities(kind: ActivityKind.Release));
        Assert.NotEqual(completed.OperationId,
            Assert.Single(reopened.Activities(kind: ActivityKind.Download, state: ActivityState.Running)).OperationId);
    }

    [Fact]
    public void PartialRangeIsNotAFinishedDownloadAndSurvivesReopen()
    {
        var store = Open();
        const string key = "original";
        var path = Path.Combine(Local, key);
        var stamp = DateTimeOffset.UtcNow;
        store.UpsertFile(key, path, key, 42, true, false, 65536, stamp, true, 65536, stamp.UtcDateTime, "digest");
        var scope = store.GetBinding();
        var row = store.GetByRemotePath(key)!;
        store.ObserveLabResidency(row, scope, 0, false, 61440);
        store.ObserveLabResidency(row, scope, 4096, false);
        Assert.False(store.GetByRemotePath(key)!.IsHydrated);
        Assert.Equal(61440, Assert.Single(store.Activities(kind: ActivityKind.Release)).Released);
        Assert.Equal(ActivityState.Running, Assert.Single(store.Activities(kind: ActivityKind.Download)).State);
        var reopened = Open();
        Assert.Throws<InvalidOperationException>(() => reopened.ObserveLabResidency(row, "other", 61440, true));
        Assert.False(reopened.GetByRemotePath(key)!.IsHydrated);
        reopened.ObserveLabResidency(row, scope, 61440, true);
        Assert.True(reopened.GetByRemotePath(key)!.IsHydrated);
        var completed = Assert.Single(reopened.Activities(kind: ActivityKind.Download, latestOnly: true));
        Assert.Equal(ActivityState.Succeeded, completed.State);
        Assert.Equal(65536, completed.Transferred);
        Assert.Equal(2, reopened.Activities(operation: completed).Count);
        reopened.ObserveLabResidency(row, scope, 0, false, 0);
        Assert.Null(reopened.Activities(kind: ActivityKind.Release).First().Released);
        reopened.ObserveLabResidency(row, scope, 65536, true);
        Assert.Equal(2, reopened.Activities(kind: ActivityKind.Download, latestOnly: true).Count);
    }

    [Fact]
    public async Task WorkerWatchesBothSidesOnlyAfterReviewAndHonorsDurablePause()
    {
        async Task Approve(NativeWorker worker)
        {
            Assert.StartsWith("Blocked", await worker.Command("local", default));
            Assert.StartsWith("Matched 3", await worker.Command("scan", default));
            Assert.StartsWith("Verified 3", await worker.Command("approve", default));
            Assert.Equal("Open local", await worker.Command("local", default));
            Assert.Equal("Open remote", await worker.Command("remote", default));
        }
        var local = Path.Combine(Local, "example.txt");
        var peer = Path.Combine(Remote, "example.txt");
        var store = new SqliteMetadataStore(History);
        int Successes(ActivityKind kind) => store.Activities(kind: kind, state: ActivityState.Succeeded).Count;
        await using (var worker = new NativeWorker(History))
        {
            Assert.StartsWith("Ready", await worker.Command("start", default));
            Assert.False(Directory.Exists(Local));
            await Approve(worker);
            File.WriteAllText(local, "first");
            await Until(() => Successes(ActivityKind.Upload) == 1);
            Assert.Equal("first", File.ReadAllText(peer));
            File.WriteAllText(peer, "second");
            await Until(() => Successes(ActivityKind.Download) == 1);
            Assert.Equal("second", File.ReadAllText(local));
            Assert.StartsWith("Paused", await worker.Command("pause", default));
            File.WriteAllText(local, "third");
        }
        await using var restarted = new NativeWorker(History);
        Assert.StartsWith("Paused by you", await restarted.Command("start", default));
        Assert.StartsWith("Ready", await restarted.Command("resume", default));
        Assert.Equal("second", File.ReadAllText(peer));
        await Approve(restarted);
        await Until(() => Successes(ActivityKind.Upload) == 2);
        Assert.Equal("third", File.ReadAllText(peer));
        Assert.Equal(1, Successes(ActivityKind.Download));
        Assert.Null(store.PendingHold());
    }

    [Fact]
    public async Task NestedMoveRenameAndDeletesKeepPriorVersionsWithoutRetransfer()
    {
        var store = Open();
        using var sync = new ContinuousSync(store, "test", () => { });
        Directory.CreateDirectory(Path.Combine(Local, "sub"));
        File.WriteAllText(Path.Combine(Local, "sub", "first"), "abc");
        File.WriteAllBytes(Path.Combine(Remote, "zero"), []);
        await Sync(sync);
        Assert.Empty(File.ReadAllBytes(Path.Combine(Local, "zero")));
        Directory.Move(Path.Combine(Local, "sub"), Path.Combine(Local, "renamed"));
        await Sync(sync);
        Assert.False(Directory.Exists(Path.Combine(Remote, "sub")));
        Assert.Equal("abc", File.ReadAllText(Path.Combine(Remote, "renamed", "first")));
        File.Move(Path.Combine(Remote, "renamed", "first"), Path.Combine(Remote, "renamed", "second"));
        await Sync(sync);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(Local, "renamed", "second")));
        File.Delete(Path.Combine(Local, "zero"));
        File.Delete(Path.Combine(Remote, "renamed", "second"));
        Directory.Delete(Path.Combine(Remote, "renamed"));
        await Sync(sync);
        await Sync(sync);
        Assert.Empty(Directory.GetFileSystemEntries(Local));
        Assert.Empty(Directory.GetFileSystemEntries(Remote));
        Assert.Contains(Directory.GetFiles(Vault), path => File.ReadAllText(path) == "abc");
        var successes = store.Activities(state: ActivityState.Succeeded);
        Assert.Equal(3L, successes.Sum(x => x.Transferred ?? 0));
        Assert.Single(successes, a => a.Kind == ActivityKind.Move);
        Assert.Single(successes, a => a.Kind == ActivityKind.Rename);
        Assert.Contains(successes, a => a.Kind == ActivityKind.RemoteDelete);
        Assert.Contains(successes, a => a.Kind == ActivityKind.LocalDelete);
    }

    [Theory]
    [InlineData(true, "occupied")]
    [InlineData(false, "occupied")]
    [InlineData(true, "divergent")]
    [InlineData(false, "edited")]
    [InlineData(true, "same-bytes")]
    [InlineData(false, "edited-source")]
    public async Task AmbiguousRenameNeverDegradesToIndependentDeleteAndCreate(bool local, string race)
    {
        var store = Open();
        var source = local ? Local : Remote;
        var peer = local ? Remote : Local;
        using (var sync = new ContinuousSync(store, "test", () => { }))
        {
            File.WriteAllText(Path.Combine(source, "first"), "original");
            await Sync(sync);
            File.Move(Path.Combine(source, "first"), Path.Combine(source, "second"));
            switch (race)
            {
                case "divergent": File.Move(Path.Combine(peer, "first"), Path.Combine(peer, "third")); break;
                case "edited": File.WriteAllText(Path.Combine(source, "second"), "edited"); break;
                case "edited-source": File.WriteAllText(Path.Combine(peer, "first"), "other edit"); break;
                default: File.WriteAllText(Path.Combine(peer, "second"), race=="occupied" ? "occupied" : "original"); break;
            }
            File.WriteAllText(Path.Combine(peer, "unrelated"), "still eligible");
            await sync.Run(default);
            Assert.True(sync.Progress.Blocked);
            Assert.Equal("still eligible", File.ReadAllText(Path.Combine(source, "unrelated")));
        }
        var reopened = Open();
        using var next = new ContinuousSync(reopened, "test", () => { });
        await next.Run(default);
        Assert.True(next.Progress.Blocked);
        Assert.Equal(race=="edited" ? "edited" : "original", File.ReadAllText(Path.Combine(source, "second")));
        Assert.Equal(race=="edited-source" ? "other edit" : "original",
            File.ReadAllText(Path.Combine(peer, race=="divergent" ? "third" : "first")));
        Assert.False(File.Exists(Path.Combine(source, "third")));
        Assert.False(File.Exists(Path.Combine(source, "first")));
        if (race is "occupied" or "same-bytes")
            Assert.Equal(race=="occupied" ? "occupied" : "original", File.ReadAllText(Path.Combine(peer, "second")));
        else Assert.False(File.Exists(Path.Combine(peer, "second")));
        Assert.DoesNotContain(reopened.Activities(state: ActivityState.Succeeded),
            a => a.Kind is ActivityKind.RemoteDelete or ActivityKind.LocalDelete);
        Assert.NotEmpty(reopened.Activities(kind: ActivityKind.Conflict, state: ActivityState.Blocked));
        Assert.Empty(Directory.GetFiles(Vault));
    }

    [Fact]
    public async Task CancellationPersistsOnlyUnsentWorkAndReplansAReplacedSource()
    {
        var store = Open();
        var first = Path.Combine(Local, "first");
        var events = new List<DesktopProgress>();
        using var stop = new CancellationTokenSource();
        using (var interrupted = new ContinuousSync(store, "test", () => { })
        {
            Observe = item =>
            {
                events.Add(item);
                if (item.Done > 0) stop.Cancel();
            }
        })
        {
            File.WriteAllBytes(first, new byte[256 * 1024]);
            await interrupted.Run(stop.Token);
            Assert.True(interrupted.Progress.Paused);
        }
        Assert.Empty(Directory.GetFiles(Remote));
        Assert.Empty(Directory.GetFiles(Vault));
        var pending = Assert.Single(store.Activities());
        Assert.Equal(ActivityState.Queued, pending.State);
        Assert.Contains(events, p => p.Active && p.OperationId == pending.OperationId &&
            p.Done == 65536 && p.RemainingBytes == 3 * 65536);
        var temp = Path.Combine(Local, "temp");
        File.WriteAllText(temp, "edited");
        File.Move(temp, first, true);
        var reopened = Open();
        using var restarted = new ContinuousSync(reopened, "test", () => { });
        await Sync(restarted);
        Assert.Equal("edited", File.ReadAllText(Path.Combine(Remote, "first")));
        Assert.Equal(pending.OperationId, Assert.Single(reopened.Activities(state: ActivityState.Cancelled)).OperationId);
        Assert.NotEqual(pending.OperationId, Assert.Single(reopened.Activities(state: ActivityState.Succeeded)).OperationId);
    }

    [Fact]
    public async Task LostResultRequiresReviewEvenIfTheFilesNowMatch()
    {
        var store = Open();
        using (var sync = new ContinuousSync(store, "test", () => { }) { LoseReceipt = true })
        {
            File.WriteAllText(Path.Combine(Local, "only"), "preserve");
            await sync.Run(default);
            Assert.True(sync.Progress.Blocked);
        }
        var reopened = Open();
        using var restart = new ContinuousSync(reopened, "test", () => { });
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(Remote, "only")));
        await restart.Run(default);
        Assert.True(restart.Progress.Blocked);
        Assert.Equal(GuardState.Uncertain, reopened.PendingHold()!.State);
        Assert.Single(reopened.Activities(state: ActivityState.Unknown));
        Assert.Empty(reopened.Activities(state: ActivityState.Succeeded));
        Assert.Single(reopened.Continuous(reopened.GetConfig("desktop-roots"), false).Queue);
    }

    [Fact]
    public async Task ConcurrentDestinationEditIsPreservedAndReportedOnlyOnce()
    {
        var store = Open();
        var peer = Path.Combine(Remote, "draft");
        using var sync = new ContinuousSync(store, "test", () => { })
        {
            Observe = p =>
            {
                if (p.Active && p.Done == 0) File.WriteAllText(peer, "theirs");
            }
        };
        File.WriteAllText(Path.Combine(Local, "draft"), "mine");
        await sync.Run(default);
        Assert.True(sync.Progress.Blocked);
        Assert.Null(store.PendingHold());
        Assert.Empty(Directory.GetFiles(Vault));
        await sync.Run(default);
        await sync.Run(default);
        Assert.True(sync.Progress.Blocked);
        Assert.Single(store.Activities(kind: ActivityKind.Conflict));
        Assert.Empty(store.Activities(state: ActivityState.Succeeded));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Local, "draft")));
        Assert.Equal("theirs", File.ReadAllText(peer));
    }

    [Fact]
    public async Task ReplacementBurstAndSmallFileBatchProduceOneReceiptPerSurvivingVersion()
    {
        var store = Open();
        using var sync = new ContinuousSync(store, "test", () => { });
        var draft = Path.Combine(Local, "draft");
        File.WriteAllText(draft, "before");
        await Sync(sync);
        const int count = 128;
        for (var i = 0; i < count; ++i)
        {
            var temporary = Path.Combine(Local, "~draft.tmp");
            File.WriteAllText(temporary, $"revision-{i}");
            File.Move(temporary, draft, true);
            File.WriteAllText(Path.Combine(i % 2 == 0 ? Local : Remote, $"file-{i}"), $"item-{i}");
        }
        await Sync(sync);
        await Sync(sync);
        Assert.Equal($"revision-{count - 1}", File.ReadAllText(Path.Combine(Remote, "draft")));
        Assert.Equal("before", File.ReadAllText(Assert.Single(Directory.GetFiles(Vault))));
        for (var i = 0; i < count; ++i)
            Assert.Equal($"item-{i}", File.ReadAllText(Path.Combine(i % 2 == 0 ? Remote : Local, $"file-{i}")));
        var state = store.Continuous(store.GetConfig("desktop-roots"), false);
        Assert.Equal(count + 1, state.Files.Count);
        Assert.Empty(state.Queue);
        Assert.Equal(count + 2, store.Activities(state: ActivityState.Succeeded, limit: 200).Count);
    }

    [Fact]
    public async Task SharingViolationAndAmbiguousNamesAreNeverTreatedAsOmissions()
    {
        var store = Open();
        using var sync = new ContinuousSync(store, "test", () => { });
        var draft = Path.Combine(Local, "draft");
        File.WriteAllText(draft, "baseline");
        await Sync(sync);
        using (var busy = File.Open(draft, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await sync.Run(default);
            Assert.True(sync.Progress.Blocked);
            Assert.Equal("baseline", File.ReadAllText(Path.Combine(Remote, "draft")));
        }
        File.Delete(draft);
        File.WriteAllText(Path.Combine(Local, "\u00e9"), "one");
        File.WriteAllText(Path.Combine(Remote, "e\u0301"), "two");
        await sync.Run(default);
        Assert.True(sync.Progress.Blocked);
        Assert.Equal("baseline", File.ReadAllText(Path.Combine(Remote, "draft")));
        Assert.Empty(store.Activities(kind: ActivityKind.RemoteDelete));
    }

    [Fact]
    public async Task ReplacedParentAndRecreatedRootBlockQueuedWork()
    {
        var store = Open();
        var sub = Path.Combine(Remote, "sub");
        var inside = Path.Combine(Local, "sub", "a");
        bool swap = false;
        using (var sync = new ContinuousSync(store, "test", () => { })
        {
            Observe = p =>
            {
                if (!p.Active || !swap) return;
                Directory.Move(sub, Path.Combine(Remote, "old"));
                Directory.CreateDirectory(sub);
            }
        })
        {
            Directory.CreateDirectory(Path.Combine(Local, "sub"));
            await Sync(sync);
            File.WriteAllText(inside, "only copy");
            swap = true;
            await sync.Run(default);
            Assert.True(sync.Progress.Blocked);
            Assert.Empty(Directory.GetFiles(sub));
            Assert.Single(store.Activities(kind: ActivityKind.Upload, state: ActivityState.Queued));
        }
        var retired = Path.Combine(_lab.FullName, "retired");
        Directory.Move(Remote, retired);
        try
        {
            Directory.CreateDirectory(Remote);
            Assert.Throws<InvalidOperationException>(() => new ContinuousSync(store, "test", () => { }));
            Assert.Equal("only copy", File.ReadAllText(inside));
        }
        finally
        {
            Directory.Delete(Remote);
            Directory.Move(retired, Remote);
        }
    }

    [Fact]
    public async Task HardLinkToAnotherSyntheticFolderIsRejectedBeforeDispatch()
    {
        var store = Open();
        using var sync = new ContinuousSync(store, "test", () => { });
        var outside = Path.Combine(_lab.FullName, "outside");
        File.WriteAllText(outside, "not in scope");
        try
        {
            Assert.True(CreateHardLinkW(Path.Combine(Local, "alias"), outside, IntPtr.Zero));
            await sync.Run(default);
            Assert.True(sync.Progress.Blocked);
            Assert.Empty(store.Activities());
            Assert.Empty(Directory.GetFiles(Remote));
            Assert.Equal("not in scope", File.ReadAllText(outside));
        }
        finally { File.Delete(outside); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    [Fact]
    public async Task LateChildPreventsEmptyFolderRemoval()
    {
        using var files = new ContinuousFiles(_lab.FullName, true);
        var folder = Path.Combine(Local, "sub");
        Directory.CreateDirectory(folder);
        var entry = Assert.Single(await files.Snapshot(Local, default));
        using var handle = ContinuousFiles.Lock(folder, entry.Value, true);
        var path = Path.Combine(folder, "last");
        File.WriteAllText(path, "only copy");
        Assert.Throws<IOException>(() => ContinuousFiles.RemoveEmpty(handle));
        Assert.Equal("only copy", File.ReadAllText(path));
    }

    public void Dispose()
    {
        static void RemoveGenerated(DirectoryInfo directory)
        {
            if (!directory.Exists) return;
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            foreach (var child in directory.EnumerateDirectories()) RemoveGenerated(child);
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete(false);
        }
        SqliteMetadataStore.Delete(History);
        File.Delete(History + ".generation");
        foreach (var path in new[] { Local, Remote, Vault }) RemoveGenerated(new DirectoryInfo(path));
        _lab.Delete(false);
    }
}
