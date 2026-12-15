using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed class AdoptionPlanTests
{
    private sealed class Inventory : IRemoteInventory, IAdoptionTarget
    {
        public bool Complete = true;
        public string Scope { get; set; } = "fixture";
        IRemoteInventory IAdoptionTarget.Inventory => this;
        public string? Digest = "md5:900150983cd24fb0d6963f7d28e17f72";
        public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult(new InventoryListing([new CloudItem
                { Name = "a", Path = "a", Size = 3, Hash = Digest }], Complete));
        public Task<IDisposable> VerifyAsync(AdoptionEntry entry, AdoptionPhase phase, Func<Task> arm, CancellationToken token)
            => throw new InvalidOperationException("Must not reach conversion.");
    }

    private sealed class Wide : IRemoteInventory
    {
        public readonly List<CloudItem> Items = Enumerable.Range(0, 25_000).Select(i =>
            new CloudItem { Name = $"row{i}", Path = $"row{i}", Size = 1 }).ToList();

        public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult(new InventoryListing(Items, true));
    }

    [Fact]
    public async Task OwnershipIsIndependentOfJournalAndTablesAreNotAnUnlockSwitch()
    {
        var temp = Directory.CreateTempSubdirectory();
        var db = Path.Combine(temp.FullName, "local.db");
        try
        {
            var root = temp.CreateSubdirectory("sample").FullName;
            File.WriteAllText(Path.Combine(root, "a"), "abc");
            using (SqliteMetadataStore.OwnRoot(root))
                Assert.Throws<IOException>(() => SqliteMetadataStore.OwnRoot(root));
            var remote = new Inventory();
            var store = new SqliteMetadataStore(db);
            store.Initialize();
            var (plan, _) = await store.PreviewAdoptionAsync(root, remote.Scope, remote, default);
            store.SaveAdoption(plan, plan.Approval);
            Assert.Contains("Recorded 0 of 1", SqliteMetadataStore.AdoptionNotice(db));
            Assert.Throws<InvalidOperationException>(() =>
                store.CheckActivation(root, plan.Approval, remote.Scope, "fixture", true, default));
            File.Delete(db + ".adoption-lock");
            SqliteMetadataStore.Delete(db);
            Assert.NotNull(SqliteMetadataStore.AdoptionNotice(db));
            new SqliteMetadataStore(db).Initialize();
            Assert.Throws<IOException>(() => SqliteMetadataStore.OpenPrimary(db, db + ".fallback", () => true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdoptAsync(root, plan.Approval, remote, null, default));
            Assert.Equal("abc", File.ReadAllText(Path.Combine(root, "a")));
        }
        finally
        {
            SqliteMetadataStore.Delete(db);
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task SealIncludesExcludedRowsAndLateCollisionsBeyondPreview()
    {
        var temp = Directory.CreateTempSubdirectory();
        var db = Path.Combine(temp.FullName, "journal.db");
        try
        {
            var root = temp.CreateSubdirectory("sample").FullName;
            var remote = new Wide();
            var store = new SqliteMetadataStore(db);
            store.Initialize();
            remote.Items.Add(new CloudItem { Name = "ROW0", Path = "ROW0", Size = 1 });
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.PreviewAdoptionAsync(root, "fixture", remote, default));
            remote.Items.RemoveAt(25_000);
            var (plan, report) = await store.PreviewAdoptionAsync(root, "fixture", remote, default);
            Assert.Equal(50, report.Rows.Count);
            Assert.True(report.PreviewTruncated);
            Assert.False(report.Partial);
            Assert.Equal(25_000, report.Counts[Finding.RemoteOnly]);
            Assert.Equal(25_000, plan.Excluded);
            Assert.Equal(0, plan.Header.Count);
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM EvidenceRow WHERE Id=25000";
            Assert.Equal(1, cmd.ExecuteNonQuery());
            Assert.Throws<InvalidOperationException>(() => store.SaveAdoption(plan, plan.Approval));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            SqliteMetadataStore.Delete(db);
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task ApprovalCannotCrossScopeOrRootAndChangedEvidenceCannotReachConversion()
    {
        var temp = Directory.CreateTempSubdirectory();
        var db = Path.Combine(temp.FullName, "journal.db");
        try
        {
            var root = temp.CreateSubdirectory("drive").FullName;
            File.WriteAllText(Path.Combine(root, "a"), "abc");
            var remote = new Inventory();
            var store = new SqliteMetadataStore(db);
            store.Initialize();
            var (plan, preview) = await store.PreviewAdoptionAsync(root, remote.Scope, remote, default);
            Assert.Equal(1, plan.Header.Count);
            Assert.Equal(3, preview.ReusableBytes);
            Assert.Throws<InvalidOperationException>(() => store.SaveAdoption(plan, "other"));
            store.SaveAdoption(plan, plan.Approval);
            Task<AdoptionProgress> Execute() => store.AdoptAsync(root, plan.Approval, remote, null, default);
            remote.Scope = "other";
            await Assert.ThrowsAsync<InvalidOperationException>(Execute);
            remote.Scope = plan.Header.Scope;
            remote.Complete = false;
            Assert.Equal(1, (await Execute()).Failed);
            var incomplete = new SqliteMetadataStore(Path.Combine(temp.FullName, "incomplete.db"));
            incomplete.Initialize();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                incomplete.PreviewAdoptionAsync(root, remote.Scope, remote, default));
            SqliteMetadataStore.Delete(incomplete.DbPath);
            remote.Complete = true;
            foreach (var hash in new string?[] { null, "md5:bad", "md5:d16fb36f0911f878998c136191af705e",
                "sha1:a9993e364706816aba3e25717850c26c9cd0d89d" })
            {
                remote.Digest = hash;
                Assert.Equal(1, (await Execute()).Failed);
            }
            Directory.Move(root, Path.Combine(temp.FullName, "old"));
            Directory.CreateDirectory(root);
            await Assert.ThrowsAsync<InvalidOperationException>(Execute);
            Directory.Move(root, Path.Combine(temp.FullName, "other"));
            Directory.Move(Path.Combine(temp.FullName, "old"), root);
            Assert.True(SqliteMetadataStore.HasAdoption(db));
            Assert.Throws<IOException>(() => SqliteMetadataStore.OpenPrimary(db, db + ".fallback", () => true));
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE EvidenceRow SET Finding='{}'";
                command.ExecuteNonQuery();
                await Assert.ThrowsAsync<InvalidOperationException>(Execute);
                command.CommandText = "DROP TABLE AdoptionItem; DROP TABLE EvidenceRow; DROP TABLE Adoption";
                command.ExecuteNonQuery();
                Assert.True(SqliteMetadataStore.HasAdoption(db));
                Assert.False(SqliteMetadataStore.MayChangeDrive(db, db + ".fallback"));
            }
            Assert.Equal(0, store.Count());
            Assert.Equal("abc", File.ReadAllText(Path.Combine(root, "a")));
        }
        finally
        {
            SqliteMetadataStore.Delete(db);
            temp.Delete(true);
        }
    }
}
