using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    internal DateTimeOffset? OldestActivity()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT MIN(Stamp) FROM ActivityEvent";
        return cmd.ExecuteScalar() is long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    private static void InitializeActivity(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ActivityEvent (
                EventId INTEGER PRIMARY KEY AUTOINCREMENT,
                OperationId TEXT NOT NULL, Backend TEXT NOT NULL, Scope TEXT NOT NULL,
                Kind TEXT NOT NULL, State TEXT NOT NULL, Path TEXT NOT NULL, Target TEXT,
                Stamp INTEGER NOT NULL, Size INTEGER, Transferred INTEGER, Released INTEGER,
                Source TEXT NOT NULL, Reason TEXT, Related TEXT,
                UNIQUE(Backend, Scope, OperationId, State)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS activity_terminal
                ON ActivityEvent(Backend, Scope, OperationId)
                WHERE State IN ('Succeeded','Failed','Cancelled');
            CREATE INDEX IF NOT EXISTS activity_operation ON ActivityEvent(Backend,Scope,OperationId,EventId);
            CREATE INDEX IF NOT EXISTS activity_time ON ActivityEvent(Stamp, EventId);
            CREATE INDEX IF NOT EXISTS activity_kind ON ActivityEvent(Kind,Stamp,EventId);
            CREATE INDEX IF NOT EXISTS activity_state ON ActivityEvent(State,Stamp,EventId);
            CREATE INDEX IF NOT EXISTS activity_flyout ON ActivityEvent(Stamp,EventId)
                WHERE Kind NOT IN ('Upload','Download');
            CREATE TABLE IF NOT EXISTS ObservedPin (
                Path TEXT PRIMARY KEY, FileId INTEGER NOT NULL, Pinned INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void RecordActivity(string operationId, string backend, string scope, ActivityKind kind, ActivityState state,
        string path, string? target = null, long? size = null, long? transferred = null, long? released = null,
        ActivitySource source = ActivitySource.Engine, string? reason = null, string? related = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        Append(command, operationId, kind, state, path, target, size, transferred, released, source,
            reason, related, backend, scope);
    }

    // A second command does not disturb the caller's parameters. Guard and metadata writes
    // can commit their event in the same transaction. Fail on conflicting terminal states.
    private static void Append(SqliteCommand owner, string operationId, ActivityKind kind, ActivityState state,
        string path, string? target = null, long? size = null, long? transferred = null, long? released = null,
        ActivitySource source = ActivitySource.Engine, string? reason = null, string? related = null,
        string backend = "rclone", string? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backend);
        if (size < 0 || transferred < 0 || released < 0 ||
            released != null && (kind != ActivityKind.Release || state != ActivityState.Succeeded))
            throw new ArgumentException("Invalid activity metrics.");
        using var command = owner.Connection!.CreateCommand();
        command.Transaction = owner.Transaction;
        command.CommandText = """
            INSERT INTO ActivityEvent(OperationId, Backend, Scope, Kind, State, Path, Target, Stamp,
                Size, Transferred, Released, Source, Reason, Related)
            VALUES ($op,$backend,coalesce($scope,(SELECT Binding FROM SyncScope WHERE Id=1),'unbound'),
                $kind,$state,$path,$target,$stamp,$size,$sent,$released,$source,$reason,$related)
            ON CONFLICT(Backend, Scope, OperationId, State) DO NOTHING;
            """;
        void Put(string key, object? value) => command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        Put("$op", operationId);
        Put("$backend", backend);
        Put("$scope", scope);
        Put("$kind", kind.ToString());
        Put("$state", state.ToString());
        Put("$path", path);
        Put("$target", target);
        Put("$stamp", DateTimeOffset.UtcNow.UtcTicks);
        Put("$size", size);
        Put("$sent", transferred);
        Put("$released", released);
        Put("$source", source.ToString());
        Put("$reason", reason);
        Put("$related", related);
        command.ExecuteNonQuery();
    }

    internal void RecordConflictCopy(string remotePath, string copy)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        Append(command, Guid.NewGuid().ToString("N"), ActivityKind.Conflict, ActivityState.Succeeded,
            remotePath, copy, reason: "Local version preserved");
    }

    internal void ObservePin(string relative, long fileId, bool pinned)
    {
        if (fileId == 0) return;
        using var db = OpenGuard();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ObservedPin(Path, FileId, Pinned) VALUES($path,$id,$pin)
            ON CONFLICT(Path) DO UPDATE SET FileId=$id, Pinned=$pin
            WHERE FileId<>$id OR Pinned<>$pin;
            """;
        cmd.Parameters.AddWithValue("$path", relative);
        cmd.Parameters.AddWithValue("$id", fileId);
        cmd.Parameters.AddWithValue("$pin", pinned);
        if (cmd.ExecuteNonQuery() == 1)
            Append(cmd, Guid.NewGuid().ToString("N"), pinned ? ActivityKind.Pin : ActivityKind.Unpin,
                ActivityState.Succeeded, relative, reason: "Observed pin attribute");
        tx.Commit();
    }

    // The desktop reader must never initialize, repair or create a sync database.
    public IReadOnlyList<ActivityEvent> Activities(int limit = 50, string search = "", ActivityKind? kind = null,
        ActivityState? state = null, DateTimeOffset? from = null, DateTimeOffset? until = null,
        ActivityEvent? after = null, bool oldest = false, bool excludeTransfers = false,
        CancellationToken cancellationToken = default, bool latestOnly = false, ActivityEvent? operation = null,
        bool reviewOnly = false)
    {
        if (limit is < 1 or > 250 || search.Length > 4096) throw new ArgumentOutOfRangeException();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        var clauses = new List<string> { "Stamp >= $from", "Stamp < $until" };
        cmd.Parameters.AddWithValue("$from", from?.UtcTicks ?? 0);
        cmd.Parameters.AddWithValue("$until", until?.UtcTicks ?? long.MaxValue);
        if (operation != null)
        {
            clauses.Add("Backend=$backend AND Scope=$scope AND OperationId=$operation");
            cmd.Parameters.AddWithValue("$backend", operation.Backend);
            cmd.Parameters.AddWithValue("$scope", operation.Scope);
            cmd.Parameters.AddWithValue("$operation", operation.OperationId);
        }
        if (kind != null)
        {
            clauses.Add("Kind=$kind");
            cmd.Parameters.AddWithValue("$kind", kind.ToString());
        }
        if (state != null)
        {
            clauses.Add("State=$state");
            cmd.Parameters.AddWithValue("$state", state.ToString());
        }
        if (excludeTransfers) clauses.Add("Kind NOT IN ('Upload','Download')");
        if (reviewOnly) clauses.Add("State IN ('Blocked','Failed','Unknown','Acknowledged','Waiting')");
        if (search.Length > 0)
        {
            // Literal CJK, digits and punctuation have no casing. Avoid marshaling
            // both strings to managed code for every candidate on wide scans.
            if (search.All(c => c is >= '\u4e00' and <= '\u9fff' or >= '\u3400' and <= '\u4dbf'
                    or >= ' ' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~'))
            {
                cmd.Parameters.AddWithValue("$term", search);
                clauses.Add("(instr(Path,$term)>0 OR (Target IS NOT NULL AND instr(Target,$term)>0))");
            }
            else
            {
                db.CreateFunction<string, bool>("contains_text", p => p.Contains(search, StringComparison.OrdinalIgnoreCase));
                clauses.Add("(contains_text(Path) OR (Target IS NOT NULL AND contains_text(Target)))");
            }
        }
        if (after != null)
        {
            clauses.Add($"(Stamp,EventId) {(oldest ? ">" : "<")} ($stamp,$id)");
            cmd.Parameters.AddWithValue("$stamp", after.Time.UtcTicks);
            cmd.Parameters.AddWithValue("$id", after.EventId);
        }
        // Check the indexed operation history for surviving candidates. The subquery
        // always covers the whole journal, independent of the page and filters.
        if (latestOnly)
            clauses.Add("""
                NOT EXISTS (SELECT 1 FROM ActivityEvent later
                    WHERE later.Backend = a.Backend AND later.Scope = a.Scope
                      AND later.OperationId = a.OperationId AND later.EventId > a.EventId)
                """);
        var direction = oldest ? "ASC" : "DESC";
        cmd.CommandText = $"""
            SELECT EventId,OperationId,Backend,Scope,Kind,State,Path,Target,Stamp,Size,Transferred,Released,
                Source,Reason,Related FROM ActivityEvent a WHERE {string.Join(" AND ", clauses)}
            ORDER BY Stamp {direction},EventId {direction} LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var rows = cmd.ExecuteReader();
        var events = new List<ActivityEvent>();
        string? Optional(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
        long? Bytes(int i) => rows.IsDBNull(i) ? null : rows.GetInt64(i);
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            events.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                Enum.Parse<ActivityKind>(rows.GetString(4)), Enum.Parse<ActivityState>(rows.GetString(5)),
                rows.GetString(6), Optional(7), new DateTimeOffset(rows.GetInt64(8), TimeSpan.Zero), Bytes(9),
                Bytes(10), Bytes(11), Enum.Parse<ActivitySource>(rows.GetString(12)), Optional(13), Optional(14)));
        }
        return events;
    }
}
