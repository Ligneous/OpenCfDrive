using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Core.Storage;

internal enum StepPhase { Prepared, Dispatching, Applied, Preserved, Refused, VerifiedAbsent }
internal sealed record GuardPlan(IReadOnlyCollection<FileRecord> Rows, IEnumerable<long> Notifications);
internal sealed record GuardStep(FileRecord Row, StepPhase Phase);
internal sealed record HeldPlan(long Id, long Revision, string Binding, string Policy,
    IReadOnlyList<GuardStep> Steps, IReadOnlyList<PendingChange> Queue, GuardSource Source, Impact Impact);

public sealed partial class SqliteMetadataStore
{
    internal string GetBinding()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT Binding FROM SyncScope WHERE Id=1;";
        return command.ExecuteScalar() as string ?? throw ChangedPlan();
    }

    // Consume the checkpoint before probing. Any interruption or rejected
    // answer discards that generation rather than reusing stale negatives.
    internal (int Count, long Stamp, string Hash)? TakeCheck(string folder)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        using var tx = db.BeginTransaction(deferred: false);
        command.Transaction = tx;
        command.Parameters.AddWithValue("$folder", Evidence(folder));
        command.CommandText = "SELECT Checked,Stamp,Evidence FROM OmissionCheck WHERE Folder=$folder;";
        (int Count, long Stamp, string Hash) saved;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            saved = (row.GetInt32(0), row.GetInt64(1), row.GetString(2));
        }
        // Negative cursors carry no reusable evidence. A failed listing
        // or restart must not restart a timed-out sweep indefinitely.
        if (saved.Count >= 0)
        {
            command.CommandText = "DELETE FROM OmissionCheck WHERE Folder=$folder;";
            command.ExecuteNonQuery();
        }
        tx.Commit();
        return saved;
    }

    internal void RestartExpiredChecks()
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM OmissionCheck WHERE Checked < 0;";
        command.ExecuteNonQuery();
    }

    internal void SaveCheck(string folder, string evidence, int count, long stamp)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO OmissionCheck VALUES($folder,$hash,$count,$stamp);";
        command.Parameters.AddWithValue("$folder", Evidence(folder));
        command.Parameters.AddWithValue("$hash", evidence);
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$stamp", stamp);
        command.ExecuteNonQuery();
    }

    private static InvalidOperationException ChangedPlan() => new("The stored plan no longer matches current evidence.");

    private static PendingChange ReadNotification(SqliteCommand command, long id)
    {
        command.CommandText = "SELECT Kind,RemotePath,LocalPath,NewLocalPath FROM PendingChanges WHERE Id=$key;";
        command.Parameters["$key"].Value = id;
        using var row = command.ExecuteReader();
        if (!row.Read()) throw ChangedPlan();
        return new(id, Enum.Parse<PendingChangeKind>(row.GetString(0)), row.GetString(1), row.GetString(2),
            row.IsDBNull(3) ? null : row.GetString(3));
    }

    private static void SavePlan(SqliteCommand command, long id, GuardPlan plan, RiskLimits? policy)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$plan", id);
        command.Parameters.AddWithValue("$policy", Evidence(policy));
        command.CommandText = """
            INSERT INTO GuardContext(Plan,Binding,Policy) SELECT $plan,Binding,$policy FROM SyncScope WHERE Id=1;
            """;
        if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
        var key = command.Parameters.Add("$key", SqliteType.Integer);
        var evidence = command.Parameters.Add("$evidence", SqliteType.Text);
        command.CommandText = "INSERT INTO GuardItem VALUES($plan,$key,$evidence,0);";
        foreach (var row in plan.Rows)
        {
            key.Value = row.Id;
            evidence.Value = Evidence(row);
            command.ExecuteNonQuery();
        }
        foreach (var notification in plan.Notifications.Where(k => k > 0).Distinct())
        {
            evidence.Value = Evidence(ReadNotification(command, notification));
            command.CommandText = "INSERT INTO GuardQueue VALUES($plan,$key,$evidence);";
            command.ExecuteNonQuery();
        }
    }

    internal HeldPlan ReadPlan(long id)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        return ReadPlan(command, id);
    }

    private static HeldPlan ReadPlan(SqliteCommand command, long id, bool settlingMove = false)
    {
        command.Parameters.AddWithValue("$plan", id);
        command.CommandText = """
            SELECT Revision,Binding,Policy,Source,Deletes,Overwrites,Moves,Releases,Bytes
            FROM GuardContext JOIN SyncGuard ON Id=Plan WHERE Plan=$plan;
            """;
        var steps = new List<GuardStep>();
        var queue = new List<PendingChange>();
        HeldPlan plan;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw ChangedPlan();
            plan = new(id, row.GetInt64(0), row.GetString(1), row.GetString(2), steps, queue,
                (GuardSource)row.GetInt32(3), new(row.GetInt64(4), row.GetInt64(5), row.GetInt64(6),
                    row.GetInt64(7), row.GetInt64(8)));
        }
        command.CommandText = """
            SELECT Files.*, Evidence, Phase FROM GuardItem LEFT JOIN Files ON Files.Id=ObjectId
            WHERE Plan=$plan ORDER BY ObjectId;
            """;
        using (var row = command.ExecuteReader())
        {
            while (row.Read())
            {
                if (row["Id"] is DBNull) throw ChangedPlan();
                var file = FileRecord.FromReader(row);
                if (!Equals(Evidence(file), row["Evidence"]))
                {
                    // FETCH_DATA releases the move gate once the read has begun.
                    // Its completion can mark the same version hydrated during
                    // the RC move. Match every other field of the original row.
                    if (!settlingMove || !file.IsHydrated || !file.IsPlaceholder || file.IsDirectory ||
                        !Equals(Evidence(FileRecord.FromReader(row, priorHydration: false)), row["Evidence"]))
                        throw ChangedPlan();
                }
                steps.Add(new(file, (StepPhase)row.GetInt32(row.GetOrdinal("Phase"))));
            }
        }
        command.Parameters.Add("$key", SqliteType.Integer);
        foreach (var entry in QueueEvidence(command))
        {
            var notification = ReadNotification(command, entry.Id);
            if (Evidence(notification) != entry.Hash) throw ChangedPlan();
            queue.Add(notification);
        }
        return plan;
    }

    private static List<(long Id, string Hash)> QueueEvidence(SqliteCommand command)
    {
        command.CommandText = "SELECT Notification,Evidence FROM GuardQueue WHERE Plan=$plan ORDER BY Notification;";
        using var row = command.ExecuteReader();
        var result = new List<(long, string)>();
        while (row.Read()) result.Add((row.GetInt64(0), row.GetString(1)));
        return result;
    }

    private static void AcknowledgePlan(SqliteCommand command, long id, IReadOnlyList<FileRecord> rows)
    {
        command.Parameters.AddWithValue("$plan", id);
        command.Parameters.Add("$key", SqliteType.Integer);
        var expected = rows.ToDictionary(r => r.Id);
        command.CommandText = "SELECT ObjectId,Evidence,Phase FROM GuardItem WHERE Plan=$plan;";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!expected.Remove(reader.GetInt64(0), out var row) || Evidence(row) != reader.GetString(1) ||
                    (StepPhase)reader.GetInt32(2) is not (StepPhase.Applied or StepPhase.Preserved or StepPhase.VerifiedAbsent))
                    throw ChangedPlan();
            }
        }
        if (expected.Count != 0) throw ChangedPlan();
        foreach (var entry in QueueEvidence(command))
        {
            if (Evidence(ReadNotification(command, entry.Id)) != entry.Hash) throw ChangedPlan();
            command.CommandText = "DELETE FROM PendingChanges WHERE Id=$key;";
            if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
        }
    }

    internal void Advance(long id, FileRecord row, StepPhase before, StepPhase after)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE GuardItem SET Phase=$after WHERE Plan=$plan AND ObjectId=$key AND Evidence=$hash AND Phase=$before
            AND EXISTS(SELECT 1 FROM SyncGuard WHERE Id=$plan AND State=$running);
            """;
        command.Parameters.AddWithValue("$plan", id);
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$key", row.Id);
        command.Parameters.AddWithValue("$hash", Evidence(row));
        command.Parameters.AddWithValue("$before", (int)before);
        command.Parameters.AddWithValue("$after", (int)after);
        if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
    }

    // Claim before any recovery I/O. Another reviewer must start over, even
    // if this attempt subsequently fails or the process exits.
    internal void Claim(HeldPlan plan, GuardState state)
    {
        using var db = OpenGuard();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE GuardContext SET Revision=Revision+1, Approved=1
            WHERE Plan=$id AND Revision=$revision AND Binding=(SELECT Binding FROM SyncScope WHERE Id=1);
            """;
        command.Parameters.AddWithValue("$id", plan.Id);
        command.Parameters.AddWithValue("$revision", plan.Revision);
        if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
        command.CommandText = """
            UPDATE SyncGuard SET State=$running WHERE Id=$id AND State=$state AND Decision<>$block;
            """;
        command.Parameters.AddWithValue("$running", (int)GuardState.Executing);
        command.Parameters.AddWithValue("$state", (int)state);
        command.Parameters.AddWithValue("$block", (int)RiskDecision.Block);
        if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
        transaction.Commit();
    }
}
