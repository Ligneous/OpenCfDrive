#if ADOPTION_FIXTURE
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
        foreach (var item in ReviewSelection(plan))
        {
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
