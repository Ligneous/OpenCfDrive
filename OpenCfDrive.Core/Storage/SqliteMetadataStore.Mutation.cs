using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;
using System.Collections.Concurrent;

namespace OpenCfDrive.Core.Storage;

internal sealed record Mutation(string Target, string Expected);
internal sealed record MoveMapping(string Source, string Target, string NewLocal, string? OldDirectory = null);
internal enum MutationResult { Accepted, Rejected, Replan }

public sealed partial class SqliteMetadataStore
{
    // Only concurrent uploads owned by this store may proceed together.
    // A second store, including the next process, sees every unsettled row.
    private readonly ConcurrentDictionary<long, byte> _activeWrites = new();

    private void SaveMutation(SqliteCommand command, long id, Mutation mutation)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$plan", id);
        command.Parameters.AddWithValue("$target", Evidence(mutation.Target));
        command.Parameters.AddWithValue("$expected", mutation.Expected);
        command.CommandText = """
            INSERT INTO GuardMutation(Plan,Target,Expected) VALUES($plan,$target,$expected);
            UPDATE GuardItem SET Phase=$sent WHERE Plan=$plan;
            """;
        command.Parameters.AddWithValue("$sent", (int)StepPhase.Dispatching);
        if (command.ExecuteNonQuery() < 2 || !_activeWrites.TryAdd(id, 0)) throw ChangedPlan();
    }

    internal void HoldMutation(long id) => _activeWrites.TryRemove(id, out _);

    // Keep a failure unresolved unless the caller actually observed a
    // terminal result. In particular, transaction failure is never success.
    internal void SettleMutation(long id, MutationResult result, string observation, FileRow? replacement = null,
        MoveMapping? move = null)
    {
        if (!_activeWrites.ContainsKey(id)) throw ChangedPlan();
        try
        {
            using var db = OpenGuard();
            using var tx = db.BeginTransaction(deferred: false);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            if (move != null)
            {
                if (result != MutationResult.Accepted || replacement != null) throw ChangedPlan();
                var plan = ReadPlan(command, id, settlingMove: true);
                command.CommandText = "SELECT Target FROM GuardMutation WHERE Plan=$plan;";
                if (!Equals(command.ExecuteScalar(), Evidence(move.Target)) || plan.Impact.Moves != plan.Steps.Count ||
                    plan.Steps.Count == 0 || plan.Steps.Any(s => s.Phase != StepPhase.Dispatching)) throw ChangedPlan();

                using var rekey = db.CreateCommand();
                rekey.Transaction = tx;
                if (move.OldDirectory is { } folder)
                {
                    var prefix = move.Source.TrimEnd('/') + "/";
                    if (plan.Steps.Any(s => !s.Row.RemotePath.StartsWith(prefix, StringComparison.Ordinal)) ||
                        RenameTree(rekey, move.Source, move.Target, folder, move.NewLocal) != plan.Steps.Count)
                        throw ChangedPlan();
                }
                else if (plan.Steps.Count != 1 || plan.Steps[0].Row.RemotePath != move.Source ||
                    !RenameRemotePath(rekey, move.Source, move.Target, move.NewLocal, move.Target)) throw ChangedPlan();
                command.Parameters.Clear();
            }
            command.Parameters.AddWithValue("$plan", id);
            if (replacement != null)
            {
                if (result != MutationResult.Accepted) throw ChangedPlan();
                command.CommandText = """
                    SELECT Files.*, Evidence, Target FROM GuardItem
                    JOIN GuardMutation USING(Plan) JOIN Files ON Files.Id=ObjectId WHERE Plan=$plan;
                    """;
                using (var row = command.ExecuteReader())
                {
                    if (!row.Read() || Evidence(FileRecord.FromReader(row)) != (string)row["Evidence"] ||
                        replacement.RemotePath != (string)row["RemotePath"] ||
                        Evidence(replacement.RemotePath) != (string)row["Target"] || row.Read()) throw ChangedPlan();
                }
                using var write = db.CreateCommand();
                write.Transaction = tx;
                WriteRows(write, [replacement]);
            }
            command.Parameters.AddWithValue("$result", result.ToString());
            command.Parameters.AddWithValue("$observed", observation);
            command.CommandText = "UPDATE GuardMutation SET Result=$result,Observed=$observed WHERE Plan=$plan AND Result IS NULL;";
            if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
            command.Parameters.AddWithValue("$sent", (int)StepPhase.Dispatching);
            command.Parameters.AddWithValue("$phase", (int)(result switch
            {
                MutationResult.Accepted => StepPhase.Applied,
                MutationResult.Rejected => StepPhase.Refused,
                _ => StepPhase.Preserved
            }));
            command.CommandText = "UPDATE GuardItem SET Phase=$phase WHERE Plan=$plan AND Phase=$sent;";
            if (command.ExecuteNonQuery() < 1) throw ChangedPlan();
            command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
            command.Parameters.AddWithValue("$state", (int)(result == MutationResult.Accepted
                ? GuardState.Completed : GuardState.Attempted));
            command.CommandText = """
                UPDATE SyncGuard SET State=$state, Finished=CASE WHEN $result='Accepted' THEN Moves+Overwrites ELSE 0 END
                WHERE Id=$plan AND State=$running;
                """;
            if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
            command.Parameters.Add("$key", SqliteType.Integer);
            foreach (var entry in QueueEvidence(command))
            {
                if (Evidence(ReadNotification(command, entry.Id)) != entry.Hash) throw ChangedPlan();
                command.CommandText = "DELETE FROM PendingChanges WHERE Id=$key;";
                if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
            }
            if (replacement != null)
            {
                Append(command, $"mutation/{id}", ActivityKind.Upload, ActivityState.Succeeded,
                    replacement.RemotePath, size: replacement.Size >= 0 ? replacement.Size : null);
            }
            if (move != null)
            {
                var sameParent = Path.GetDirectoryName(move.Source.TrimEnd('/')) == Path.GetDirectoryName(move.Target.TrimEnd('/'));
                Append(command, $"mutation/{id}", sameParent ? ActivityKind.Rename : ActivityKind.Move,
                    ActivityState.Acknowledged, move.Source, move.Target, reason: "Remote reply and local mapping committed");
            }
            tx.Commit();
        }
        finally { HoldMutation(id); }
    }
}
