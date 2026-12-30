using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Storage;

// No production registration or execution entry. Only a host with an
// independently verified inventory and a native verifier can supply a session.
internal sealed record AdoptionEntry(string Path, LocalInventory.Stamp Stamp, string Digest,
    DateTimeOffset? Modified, bool Directory);
internal sealed record AdoptionHeader(string RootId, string Scope, string? Revision, int Count, int Excluded);
internal sealed record AdoptionPlan(AdoptionHeader Header, string Approval)
{
    internal string RootId => Header.RootId;
    internal int Excluded => Header.Excluded;
}

// Opt in only with an authoritative, non-reusable whole-tree revision.
// It must cover account, mount, names, directory membership and object versions.
// A TTL, an object ETag, and a second listing are insufficient.
internal interface IRevisionInventory : IRemoteInventory
{
    string Revision { get; }
}

internal enum AdoptionPhase { Planned, Started, Committed }
internal sealed record AdoptionProgress(int Processed, int Verified, int Failed, long VerifiedBytes,
    bool Cancelled, string? Item = null, string? Error = null);

internal interface IAdoptionTarget
{
    string Scope { get; }
    IRemoteInventory Inventory { get; }
    // Hold the verified object until the database transaction finishes.
    Task<IDisposable> VerifyAsync(AdoptionEntry entry, AdoptionPhase phase, Func<Task> arm, CancellationToken token);
}

public sealed partial class SqliteMetadataStore
{
    internal TimeSpan AdoptionWriteTime { get; private set; }

    // The preview is capped for display only. The journal owns all selection and exclusion evidence.
    internal async Task<(AdoptionPlan Plan, PreflightReport Preview)> PreviewAdoptionAsync(
        string root, string scope, IRemoteInventory remote, CancellationToken token,
        Action<PreflightRow>? reportRow = null, IProgress<ScanProgress>? progress = null,
        Func<string, bool>? includeFile = null)
    {
        var identity = CloudPlaceholderService.RootIdentity(root) ?? throw new IOException("Unknown root.");
        if (string.IsNullOrWhiteSpace(scope) || Count() != 0 || PendingHold() != null || GetPendingChanges().Count != 0)
            throw ChangedPlan();
        using var owner = OwnRoot(root);
        using var witness = AcquireAdoption();
        var revision = (remote as IRevisionInventory)?.Revision;
        using var db = OpenGuard();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE Adoption(Approval TEXT PRIMARY KEY, Document TEXT NOT NULL, Approved INTEGER NOT NULL);
            CREATE TABLE EvidenceRow(Id INTEGER PRIMARY KEY, Path TEXT, Folder INTEGER, Data TEXT, Finding TEXT NOT NULL);
            CREATE UNIQUE INDEX EvidencePath ON EvidenceRow(Path);
            CREATE TABLE AdoptionItem(Ordinal INTEGER PRIMARY KEY, Source INTEGER UNIQUE, Phase INTEGER NOT NULL, Failure TEXT);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO EvidenceRow(Path,Folder,Data,Finding) VALUES($p,$f,$data,$finding)";
        var path = cmd.Parameters.Add("$p", SqliteType.Text);
        var folder = cmd.Parameters.Add("$f", SqliteType.Integer);
        var data = cmd.Parameters.Add("$data", SqliteType.Text);
        var finding = cmd.Parameters.Add("$finding", SqliteType.Text);
        var count = 0;
        var sample = remote as Backends.ProtectedSample;
        if (sample != null && (scope != sample.Scope || includeFile != null)) throw ChangedPlan();
        void Append(PreflightRow row)
        {
            reportRow?.Invoke(row);
            AdoptionEntry? entry = null;
            if (row.Scope == ScopeEvidence.Complete && row.LocalPath != null && row.LocalPath == row.RemotePath &&
                row.LocalStamp is { Id: not 0 } stamp)
            {
                if (row.Finding == Finding.Directory)
                    entry = new(row.LocalPath, stamp, "", null, true);
                else if (row.Finding == Finding.Identical && row.Content == ContentEvidence.Match &&
                    FileVersions.SameHash(row.LocalHash, row.RemoteHash) == true)
                    entry = new(row.LocalPath, stamp, row.LocalHash!, row.RemoteModified, false);
            }
            if (sample != null)
                entry = sample.Select(row) ? new(row.LocalPath!, row.LocalStamp!.Value, row.LocalHash!,
                    row.RemoteModified, false) : null;
            // Selection can only narrow the eligible set. Keep ancestor evidence
            // and the full finding even for explicitly declined files.
            if (entry is { Directory: false } && includeFile != null && !includeFile(entry.Path))
                entry = null;
            if (entry != null) count = checked(count + 1);
            path.Value = (object?)entry?.Path ?? DBNull.Value;
            folder.Value = entry?.Directory == true ? 1 : 0;
            data.Value = entry == null ? DBNull.Value : JsonSerializer.Serialize(entry);
            finding.Value = JsonSerializer.Serialize(row);
            cmd.ExecuteNonQuery();
        }

        var report = await MigrationPreflight.ScanAsync(root, remote, Append, progress, 50, token);
        token.ThrowIfCancellationRequested();
        // A protected sample must retain an explicit gap in the seal. Both
        // handoff and activation reject any plan that has exclusions.
        var usable = sample == null ? !report.Partial :
            count == 1 && report.Entries > count && !report.RemoteComplete && report.LocalComplete &&
            !report.Cancelled && !report.Limited && report.IncompleteScopes == 1 &&
            report.UnscannedDirectories == 0 && report.Counts[Finding.Conflict] == 0;
        if (!usable || identity != CloudPlaceholderService.RootIdentity(root) ||
            revision != (remote as IRevisionInventory)?.Revision || revision == "")
            throw new InvalidDataException("Incomplete adoption inventory.");
        cmd.CommandText = """
            INSERT INTO AdoptionItem SELECT row_number() OVER (ORDER BY Folder, Path)-1,Id,0,NULL
            FROM EvidenceRow WHERE Data IS NOT NULL;
            """;
        if (cmd.ExecuteNonQuery() != count) throw ChangedPlan();
        var header = new AdoptionHeader(identity, scope, revision, count, checked((int)report.Entries - count));
        var approval = Seal(cmd, header, token);
        cmd.CommandText = "INSERT INTO Adoption VALUES($key,$document,0)";
        cmd.Parameters.AddWithValue("$key", approval);
        cmd.Parameters.AddWithValue("$document", JsonSerializer.Serialize(header));
        cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return (new(header, approval), report);
    }

