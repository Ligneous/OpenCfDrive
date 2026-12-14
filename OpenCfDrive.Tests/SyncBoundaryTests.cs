using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Fixture = OpenCfDrive.Tests.RemoteListingSafetyTests.Fixture;

namespace OpenCfDrive.Tests;

public sealed class SyncBoundaryTests
{
    [Theory]
    [InlineData("lost")]
    [InlineData("replaced")]
    [InlineData("fallback")]
    [InlineData("inaccessible")]
    [InlineData("missing-witness")]
    public void MissingOrAmbiguousJournalCannotReinitialize(string fault)
    {
        var folder = Directory.CreateTempSubdirectory("journal-");
        var file = Path.Combine(folder.FullName, "primary.db");
        var other = Path.Combine(folder.FullName, "alternate.db");
        try
        {
            var store = SqliteMetadataStore.OpenPrimary(file, other, () => true);
            store.AddPendingChange(PendingChangeKind.Delete, "example", "example");
            Assert.False(SqliteMetadataStore.MayChangeDrive(file, other));
            Assert.Throws<IOException>(() => SqliteMetadataStore.DiscardSettled(file));
            Assert.Single(SqliteMetadataStore.OpenPrimary(file, other, () => false).GetPendingChanges());
            switch (fault)
            {
                case "lost": SqliteMetadataStore.Delete(file); break;
                case "replaced":
                    SqliteMetadataStore.Delete(file);
                    new SqliteMetadataStore(file).Initialize();
                    break;
                case "fallback": File.WriteAllText(other, "ambiguous"); break;
                case "inaccessible":
                    SqliteMetadataStore.Delete(file);
                    Directory.CreateDirectory(file);
                    break;
                case "missing-witness": File.Delete(file + ".generation"); break;
            }
            var fresh = false;
            var error = Record.Exception(() => SqliteMetadataStore.OpenPrimary(file, other,
                () => { fresh = true; return true; }));
            Assert.True(error is IOException or Microsoft.Data.Sqlite.SqliteException);
            Assert.False(fresh);
            Assert.False(SqliteMetadataStore.MayChangeDrive(file, other));
            if (fault == "lost")
            {
                Assert.False(store.StillCurrent(store.ExpectedGeneration));
                Assert.False(File.Exists(file));
            }
            if (fault != "fallback") Assert.False(File.Exists(other));
        }
        finally
        {
            if (File.Exists(file)) SqliteMetadataStore.Delete(file);
            folder.Delete(true);
        }
    }

