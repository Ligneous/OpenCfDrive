using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Migration;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Core.Storage;

public sealed record PlanReview(string Summary, string[] Items, int Offset = 0, int Total = 0,
    string? Action = null, Guid? Ticket = null);

// A service session for one drive. A ticket authorizes local accounting only.
// No endpoint, shell action, provider or remote request is used by this session.
public sealed class LocalPlanReview(SqliteMetadataStore store, string root, string remote,
    string? config, bool heldAtStartup)
{
    private readonly object _gate = new();
    private (Guid Id, string Snapshot, long Start)? _ticket;

    public PlanReview Check(int offset, Guid? confirm)
    {
        lock (_gate)
        {
            var prior = _ticket;
            _ticket = null;
            try
            {
                if (offset < 0 || confirm != null && (prior == null || prior.Value.Id != confirm))
                    throw new InvalidOperationException();
                var start = Stopwatch.GetTimestamp();
                var result = store.ReviewLocal(root, remote, config, heldAtStartup, offset,
                    confirm == null ? null : prior!.Value.Snapshot, confirm == null ? start : prior!.Value.Start);
                if (result.Snapshot == null) return result.View;
                var id = Guid.NewGuid();
                _ticket = (id, result.Snapshot, start);
                return result.View with { Ticket = id };
            }
            catch (Exception)
            {
                return new("Cannot verify this plan. Keep paused. Recheck the original drive, database and generation marker.", []);
            }
        }
    }
}

