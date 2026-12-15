using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OpenCfDrive.Core.Storage;

public sealed partial class SqliteMetadataStore
{
    internal bool BindEvidence(string key, string value)
    {
        using var db = OpenGuard();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO Config(Key,Value) VALUES($key,$value);
            SELECT Value FROM Config WHERE Key=$key;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        return Equals(command.ExecuteScalar(), value);
    }

    internal static string Evidence<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private const string Generation = "GuardGeneration";
    public string? ExpectedGeneration { get; private set; }

    internal bool StillCurrent(string? expected) => expected == null ||
        (Present(_dbPath) && File.ReadAllText(_dbPath + ".generation") == expected && GetConfig(Generation) == expected);

    private static bool Present(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Redirected state location.");
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // An independent generation survives loss or replacement of the main
    // database. Never create a new database to diagnose a missing one.
    private static string? VerifyGeneration(string path)
    {
        var witness = path + ".generation";
        var recorded = Present(witness);
        if (!Present(path))
        {
            if (recorded || Present(path + "-wal") || Present(path + "-journal") || Present(path + "-shm"))
                throw new IOException("The original journal is missing.");
            return null;
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('Files','Config','PendingChanges');
            """;
        if ((long)command.ExecuteScalar()! != 3) throw new IOException("Incomplete journal.");
        command.CommandText = "SELECT Value FROM Config WHERE Key=$key;";
        command.Parameters.AddWithValue("$key", Generation);
        var generation = command.ExecuteScalar() as string;
        if (!recorded && generation == null) return "legacy";
        if (!recorded || !Guid.TryParseExact(generation, "N", out _) ||
            File.ReadAllText(witness) != generation) throw new IOException("Journal generation mismatch.");
        return generation;
    }

    public static SqliteMetadataStore OpenPrimary(string path, string fallback, Func<bool> safeFirstUse)
    {
        if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase)
            || Present(fallback) || Present(fallback + ".generation"))
            throw new IOException("Ambiguous state location.");
        if (HasAdoption(path)) throw new IOException("Adoption requires a separate startup review.");
        var prior = VerifyGeneration(path);
        if (prior == null && !safeFirstUse()) throw new IOException("Missing state for an existing drive.");
        var store = new SqliteMetadataStore(path);
        store.Initialize();
        if (prior is null or "legacy")
        {
            var id = Guid.NewGuid().ToString("N");
            if (!store.BindEvidence(Generation, id)) throw new IOException("Concurrent journal initialization.");
            using var stream = new FileStream(path + ".generation", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(System.Text.Encoding.ASCII.GetBytes(id));
            stream.Flush(flushToDisk: true);
        }
        store.ExpectedGeneration = store.GetConfig(Generation);
        if (VerifyGeneration(path) != store.ExpectedGeneration || store.ExpectedGeneration == null)
            throw new IOException("Changed journal.");
        return store;
    }

    public static bool MayChangeDrive(string path, string fallback)
    {
        try
        {
            return !HasAdoption(path) && !Present(fallback) && !Present(fallback + ".generation") &&
                (VerifyGeneration(path) == null || CanDiscardState(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    public static void DiscardSettled(string path)
    {
        if (HasAdoption(path) || VerifyGeneration(path) == null || !CanDiscardState(path))
            throw new IOException("Cannot discard unverified or pending state.");
        Delete(path);
        File.Delete(path + ".generation");
    }
}
