using OpenCfDrive.App;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;
using PreflightPreview;

namespace OpenCfDrive.Tests;

public sealed class DesktopWorkerTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("native-contract-");
    private string History => Path.Combine(_folder.FullName, "history.db");
    public void Dispose()
    {
        foreach (var name in new[] { "LabLocal", "LabRemote", "LabVault" })
        {
            var directory = Path.Combine(_folder.FullName, name);
            if (Directory.Exists(directory)) Directory.Delete(directory, false);
        }
        var lab = Path.Combine(_folder.FullName, "Samples");
        if (Directory.Exists(lab) && (File.GetAttributes(lab) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var file in Directory.EnumerateFiles(lab))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file),
                        "^(edit|sent|received)-[a-f0-9]{32}[.]txt$")) throw new IOException();
                File.Delete(file);
            }
            Directory.Delete(lab);
        }
        SqliteMetadataStore.Delete(History);
        File.Delete(History + ".generation");
        _folder.Delete(false);
    }

    [Fact]
    public void ExistingSamplesWithoutJournalNeverInitializeAsAnEmptyDrive()
    {
        _folder.CreateSubdirectory("Samples");
        Assert.Throws<IOException>(() => new NativeWorker(History));
        Assert.False(File.Exists(History));
    }

    [Fact]
    public async Task PauseAndQueueSurviveWorkerRestartWithoutImplicitDispatch()
    {
        async Task Approve(NativeWorker worker)
        {
            Assert.StartsWith("Matched 3", await worker.Command("scan", default));
            Assert.StartsWith("Verified 3", await worker.Command("approve", default));
        }
        var samples = Path.Combine(_folder.FullName, "Samples");
        await using (var worker = new NativeWorker(History))
        {
            Assert.StartsWith("Ready", await worker.Command("start", default));
            Assert.StartsWith("Blocked", await worker.Command("queue", default));
            await Approve(worker);
            Assert.StartsWith("Queued", await worker.Command("queue", default));
            Assert.StartsWith("Waiting", await worker.Command("queue", default));
            Assert.StartsWith("Paused by you", await worker.Command("pause", default));
            Assert.StartsWith("Paused by you", await worker.Command("sync", default));
        }
        var original = Assert.Single(Directory.GetFiles(samples));
        var content = File.ReadAllBytes(original);
        var history = new SqliteMetadataStore(History);
        var pending = Assert.Single(history.Activities(kind: ActivityKind.Upload));
        Assert.Equal(ActivityState.Queued, pending.State);
        await using (var restart = new NativeWorker(History))
        {
            Assert.StartsWith("Paused by you", await restart.Command("start", default));
            Assert.StartsWith("Ready", await restart.Command("resume", default));
            Assert.StartsWith("Blocked", await restart.Command("sync", default));
            Assert.Single(Directory.GetFiles(samples));
            await Approve(restart);
            Assert.Equal("Open samples", await restart.Command("folder", default));
            Assert.StartsWith("Protected", await restart.Command("sync", default));
            Assert.StartsWith("Ready", await restart.Command("sync", default));
        }
        Assert.Equal(content, File.ReadAllBytes(original));
        Assert.Equal(content, File.ReadAllBytes(Assert.Single(Directory.GetFiles(samples, "sent-*.txt"))));
        Assert.Equal(new string('x', 65536), File.ReadAllText(Assert.Single(Directory.GetFiles(samples, "received-*.txt"))));
        var uploads = history.Activities(kind: ActivityKind.Upload);
        Assert.Equal([ActivityState.Succeeded, ActivityState.Running, ActivityState.Queued],
            uploads.Select(t => t.State));
        Assert.All(uploads, a => Assert.Equal(pending.OperationId, a.OperationId));
        Assert.Empty(history.GetConfig(SqliteMetadataStore.PairSlot));
        Assert.Null(history.PendingHold());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("replaced")]
    [InlineData("lost")]
    [InlineData("cancelled")]
    public async Task AChangedFileOrLostReplyNeverDropsTheOnlyCopy(string scenario)
    {
        using var sample = new NativeSample();
        var store = new SqliteMetadataStore(History);
        store.Initialize();
        Assert.True(store.BindScope(sample.Binding));
        var pair = new SyntheticPair(store, sample.Backend) { LoseReceipt = scenario == "lost" };
        await pair.QueueAsync(default);
        var samples = Path.Combine(_folder.FullName, "Samples");
        var original = Assert.Single(Directory.GetFiles(samples));
        if (scenario == "changed") File.WriteAllText(original, "unreviewed");
        if (scenario == "replaced")
        {
            var copy = File.ReadAllBytes(original);
            File.Delete(original);
            File.WriteAllBytes(original, copy);
        }
        var expected = File.ReadAllBytes(original);
        if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.SyncAsync(new CancellationToken(true)));
        else await Assert.ThrowsAsync<IOException>(() => pair.SyncAsync(default));
        Assert.Equal(expected, File.ReadAllBytes(original));
        var reopened = new SqliteMetadataStore(History);
        Assert.NotEmpty(reopened.GetConfig(SqliteMetadataStore.PairSlot));
        Assert.Empty(reopened.Activities(state: ActivityState.Succeeded));
        if (scenario == "lost")
        {
            Assert.Equal(GuardState.Uncertain, reopened.PendingHold()!.State);
            Assert.Equal(ActivityState.Unknown, reopened.Activities().First().State);
            Assert.Throws<InvalidOperationException>(() => pair.SetPaused(false));
            await Assert.ThrowsAsync<IOException>(() => new SyntheticPair(reopened, sample.Backend).SyncAsync(default));
            Assert.Single(Directory.GetFiles(samples, "sent-*.txt"));
        }
        else Assert.Single(Directory.GetFiles(samples));
    }

    [Fact]
    public async Task ReviewAndScratchResultsSurviveRestartWithoutRestoringConsent()
    {
        await using (var worker = new NativeWorker(History))
        {
            Assert.StartsWith("Ready", await worker.Command("start", default));
            Assert.StartsWith("Blocked", await worker.Command("exercise", default));
            Assert.StartsWith("Matched 3", await worker.Command("scan", default));
            Assert.StartsWith("Verified 3", await worker.Command("approve", default));
            Assert.StartsWith("Read ", await worker.Command("range", default));
            Assert.StartsWith("Scratch cycle", await worker.Command("exercise", default));
        }
        var store = new SqliteMetadataStore(History);
        Assert.Null(store.PendingHold());
        var events = store.Activities(state: ActivityState.Succeeded);
        Assert.Equal(8, events.Count);
        Assert.Equal(2, events.Count(e => e.Kind == ActivityKind.RemoteDelete));
        Assert.Equal(4096L, events.Single(e => e.Kind == ActivityKind.Download).Transferred);
        Assert.Equal("renamed.txt", events.Single(e => e.Kind == ActivityKind.Rename).Target);
        Assert.DoesNotContain(events, e => e.Kind == ActivityKind.Adopt);
        await using var restart = new NativeWorker(History);
        Assert.StartsWith("Ready", await restart.Command("start", default));
        Assert.StartsWith("Blocked", await restart.Command("exercise", default));
        Assert.Equal(events, store.Activities(state: ActivityState.Succeeded));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusalOrUnknownOutcomePersistsWithoutFallback(bool lost)
    {
        using var sample = new NativeSample();
        var store = new SqliteMetadataStore(History);
        store.Initialize();
        Assert.True(store.BindScope(sample.Binding));
        var writer = new SyntheticWriter { LoseReceipt = lost, RejectCondition = !lost };
        await Assert.ThrowsAsync<IOException>(() => writer.ExerciseAsync(store, sample.Backend, null, default));
        Assert.Equal(lost ? 1 : 2, writer.Dispatches);
        var reopened = new SqliteMetadataStore(History);
        Assert.NotNull(reopened.PendingHold());
        Assert.Equal(ActivityState.Unknown, reopened.Activities().First().State);
        var fresh = new SyntheticWriter();
        await Assert.ThrowsAsync<IOException>(() => fresh.ExerciseAsync(reopened, sample.Backend, null, default));
        Assert.Equal(0, fresh.Dispatches);
        await using var worker = new NativeWorker(History);
        Assert.StartsWith("Paused", await worker.Command("start", default));
    }

    [Fact]
    public async Task ObservedMemberIsSelectedWithoutGrantingTheRoot()
    {
        using var source = new NativeSample();
        var inventory = new ProtectedSample(source.Backend);
        var store = new SqliteMetadataStore(History);
        store.Initialize();
        var root = _folder.CreateSubdirectory("samples");
        var key = Path.Combine(root.FullName, "original");
        var other = Path.Combine(root.FullName, "unverified");
        try
        {
            File.WriteAllText(key, new string('x', 65536));
            File.WriteAllText(other, "keep");
            var (plan, report) = await store.PreviewAdoptionAsync(root.FullName, inventory.Scope, inventory, default);
            Assert.True(report.Partial);
            Assert.Equal(0, report.ReusableBytes);
            Assert.True(plan.Excluded > 0);
            store.SaveAdoption(plan, plan.Approval);
            var entry = Assert.Single(store.ReviewSelection(plan));
            Assert.Equal("original", entry.Path);
            Assert.True(await inventory.Recheck(entry, default));
            Assert.False(await inventory.Recheck(entry with { Modified = null }, default));
            Assert.Throws<InvalidOperationException>(() => store.CheckActivation(root.FullName, plan.Approval,
                inventory.Scope, "synthetic", true, default));
            Assert.Equal("keep", File.ReadAllText(other));
            Assert.Equal(0, source.Backend.BytesReceived);
        }
        finally
        {
            File.Delete(key);
            File.Delete(other);
            root.Delete(false);
            File.Delete(History + ".adoption-owner");
            File.Delete(History + ".adoption-lock");
        }
    }

    [Fact]
    public async Task CallerCannotSupplyDestinationOrTriggerAnExternalSend()
    {
        var writer = new SyntheticWriter();
        var command = new Core.Backends.Mutation(new(Provider.KoofrNative, "fake", true),
            MutationKind.Move, "draft.txt", "outside", null, 0, null, "fake");
        Assert.Equal(DispatchState.NotSent, (await writer.ExecuteAsync(command, null, null, default)).Dispatch);
        Assert.Equal(0, writer.Dispatches);
    }
}
