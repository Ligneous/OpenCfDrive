using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Fixture = OpenCfDrive.Tests.RemoteListingSafetyTests.Fixture;

namespace OpenCfDrive.Tests;

public sealed class SyncExecutionTests
{
    private static readonly DateTimeOffset Stamp = DateTimeOffset.Parse("2025-01-01T00:00:00Z");
    private static readonly Impact One = new(1, 0, 0, 0, 4);
    private const string Version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"2025-01-01T00:00:00Z"}}""";

    private static void Track(Fixture f, string path)
    {
        var local = Path.Combine(f.Root, path.Replace('/', Path.DirectorySeparatorChar));
        f.Store.UpsertFile(path, local, path, 0, true, false, 4, Stamp, inSync: true);
    }

    private static void Queue(Fixture f, string path = "d/x")
    {
        f.Store.AddPendingChange(PendingChangeKind.Delete, path,
            Path.Combine(f.Root, path.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar)));
        f.Engine.LoadPendingOperations();
    }

    [Fact]
    public async Task MissingRootStopsBeforePlannerOrAcknowledgement()
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Queue(f);
        Directory.Move(f.Root, f.Root + "-moved");
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Directory.CreateDirectory(f.Root);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.ThrowsAny<IOException>(() => f.Engine.BindExecutionRoot());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Fact]
    public async Task SmallDeleteConfirmsVersionBeforeDroppingRows()
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Queue(f);
        var sending = f.Engine.SendLocalChangesAsync(default);
        Assert.Contains("\"filesOnly\":true", await f.Reply("stat", Version));
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Single(f.Store.GetPendingChanges());
        await f.Reply("deletefile", "{}");
        await sending;
        Assert.Null(f.Store.GetByRemotePath("d/x"));
        Assert.Empty(f.Store.GetPendingChanges());
        Assert.Null(f.Store.PendingHold());
    }

    [Fact]
    public async Task ChangedRemoteIsPreservedWithoutDelete()
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Queue(f);
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version.Replace("\"Size\":4", "\"Size\":5"));
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(f.Store.GetPendingChanges());
        Assert.Null(f.Store.PendingHold());
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(503)]
    [InlineData(200)]
    public async Task AmbiguousVersionCannotLoseRowsOrReplay(int status)
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Queue(f);
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", """{"item":null}""", status);
        await Assert.ThrowsAnyAsync<IOException>(() => sending);
        Assert.Equal(GuardState.Uncertain, f.Store.PendingHold()!.State);
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Queue(f, "later");
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(2, f.Store.GetPendingChanges().Count);
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        reopened.Initialize();
        Assert.Equal(f.Store.PendingHold(), reopened.PendingHold());
        Assert.Equal(2, reopened.GetPendingChanges().Count);
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(200, "null")]
    [InlineData(206, "{}")]
    [InlineData(200, """{"error":"partial"}""")]
    public async Task UncertainWriteKeepsMetadataAndDoesNotRetry(int code, string receipt)
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Queue(f);
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version);
        await f.Reply("deletefile", receipt, code);
        await Assert.ThrowsAnyAsync<IOException>(() => sending);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(GuardState.Uncertain, f.Store.PendingHold()!.State);
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
    }

    [Fact]
    public async Task DirectoryFailureRecordsPartialProgressAndPreservesTheWholePlan()
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Track(f, "d/y");
        Track(f, "other");
        Directory.Delete(f.Folder);
        Queue(f, "d/");
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version);
        await f.Reply("deletefile", "{}");
        await f.Reply("stat", "{}", 403);
        await Assert.ThrowsAnyAsync<IOException>(() => sending);
        Assert.Equal(GuardState.Partial, f.Store.PendingHold()!.State);
        Assert.Equal(1, f.Store.PendingHold()!.Completed);
        Assert.Equal(3, f.Store.GetTree("d").Count);
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Fact]
    public async Task LibraryDisappearanceIsBlockedBeforeAnyRemoteCall()
    {
        await using var f = new Fixture();
        for (int i = 0; i < 64; ++i) Track(f, "d/" + i);
        Directory.Delete(f.Folder);
        Queue(f, "d/");
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(GuardState.Blocked, f.Store.PendingHold()!.State);
        Assert.Equal(65, f.Store.GetTree("d").Count);
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Fact]
    public async Task PriorBatchesRemainChargedAfterReopening()
    {
        await using var f = new Fixture(new RiskLimits(2, 1000, 10000));
        Track(f, "d/x");
        Track(f, "d/y");
        Track(f, "other");
        Track(f, "another");
        Queue(f);
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version);
        await f.Reply("deletefile", "{}");
        await sending;
        Queue(f, "d/y");
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Equal(GuardState.Review, reopened.PendingHold()!.State);
        Assert.NotNull(reopened.GetByRemotePath("d/y"));
        Assert.Single(reopened.GetPendingChanges());
        Assert.Throws<InvalidOperationException>(() =>
            reopened.RecordProgress(reopened.PendingHold()!.Id, 1, GuardState.Completed));
    }

    [Fact]
    public async Task AnUntrackedFileStopsIncomingTreeRemoval()
    {
        await using var f = new Fixture();
        f.Seed();
        var extra = Path.Combine(f.Folder, "unknown");
        File.WriteAllText(extra, "local");
        var scan = f.Engine.ListNewRemoteEntriesAsync("", default);
        await f.Reply("list", """{"list":[{"Name":"other","Path":"other","IsDir":true,"Size":0}]}""");
        await f.Reply("stat", """{"item":null}""");
        await f.Reply("stat", """{"item":null}""");
        await scan;
        await f.Engine.ApplyServerChangesAsync("");
        Assert.Equal("local", File.ReadAllText(extra));
        Assert.NotNull(f.Store.GetByRemotePath("d/"));
        await f.AssertRetained();
    }

    [Fact]
    public async Task ReviewStopsIncomingReplacementAndPreservesFiles()
    {
        await using var f = new Fixture(new RiskLimits(1, 100, 10000));
        f.Seed();
        var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", """{"list":[{"Path":"d/x","Name":"x","Size":9,"IsDir":false,"ModTime":"2025-01-01T00:00:00Z"}]}""");
        await scan;
        await f.AssertRetained();
        Assert.Equal(GuardState.Review, f.Store.PendingHold()!.State);
        Assert.Equal(GuardDirection.Incoming, f.Store.PendingHold()!.Direction);
    }

    [Fact]
    public async Task AtomicReservationSurvivesInterruption()
    {
        await using var f = new Fixture();
        var receipts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            var db = new SqliteMetadataStore(f.Store.DbPath);
            try
            {
                return db.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, One, 100,
                    RiskReason.None, null, Stamp);
            }
            catch (InvalidOperationException) { return null; }
        })));
        Assert.Single(receipts, x => x != null);
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Equal(GuardState.Executing, reopened.PendingHold()!.State);
        Assert.Throws<InvalidOperationException>(() => reopened.ReserveImpact(GuardDirection.Outgoing,
            GuardSource.Replay, One, 100, RiskReason.None, null, Stamp.AddDays(30)));
    }
}
