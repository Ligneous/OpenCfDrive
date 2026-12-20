using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Core.Storage;

internal sealed record GuardActivity(string Operation, string Backend, string Scope, ActivityKind Kind, string Path,
    string? Target, long? Size, long? Bytes, string Evidence)
{
#if ADOPTION_FIXTURE
    internal ContinuousReceipt? LabReceipt { get; init; }
#endif
}

internal enum GuardDirection { Incoming, Outgoing }
internal enum GuardSource { Sync, Replay, MoveOut, Explicit, BackendFailure }
internal enum GuardState { Executing, Completed, Blocked, Review, Uncertain, Partial, Refused, Attempted }

internal sealed record GuardReceipt(long Id, GuardDirection Direction, GuardState State,
    RiskDecision Decision, RiskReason Reasons, long Completed);

public sealed partial class SqliteMetadataStore
{
    // One database belongs to one root. Unsettled work outlives both the
    // accounting window and the service. No paths or content in the audit.
    private SqliteConnection OpenGuard()
    {
        var db = Open();
        try
        {
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA synchronous=FULL;";
            command.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal bool BindScope(string scope)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO SyncScope(Id, Binding) VALUES(1, $scope);
            SELECT Binding FROM SyncScope WHERE Id=1;
            """;
        command.Parameters.AddWithValue("$scope", scope);
        return Equals(command.ExecuteScalar(), scope);
    }

    private static GuardReceipt? PendingHold(SqliteCommand command, SqliteMetadataStore? owner = null)
    {
        command.CommandText = """
            SELECT Id, Direction, State, Decision, Reasons, Finished FROM SyncGuard
            WHERE State NOT IN ($done,$refused,$attempt) ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$done", (int)GuardState.Completed);
        command.Parameters.AddWithValue("$attempt", (int)GuardState.Attempted);
        command.Parameters.AddWithValue("$refused", (int)GuardState.Refused);
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            var id = row.GetInt64(0);
            if (owner?._activeWrites.ContainsKey(id) == true) continue;
            return new(id, (GuardDirection)row.GetInt32(1), (GuardState)row.GetInt32(2),
                (RiskDecision)row.GetInt32(3), (RiskReason)row.GetInt32(4), row.GetInt64(5));
        }
        return null;
    }

