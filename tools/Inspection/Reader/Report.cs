using Microsoft.Data.Sqlite;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Migration;

internal sealed class Report : IDisposable
{
    internal static readonly string[] States = ["All observations", "Match", "Different", "Local observed",
        "Cloud observed", "Unverified", "Name conflict", "Folder"];
    private readonly SqliteConnection db;
    private readonly SqliteCommand insert;
    private readonly CancellationToken stop;
    internal readonly ManualResetEventSlim Running = new(true);
    private long rows;
    internal long Count => Interlocked.Read(ref rows);
    internal long Bytes;
    internal string Name { get; }
    internal string Summary => (string)Command("SELECT note FROM status").ExecuteScalar()!;
    internal Report(string file, CancellationToken token, bool create)
    {
        Name = file;
        stop = token;
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
        }.ToString());
        db.Open();
        Command("PRAGMA cache_size=-16384; PRAGMA temp_store=FILE; PRAGMA trusted_schema=OFF").ExecuteNonQuery();
        if (create)
            Command("""
                CREATE TABLE status(note TEXT);
                INSERT INTO status VALUES('Interrupted. No comparison authorized. Start a fresh scan.');
                CREATE TABLE observation(k TEXT, side INT, path TEXT, folder INT, n INT, md5 TEXT, problem INT, stamp INT);
                CREATE INDEX by_key ON observation(k);
                CREATE TABLE finding(id INTEGER PRIMARY KEY, k TEXT, state INT, path TEXT, cloud TEXT, localBytes INT, cloudBytes INT);
                BEGIN;
                """).ExecuteNonQuery();
        insert = Command("INSERT INTO observation VALUES($k,$s,$p,$d,$n,$h,$u,$t)");
        foreach (var key in "kspdnhut")
            insert.Parameters.Add("$" + key, "kph".Contains(key) ? SqliteType.Text : SqliteType.Integer);
    }

    private SqliteCommand Command(string sql)
    {
        var c = db.CreateCommand();
        c.CommandText = sql;
        return c;
    }

    internal void Add(Member m, bool cloud)
    {
        Running.Wait(stop);
        stop.ThrowIfCancellationRequested();
        var p = m.Path;
        if (p.Length is 0 or > 32760 || p.Any(char.IsControl) || p.Contains('\\') || p[0] == '/' ||
            p.Split('/').Any(x => x is "" or "." or "..") || m.Size < 0 || rows >= 4_000_000)
            throw new InvalidDataException();
        bool unsafeName = !p.Split('/').All(MigrationPreflight.ValidName);
        string hash = m.MD5.ToLowerInvariant();
        int problem = unsafeName ? 2 : m.Restricted || !m.Dir && (hash.Length != 32 || !hash.All(char.IsAsciiHexDigit)) ? 1 : 0;
        var v = insert.Parameters;
        v[0].Value = p.Normalize().ToUpperInvariant();
        v[1].Value = cloud;
        v[2].Value = p;
        v[3].Value = m.Dir;
        v[4].Value = m.Size;
        v[5].Value = hash;
        v[6].Value = problem;
        v[7].Value = m.Modified;
        insert.ExecuteNonQuery();
        if (Interlocked.Increment(ref rows) % 8192 == 0)
        {
            using var batch = Command("COMMIT; BEGIN;");
            batch.ExecuteNonQuery();
        }
    }

    internal static void VerifyRoot(Scope scope)
    {
        using var handle = LocalInventory.Open(scope.Root, true);
        var id = LocalInventory.Inspect(handle, true);
        if (scope.VolumeId != $"{id.Volume:X8}-{id.Id:X16}" && (scope.Portable || scope.Image != null || scope.VolumeId != null))
            throw new IOException();
    }

    internal void Scan(Scope scope)
    {
        using var root = new LocalInventory(scope.Root, null);
        VerifyRoot(scope);
        Walk(root, "", 0);
        void Walk(LocalInventory dir, string prefix, int depth)
        {
            foreach (var item in dir.Children(prefix, stop))
            {
                Running.Wait(stop);
                string md5 = "";
                bool blocked = item.Snapshot == null;
                if (!blocked)
                {
                    try
                    {
                        if (item.Directory)
                        {
                            if (depth >= 128) blocked = true;
                            else
                            {
                                using var next = new LocalInventory(Path.Combine(scope.Root, item.Path), item.Snapshot);
                                Walk(next, item.Path, depth + 1);
                            }
                        }
                        else
                        {
                            var hash = LocalInventory.HashAsync(scope.Root, item, "md5", n =>
                            {
                                Running.Wait(stop);
                                Interlocked.Add(ref Bytes, n);
                            }, stop).GetAwaiter().GetResult();
                            md5 = hash[4..];
                        }
                    }
                    catch (Exception e) when (!item.Directory && e is IOException or UnauthorizedAccessException)
                    {
                        blocked = true;
                    }
                }
                Add(new(item.Path, item.Directory, item.Size ?? 0, item.Snapshot?.WriteTime ?? 0, md5, blocked), false);
            }
            if (!dir.Unchanged()) throw new IOException();
        }
    }

    internal void Compare(Receipt receipt)
    {
        stop.ThrowIfCancellationRequested();
        // An omitted member is never evidence of deletion. Ancestor aliases taint descendants.
        using var registration = stop.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var merge = Command("""
            COMMIT;
            BEGIN;
            CREATE TEMP TABLE ambiguous(k TEXT PRIMARY KEY);
            INSERT INTO ambiguous SELECT k FROM observation GROUP BY k
              HAVING count(*)>count(distinct side) OR min(path)<>max(path) OR max(problem)=2 OR min(folder)<>max(folder);
            INSERT INTO finding(k,state,path,cloud,localBytes,cloudBytes)
              SELECT o.k, CASE WHEN a.k IS NOT NULL THEN 6 WHEN max(problem)=1 THEN 5
                WHEN max(side)=0 THEN 3 WHEN min(side)=1 THEN 4 WHEN min(folder)=1 THEN 7
                WHEN min(n)=max(n) AND min(md5)=max(md5) THEN 1 ELSE 2 END,
                min(path) FILTER(WHERE side=0), min(path) FILTER(WHERE side=1),
                min(n) FILTER(WHERE side=0),min(n) FILTER(WHERE side=1)
              FROM observation o LEFT JOIN ambiguous a USING(k) GROUP BY o.k;
            CREATE INDEX finding_keys ON finding(k);
            UPDATE finding SET state=6 WHERE id IN (SELECT f.id FROM ambiguous a CROSS JOIN finding f
              WHERE f.k >= a.k || '/' AND f.k < a.k || '0');
            CREATE INDEX by_state ON finding(state,id);
            """);
        merge.ExecuteNonQuery();
        stop.ThrowIfCancellationRequested();
        using var summary = Command("""
            UPDATE status SET note=(SELECT count(*) || ' paths    •    ' || coalesce(sum(state=1),0) ||
                ' matched    •    ' || coalesce(sum(localBytes),0) || ' local bytes    •    ' || $requests ||
                ' requests    •    ' || $remaining FROM finding);
            COMMIT;
            """);
        summary.Parameters.AddWithValue("$requests",receipt.Requests);
#if OFFLINE_INSPECTION
        summary.Parameters.AddWithValue("$remaining","offline");
#else
        summary.Parameters.AddWithValue("$remaining",receipt.Remaining + " left");
#endif
        summary.ExecuteNonQuery();
    }

    internal DataTable Page(int filter, string text, int offset)
    {
        using var q = Command("""
            SELECT state, path AS Local, cloud AS Cloud, localBytes AS [Local bytes], cloudBytes AS [Cloud bytes]
            FROM finding WHERE ($f=0 OR state=$f) AND ($p='' OR instr(upper(path),upper($p)) OR instr(upper(cloud),upper($p)))
            ORDER BY id LIMIT 100 OFFSET $offset
            """);
        q.Parameters.AddWithValue("$f", filter);
        q.Parameters.AddWithValue("$p", text);
        q.Parameters.AddWithValue("$offset", offset);
        using var r = q.ExecuteReader();
        var t = new DataTable();
        t.Load(r);
        t.Columns.Add("Result");
        foreach (DataRow row in t.Rows) row["Result"] = States[Convert.ToInt32(row[0])];
        t.Columns.RemoveAt(0);
        t.Columns["Result"]!.SetOrdinal(0);
        return t;
    }

    internal void Export(string path)
    {
        using var writer = new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None));
        writer.WriteLine(JsonSerializer.Serialize(new { Summary, CompleteInventory = false, StatusCodes = States }));
        using var query = Command("SELECT state,path,cloud,localBytes,cloudBytes FROM finding ORDER BY id");
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            object[] values = new object[5];
            reader.GetValues(values);
            writer.WriteLine(JsonSerializer.Serialize(values.Select(v => v is DBNull ? null : v)));
        }
    }

    public void Dispose()
    {
        insert.Dispose();
        db.Dispose();
        Running.Dispose();
    }
}
