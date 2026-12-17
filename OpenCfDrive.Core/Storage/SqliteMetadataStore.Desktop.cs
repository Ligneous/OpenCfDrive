#if ADOPTION_FIXTURE
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    // Exactly one synthetic edit at a time. Never inject fixture commands into
    // the ordinary drive's delete and rename notification queue.
    internal const string PairBackend = "native-pair";
    internal const string PairSlot = "desktop-pair";
    internal const string PairPause = "desktop-paused";

    internal void SetDesktopPause(bool paused, string scope)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) != null) throw ChangedPlan();
        cmd.CommandText = "INSERT OR REPLACE INTO Config(Key,Value) VALUES($slot,$value);";
        cmd.Parameters.AddWithValue("$slot", PairPause);
        cmd.Parameters.AddWithValue("$value", paused ? "yes" : "no");
        cmd.ExecuteNonQuery();
        Append(cmd, Guid.NewGuid().ToString("N"), paused ? ActivityKind.Pause : ActivityKind.Recovery,
            paused ? ActivityState.Waiting : ActivityState.Succeeded, "samples",
            source: ActivitySource.User, reason: paused ? "User pause" : "User pause lifted",
            backend: PairBackend, scope: scope);
        tx.Commit();
    }

    internal void QueueDesktopPair(GuardActivity upload)
    {
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (PendingHold(cmd) != null) throw ChangedPlan();
        cmd.CommandText = "INSERT INTO Config(Key,Value) VALUES($slot,$value);";
        cmd.Parameters.AddWithValue("$slot", PairSlot);
        cmd.Parameters.AddWithValue("$value", upload.Evidence);
        cmd.ExecuteNonQuery();
        Append(cmd, upload.Operation, upload.Kind, ActivityState.Queued, upload.Path,
            size: upload.Size, source: ActivitySource.User, backend: PairBackend, scope: upload.Scope);
        tx.Commit();
    }

    private static void SettleDesktopPair(SqliteCommand command, GuardActivity operation)
    {
        command.CommandText = operation.Kind switch
        {
            ActivityKind.Upload => "UPDATE Config SET Value='incoming/'||Value WHERE Key=$slot AND Value=$ticket;",
            ActivityKind.Download => "DELETE FROM Config WHERE Key=$slot AND Value=$ticket;",
            _ => throw ChangedPlan()
        };
        command.Parameters.AddWithValue("$slot", PairSlot);
        command.Parameters.AddWithValue("$ticket", operation.Evidence);
        if (command.ExecuteNonQuery() != 1) throw ChangedPlan();
    }
}
#endif