    [Fact]
    public void FirstUseRequiresExplicitEvidenceAndSettledStateCanRetire()
    {
        var dir = Directory.CreateTempSubdirectory("first-");
        var file = Path.Combine(dir.FullName, "journal.db");
        var other = file + ".other";
        try
        {
            Assert.Throws<IOException>(() => SqliteMetadataStore.OpenPrimary(file, other, () => false));
            Assert.False(File.Exists(file));
            SqliteMetadataStore.OpenPrimary(file, other, () => true);
            SqliteMetadataStore.DiscardSettled(file);
            Assert.False(File.Exists(file + ".generation"));
            Assert.False(File.Exists(file));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task BackendDriftStopsBeforeMockMaterialization()
    {
        await using var f = new Fixture();
        var bind = f.Engine.VerifyEndpointAsync(default);
        await f.Reply("fsinfo", """{"Name":"test","Root":"","String":"koofr:one:"}""");
        await bind;
        var startup = f.Engine.InitializeAsync();
        await f.Reply("fsinfo", """{"Name":"test","Root":"","String":"koofr:two:"}""");
        await Assert.ThrowsAnyAsync<IOException>(() => startup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(f.Folder));
        Assert.NotNull(f.Store.GetByRemotePath("d/"));
    }

    [Fact]
    public async Task UnknownEndpointStopsBeforeCreatingMissingRoot()
    {
        await using var f = new Fixture();
        f.Store.DeleteByRemotePath("d/");
        Directory.Delete(f.Folder);
        Directory.Delete(f.Root);
        var startup = f.Engine.InitializeAsync();
        await f.Reply("fsinfo", "{}");
        await Assert.ThrowsAnyAsync<IOException>(() => startup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(Directory.Exists(f.Root));
    }

    [Fact]
    public async Task DirectoryAtFilePathCannotEraseOriginalRow()
    {
        await using var f = new Fixture();
        f.Seed();
        File.Delete(f.Sentinel);
        Directory.CreateDirectory(f.Sentinel);
        var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("stat", """{"item":null}""");
        await scan;
        await f.Engine.ApplyServerChangesAsync("d");
        Assert.True(Directory.Exists(f.Sentinel));
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeniedMoveRequiresTheUnchangedSource(bool retained)
    {
        await using var f = new Fixture();
        var target = Path.Combine(f.Folder, "y");
        File.WriteAllText(target, "safe");
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UnixEpoch, true);
        f.Store.AddPendingChange(PendingChangeKind.Rename, "d/x", f.Sentinel, target);
        f.Engine.LoadPendingOperations();
        var problems = new List<string>();
        f.Engine.ProblemReported += problems.Add;
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("movefile", """{"error":"403 Forbidden"}""", 500);
        await f.Reply("stat", retained ?
            """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""" :
            """{"item":null}""");
        if (retained)
        {
            await f.Reply("stat", """{"item":null}""");
            await sending;
            Assert.Contains("Rename propagation failed", Assert.Single(problems));
            Assert.Empty(f.Store.GetPendingChanges());
        }
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => sending);
            Assert.Single(f.Store.GetPendingChanges());
        }
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Equal("safe", File.ReadAllText(target));
    }

    [Fact]
    public async Task ParallelWriteReservationsCountBeforeEitherReceiptArrives()
    {
        await using var f = new Fixture();
        f.Seed();
        var row = f.Store.GetByRemotePath("d/x")!;
        GuardReceipt Reserve() => f.Store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync,
            new Impact(0, 1, 0, 0, 4), 100, RiskReason.None, new RiskLimits(2, 10000, 10000),
            DateTimeOffset.UtcNow, plan: new([row], []), mutation: new(row.RemotePath, SqliteMetadataStore.Evidence(row)));
        var first = Reserve();
        Assert.Equal(GuardState.Executing, first.State);
        Assert.Equal(first, new SqliteMetadataStore(f.Store.DbPath).PendingHold());
        var second = Reserve();
        Assert.Equal(GuardState.Review, second.State);
        f.Store.SettleMutation(first.Id, MutationResult.Accepted, "receipt");
        Assert.Equal(second, f.Store.PendingHold());
        Assert.Throws<InvalidOperationException>(() => f.Store.SettleMutation(first.Id, MutationResult.Accepted, "again"));
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Fact]
    public async Task LostOverwriteReplyCannotEnterTheResendLoop()
    {
        await using var f = new Fixture();
        File.WriteAllText(f.Sentinel, "replacement");
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UnixEpoch, true);
        var upload = f.Engine.UploadAsync(f.Sentinel);
        const string version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""";
        await f.Reply("stat", version);
        await f.Reply("stat", """{"item":null}""");
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        var hold = Assert.IsType<GuardReceipt>(reopened.PendingHold());
        var plan = reopened.ReadPlan(hold.Id);
        Assert.Equal(1, plan.Impact.Overwrites);
        Assert.Equal(StepPhase.Dispatching, Assert.Single(plan.Steps).Phase);
        await f.Reply("uploadfile", "{}", 503);
        await f.Reply("stat", version);
        await Assert.ThrowsAnyAsync<IOException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(hold, reopened.PendingHold());
        Assert.Equal("replacement", File.ReadAllText(f.Sentinel));
        Assert.Equal(4, reopened.GetByRemotePath("d/x")!.Size);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
    }

    [Fact]
    public async Task FailedRenameKeepsItsJournalAndLocalContent()
    {
        await using var f = new Fixture();
        var target = Path.Combine(f.Folder, "y");
        File.WriteAllText(target, "safe");
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UtcNow, true);
        f.Store.AddPendingChange(PendingChangeKind.Rename, "d/x", f.Sentinel, target);
        f.Engine.LoadPendingOperations();
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("movefile", "{}", 500);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        var plan = reopened.ReadPlan(reopened.PendingHold()!.Id);
        Assert.Equal(1, plan.Impact.Moves);
        Assert.Equal(target, Assert.Single(plan.Queue).NewLocalPath);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Equal("safe", File.ReadAllText(target));
    }
}