    private static string Seal(SqliteCommand cmd, AdoptionHeader header, CancellationToken token = default)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(header));
        cmd.CommandText = """
            SELECT e.Id,e.Path,e.Data,e.Finding,a.Ordinal FROM EvidenceRow e
            LEFT JOIN AdoptionItem a ON a.Source=e.Id ORDER BY e.Id
            """;
        using var reader = cmd.ExecuteReader();
        var total = 0;
        var selected = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(4)) selected++;
            var fields = new object[5];
            reader.GetValues(fields);
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(fields));
            total++;
        }
        if (selected != header.Count || total - selected != header.Excluded) throw ChangedPlan();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal void SaveAdoption(AdoptionPlan plan, string approval)
    {
        if (plan.Approval != approval || Count() != 0 || PendingHold() != null || GetPendingChanges().Count != 0)
            throw ChangedPlan();
        using var lease = AcquireAdoption();
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        if (Seal(cmd, plan.Header) != approval) throw ChangedPlan();
        WriteOwner(approval);
        cmd.CommandText = "UPDATE Adoption SET Approved=1 WHERE Approval=$key AND Approved=0";
        cmd.Parameters.AddWithValue("$key", approval);
        if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
    }

    // The desktop rehearsal reads the same approved pages but cannot issue receipts.
    internal IEnumerable<AdoptionEntry> ReviewSelection(AdoptionPlan plan)
    {
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        if (Seal(cmd, plan.Header) != plan.Approval) throw ChangedPlan();
        cmd.CommandText = "SELECT count(*) FROM Adoption WHERE Approval=$key AND Approved=1";
        cmd.Parameters.AddWithValue("$key", plan.Approval);
        if ((long)cmd.ExecuteScalar()! != 1) throw ChangedPlan();
        for (var i = 0; i < plan.Header.Count; i += AdoptionPageSize)
        {
            var page = ReadPage(db, i);
            if (page.Count != Math.Min(AdoptionPageSize, plan.Header.Count - i)) throw ChangedPlan();
            foreach (var row in page) yield return row.Item;
        }
    }

#if ADOPTION_FIXTURE
    internal LocalInventory.Stamp AdoptedFileStamp(string key)
    {
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Data FROM EvidenceRow WHERE Path=$p AND Folder=0";
        cmd.Parameters.AddWithValue("$p", key);
        var entry = JsonSerializer.Deserialize<AdoptionEntry>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan());
        return entry is { Directory: false } && entry.Path == key ? entry.Stamp : throw ChangedPlan();
    }
