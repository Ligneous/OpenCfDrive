using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    // Named kernel object, independent of the journal and released on process exit.
    // Use volume and file ID, not a path spelling, PID or managed thread affinity.
    internal static EventWaitHandle OwnRoot(string root)
    {
        var identity = CloudPlaceholderService.RootIdentity(root) ?? throw new IOException("Unknown root.");
        var handle = new EventWaitHandle(false, EventResetMode.ManualReset,
            @"Global\OpenCfDrive-Root-" + identity[..24], out var created);
        if (created && identity == CloudPlaceholderService.RootIdentity(root)) return handle;
        handle.Dispose();
        throw new IOException("Root changed or another owner is active.");
    }

    private string Witness => DbPath + ".adoption-owner";

    private void WriteOwner(string approval)
    {
        var nonce = Guid.NewGuid().ToString("N");
        using var file = new FileStream(Witness, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(System.Text.Encoding.ASCII.GetBytes(nonce));
        file.Flush(true);
        if (!BindEvidence("AdoptionOwner", Evidence(new { nonce, approval, DbPath }))) throw ChangedPlan();
    }

    private string Owner(string approval)
    {
        if (!Present(Witness) || new FileInfo(Witness).Length != 32 || !Present(DbPath)) throw ChangedPlan();
        var nonce = File.ReadAllText(Witness);
        var stamp = Evidence(new { nonce, approval, DbPath });
        if (!Guid.TryParseExact(nonce, "N", out _) || GetConfig("AdoptionOwner") != stamp) throw ChangedPlan();
        return stamp;
    }

    internal void CheckActivation(string root, string approval, string scope, string binding,
        bool issue, CancellationToken token)
    {
        var owner = Owner(approval);
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Document FROM Adoption WHERE Approval=$key AND Approved=1";
        cmd.Parameters.AddWithValue("$key", approval);
        var plan = JsonSerializer.Deserialize<AdoptionHeader>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan())!;
        if (plan.Count <= 0 || plan.Excluded != 0 || plan.Scope != scope ||
            CloudPlaceholderService.RootIdentity(root) != plan.RootId || Seal(cmd, plan, token) != approval ||
            PendingHold() != null) throw ChangedPlan();
        cmd.CommandText = "SELECT COUNT(*) FROM AdoptionItem WHERE Phase=2 AND Failure IS NULL";
        if ((long)cmd.ExecuteScalar()! != plan.Count) throw ChangedPlan();
        var receipt = Evidence(new { owner, scope, binding, plan.RootId });
        const string key = "AdoptionActivated";
        if (issue && (GetPendingChanges().Count != 0 || !BindEvidence(key, receipt))) throw ChangedPlan();
        if (GetConfig(key) != receipt) throw ChangedPlan();
    }

    internal FileStream AcquireAdoption() =>
        new(DbPath + ".adoption-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // A separate witness also survives accidental loss of the tables or database.
    internal static bool HasAdoption(string path)
    {
        if (Present(path + ".adoption-lock") || Present(path + ".adoption-owner")) return true;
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
        if ((long)cmd.ExecuteScalar()! != 0) return true;
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Config'";
        if ((long)cmd.ExecuteScalar()! == 0) return false;
        cmd.CommandText = "SELECT count(*) FROM Config WHERE Key IN ('AdoptionOwner','AdoptionActivated')";
        return (long)cmd.ExecuteScalar()! != 0;
    }

    // Read-only IPC diagnostics. No ticket, names, hashes or implicit approval.
    public static string? AdoptionNotice(string path)
    {
        if (!HasAdoption(path)) return null;
        const string hold = "Adoption paused. Preserve the original database, owner marker and journal. " +
            "Do not remove the registration or recreate the database.";
        if (!Present(path)) return hold;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('Adoption','EvidenceRow','AdoptionItem')";
        if ((long)cmd.ExecuteScalar()! != 3) return hold;
        cmd.CommandText = """
            SELECT count(*),count(*) FILTER(WHERE Phase=2 AND Failure IS NULL),
                count(*) FILTER(WHERE Phase=1),count(*) FILTER(WHERE Failure IS NOT NULL),
                (SELECT count(*) FROM EvidenceRow WHERE Data IS NULL) FROM AdoptionItem
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return hold;
        return $"Recorded {r[1]} of {r[0]}, started {r[2]}, errors {r[3]}, excluded {r[4]}. " + hold;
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
