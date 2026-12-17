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
        SqliteMetadataStore.Delete(History);
        File.Delete(History + ".generation");
        _folder.Delete(false);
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
