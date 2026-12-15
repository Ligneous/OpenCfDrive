using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Storage;

// No production registration or execution entry. Only a host with an
// independently verified inventory and a native verifier can supply a session.
internal sealed record AdoptionEntry(string Path, LocalInventory.Stamp Stamp, string Digest,
    DateTimeOffset? Modified, bool Directory);
internal sealed record AdoptionPlan(string RootId, string Scope, AdoptionEntry[] Entries, int Excluded)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string Approval => SqliteMetadataStore.Evidence(this);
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

    internal static async Task<(AdoptionPlan Plan, PreflightReport Preview)> PreviewAdoptionAsync(
        string root, string scope, IRemoteInventory remote, CancellationToken token)
    {
        var identity = CloudPlaceholderService.RootIdentity(root) ?? throw new IOException("Unknown root.");
        var report = await MigrationPreflight.ScanAsync(root, remote, previewLimit: 4096, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (report.Partial || report.PreviewTruncated || identity != CloudPlaceholderService.RootIdentity(root)
            || string.IsNullOrWhiteSpace(scope)) throw new InvalidDataException("Incomplete adoption inventory.");

        var entries = new List<AdoptionEntry>();
        foreach (var row in report.Rows)
        {
            if (row.Scope != ScopeEvidence.Complete || row.LocalPath == null || row.LocalPath != row.RemotePath ||
                row.LocalStamp is not { } stamp || stamp.Id == 0) continue;
            if (row.Finding == Finding.Directory)
                entries.Add(new(row.LocalPath, stamp, "", null, true));
            else if (row.Finding == Finding.Identical && row.Content == ContentEvidence.Match &&
                FileVersions.SameHash(row.LocalHash, row.RemoteHash) == true)
                entries.Add(new(row.LocalPath, stamp, row.LocalHash!, row.RemoteModified, false));
        }
        // Record paired folders after their files. Never convert or remove a folder.
        var ordered = entries.OrderBy(x => x.Directory).ThenBy(x => x.Path, StringComparer.Ordinal).ToArray();
        return (new(identity, scope, ordered, report.Rows.Count - entries.Count), report);
    }

    internal void SaveAdoption(AdoptionPlan plan, string approval)
    {
        if (plan.Approval != approval || Count() != 0 || PendingHold() != null || GetPendingChanges().Count != 0)
            throw new InvalidOperationException("A fresh adoption journal and exact approval are required.");
        using var db = OpenGuard();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE Adoption(Approval TEXT PRIMARY KEY, Document TEXT NOT NULL);
            CREATE TABLE AdoptionItem(Ordinal INTEGER PRIMARY KEY, Phase INTEGER NOT NULL, Failure TEXT);
            INSERT INTO Adoption VALUES($key,$document);
            """;
        cmd.Parameters.AddWithValue("$key", approval);
        cmd.Parameters.AddWithValue("$document", JsonSerializer.Serialize(plan));
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO AdoptionItem VALUES($n,0,NULL)";
        var index = cmd.Parameters.Add("$n", SqliteType.Integer);
        for (var i = 0; i < plan.Entries.Length; i++)
        {
            index.Value = i;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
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
        Action<AdoptionProgress>? progress, CancellationToken token)
    {
        using var lease = new FileStream(DbPath + ".adoption-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var db = OpenGuard();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Document FROM Adoption WHERE Approval=$approval";
        cmd.Parameters.AddWithValue("$approval", approval);
        var plan = JsonSerializer.Deserialize<AdoptionPlan>((string?)cmd.ExecuteScalar() ?? throw ChangedPlan())!;
        bool Current() => target.Scope == plan.Scope && CloudPlaceholderService.RootIdentity(root) == plan.RootId;
        if (approval != plan.Approval || !Current() || PendingHold() != null || GetPendingChanges().Count != 0)
            throw ChangedPlan();

        if (plan.Entries.Length > 4096) throw ChangedPlan();
        var status = new AdoptionProgress(0, 0, 0, 0, false);
        var index = cmd.Parameters.Add("$n", SqliteType.Integer);
        for (var i = 0; i < plan.Entries.Length; i++)
        {
            if (token.IsCancellationRequested) return status with { Cancelled = true };
            if (!Current()) throw ChangedPlan();
            var entry = plan.Entries[i];
            index.Value = i;
            cmd.CommandText = "SELECT Phase FROM AdoptionItem WHERE Ordinal=$n";
            var phase = (AdoptionPhase)checked((int)(long)(cmd.ExecuteScalar() ?? throw ChangedPlan()));
            if (!Enum.IsDefined(phase)) throw ChangedPlan();
            if (entry.Path.Split('/').Any(p => !MigrationPreflight.ValidName(p) || p is "." or "..")) throw ChangedPlan();
            var key = entry.Path + (entry.Directory ? "/" : "");
            var path = Path.GetFullPath(Path.Combine(root, entry.Path));
            var id = unchecked((long)entry.Stamp.Id);
            var size = entry.Directory ? 0 : entry.Stamp.Size;
            try
            {
                if (!await CurrentRemoteAsync(target.Inventory, entry, token) || !Current())
                    throw new IOException("Stale scope or remote.");
                async Task Arm()
                {
                    // Hashing a large object can outlive the first listing.
                    if (!await CurrentRemoteAsync(target.Inventory, entry, token)) throw new IOException("Drift.");
                    token.ThrowIfCancellationRequested();
                    if (!Current()) throw ChangedPlan();
                    if (phase != AdoptionPhase.Planned) return;
                    cmd.CommandText = "UPDATE AdoptionItem SET Phase=1 WHERE Ordinal=$n AND Phase=0";
                    if (cmd.ExecuteNonQuery() != 1) throw ChangedPlan();
                }
                using var held = await target.VerifyAsync(entry, phase, Arm, token);
                if (!Current() || !await CurrentRemoteAsync(target.Inventory, entry, token)) throw new IOException("Drift.");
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
