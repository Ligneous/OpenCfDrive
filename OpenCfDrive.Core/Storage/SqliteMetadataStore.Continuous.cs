#if ADOPTION_FIXTURE
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.Storage;

internal sealed record ContinuousReceipt(string? Both, bool OrdinaryArea = false);
internal sealed record ContinuousJob(GuardActivity Activity, string Proof);
internal sealed record ContinuousState(Dictionary<string, string> Files, Dictionary<string, string> Queue);

public sealed partial class SqliteMetadataStore
{
    // Reopening an existing journal for a reviewed lab plan is distinct
    // from initializing a new drive. Never create or repair missing state.
    internal static SqliteMetadataStore ReopenAdoptedLab(string path, string generation)
    {
        if (!Guid.TryParseExact(generation, "N", out _) || VerifyGeneration(path) != generation ||
            !HasAdoption(path)) throw ChangedPlan();
        return new SqliteMetadataStore(path) { ExpectedGeneration = generation };
    }

    internal const string ContinuousBackend = "NativeContinuous";

    internal void ObserveSavedLabFile(string scope, string proof, string digest, Func<string> project,
        string path = "note.txt", long size = 11, string? operation = null, bool existing = true, string? snapshot = null)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) is not { State: GuardState.Uncertain, Direction: GuardDirection.Outgoing,
                Completed: 0 } hold) throw ChangedPlan();
        cmd.Parameters.Clear();
        cmd.CommandText = """
            SELECT q.Id FROM LabQueue q JOIN ActivityEvent a ON a.OperationId=q.Id
              JOIN SyncGuard g ON g.Id=$id
              WHERE q.Proof=$proof AND q.Digest=$digest AND a.Scope=$scope AND a.Backend=$backend
              AND a.Kind='Upload' AND a.State='Unknown' AND a.Path=$name
              AND a.Related=('plan/'||g.Id||'/'||q.Digest) AND g.Bytes=$size AND g.Overwrites=1
              AND g.Deletes=0 AND g.Moves=0 AND g.Releases=0 AND (SELECT COUNT(*) FROM LabQueue)=1
              AND EXISTS(SELECT 1 FROM LabIndex WHERE Path=$name)=$existing;
            """;
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$id", hold.Id);
        cmd.Parameters.AddWithValue("$backend", ContinuousBackend);
        cmd.Parameters.AddWithValue("$proof", proof);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.Parameters.AddWithValue("$name", path);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$existing", existing ? 1 : 0);
        var op = cmd.ExecuteScalar() as string ?? throw ChangedPlan();
        if (operation != null && operation != op) throw ChangedPlan();
        if (snapshot != null)
        {
            cmd.CommandText = "UPDATE Config SET Value=$snapshot WHERE Key='library-snapshot';";
            cmd.Parameters.AddWithValue("$snapshot", snapshot);
            if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        }
        var pair = project();
        cmd.CommandText = "UPDATE SyncGuard SET State=$done, Finished=1 WHERE Id=$id AND State=$unknown AND Finished=0;";
        cmd.Parameters.AddWithValue("$done", (int)GuardState.Completed);
        cmd.Parameters.AddWithValue("$unknown", (int)GuardState.Uncertain);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        Append(cmd, op, ActivityKind.Upload, ActivityState.Succeeded, path,
            size: size, transferred: size, reason: "Upload independently verified after restart",
            related: $"plan/{hold.Id}/{digest}", source: ActivitySource.Recovery, backend: ContinuousBackend, scope: scope);
        SettleContinuous(cmd, new GuardActivity(op, ContinuousBackend, scope, ActivityKind.Upload,
            path, null, size, size, digest) { LabReceipt = new ContinuousReceipt(pair) });
        tx.Commit();
    }

    // A refused dispatch is a failed attempt. Preserve the original
    // unknown event, guard row, proof, queue and all charged capacity.
    internal void ObserveUnsentLabCreate(string scope, string proof, string digest)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) is not { State: GuardState.Uncertain, Direction: GuardDirection.Outgoing,
                Completed: 0 } hold) throw ChangedPlan();
        cmd.Parameters.Clear();
        cmd.CommandText = """
            SELECT q.Id FROM LabQueue q JOIN ActivityEvent a ON a.OperationId=q.Id
              JOIN SyncGuard g ON g.Id=$id
              WHERE q.Proof=$proof AND q.Digest=$digest AND a.Scope=$scope AND a.Backend=$backend
              AND a.Kind='Upload' AND a.State='Unknown' AND a.Path='note.txt'
              AND a.Related=('plan/'||g.Id||'/'||q.Digest) AND g.Bytes=10 AND g.Overwrites=1
              AND g.Deletes=0 AND g.Moves=0 AND g.Releases=0 AND (SELECT COUNT(*) FROM LabQueue)=1
              AND NOT EXISTS(SELECT 1 FROM LabIndex WHERE Path='note.txt');
            """;
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$id", hold.Id);
        cmd.Parameters.AddWithValue("$backend", ContinuousBackend);
        cmd.Parameters.AddWithValue("$proof", proof);
        cmd.Parameters.AddWithValue("$digest", digest);
        var op = cmd.ExecuteScalar() as string ?? throw ChangedPlan();
        cmd.CommandText = "UPDATE SyncGuard SET State=$refused WHERE Id=$id AND State=$uncertain AND Finished=0;";
        cmd.Parameters.AddWithValue("$refused", (int)GuardState.Refused);
        cmd.Parameters.AddWithValue("$uncertain", (int)GuardState.Uncertain);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        Append(cmd, op, ActivityKind.Review, ActivityState.Failed, "note.txt",
            reason: "Not sent. Both broker journals precede creation. Original job retained.",
            related: $"plan/{hold.Id}/{digest}", backend: ContinuousBackend, scope: scope);
        // A terminal review must not share the next attempt's Running
        // or terminal index. Link the attempts, keeping the original proof.
        var retry = Guid.NewGuid().ToString("N");
        cmd.CommandText = "UPDATE LabQueue SET Id=$retry WHERE Id=$old AND Proof=$proof AND Digest=$digest;";
        cmd.Parameters.AddWithValue("$retry", retry);
        cmd.Parameters.AddWithValue("$old", op);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        Append(cmd, retry, ActivityKind.Upload, ActivityState.Queued, "note.txt", size: 10,
            related: op, backend: ContinuousBackend, scope: scope);
        tx.Commit();
    }

    // Reconcile the already dispatched attempt from the first trial build.
    // No fallback for a different operation, guard or absent object.
    internal void ObserveCreatedLabFile(string scope, string proof, string digest, string pair)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) is not { State: GuardState.Executing, Direction: GuardDirection.Outgoing,
                Completed: 0 } hold) throw ChangedPlan();
        cmd.Parameters.Clear();
        cmd.CommandText = """
            SELECT q.Id FROM LabQueue q JOIN ActivityEvent a ON a.OperationId=q.Id
              JOIN SyncGuard g ON g.Id=$id JOIN SyncGuard prev ON prev.Id=g.Id-1
              WHERE q.Proof=$proof AND q.Digest=$digest AND a.Scope=$scope AND a.Backend=$backend
              AND a.Kind='Review' AND a.State='Failed' AND a.Path='note.txt' AND prev.State=$refused
              AND a.Related=('plan/'||prev.Id||'/'||q.Digest) AND g.Bytes=10 AND g.Overwrites=1
              AND g.Deletes=0 AND g.Moves=0 AND g.Releases=0 AND (SELECT COUNT(*) FROM LabQueue)=1
              AND NOT EXISTS(SELECT 1 FROM LabIndex WHERE Path='note.txt');
            """;
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$id", hold.Id);
        cmd.Parameters.AddWithValue("$refused", (int)GuardState.Refused);
        cmd.Parameters.AddWithValue("$backend", ContinuousBackend);
        cmd.Parameters.AddWithValue("$proof", proof);
        cmd.Parameters.AddWithValue("$digest", digest);
        var op = cmd.ExecuteScalar() as string ?? throw ChangedPlan();
        cmd.CommandText = "UPDATE SyncGuard SET State=$done, Finished=1 WHERE Id=$id AND State=$running AND Finished=0;";
        cmd.Parameters.AddWithValue("$done", (int)GuardState.Completed);
        cmd.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        Append(cmd, $"observed/{hold.Id}/{op}", ActivityKind.Upload, ActivityState.Succeeded, "note.txt",
            size: 10, transferred: 10, reason: "Creation independently verified after restart",
            related: op, source: ActivitySource.Recovery, backend: ContinuousBackend, scope: scope);
        SettleContinuous(cmd, new GuardActivity(op, ContinuousBackend, scope, ActivityKind.Upload,
            "note.txt", null, 10, 10, digest) { LabReceipt = new ContinuousReceipt(pair) });
        tx.Commit();
    }

    // A replacement is neither a release nor a remote creation. Arm a
    // distinct operation before reconnecting without inventing either event.
    internal void ArmRevisionRead(FileRecord row, string scope, string intent)
    {
        if (intent.Length == 0 || row.FileId == 0 || row.Size <= 0 || row.LocalWriteUtc == null ||
            row.Hash == null || !row.InSync || !row.IsPlaceholder) throw ChangedPlan();
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        var binding = Evidence(new { scope, row.FileId, row.Size, row.Hash, row.LocalWriteUtc });
        cmd.CommandText = """
            INSERT OR REPLACE INTO Config(Key,Value)
            SELECT $key,$value FROM Files
            WHERE RemotePath=$path AND FileId=$id AND Size=$size AND Hash=$hash AND LocalWriteUtc=$stamp
            AND IsPlaceholder=1 AND InSync=1 AND IsHydrated=0
            AND (SELECT Binding FROM SyncScope WHERE Id=1)=$scope
            AND (SELECT Value FROM Config WHERE Key=$pending)=$intent;
            """;
        cmd.Parameters.AddWithValue("$key", "native-read/" + row.RemotePath);
        cmd.Parameters.AddWithValue("$value", $"{binding}/{Guid.NewGuid():N}/0");
        cmd.Parameters.AddWithValue("$path", row.RemotePath);
        cmd.Parameters.AddWithValue("$id", row.FileId);
        cmd.Parameters.AddWithValue("$size", row.Size);
        cmd.Parameters.AddWithValue("$hash", row.Hash);
        cmd.Parameters.AddWithValue("$stamp", row.LocalWriteUtc.Value.Ticks);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$pending", CloudFiles.NativeRevision.Pending);
        cmd.Parameters.AddWithValue("$intent", intent);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
    }

    // Keep a single operation for all verified range callbacks following
    // a release, even across a process restart. A partial transfer never
    // promotes the row to hydrated. Do not compute reclaimed bytes from EOF.
    internal void ObserveLabResidency(FileRecord row, string scope, long delivered, bool resident, long? released = null,
        bool arrival = false, string? releaseIntent = null)
    {
        if (row.FileId == 0 || (row.Size < 0 || row.Size == 0 && !arrival) || delivered < 0 || delivered > row.Size ||
            (delivered == 0 ? released is null or < 0 || resident : released != null)) throw ChangedPlan();
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (releaseIntent != null)
        {
            if (released == null || delivered != 0) throw ChangedPlan();
            cmd.CommandText = "DELETE FROM Config WHERE Key='selected-release' AND Value=$intent;";
            cmd.Parameters.AddWithValue("$intent",releaseIntent);
            if (cmd.ExecuteNonQuery()!=1) throw ChangedPlan();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = """
            UPDATE Files SET IsHydrated=$full WHERE RemotePath=$path AND FileId=$id AND Size=$size
                AND Hash=$hash AND IsPlaceholder=1 AND InSync=1
                AND (SELECT Binding FROM SyncScope WHERE Id=1)=$scope;
            """;
        cmd.Parameters.AddWithValue("$path", row.RemotePath);
        cmd.Parameters.AddWithValue("$id", row.FileId);
        cmd.Parameters.AddWithValue("$size", row.Size);
        cmd.Parameters.AddWithValue("$hash", row.Hash ?? throw ChangedPlan());
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$full", resident);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();

        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$key", "native-read/" + row.RemotePath);
        var operation = Guid.NewGuid().ToString("N");
        long total = 0;
        var binding = Evidence(new { scope, row.FileId, row.Size, row.Hash, row.LocalWriteUtc });
        if (arrival)
        {
            var dynamicArrival = GetConfig(CloudFiles.NativeAdmission.ArrivalKey(row.RemotePath)) != "";
            if ((!dynamicArrival && row.RemotePath != "arrival.txt" && row.RemotePath != GetConfig("library-arrival")) ||
                delivered != 0 || resident || released != 0 || row.Size == 0 && !dynamicArrival) throw ChangedPlan();
            Append(cmd, Guid.NewGuid().ToString("N"), ActivityKind.RemoteAdd, ActivityState.Succeeded,
                row.RemotePath, size: row.Size, source: ActivitySource.Remote, reason: "Online only",
                backend: "native-desktop", scope: scope);
        }
        else if (delivered == 0)
        {
            Append(cmd, Guid.NewGuid().ToString("N"), ActivityKind.Release,
                released > 0 ? ActivityState.Succeeded : ActivityState.Unknown, row.RemotePath,
                released: released > 0 ? released : null, backend: "native-desktop", scope: scope,
                reason: released > 0 ? null : "Online-only. No measurable allocation decrease.");
        }
        else
        {
            cmd.CommandText = "SELECT Value FROM Config WHERE Key=$key;";
            var prior = cmd.ExecuteScalar() as string;
            if (prior?.Split('/') is not [var expected, var id, var bytes] || expected != binding ||
                !Guid.TryParseExact(id, "N", out _) || !long.TryParse(bytes, out var count) || count < 0)
                throw ChangedPlan();
            operation = id;
            total = checked(count + delivered);
            Append(cmd, operation, ActivityKind.Download,
                resident ? ActivityState.Succeeded : ActivityState.Running, row.RemotePath,
                size: row.Size, transferred: total, reason: resident ? "Hydrated" : "Verified range only",
                backend: "native-desktop", scope: scope);
        }
        cmd.CommandText = "INSERT OR REPLACE INTO Config(Key,Value) VALUES ($key,$value);";
        cmd.Parameters.AddWithValue("$value", $"{binding}/{operation}/{total}");
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // The disposable desktop has a separate schema. Losing either table is
    // a continuity failure. Never reconstruct a missing baseline on startup.
    internal ContinuousState Continuous(string binding, bool initialize)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: !initialize);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (initialize)
        {
            cmd.CommandText = """
                CREATE TABLE LabIndex(Path TEXT PRIMARY KEY, State TEXT NOT NULL);
                CREATE TABLE LabQueue(Id TEXT PRIMARY KEY, Proof TEXT UNIQUE NOT NULL, Digest TEXT NOT NULL);
                INSERT INTO Config(Key,Value) VALUES ('desktop-roots',$binding);
                """;
            cmd.Parameters.AddWithValue("$binding", binding);
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "SELECT Value FROM Config WHERE Key='desktop-roots';";
        if (!Equals(cmd.ExecuteScalar(), binding)) throw ChangedPlan();
        Dictionary<string, string> Load(string sql)
        {
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var items = new Dictionary<string, string>();
            while (reader.Read())
            {
                if (items.Count >= 8192) throw ChangedPlan();
                items.Add(reader.GetString(0), reader.GetString(1));
            }
            return items;
        }

        var state = new ContinuousState(Load("SELECT Path, State FROM LabIndex;"),
            Load("SELECT Proof, Id FROM LabQueue;"));
        tx.Commit();
        return state;
    }

    internal void PrepareContinuous(ContinuousState state, IReadOnlyDictionary<string, string?> matched,
        IReadOnlyList<ContinuousJob> tasks, IReadOnlyList<GuardActivity> conflicts, string scope)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) != null) throw ChangedPlan();
        foreach (var (path, evidence) in matched)
            SaveObservation(cmd, path, evidence);

        var keep = tasks.Select(t => t.Activity.Operation).ToHashSet();
        foreach (var id in state.Queue.Values.Where(id => !keep.Contains(id)))
        {
            // Only unsent proposals can be superseded. Any running guard
            // would block this transaction, including after process death.
            cmd.Parameters.Clear();
            cmd.CommandText = """
                SELECT Kind,Path,Target FROM ActivityEvent WHERE Backend=$backend AND Scope=$scope
                    AND OperationId=$id AND State='Queued';
                """;
            cmd.Parameters.AddWithValue("$backend", ContinuousBackend);
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$id", id);
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) throw ChangedPlan();
                var kind = Enum.Parse<ActivityKind>(row.GetString(0));
                var path = row.GetString(1);
                string? target = row.IsDBNull(2) ? null : row.GetString(2);
                row.Close();
                Append(cmd, id, kind, ActivityState.Cancelled, path, target, reason: "Unsent plan superseded",
                    backend: ContinuousBackend, scope: scope);
            }
            cmd.CommandText = "DELETE FROM LabQueue WHERE Id=$id;";
            if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        }

        foreach (var job in tasks)
        {
            if (state.Queue.ContainsKey(job.Proof)) continue;
            var a = job.Activity;
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT INTO LabQueue(Id,Proof,Digest) VALUES ($id,$proof,$digest);";
            cmd.Parameters.AddWithValue("$id", a.Operation);
            cmd.Parameters.AddWithValue("$proof", job.Proof);
            cmd.Parameters.AddWithValue("$digest", a.Evidence);
            cmd.ExecuteNonQuery();
            Append(cmd, a.Operation, a.Kind, ActivityState.Queued, a.Path, a.Target, a.Size,
                backend: ContinuousBackend, scope: scope);
        }
        foreach (var a in conflicts)
            Append(cmd, a.Operation, ActivityKind.Conflict, ActivityState.Blocked, a.Path, a.Target,
                reason: a.Evidence == "missing" ? "Missing or moved outside the approved area. The other copy was kept." :
                    a.Target == null ? "Both versions retained. Resolve the difference in the lab folders."
                    : "Move paused. Review the source and destination. No deletion inferred.",
                backend: ContinuousBackend, scope: scope);
        tx.Commit();
    }

    private static void SaveObservation(SqliteCommand cmd, string path, string? state)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$path", path);
        if (state == null) cmd.CommandText = "DELETE FROM LabIndex WHERE Path=$path;";
        else
        {
            cmd.CommandText = "INSERT OR REPLACE INTO LabIndex(Path,State) VALUES($path,$state);";
            cmd.Parameters.AddWithValue("$state", state);
        }
        cmd.ExecuteNonQuery();
    }

    private static void RequireQueuedContinuous(SqliteCommand cmd, GuardActivity activity)
    {
        if (!Guid.TryParseExact(activity.Operation, "N", out var id) || id.ToString("N") != activity.Operation)
            throw ChangedPlan();
        cmd.CommandText = """
            SELECT COUNT(*) FROM LabQueue q JOIN ActivityEvent a ON a.OperationId=q.Id
              WHERE q.Id=$job AND q.Digest=$evidence AND a.Backend=$backend AND a.Scope=$scope
              AND a.Path=$path AND a.Kind=$kind AND a.State='Queued';
            """;
        cmd.Parameters.AddWithValue("$job", activity.Operation);
        cmd.Parameters.AddWithValue("$evidence", activity.Evidence);
        cmd.Parameters.AddWithValue("$backend", ContinuousBackend);
        cmd.Parameters.AddWithValue("$scope", activity.Scope);
        cmd.Parameters.AddWithValue("$path", activity.Path);
        cmd.Parameters.AddWithValue("$kind", activity.Kind.ToString());
        if ((long)cmd.ExecuteScalar()! != 1) throw ChangedPlan();
    }

    private static void SettleContinuous(SqliteCommand cmd, GuardActivity activity)
    {
        var receipt = activity.LabReceipt ?? throw ChangedPlan();
        cmd.Parameters.Clear();
        cmd.CommandText = "DELETE FROM LabQueue WHERE Id=$id AND Digest=$digest;";
        cmd.Parameters.AddWithValue("$id", activity.Operation);
        cmd.Parameters.AddWithValue("$digest", activity.Evidence);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
        if (activity.Target != null) SaveObservation(cmd, activity.Path, null);
        SaveObservation(cmd, activity.Target ?? activity.Path, receipt.Both);
        if (!receipt.OrdinaryArea && activity.Kind == ActivityKind.Upload && activity.Target == null && receipt.Both != null)
        {
            // The index and this operation are durable before changing a placeholder.
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO Config(Key,Value)
                SELECT $key,$op WHERE EXISTS(SELECT 1 FROM Config WHERE Key='SelectionActive' AND Value<>'');
                """;
            cmd.Parameters.AddWithValue("$key", "selected-pending/" + activity.Path);
            cmd.Parameters.AddWithValue("$op", activity.Operation);
            cmd.ExecuteNonQuery();
        }
    }
}
#endif
