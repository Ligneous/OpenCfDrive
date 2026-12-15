using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    internal FileStream AcquireAdoption() =>
        new(DbPath + ".adoption-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // A separate witness also survives accidental loss of the tables or database.
    internal static bool HasAdoption(string path)
    {
        if (Present(path + ".adoption-lock")) return true;
        if (!Present(path)) return false;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT count(*) FROM sqlite_master WHERE name IN ('Adoption','AdoptionItem','EvidenceRow')
            """;
        return (long)cmd.ExecuteScalar()! != 0;
    }

    internal async Task CheckHandoffAsync(string root, string approval, IAdoptionTarget target,
        FileStream lease, CancellationToken token)
    {
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Document FROM Adoption WHERE Approval=$key AND Approved=1";
        cmd.Parameters.AddWithValue("$key", approval);
        var plan = JsonSerializer.Deserialize<AdoptionHeader>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan())!;
        if (plan.Excluded != 0 || plan.Count == 0 || Count() != plan.Count || plan.Scope != target.Scope ||
            CloudPlaceholderService.RootIdentity(root) != plan.RootId || Seal(cmd, plan) != approval) throw ChangedPlan();
        cmd.CommandText = "SELECT COUNT(*) FROM AdoptionItem WHERE Phase=2 AND Failure IS NULL";
        if ((long)cmd.ExecuteScalar()! != plan.Count) throw ChangedPlan();

        // Committed-only verification cannot arm a new conversion.
        var result = await AdoptAsync(root, approval, target, null, token, lease);
        if (result.Cancelled || result.Verified != plan.Count || result.Failed != 0) throw ChangedPlan();
        var localCount = 0;
        var remoteCount = 0;
        var path = cmd.Parameters.Add("$path", SqliteType.Text);
        cmd.CommandText = "SELECT Data FROM EvidenceRow WHERE Path=$path";
        AdoptionEntry Expected(string key)
        {
            path.Value = key;
            return JsonSerializer.Deserialize<AdoptionEntry>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan())!;
        }
        async Task CheckFolder(string relative)
        {
            var folder = Path.Combine(root, relative);
            using var handle = LocalInventory.Open(folder, true);
            if (relative != "")
            {
                var actual = LocalInventory.Inspect(handle, true);
                var expected = Expected(relative);
                if (!expected.Directory || actual.Id != expected.Stamp.Id || actual.Volume != expected.Stamp.Volume)
                    throw ChangedPlan();
            }
            var prefix = relative == "" ? "" : relative + "/";
            var list = await target.Inventory.ListAsync(relative, token);
            if (!list.Complete || list.ObservationOnly || list.LimitReached ||
                list.Items.Count > MigrationPreflight.DirectoryLimit) throw ChangedPlan();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list.Items)
            {
                if (!MigrationPreflight.ValidName(item.Name) || item.Path != prefix + item.Name ||
                    !seen.Add(item.Name.Normalize())) throw ChangedPlan();
                var e = Expected(item.Path);
                if (e.Path != item.Path || e.Directory != item.IsDirectory ||
                    !e.Directory && (item.Size != e.Stamp.Size || item.ModifiedTime != e.Modified ||
                    FileVersions.SameHash(e.Digest, item.Hash) != true)) throw ChangedPlan();
                remoteCount++;
            }
            foreach (var child in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                var key = prefix + Path.GetFileName(child);
                var e = Expected(key);
                if (e.Path != key || !seen.Remove(Path.GetFileName(child).Normalize())) throw ChangedPlan();
                localCount++;
                if (e.Directory) await CheckFolder(key);
                else
                {
                    var state = new CloudPlaceholderService().QueryState(child);
                    if (!state.IsPlaceholder || state.Partial || !state.InSync || state.FileId != unchecked((long)e.Stamp.Id)
                        || File.GetLastWriteTimeUtc(child).ToFileTimeUtc() != e.Stamp.WriteTime) throw ChangedPlan();
                }
            }
            if (seen.Count != 0) throw ChangedPlan();
        }
        await CheckFolder("");
        token.ThrowIfCancellationRequested();
        if (localCount != plan.Count || remoteCount != plan.Count || PendingHold() != null ||
            GetPendingChanges().Count != 0 || CloudPlaceholderService.RootIdentity(root) != plan.RootId ||
            target.Scope != plan.Scope || (target.Inventory as IRevisionInventory)?.Revision != plan.Revision)
            throw ChangedPlan();
    }
}
