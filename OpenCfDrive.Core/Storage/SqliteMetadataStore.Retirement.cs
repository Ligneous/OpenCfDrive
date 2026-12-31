#if ADOPTION_FIXTURE
using System.Text.Json;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    internal void CheckSelection(AdoptionPlan plan, string binding, bool first, bool issue, CancellationToken token)
    {
        var owner = Owner(plan.Approval);
        if (plan.Excluded <= 0 || GetConfig("AdoptionActivated") != "" || GetConfig("SelectionRetiring") != "" ||
            PendingHold() != null || GetPendingChanges().Count != 0) throw ChangedPlan();
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        if (Seal(cmd, plan.Header, token) != plan.Approval) throw ChangedPlan();
        cmd.CommandText = "SELECT COUNT(*) FROM AdoptionItem WHERE Phase=2 AND Failure IS NULL";
        if ((long)cmd.ExecuteScalar()! != plan.Header.Count) throw ChangedPlan();
        var receipt = Evidence(new { owner, binding, plan, ExpectedGeneration });
        const string key = "SelectionActive";
        if (first && GetConfig(key) != "" || issue && (!first || !BindEvidence(key, receipt)) ||
            (!first || issue) && GetConfig(key) != receipt) throw ChangedPlan();
    }

    // Never rewrite the approved selection. A new binding must come from
    // the independently verified pair that settled a queued operation.
    private sealed record SelectedRevision(AdoptionEntry Entry, string Operation, string Seal);
    internal AdoptionEntry CurrentSelection(AdoptionEntry original)
    {
        var raw = GetConfig("selected-version/" + original.Path);
        if (raw == "") return original;
        var revision = JsonSerializer.Deserialize<SelectedRevision>(raw) ?? throw ChangedPlan();
        var next = revision.Entry;
        if (original.Directory || next.Directory || next.Path != original.Path ||
            next.Stamp.Volume != original.Stamp.Volume || next.Stamp.Id == 0 ||
            !Guid.TryParseExact(revision.Operation, "N", out _) ||
            revision.Seal != Evidence(new { original, next, revision.Operation, ExpectedGeneration,
                Active = GetConfig("SelectionActive") })) throw ChangedPlan();
        return next;
    }

    internal Dictionary<string,string> SelectionPending()
    {
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT substr(Key,18),Value FROM Config WHERE Key GLOB 'selected-pending/*'";
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    internal void PublishSelection(AdoptionEntry original, AdoptionEntry before, AdoptionEntry next,
        string operation, string pair)
    {
        var key = original.Path;
        var active = GetConfig("SelectionActive");
        if (active == "" || !Guid.TryParseExact(operation, "N", out _) ||
            next.Path != key || CurrentSelection(original) != before ||
            !StillCurrent(ExpectedGeneration) || PendingHold() != null) throw ChangedPlan();
        var revision = new SelectedRevision(next, operation, Evidence(new { original, next,
            Operation = operation, ExpectedGeneration, Active = active }));
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred:false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM Config WHERE Key=$pending AND Value=$op
                AND (SELECT State FROM LabIndex WHERE Path=$path)=$pair
                AND NOT EXISTS (SELECT 1 FROM LabQueue)
                AND (SELECT Value FROM Config WHERE Key='SelectionActive')=$active;
            """;
        cmd.Parameters.AddWithValue("$path", key);
        cmd.Parameters.AddWithValue("$op", operation);
        cmd.Parameters.AddWithValue("$pair", pair);
        cmd.Parameters.AddWithValue("$active", active);
        cmd.Parameters.AddWithValue("$pending", "selected-pending/" + key);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        cmd.CommandText = """
            UPDATE Files SET Size=$size, LocalSize=$size, Hash=$hash, LocalWriteUtc=$time,
                FileId=$new, ModifiedUtc=NULL, IsHydrated=1
            WHERE RemotePath=$path AND FileId=$old AND Hash=$prior AND Size=$prev
                AND InSync=1 AND IsPlaceholder=1 AND IsDirectory=0;
            """;
        cmd.Parameters.AddWithValue("$size", next.Stamp.Size);
        cmd.Parameters.AddWithValue("$hash", next.Digest);
        cmd.Parameters.AddWithValue("$time", DateTime.FromFileTimeUtc(next.Stamp.WriteTime).Ticks);
        cmd.Parameters.AddWithValue("$new", unchecked((long)next.Stamp.Id));
        cmd.Parameters.AddWithValue("$old", unchecked((long)before.Stamp.Id));
        cmd.Parameters.AddWithValue("$prior", before.Digest);
        cmd.Parameters.AddWithValue("$prev", before.Stamp.Size);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        cmd.CommandText = """
            DELETE FROM Config WHERE Key='native-read/'||$path;
            INSERT OR REPLACE INTO Config(Key,Value) VALUES('selected-version/'||$path,$value);
            """;
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(revision));
        cmd.ExecuteNonQuery();
        var replaced = before.Stamp.Id != next.Stamp.Id;
        Append(cmd, "bind/" + operation, ActivityKind.Review, ActivityState.Succeeded, key,
            size: next.Stamp.Size, transferred: 0, related: operation,
            reason: replaced ? "Editor replacement and revision verified" : "New resident revision verified",
            backend: "native-desktop", scope: active);
        tx.Commit();
    }

    // Terminal, non-activating exit for a partially selected, resident-only plan.
    // The caller must verify ownership of the registration and hold each native
    // handle through the receipt. No remote absence or callback grants authority.
    internal int RetireSelection(string root, AdoptionPlan plan, Action checkRegistration,
        Func<AdoptionEntry, bool, bool, IDisposable> restore, CancellationToken token)
    {
        using var owner = OwnRoot(root);
        using var lease = AcquireAdoption();
        var binding = Owner(plan.Approval);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            checkRegistration();
            if (plan.Excluded <= 0 || plan.Header.Count == 0 ||
                CloudPlaceholderService.RootIdentity(root) != plan.RootId ||
                ExpectedGeneration == null || !StillCurrent(ExpectedGeneration) || GetConfig("AdoptionActivated") != "" ||
                PendingHold() != null || GetPendingChanges().Count != 0)
                throw ChangedPlan();
        }
        Check();
        if (plan.Approval != EvidenceApproval(plan) || Count() != plan.Header.Count) throw ChangedPlan();
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM AdoptionItem WHERE Phase<>2 OR Failure IS NOT NULL";
        if ((long)cmd.ExecuteScalar()! != 0 || !BindEvidence("SelectionRetiring", binding))
            throw ChangedPlan();
        string EvidenceApproval(AdoptionPlan candidate)
        {
            using var read = OpenGuard();
            using var proof = read.CreateCommand();
            return Seal(proof, candidate.Header);
        }
        int n = 0;
        foreach (var original in ReviewSelection(plan))
        {
            var item = CurrentSelection(original);
            if (item.Directory) continue;
            Check();
            if (item.Path.Split('/').Any(p => !MigrationPreflight.ValidName(p) || p is "." or ".."))
                throw ChangedPlan();
            var row = GetByRemotePath(item.Path);
            if (row == null || row.LocalPath != Path.GetFullPath(Path.Combine(root, item.Path)) ||
                !row.InSync || !row.IsHydrated || !row.IsPlaceholder ||
                row.FileId != unchecked((long)item.Stamp.Id) || row.Size != item.Stamp.Size ||
                row.Hash != item.Digest) throw ChangedPlan();

            var op = $"detach/{n++}";
            var scope = Evidence(new { plan.RootId, plan.Header.Scope });
            cmd.CommandText = """
                SELECT State,Path FROM ActivityEvent
                WHERE Backend='adoption' AND Scope=$scope AND OperationId=$op ORDER BY EventId
                """;
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$op", op);
            int phase = 0;
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    if (r.GetString(1) != item.Path || phase > 1 ||
                        r.GetString(0) != (phase == 0 ? "Running" : "Succeeded")) throw ChangedPlan();
                    phase++;
                }
            if (phase == 0)
                Append(cmd, op, ActivityKind.Detach, ActivityState.Running, item.Path,
                    size: item.Stamp.Size, transferred: 0, backend: "adoption", scope: scope);
            using var locked = restore(item, phase != 0, phase == 2);
            Check();
            if (phase != 2)
                Append(cmd, op, ActivityKind.Detach, ActivityState.Succeeded, item.Path,
                    size: item.Stamp.Size, transferred: 0, backend: "adoption", scope: scope);
        }
        return n;
    }
}
#endif
