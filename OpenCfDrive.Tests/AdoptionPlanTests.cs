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
