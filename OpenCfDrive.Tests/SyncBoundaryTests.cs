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
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Equal("safe", File.ReadAllText(target));
    }
}
