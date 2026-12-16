using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Fixture = OpenCfDrive.Tests.RemoteListingSafetyTests.Fixture;

namespace OpenCfDrive.Tests;

public sealed class SyncRaceTests
{
    [Fact]
    public async Task ShutdownWaitsForWorkerAndCancelsQueuedCycle()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new SyncScheduler(async (_, token) =>
        {
            started.SetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
        }, TimeSpan.FromMinutes(1));
        var first = scheduler.SyncNowAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = scheduler.SyncNowAsync();
        var drain = scheduler.DisposeAsync().AsTask();
        Assert.False(drain.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, drain).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(queued.IsCanceled);
    }

    private const string Current = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""";

    [Fact]
    public async Task RenameDuringStatDoesNotChargeAnUnsentOverwrite()
    {
        await using var f = new Fixture();
        File.WriteAllText(f.Sentinel, "safe");
        File.SetLastWriteTimeUtc(f.Sentinel, DateTime.UnixEpoch.AddMinutes(1));
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UnixEpoch, true, 4, DateTime.UnixEpoch);

        // A stale Changed notification starts a new stat of the old name.
        var upload = f.Engine.UploadAsync(f.Sentinel);
        var waiting = f.NextRequest();
        if (await Task.WhenAny(upload, waiting) == upload)
            Assert.Fail($"No stat issued. Upload returned {await upload}");
        var stat = await waiting;
        Assert.Equal("/operations/stat", stat.Request.Url!.AbsolutePath);
        var target = Path.Combine(f.Folder, "y");
        File.Move(f.Sentinel, target);
        // The editor restores the original stamp at the destination.
        File.SetLastWriteTimeUtc(target, DateTime.UnixEpoch);
        var id = f.Store.AddPendingChange(PendingChangeKind.Rename, "d/x", f.Sentinel, target);
        stat.Response.Close(Encoding.UTF8.GetBytes(Current), false);

        await Assert.ThrowsAnyAsync<IOException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5)));
        var db = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Null(db.PendingHold());
        Assert.Equal(id, Assert.Single(db.GetPendingChanges()).Id);
        Assert.NotNull(db.GetByRemotePath("d/x"));
        Assert.Equal("safe", File.ReadAllText(target));

        // The durable rename can run once. The next RC calls must be its
        // destination check and move, without an intervening transfer.
        f.Engine.LoadPendingOperations();
        var send = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("movefile", "{}");
        await send.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(db.GetPendingChanges());
        Assert.Null(db.GetByRemotePath("d/x"));
        Assert.NotNull(db.GetByRemotePath("d/y"));
        Assert.Null(db.PendingHold());
        Assert.Equal("safe", File.ReadAllText(target));
    }
}
