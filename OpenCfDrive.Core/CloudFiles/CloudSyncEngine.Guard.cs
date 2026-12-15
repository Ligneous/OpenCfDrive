using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

public sealed partial class CloudSyncEngine
{
    private string? _boundRoot;
    private string? _configStamp;
    public string? ManagedConfigPath { private get; init; }
    public string? ExpectedGeneration { private get; init; }

    private string ConfigStamp() => ConfigStamp(ManagedConfigPath);

    internal static string ConfigStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "unmanaged";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string ScopeDigest(string identity, string root, string remote) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            identity + "\0" + Path.GetFullPath(root).ToUpperInvariant() + "\0" + remote)));

    private FileStream ExclusivePlan() =>
        new(_store.DbPath + ".plan-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private readonly HashSet<long> _replayed = [];
    internal RiskLimits? ReviewPolicy { get; init; }

    private sealed class RemovalRefusedException() : IOException("Remote deletion refused. The server copy was retained.");

    private sealed class SyncHeldException(Exception? cause = null)
        : IOException("Synchronization paused. Reconcile the pending operation before continuing.", cause);

    internal void BindExecutionRoot()
    {
        _boundRoot = null;
        if (_adoptionLease == null && SqliteMetadataStore.HasAdoption(_store.DbPath)) throw new SyncHeldException();
        var identity = CloudPlaceholderService.RootIdentity(_syncRootPath) ?? throw new SyncHeldException();
        var scope = ScopeDigest(identity, _syncRootPath, _remote);
        if (!_store.BindScope(scope)) throw new SyncHeldException();
        _configStamp = ConfigStamp();
        if (!_store.BindEvidence("GuardConfig", _configStamp)) throw new SyncHeldException();
        _boundRoot = identity;
    }

    private static bool KnownPath(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new SyncHeldException();
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private bool RootCurrent() => _boundRoot != null && _store.StillCurrent(ExpectedGeneration) &&
        CloudPlaceholderService.RootIdentity(_syncRootPath) == _boundRoot && ConfigStamp() == _configStamp;

    private void RequireHealthyScope()
    {
        if (!RootCurrent() || _store.PendingHold() != null) throw new SyncHeldException();
    }

    internal void LoadPendingOperations()
    {
        foreach (var row in _store.GetPendingChanges()) _replayed.Add(row.Id);
        _changes.LoadJournal();
    }

    internal static bool OutsideRoot(string relative) =>
        relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative);

    private bool ConfirmAbsent(string relative)
    {
        // File.Exists also returns false on permission and device errors.
        if (!RootCurrent() || !relative.Split('/').All(Migration.MigrationPreflight.ValidName)) return false;
        try
        {
            var current = _syncRootPath;
            foreach (var segment in relative.Split('/'))
            {
                current = Path.Combine(current, segment);
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.Directory) == 0 ||
                    (attrs & FileAttributes.ReparsePoint) != 0 && !_placeholders.QueryState(current).IsPlaceholder)
                    return false;
            }
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return RootCurrent();
        }
    }

    private static bool SameRow(FileRecord row, FileRecord? current) =>
        current != null && current.Id == row.Id && current.FileId == row.FileId &&
        current.LocalPath == row.LocalPath && current.RemotePath == row.RemotePath &&
        current.FileIdentity == row.FileIdentity && current.Size == row.Size &&
        current.ModifiedUtc == row.ModifiedUtc && current.Hash == row.Hash &&
        current.IsDirectory == row.IsDirectory && current.InSync == row.InSync;

    // Check all planned deletions together before dropping redundant child
    // events. Then re-reserve each real step under a SQLite write transaction.
    private void CheckPlan(LocalChangePlan plan)
    {
        if (plan.Deletes.Count == 0 && plan.Moves.Count == 0) return;
        var records = new Dictionary<long, FileRecord>();
        var faults = RiskReason.None;
        var replacements = 0;
        void Include(string path)
        {
            var relative = path.TrimEnd('/');
            if (relative.Length == 0 || !relative.Split('/').All(Migration.MigrationPreflight.ValidName))
                throw new SyncHeldException();
            if (_store.GetByRemotePath(relative) is { } row) records[row.Id] = row;
            foreach (var child in _store.GetTree(relative)) records[child.Id] = child;
        }
        foreach (var delete in plan.Deletes)
            if (!IsServerDelete(delete.RemotePath)) Include(delete.RemotePath);
        foreach (var move in plan.Moves)
        {
            var target = RelativeOf(move.NewLocalPath);
            if (OutsideRoot(target))
                Include(move.RemotePath);
            else if (!LocalChanges.Same(move.OldLocalPath, move.NewLocalPath) &&
                // An untracked editor temporary file goes through UploadAsync,
                // including its normal conflict and version checks.
                (_store.GetByLocalPath(move.OldLocalPath) != null || _store.GetTree(move.RemotePath).Count != 0) &&
                _store.GetByLocalPath(move.NewLocalPath) is { } destination)
            {
                // A known collision needs a preservation plan, not an overwrite.
                faults |= RiskReason.UnprotectedChanges;
                records[destination.Id] = destination;
                replacements++;
            }
        }
        if (records.Count == 0) return;
        var baseline = _store.TrackedCount();
        if (!RootCurrent()) faults |= RiskReason.RootUnverified;
        long bytes = 0;
        foreach (var record in records.Values)
        {
            if (record.Size < 0) faults |= RiskReason.IncompleteInventory;
            try { bytes = checked(bytes + record.Size); }
            catch (OverflowException) { faults |= RiskReason.InvalidInput; }
        }
        var proposed = new Impact(records.Count - replacements, replacements, 0, 0, bytes);
        var check = _store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, proposed, baseline,
            faults, ReviewPolicy, DateTimeOffset.UtcNow, preview: true,
            filesAtRisk: records.Values.Count(r => !r.IsDirectory),
            plan: new(records.Values, plan.Deletes.SelectMany(d => d.From).Concat(plan.Moves.SelectMany(m => m.From))
                .Select(c => c.JournalId)));
        if (check.State != GuardState.Executing)
        {
            ReportProblem("Pending operations require review.");
            throw new SyncHeldException();
        }
    }

    // Charge an attempted application, never claim it deleted bytes. A retry
    // is a fresh exposure even if the prior attempt preserved a conflict.
    private void CheckIncoming(DirectoryDiff diff)
    {
        var records = new Dictionary<long, FileRecord>();
        foreach (var row in diff.Deleted)
        {
            records.Add(row.Id, row);
            if (row.IsDirectory)
                foreach (var child in _store.GetTree(row.RemotePath))
                    records.TryAdd(child.Id, child);
        }
        var deletes = records.Count;
        foreach (var change in diff.Changed) records.Add(change.Record.Id, change.Record);
        long bytes = 0;
        foreach (var row in records.Values)
        {
            if (row.Size < 0 || !LocalChanges.Same(row.LocalPath, LocalPathOf(row.RemotePath)) ||
                !SameRow(row, _store.GetByRemotePath(row.RemotePath))) throw InconsistentListing();
            bytes = checked(bytes + row.Size);
        }
        var check = _store.ReserveImpact(GuardDirection.Incoming, GuardSource.Sync,
            new Impact(deletes, diff.Changed.Count, 0, 0, bytes), _store.TrackedCount(),
            RootCurrent() ? RiskReason.None : RiskReason.RootUnverified, ReviewPolicy,
            DateTimeOffset.UtcNow, chargeAttempt: true);
        if (check.State != GuardState.Attempted) throw new SyncHeldException();
    }

    private (List<string> Files, List<string> Folders) InspectSubtree(string root)
    {
        var files = new List<string>();
        var folders = new List<string>();
        var pending = new Stack<string>();
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 && !_placeholders.QueryState(root).IsPlaceholder)
            throw InconsistentListing();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attrs = File.GetAttributes(path);
                bool directory = (attrs & FileAttributes.Directory) != 0;
                if (_store.GetByLocalPath(path) is not { } row || row.IsDirectory != directory ||
                    row.RemotePath != RelativeOf(path) + (directory ? "/" : "") ||
                    ((attrs & FileAttributes.ReparsePoint) != 0 && !_placeholders.QueryState(path).IsPlaceholder))
                    throw InconsistentListing();
                if (directory)
                {
                    pending.Push(path);
                    folders.Add(path);
                }
                else files.Add(path);
            }
        }
        folders.Reverse();
        return (files, folders);
    }

    // Keep cloud enumeration one folder at a time. Visit only known
    // descendants, and stop on any unplanned item or unreliable reply.
    private async Task<bool> OnlyKnownEmptyFoldersAsync(string relative, HashSet<string> expected)
    {
        var pending = new Stack<string>();
        pending.Push(relative);
        while (pending.TryPop(out var directory))
        {
            var children = await _rc!.ListDirectoryAsync(_remote, directory,
                new Services.ListingOptions(WithTimes: false)).ConfigureAwait(false);
            foreach (var child in children)
            {
                if (!child.IsDirectory || !expected.Remove(child.Path[(relative.Length + 1)..])) return false;
                pending.Push(child.Path);
            }
        }
        if (expected.Count != 0) throw InconsistentListing();
        return true;
    }

    private async Task CheckMoveDestinationAsync(string source, string target)
    {
        RequireHealthyScope();
        var path = target.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        try
        {
            var items = await _rc!.ListDirectoryAsync(_remote, slash < 0 ? "" : path[..slash],
                new Services.ListingOptions(WithTimes: false)).ConfigureAwait(false);
            if (items.Any(i => i.Path != source.TrimEnd('/') &&
                string.Equals(i.Path.Normalize(), path.Normalize(), StringComparison.OrdinalIgnoreCase)))
                throw new SyncHeldException();
            RequireHealthyScope();
        }
        catch (Exception error) { throw new SyncHeldException(error); }
    }

    private async Task PropagateDeletionAsync(string remotePath, IReadOnlyList<LocalChange> from, bool moveOut)
    {
        if (IsServerDelete(remotePath)) return;
        var relative = remotePath.TrimEnd('/');
        if (relative.Length == 0 || !relative.Split('/').All(Migration.MigrationPreflight.ValidName))
            throw new SyncHeldException();

        using var lease = ExclusivePlan();
        RequireHealthyScope();
        var single = _store.GetByRemotePath(relative);
        var tree = _store.GetTree(relative);
        // Never delete an unknown remote object. A late duplicate notification
        // after completion has no remaining tracked rows.
        if (single == null && tree.Count == 0) return;
        var folder = tree.Count != 0;
        IReadOnlyList<FileRecord> rows = folder ? tree : [single!];
        var faults = RiskReason.None;
        if (folder && single != null || !folder && remotePath.EndsWith('/')) faults |= RiskReason.StalePlan;
        if (!ConfirmAbsent(relative)) faults |= RiskReason.RootUnverified;
        if (from.Count == 0 || !from.Any(change => change.JournalId > 0 &&
            LocalChanges.Same(change.LocalPath, LocalPathOf(relative)))) faults |= RiskReason.StalePlan;
        long bytes = 0;
        foreach (var row in rows)
        {
            if (row.Size < 0 || !row.RemotePath.TrimEnd('/').Split('/').All(Migration.MigrationPreflight.ValidName) ||
                !LocalChanges.Same(LocalPathOf(row.RemotePath), row.LocalPath)) faults |= RiskReason.IncompleteInventory;
            if (!row.IsDirectory)
            {
                if ((!IsSimulated && !row.InSync) || (row.Hash == null && row.ModifiedUtc == null)) faults |= RiskReason.StalePlan;
                try { bytes = checked(bytes + row.Size); }
                catch (OverflowException) { faults |= RiskReason.InvalidInput; }
            }
        }

        var impact = new Impact(rows.Count, 0, 0, 0, bytes);
        var source = from.Any(c => _replayed.Contains(c.JournalId)) ? GuardSource.Replay :
            moveOut ? GuardSource.MoveOut : GuardSource.Sync;
        var baseline = _store.TrackedCount();
        var receipt = _store.ReserveImpact(GuardDirection.Outgoing, source, impact, baseline,
            faults, ReviewPolicy, DateTimeOffset.UtcNow, filesAtRisk: rows.Count(r => !r.IsDirectory),
            plan: new(rows, from.Select(c => c.JournalId)));
        if (receipt.State != GuardState.Executing) throw new SyncHeldException();

        long finished = 0;
        try
        {
            _rc ??= new Services.RcloneRcClient(_rclone);
            var preserved = false;
            foreach (var row in rows.Where(r => !r.IsDirectory))
            {
                var server = await _rc.LookupAsync(_remote, row.RemotePath, Listing(), true, default).ConfigureAwait(false);
                if (server == null || server.IsDirectory || !ConfirmAbsent(relative) ||
                    !SameRow(row, _store.GetByRemotePath(row.RemotePath))) throw new SyncHeldException();

                if (DiffersFromServer(row, server))
                {
                    // Preserve the newer server copy. The next listing restores it.
                    _store.Advance(receipt.Id, row, StepPhase.Prepared, StepPhase.Preserved);
                    preserved = true;
                }
                else
                {
                    if (FileVersions.SameHash(row.Hash, server.Hash) == null &&
                        (row.Hash != null ||
                         !DateTimeOffset.TryParse(row.ModifiedUtc, out _) || server.ModifiedTime == null))
                        throw new SyncHeldException();
                    var (fs, file) = ResolveRemoteFile(row.RemotePath);
                    try
                    {
                        _store.Advance(receipt.Id, row, StepPhase.Prepared, StepPhase.Dispatching);
                        if (!ConfirmAbsent(relative)) throw new SyncHeldException();
                        await _rc.RequestRemovalAsync(fs, file, emptyDirectories: false).ConfigureAwait(false);
                        _store.Advance(receipt.Id, row, StepPhase.Dispatching, StepPhase.Applied);
                    }
                    catch (UnauthorizedAccessException) when (!folder)
                    {
                        // A denial is terminal only after verifying that the
                        // original still exists. Relist it without retrying deletion.
                        var retained = await _rc.LookupAsync(_remote, row.RemotePath, Listing(), true, default).ConfigureAwait(false);
                        if (retained == null || retained.IsDirectory || retained.Size != server.Size ||
                            retained.ModifiedTime != server.ModifiedTime || retained.Hash != server.Hash ||
                            !RootCurrent() || !SameRow(row, _store.GetByRemotePath(row.RemotePath)))
                            throw new SyncHeldException();
                        _store.RecordRefusal(receipt.Id, from.Select(c => c.JournalId).Where(id => id > 0).Distinct());
                        throw new RemovalRefusedException();
                    }
                }
                _store.RecordProgress(receipt.Id, ++finished, GuardState.Executing);
            }

            var directories = rows.Where(r => r.IsDirectory).ToList();
            var removed = false;
            if (folder && !preserved && _remoteKeepsEmptyFolders)
            {
                if (!ConfirmAbsent(relative)) throw new SyncHeldException();
                var (fs, directory) = ResolveRemoteFile(relative);
                // rmdirs walks descendants. Retain a tree containing any new
                // item, even an empty directory with no tracked children.
                var expected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    var path = row.RemotePath.TrimEnd('/');
                    if (path == relative) continue;
                    var suffix = path[(relative.Length + 1)..];
                    if (row.IsDirectory) expected.Add(suffix);
                    for (int i = suffix.IndexOf('/'); i >= 0; i = suffix.IndexOf('/', i + 1))
                        expected.Add(suffix[..i]);
                }
                var nested = expected.ToArray();
                if (await OnlyKnownEmptyFoldersAsync(relative, expected).ConfigureAwait(false))
                {
                    foreach (var dir in directories)
                        _store.Advance(receipt.Id, dir, StepPhase.Prepared, StepPhase.Dispatching);
                    if (!ConfirmAbsent(relative)) throw new SyncHeldException();
                    await _rc.RequestRemovalAsync(fs, directory, emptyDirectories: true, descendants: nested).ConfigureAwait(false);
                    if (nested.Length != 0 &&
                        !await _rc.ConfirmsMissingDirectoryAsync(_remote, relative, default).ConfigureAwait(false))
                        throw new SyncHeldException();
                    removed = true;
                }
            }
            foreach (var dir in directories)
                _store.Advance(receipt.Id, dir, removed ? StepPhase.Dispatching : StepPhase.Prepared,
                    removed ? StepPhase.Applied : StepPhase.Preserved);

            if (!ConfirmAbsent(relative)) throw new SyncHeldException();
            _store.FinishDeletion(receipt.Id, rows);
        }
        catch (RemovalRefusedException) { throw; }
        catch (Exception error)
        {
            _store.RecordProgress(receipt.Id, finished, finished == 0 ? GuardState.Uncertain : GuardState.Partial);
            throw new SyncHeldException(error);
        }
    }
}