    internal GuardReceipt? PendingHold()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        return PendingHold(command, this);
    }

    // Shown by the existing service status and troubleshooting views. Do
    // not load object paths, transfer details or the entire plan for a pulse.
    public string? PauseSummary()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        using var transaction = db.BeginTransaction(deferred: true);
        command.Transaction = transaction;
        if (PendingHold(command) is not { } hold) return null;
        command.CommandText = """
            SELECT Deletes,Overwrites,Moves,Releases,Bytes FROM SyncGuard WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$id", hold.Id);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Missing sync plan.");
        var reason = hold.State switch
        {
            GuardState.Blocked => "evidence blocked",
            GuardState.Review => "review required",
            GuardState.Partial => "partially completed",
            _ => "outcome pending verification"
        };
        return $"Sync paused for this drive ({reason}, {hold.Reasons}). {hold.Direction} plan #{hold.Id}: " +
               $"{row.GetInt64(0)} deletions, {row.GetInt64(1)} replacements, {row.GetInt64(2)} moves, " +
               $"{row.GetInt64(3)} releases, {row.GetInt64(4)} bytes. Keep the journal for reconciliation.";
    }

    // The settings path can discard a previous database. Check after the
    // service has stopped, without creating or upgrading a missing database.
    public static bool CanDiscardState(string path)
    {
        try
        {
            try { File.GetAttributes(path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM PendingChanges;";
            if ((long)command.ExecuteScalar()! != 0) return false;
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='SyncGuard';";
            return (long)command.ExecuteScalar()! == 0 || PendingHold(command) == null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    internal GuardReceipt ReserveImpact(GuardDirection direction, GuardSource source, Impact proposed,
        long baseline, RiskReason faults, RiskLimits? policy, DateTimeOffset now, bool preview = false, int filesAtRisk = 0,
        GuardPlan? plan = null, bool chargeAttempt = false, Mutation? mutation = null,
        GuardActivity? operation = null)
    {
        using var db = OpenGuard();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (PendingHold(command, this) != null)
            throw new InvalidOperationException("An earlier operation needs reconciliation.");
#if ADOPTION_FIXTURE
        if (operation?.Backend == ContinuousBackend)
            RequireQueuedContinuous(command, operation);
#endif

        // Completed exposure remains charged for a rolling interval. Count
        // future rows too if the clock moved back. Outstanding work never expires.
        command.CommandText = """
            DELETE FROM SyncGuard WHERE State IN ($done,$refused,$attempt) AND Stamp < $retention;
            DELETE FROM GuardItem WHERE Plan NOT IN (SELECT Id FROM SyncGuard);
            DELETE FROM GuardQueue WHERE Plan NOT IN (SELECT Id FROM SyncGuard);
            DELETE FROM GuardContext WHERE Plan NOT IN (SELECT Id FROM SyncGuard);
            DELETE FROM GuardMutation WHERE Plan NOT IN (SELECT Id FROM SyncGuard);
            SELECT Deletes, Overwrites, Moves, Releases, Bytes FROM SyncGuard
            WHERE Direction=$direction AND (State=$running OR (Stamp >= $start AND State IN ($done,$attempt)));
            """;
        command.Parameters.AddWithValue("$direction", (int)direction);
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$retention", now.AddDays(-7).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$start", now.AddHours(-1).ToUnixTimeMilliseconds());
        Impact recent = default;
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var prior = new Impact(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4));
                if (!prior.Valid) faults |= RiskReason.InvalidInput;
                try { recent = recent.Plus(prior); }
                catch (OverflowException) { faults |= RiskReason.InvalidInput; }
            }
        }

        // Empty directories alone do not prove that any tracked files
        // survived. Count earlier removals even if the plan was split.
        if (filesAtRisk > 0 && (filesAtRisk > 1 || recent.Deletes > 0))
        {
            command.CommandText = "SELECT count(*) FROM Files WHERE IsDirectory = 0;";
            if ((long)command.ExecuteScalar()! <= filesAtRisk)
                faults |= RiskReason.UnexpectedEmptySource;
        }
        var assessment = SyncRisk.CheckExecution(baseline, faults, proposed, recent, policy);
        var state = assessment.Decision switch
        {
            RiskDecision.BelowThreshold => GuardState.Executing,
            RiskDecision.RequireReview => GuardState.Review,
            _ => GuardState.Blocked
        };
        if (preview && state == GuardState.Executing)
            return new(0, direction, state, assessment.Decision, assessment.Reasons, 0);
        if (chargeAttempt && state == GuardState.Executing) state = GuardState.Attempted;
        command.CommandText = """
            INSERT INTO SyncGuard(Stamp,Direction,Source,Deletes,Overwrites,Moves,Releases,Bytes,
                Decision,Reasons,State,Finished)
            VALUES($now,$direction,$source,$d,$o,$m,$r,$b,$decision,$reason,$state,0);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$source", (int)source);
        command.Parameters.AddWithValue("$d", proposed.Deletes);
        command.Parameters.AddWithValue("$o", proposed.Overwrites);
        command.Parameters.AddWithValue("$m", proposed.Moves);
        command.Parameters.AddWithValue("$r", proposed.Releases);
        command.Parameters.AddWithValue("$b", proposed.Bytes);
        command.Parameters.AddWithValue("$decision", (int)assessment.Decision);
        command.Parameters.AddWithValue("$reason", (int)assessment.Reasons);
        command.Parameters.AddWithValue("$state", (int)state);
        var id = (long)command.ExecuteScalar()!;
        if (plan != null) SavePlan(command, id, plan, policy);
        if (operation != null && state == GuardState.Executing)
            RecordGuardActivity(command, id, operation, ActivityState.Running);
        if (state is GuardState.Blocked or GuardState.Review)
            Append(command, $"review/{id}", state == GuardState.Blocked ? ActivityKind.Block : ActivityKind.Review,
                state == GuardState.Blocked ? ActivityState.Blocked : ActivityState.Waiting,
                plan?.Rows.FirstOrDefault()?.RemotePath ?? "", reason: assessment.Reasons.ToString());
        if (state == GuardState.Executing && mutation != null && plan != null)
            Append(command, $"mutation/{id}", proposed.Moves > 0 ? ActivityKind.Move : ActivityKind.Upload,
                ActivityState.Running, plan.Rows.FirstOrDefault()?.RemotePath ?? "", mutation.Target,
                reason: "Intent recorded before dispatch");
        if (mutation != null && state == GuardState.Executing)
            SaveMutation(command, id, mutation);
        try { transaction.Commit(); }
        catch
        {
            _activeWrites.TryRemove(id, out _);
            throw;
        }
        return new(id, direction, state, assessment.Decision, assessment.Reasons, 0);
    }

    private static void RecordGuardActivity(SqliteCommand command, long id, GuardActivity entry, ActivityState state) =>
        Append(command, entry.Operation, entry.Kind, state, entry.Path, entry.Target, entry.Size,
            transferred: state == ActivityState.Succeeded ? entry.Bytes : null,
#if ADOPTION_FIXTURE
            source: entry.Backend == ContinuousBackend ? ActivitySource.Engine : ActivitySource.User,
#else
            source: ActivitySource.User,
#endif
            related: $"plan/{id}/{entry.Evidence}", backend: entry.Backend, scope: entry.Scope);

    internal void RecordProgress(long id, long completed, GuardState state, GuardActivity? operation = null)
    {
        if (state is not (GuardState.Executing or GuardState.Completed or GuardState.Uncertain or GuardState.Partial))
            throw new ArgumentOutOfRangeException(nameof(state));
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE SyncGuard SET State=$state, Finished=$count
            WHERE Id=$id AND State=$running AND Finished <= $count
            AND $count <= Deletes+Overwrites+Moves+Releases
            AND ($state <> $done OR $count = Deletes+Overwrites+Moves+Releases);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", (int)state);
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$done", (int)GuardState.Completed);
        command.Parameters.AddWithValue("$count", completed);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale operation receipt.");
        if (operation != null)
        {
            command.CommandText = """
                SELECT count(*) FROM ActivityEvent
                WHERE OperationId=$operation AND State='Running' AND Related=$reference AND Backend=$backend AND Scope=$scope
                """;
            command.Parameters.AddWithValue("$operation", operation.Operation);
            command.Parameters.AddWithValue("$reference", $"plan/{id}/{operation.Evidence}");
            command.Parameters.AddWithValue("$backend", operation.Backend);
            command.Parameters.AddWithValue("$scope", operation.Scope);
            if ((long)command.ExecuteScalar()! != 1) throw ChangedPlan();
            RecordGuardActivity(command, id, operation,
                state == GuardState.Completed ? ActivityState.Succeeded : ActivityState.Unknown);
#if ADOPTION_FIXTURE
            if (operation.Backend == PairBackend && state == GuardState.Completed)
                SettleDesktopPair(command, operation);
            if (operation.Backend == ContinuousBackend && state == GuardState.Completed)
                SettleContinuous(command, operation);
#endif
        }
        if (operation == null && state is (GuardState.Partial or GuardState.Uncertain))
            Append(command, $"hold/{id}", ActivityKind.Pause, ActivityState.Unknown, "",
                reason: state == GuardState.Partial ? "Partial execution" : "Outcome pending verification",
                related: $"plan/{id}");
        tx.Commit();
    }

    internal void RecordRefusal(long receipt, IEnumerable<long> pending)
    {
        using var db = OpenGuard();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE SyncGuard SET State=$refused WHERE Id=$id AND State=$running AND Finished=0;";
        command.Parameters.AddWithValue("$id", receipt);
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$refused", (int)GuardState.Refused);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale receipt.");
        command.CommandText = "UPDATE GuardItem SET Phase=$denied WHERE Plan=$id;";
        command.Parameters.AddWithValue("$denied", (int)StepPhase.Refused);
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM PendingChanges WHERE Id=$id;";
        foreach (var id in pending)
        {
            command.Parameters["$id"].Value = id;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale notification.");
        }
        transaction.Commit();
    }

    internal long TrackedCount()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM Files;";
        return (long)command.ExecuteScalar()!;
    }

    // Forget only the rows actually reconciled. The outcome and metadata
    // commit together. A failure leaves the original versions and journal.
    internal void FinishDeletion(long id, IReadOnlyList<FileRecord> rows)
    {
        using var db = OpenGuard();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        FinishDeletion(command, id, rows);
        transaction.Commit();
    }

    private static void FinishDeletion(SqliteCommand command, long id, IReadOnlyList<FileRecord> rows)
    {
        command.CommandText = """
            UPDATE SyncGuard SET State=$done, Finished=Deletes
            WHERE Id=$id AND State=$running AND Direction=$outgoing AND Deletes=$count;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$done", (int)GuardState.Completed);
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$outgoing", (int)GuardDirection.Outgoing);
        command.Parameters.AddWithValue("$count", rows.Count);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale deletion receipt.");
        AcknowledgePlan(command, id, rows);
        foreach (var row in rows)
        {
            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM Files WHERE Id=$id AND RemotePath=$remote AND LocalPath=$local
                AND FileId=$file AND FileIdentity=$identity AND Size=$size AND IsDirectory=$folder
                AND InSync=$synced AND Hash IS $hash AND ModifiedUtc IS $modified AND LocalSize IS $bytes AND LocalWriteUtc IS $time;
                """;
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$remote", row.RemotePath);
            command.Parameters.AddWithValue("$local", row.LocalPath);
            command.Parameters.AddWithValue("$file", row.FileId);
            command.Parameters.AddWithValue("$identity", row.FileIdentity);
            command.Parameters.AddWithValue("$size", row.Size);
            command.Parameters.AddWithValue("$folder", row.IsDirectory);
            command.Parameters.AddWithValue("$synced", row.InSync);
            command.Parameters.AddWithValue("$hash", (object?)row.Hash ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", (object?)row.ModifiedUtc ?? DBNull.Value);
            command.Parameters.AddWithValue("$bytes", (object?)row.LocalSize ?? DBNull.Value);
            command.Parameters.AddWithValue("$time", (object?)row.LocalWriteUtc?.Ticks ?? DBNull.Value);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale deletion plan.");
            command.CommandText = "SELECT Phase FROM GuardItem WHERE Plan=$plan AND ObjectId=$id;";
            command.Parameters.AddWithValue("$plan", id);
            var phase = (StepPhase)Convert.ToInt32(command.ExecuteScalar());
            var state = phase switch
            {
                StepPhase.Applied => ActivityState.Acknowledged,
                StepPhase.VerifiedAbsent => ActivityState.Succeeded,
                _ => ActivityState.Cancelled
            };
            Append(command, $"delete/{id}/{row.Id}", ActivityKind.RemoteDelete, state, row.RemotePath,
                size: row.Size >= 0 ? row.Size : null, reason: phase.ToString());
        }
    }
}