#endif

    internal AdoptionEntry FolderEvidence(string relative)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Data FROM EvidenceRow WHERE Path=$p AND Folder=1";
        cmd.Parameters.AddWithValue("$p", relative);
        var entry = JsonSerializer.Deserialize<AdoptionEntry>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan());
        return entry is { Directory: true } && entry.Path == relative ? entry : throw ChangedPlan();
    }

    internal const int AdoptionPageSize = 128;
    private static List<(AdoptionEntry Item, AdoptionPhase Phase)> ReadPage(SqliteConnection db, int start)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT a.Ordinal,e.Data,a.Phase FROM AdoptionItem a JOIN EvidenceRow e ON e.Id=a.Source
            WHERE a.Ordinal >= $start ORDER BY a.Ordinal LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$start", start);
        cmd.Parameters.AddWithValue("$limit", AdoptionPageSize);
        using var reader = cmd.ExecuteReader();
        var page = new List<(AdoptionEntry, AdoptionPhase)>();
        while (reader.Read())
        {
            if (reader.GetInt64(0) != start + page.Count) throw ChangedPlan();
            page.Add((JsonSerializer.Deserialize<AdoptionEntry>(reader.GetString(1)) ?? throw ChangedPlan(),
                (AdoptionPhase)checked((int)reader.GetInt64(2))));
        }
        return page;
    }

    private static async Task<bool> CurrentRemoteAsync(IRemoteInventory remote, AdoptionEntry entry,
        CancellationToken token)
    {
        var folder = "";
        var parts = entry.Path.Split('/');
        foreach (var part in parts)
        {
            if (!MigrationPreflight.ValidName(part) || part is "." or "..") return false;
            var listing = await remote.ListAsync(folder, token);
            if (!listing.Complete || listing.ObservationOnly || listing.LimitReached ||
                listing.Items.Count > MigrationPreflight.DirectoryLimit) return false;
            var prefix = folder.Length == 0 ? "" : folder + "/";
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            folder = folder.Length == 0 ? part : folder + "/" + part;
            CloudItem? item = null;
            foreach (var sibling in listing.Items)
            {
                if (!MigrationPreflight.ValidName(sibling.Name) || sibling.Path != prefix + sibling.Name ||
                    !names.Add(sibling.Name.Normalize())) return false;
                if (!string.Equals(sibling.Name.TrimEnd(' ', '.').Normalize(), part.Normalize(),
                        StringComparison.OrdinalIgnoreCase)) continue;
                if (item != null || sibling.Path != folder || sibling.Name != part) return false;
                item = sibling;
            }
            if (item == null || item.IsDirectory != (folder != entry.Path || entry.Directory)) return false;
            if (!item.IsDirectory && (item.Size != entry.Stamp.Size || item.ModifiedTime != entry.Modified ||
                FileVersions.SameHash(item.Hash, entry.Digest) != true)) return false;
        }
        return true;
    }

    internal async Task<AdoptionProgress> AdoptAsync(string root, string approval, IAdoptionTarget target,
        Action<AdoptionProgress>? progress, CancellationToken token, FileStream? reviewLease = null)
    {
        using var ownership = reviewLease == null ? OwnRoot(root) : null;
        Owner(approval);
        if (GetConfig("AdoptionActivated") != "" || GetConfig("SelectionRetiring") != "" || GetConfig("SelectionActive") != "") throw ChangedPlan();
        using var lease = reviewLease == null ? AcquireAdoption() : null;
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Document FROM Adoption WHERE Approval=$approval AND Approved=1";
        cmd.Parameters.AddWithValue("$approval", approval);
        var plan = JsonSerializer.Deserialize<AdoptionHeader>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan())!;
        bool Current() => target.Scope == plan.Scope && CloudPlaceholderService.RootIdentity(root) == plan.RootId;
        if (target.Inventory is Backends.ProtectedSample selection &&
            (plan.Scope != selection.Scope || plan.Excluded <= 0 || plan.Count != 1 || plan.Revision != null))
            throw ChangedPlan();
        Task<bool> Fresh(AdoptionEntry item) => target.Inventory is Backends.ProtectedSample sample
            ? sample.Recheck(item, token) : plan.Revision == null
            ? CurrentRemoteAsync(target.Inventory, item, token)
            : Task.FromResult((target.Inventory as IRevisionInventory)?.Revision == plan.Revision);
        if (approval != Seal(cmd, plan, token) || !Current() || PendingHold() != null || GetPendingChanges().Count != 0)
            throw ChangedPlan();

        var page = new List<(AdoptionEntry Item, AdoptionPhase Phase)>();
        var status = new AdoptionProgress(0, 0, 0, 0, false);
        var index = cmd.Parameters.Add("$n", SqliteType.Integer);
        for (var i = 0; i < plan.Count; i++)
        {
            if (token.IsCancellationRequested) return status with { Cancelled = true };
            if (!Current()) throw ChangedPlan();
            if (i % AdoptionPageSize == 0) page = ReadPage(db, i);
            var (entry, phase) = page[i % AdoptionPageSize];
            index.Value = i;
            if (!Enum.IsDefined(phase) || (reviewLease != null && phase != AdoptionPhase.Committed)) throw ChangedPlan();
            if (entry.Path.Split('/').Any(p => !MigrationPreflight.ValidName(p) || p is "." or "..")) throw ChangedPlan();
            var key = entry.Path + (entry.Directory ? "/" : "");
            var path = Path.GetFullPath(Path.Combine(root, entry.Path));
            var id = unchecked((long)entry.Stamp.Id);
            var size = entry.Directory ? 0 : entry.Stamp.Size;
            try
            {
                if (!await Fresh(entry) || !Current())
                    throw new IOException("Stale scope or remote.");
                async Task Arm()
                {
                    // Hashing a large object can outlive the first listing.
                    if (!await Fresh(entry)) throw new IOException("Drift.");
                    token.ThrowIfCancellationRequested();
                    if (!Current()) throw ChangedPlan();
                    if (reviewLease != null) throw ChangedPlan();
                    if (phase != AdoptionPhase.Planned) return;
                    cmd.CommandText = "UPDATE AdoptionItem SET Phase=1 WHERE Ordinal=$n AND Phase=0";
                    if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
                }
                using var held = await target.VerifyAsync(entry, phase, Arm, token);
                if (!Current() || !await Fresh(entry)) throw new IOException("Drift.");
                token.ThrowIfCancellationRequested();
                var write = DateTime.FromFileTimeUtc(entry.Stamp.WriteTime);
                bool Matches(FileRecord? saved) => saved != null && saved.InSync &&
                    saved.LocalPath == path && saved.FileIdentity == key && saved.FileId == id &&
                    saved.Size == size && saved.IsDirectory == entry.Directory &&
                    saved.ModifiedUtc == entry.Modified?.UtcDateTime.ToString("O") &&
                    (entry.Directory || (saved.IsHydrated && saved.IsPlaceholder && saved.Hash == entry.Digest &&
                        saved.LocalSize == size && saved.LocalWriteUtc == write));

                var began = Stopwatch.GetTimestamp();
                using var tx = db.BeginTransaction();
                using var update = db.CreateCommand();
                update.Transaction = tx;
                update.CommandText = "SELECT COUNT(*) FROM Files WHERE RemotePath=$path OR LocalPath=$local OR FileId=$id";
                update.Parameters.AddWithValue("$path", key);
                update.Parameters.AddWithValue("$local", path);
                update.Parameters.AddWithValue("$id", id);
                var done = phase == AdoptionPhase.Committed;
                if ((long)update.ExecuteScalar()! != (done ? 1 : 0)) throw ChangedPlan();
                if (!done)
                {
                    using var writeRow = db.CreateCommand();
                    writeRow.Transaction = tx;
                    WriteRows(writeRow, [new(key, path, key, id, !entry.Directory, entry.Directory, size,
                        entry.Modified, true, size, write, entry.Directory ? null : entry.Digest)]);
                    update.CommandText = "UPDATE Files SET IsHydrated=1 WHERE RemotePath=$path AND IsDirectory=0";
                    update.ExecuteNonQuery();
                }
                update.CommandText = "SELECT * FROM Files WHERE RemotePath=$path";
                using (var reader = update.ExecuteReader())
                    if (!reader.Read() || !Matches(FileRecord.FromReader(reader))) throw ChangedPlan();
                update.CommandText = "UPDATE AdoptionItem SET Phase=2,Failure=NULL WHERE Ordinal=$n AND Phase=$phase";
                update.Parameters.AddWithValue("$n", i);
                update.Parameters.AddWithValue("$phase", done ? 2 : 1);
                if (update.ExecuteNonQuery() != 1 || !Current()) throw ChangedPlan();
                if (!done)
                    Append(update, $"adopt/{i}", Control.ActivityKind.Adopt, ActivityState.Succeeded, key,
                        size: size, transferred: 0, backend: "adoption", scope: Evidence(new { plan.RootId, plan.Scope }));
                tx.Commit();
                AdoptionWriteTime += Stopwatch.GetElapsedTime(began);
                status = status with { Processed = i + 1, Verified = status.Verified + 1,
                    VerifiedBytes = checked(status.VerifiedBytes + size), Item = entry.Path, Error = null };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return status with { Cancelled = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException
                or HttpRequestException or InvalidDataException)
            {
                if (reviewLease != null) throw;
                var reason = ex.GetType().Name;
                cmd.CommandText = "UPDATE AdoptionItem SET Failure=$reason WHERE Ordinal=$n";
                if (!cmd.Parameters.Contains("$reason")) cmd.Parameters.Add("$reason", SqliteType.Text);
                cmd.Parameters["$reason"].Value = reason;
                cmd.ExecuteNonQuery();
                status = status with { Processed = i + 1, Failed = status.Failed + 1, Item = entry.Path, Error = reason };
            }
            progress?.Invoke(status);
        }
        return status;
    }
}