public sealed partial class SqliteMetadataStore
{
    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle handle, int infoClass,
        [Out] byte[] buffer, uint length, out uint returned);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetSyncRootInfoByHandle(SafeFileHandle handle, int infoClass,
        [Out] byte[] buffer, uint length, out uint returned);

    // CF_SYNC_ROOT_STANDARD_INFO has two 256-WCHAR fields after the policy header.
    private static bool ProviderMatches(SafeFileHandle parent, long rootId)
    {
        const int length = 28 + 2 * 256 * sizeof(char);
        var b = new byte[8192];
        if (CfGetSyncRootInfoByHandle(parent, 1, b, (uint)b.Length, out var n) < 0 ||
            n < length + 4 || BitConverter.ToInt64(b) != rootId) return false;
        var prefix = $"opencfdrive:{CloudSyncEngine.RegistrationProvider:D}:";
        var size = BitConverter.ToInt32(b, length);
        if (size != prefix.Length + 36 || n < length + 4 + size) return false;
        var text = Encoding.UTF8.GetString(b, length + 4, size);
        return text.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(text.AsSpan(prefix.Length), "D", out var id) && id != Guid.Empty;
    }

    internal bool MissingFile(string root, FileRecord file)
    {
        var parts = file.RemotePath.Split('/');
        if (parts.Length == 0 || !parts.All(MigrationPreflight.ValidName)) return false;
        var held = new List<SafeFileHandle>();
        try
        {
            var ancestor = Directory.GetParent(root);
            if (ancestor == null) return false;
            using var upper = new LocalInventory(ancestor.FullName, null);
            using var top = LocalInventory.Open(root, true);
            var bound = CloudPlaceholderService.RootIdentity(root);
            if (bound == null) return false;
            var cloud = new CloudPlaceholderService();
            var rootId = cloud.QueryState(root).FileId;
            var path = root;
            var key = "";
            foreach (var part in parts[..^1])
            {
                path = Path.Combine(path, part);
                key += part + "/";
                var handle = LocalInventory.Open(path, true);
                held.Add(handle);
                var attributes = File.GetAttributes(path);
                if (!attributes.HasFlag(FileAttributes.Directory)) return false;
                if (!attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (CloudPlaceholderService.RootIdentity(path) == null || rootId == 0) return false;
                var row = GetByRemotePath(key);
                if (row is not { IsDirectory: true, IsPlaceholder: true, InSync: true } ||
                    row.FileId == 0 || row.LocalPath != path || row.RemotePath != key || row.FileIdentity != key ||
                    !ProviderMatches(handle, rootId)) return false;
                // CF_PLACEHOLDER_BASIC_INFO. Neither enumerate children nor open for data.
                var b = new byte[8192];
                var identity = CloudPlaceholderService.BuildFileIdentity(key);
                if (CfGetPlaceholderInfo(handle, 0, b, (uint)b.Length, out var count) < 0 ||
                    count < 28 + identity.Length || BitConverter.ToInt32(b, 4) != 1 ||
                    BitConverter.ToInt64(b, 8) != row.FileId || BitConverter.ToInt64(b, 16) != rootId ||
                    BitConverter.ToInt32(b, 24) != identity.Length ||
                    !b.AsSpan(28, identity.Length).SequenceEqual(identity)) return false;
            }
            path = Path.Combine(path, parts[^1]);
            if (!string.Equals(file.LocalPath, path, StringComparison.Ordinal)) return false;
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return CloudPlaceholderService.RootIdentity(root) == bound; }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally { foreach (var handle in held) handle.Dispose(); }
    }

    internal (PlanReview View, string? Snapshot) ReviewLocal(string root, string remote, string? config,
        bool held, int offset, string? approved, long start)
    {
        if (ExpectedGeneration == null || VerifyGeneration(_dbPath) != ExpectedGeneration) throw ChangedPlan();
        using var lease = held ? new FileStream(_dbPath + ".plan-lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None) : null;
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: !held);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) is not { } hold)
            return (new("No outstanding plan. Check service status before restarting.", []), null);
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", hold.Id);
        cmd.CommandText = """
            SELECT Deletes,Overwrites,Moves,Releases,Bytes,Source FROM SyncGuard WHERE Id=$id;
            """;
        string summary;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) throw ChangedPlan();
            summary = $"{root}  |  {remote}\r\n#{hold.Id} {hold.Direction} / {(GuardSource)r.GetInt32(5)} / " +
                $"{hold.State} / {hold.Reasons}\r\n{r.GetInt64(0)} deletions, {r.GetInt64(1)} replacements, " +
                $"{r.GetInt64(2)} moves, {r.GetInt64(3)} releases, {r.GetInt64(4):N0} bytes. ";
        }
        var items = new List<string>();
        cmd.CommandText = """
            SELECT ObjectId,Phase,RemotePath,Size FROM GuardItem LEFT JOIN Files ON Files.Id=ObjectId
            WHERE Plan=$id ORDER BY ObjectId LIMIT 50 OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$offset", offset);
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var phase = (StepPhase)r.GetInt32(1);
                var label = phase switch
                {
                    StepPhase.Dispatching => "Outcome unknown",
                    StepPhase.Prepared => "Not dispatched",
                    StepPhase.Applied => "Acknowledged",
                    _ => phase.ToString()
                };
                items.Add($"#{r.GetInt64(0)} {label} | {r[2]} | {r[3]} bytes");
            }
        }
        cmd.CommandText = "SELECT COUNT(*) FROM GuardItem WHERE Plan=$id";
        var count = checked((int)(long)cmd.ExecuteScalar()!);
        PlanReview View(string note, string? action = null) =>
            new(summary + note, items.ToArray(), offset, count, action);
        if (!held) return (View("Restart the service into a held state to recheck."), null);
        if (hold.Decision == RiskDecision.Block || hold.Direction != GuardDirection.Outgoing ||
            count is 0 or > 4096)
            return (View("Keep paused. No eligible local settlement."), null);

        HeldPlan plan;
        try { plan = ReadPlan(cmd, hold.Id); }
        catch (InvalidOperationException) { return (View("File or queue evidence changed. Keep paused."), null); }
        var applied = plan.Steps.All(s => s.Phase == StepPhase.Applied);
        if ((!applied && !plan.Steps.All(s => s.Phase == StepPhase.Prepared)) ||
            plan.Impact.Deletes != count || plan.Impact.Actions != count || plan.Queue.Count != count ||
            plan.Source is not (GuardSource.Sync or GuardSource.Replay) || plan.Steps.Count != count ||
            plan.Policy != Evidence<RiskLimits?>(null) || hold.Decision != RiskDecision.BelowThreshold ||
            hold.State is not (GuardState.Executing or GuardState.Uncertain or GuardState.Partial) ||
            (applied ? hold.Completed > count : hold.Completed != 0))
            return (View("Keep paused. Mixed, unverified or unsupported results require further evidence."), null);

        cmd.CommandText = "SELECT count(*) FROM PendingChanges;";
        if ((long)cmd.ExecuteScalar()! != count) return (View("Other notifications pending. Keep paused."), null);
        var identity = CloudPlaceholderService.RootIdentity(root);
        if (identity == null || CloudSyncEngine.ScopeDigest(identity, root, remote) != plan.Binding)
            return (View("Drive identity changed. Keep paused."), null);
        var pending = plan.Queue.ToDictionary(q => q.RemotePath, StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            var file = step.Row;
            if (!file.InSync || file.IsDirectory || !pending.Remove(file.RemotePath, out var q) ||
                q.Kind != PendingChangeKind.Delete || q.RemotePath != file.RemotePath ||
                q.LocalPath != file.LocalPath || q.NewLocalPath != null || !MissingFile(root, file))
                return (View("Local evidence changed or unavailable. Keep paused."), null);
        }
        cmd.CommandText = """
            SELECT Binding FROM SyncScope WHERE Id=1 AND NOT EXISTS(SELECT 1 FROM GuardMutation WHERE Plan=$id)
            AND (SELECT Value FROM Config WHERE Key='GuardConfig')=$config
            AND (SELECT Value FROM Config WHERE Key='GuardGeneration')=$generation;
            """;
        cmd.Parameters.AddWithValue("$config", CloudSyncEngine.ConfigStamp(config));
        cmd.Parameters.AddWithValue("$generation", ExpectedGeneration);
        if (CloudPlaceholderService.RootIdentity(root) != identity ||
            !Equals(cmd.ExecuteScalar(), plan.Binding) || File.ReadAllText(_dbPath + ".generation") != ExpectedGeneration ||
            Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMinutes(2)) throw ChangedPlan();
        var snapshot = Evidence(new { ExpectedGeneration, hold, plan });
        if (approved == null)
            return (View("Local absence and journal checked. No live remote check or remote write.",
                applied ? "Settle acknowledged deletions" : "Retire unsent plan and keep queue"), snapshot);
        if (approved != snapshot) throw ChangedPlan();

        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$plan", plan.Id);
        cmd.Parameters.AddWithValue("$revision", plan.Revision);
        cmd.CommandText = "UPDATE GuardContext SET Approved=1, Revision=Revision+1 WHERE Plan=$plan AND Revision=$revision";
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        cmd.Parameters.AddWithValue("$state", (int)(applied ? GuardState.Executing : GuardState.Refused));
        cmd.CommandText = "UPDATE SyncGuard SET State=$state WHERE Id=$plan";
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        cmd.Parameters.Clear();
        if (applied) FinishDeletion(cmd, plan.Id, plan.Steps.Select(s => s.Row).ToList());
        Append(cmd, $"settle/{plan.Id}", Control.ActivityKind.Recovery, Control.ActivityState.Succeeded,
            "", source: Control.ActivitySource.Recovery, related: $"plan/{plan.Id}",
            reason: applied ? "Acknowledgements settled locally" : "Plan retired with queue retained");
        tx.Commit();
        return (new(applied ? "Acknowledged deletions settled locally. Recheck before restart." :
            "Unsent plan retired. Original notifications retained for fresh planning on restart.", []), null);
    }
}
