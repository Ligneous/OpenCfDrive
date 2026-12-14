using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCfDrive.Core.Migration;

/// <summary>One scan per private connection. Append during scanning, then query or export.
/// The owner serializes operations and disposes the store on replacement or close.</summary>
public sealed class ReportStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly SqliteConnection _db = new("Data Source=;Pooling=False");
    private readonly SqliteCommand _append;
    private PreflightReport? _report;

    public ReportStore()
    {
        try
        {
            _db.Open();
            using var schema = _db.CreateCommand();
            schema.CommandText = """
                PRAGMA cache_size=-8192;
                PRAGMA max_page_count=262144;
                CREATE TABLE findings (id INTEGER PRIMARY KEY, category INTEGER, search TEXT, data TEXT);
                """;
            schema.ExecuteNonQuery();
            _append = _db.CreateCommand();
            _append.CommandText = "INSERT INTO findings(category,search,data) VALUES ($category,$search,$data)";
            _append.Parameters.Add("$category", SqliteType.Integer);
            _append.Parameters.Add("$search", SqliteType.Text);
            _append.Parameters.Add("$data", SqliteType.Text);
            _append.Transaction = _db.BeginTransaction();
            _append.Prepare();
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    public void Append(PreflightRow row)
    {
        if (_report != null) throw new InvalidOperationException();
        _append.Parameters[0].Value = (int)row.Finding;
        _append.Parameters[1].Value = string.Join('\n', row.LocalPath, row.RemotePath,
            row.Reason.Replace('-', ' '), row.Content.ToString(), row.Scope.ToString()).ToUpperInvariant();
        _append.Parameters[2].Value = JsonSerializer.Serialize(row, Json);
        _append.ExecuteNonQuery();
    }

    public void Finish(PreflightReport report)
    {
        if (_report != null) throw new InvalidOperationException();
        using (var batch = _append.Transaction!)
            batch.Commit();
        _append.Transaction = null;
        using var count = _db.CreateCommand();
        count.CommandText = "SELECT count(*) FROM findings";
        if ((long)count.ExecuteScalar()! != report.Entries)
            throw new InvalidOperationException("Report row count mismatch.");
        _report = report;
    }

    public sealed record Page(long Total, long Index, IReadOnlyList<PreflightRow> Rows);

    public Page Read(Finding? filter, string query, long page, int size = 50)
    {
        if (_report == null) throw new InvalidOperationException();
        if (size is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(size));
        using var command = _db.CreateCommand();
        const string where = " FROM findings WHERE ($all OR category=$value) AND ($query='' OR instr(search,$query)>0)";
        command.Parameters.AddWithValue("$all", filter == null);
        command.Parameters.AddWithValue("$value", (int)filter.GetValueOrDefault());
        var term = query.Trim().ToUpperInvariant();
        command.Parameters.AddWithValue("$query", term);
        command.CommandText = "SELECT count(*)" + where;
        var count = term.Length == 0
            ? filter.HasValue ? _report.Counts[filter.Value] : _report.Entries
            : (long)command.ExecuteScalar()!;
        page = Math.Clamp(page, 0, Math.Max(0, (count - 1) / size));
        command.CommandText = "SELECT data" + where + " ORDER BY id LIMIT $limit OFFSET $skip";
        command.Parameters.AddWithValue("$limit", size);
        command.Parameters.AddWithValue("$skip", page * size);
        using var reader = command.ExecuteReader();
        var rows = new List<PreflightRow>(size);
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<PreflightRow>(reader.GetString(0), Json)!);
        return new(count, page, rows);
    }

    public void ExportFile(string path) => Publish(path, Export);

    internal static void Publish(string path, Action<Stream> write)
    {
        var target = Path.GetFullPath(path);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException("Destination exists.");
        var pending = Path.Combine(Path.GetDirectoryName(target)!, $"{Guid.NewGuid():N}.partial");
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            write(file);
            file.Flush(flushToDisk: true);
        }
        // A failed write or a racing destination leaves only a clearly marked
        // partial file. Never remove or replace a path that may have changed.
        File.Move(pending, target, overwrite: false);
    }

    public void Export(Stream destination)
    {
        var r = _report ?? throw new InvalidOperationException();
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT data FROM findings ORDER BY id";
        using var reader = command.ExecuteReader();
        using var json = new Utf8JsonWriter(destination);
        json.WriteStartObject();
        json.WriteNumber("version", 1);
        json.WritePropertyName("summary");
        JsonSerializer.Serialize(json, new
        {
            r.Partial, r.Cancelled, r.Limited, r.IncompleteScopes, r.UnscannedDirectories,
            r.LocalComplete, r.RemoteComplete, r.LocalFiles, r.RemoteFiles, r.LocalDirectories,
            r.RemoteDirectories, r.LocalBytes, r.RemoteBytes, r.BytesHashed, r.MatchedFiles,
            r.MatchedBytes, r.ReusableBytes, r.UncertainLocalBytes, r.Entries, r.Counts
        }, Json);
        json.WriteStartArray("rows");
        while (reader.Read())
        {
            json.WriteRawValue(reader.GetString(0), skipInputValidation: false);
            if (json.BytesPending >= 65536) json.Flush();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
    }

    public void Dispose()
    {
        _append.Transaction?.Dispose();
        _append.Dispose();
        _db.Dispose();
    }
}
