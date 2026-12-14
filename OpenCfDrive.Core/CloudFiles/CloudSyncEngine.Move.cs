using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

public sealed partial class CloudSyncEngine
{
    private sealed class MoveRefusedException() : IOException("The original was retained after a refused move.");

    private async Task RecordMoveAsync(IReadOnlyCollection<FileRecord> rows, MoveMapping mapping,
        IReadOnlyList<LocalChange> from, Func<Task> move)
    {
        if (rows.Count == 0 || !RootCurrent() ||
            rows.Any(r => !SameRow(r, _store.GetByRemotePath(r.RemotePath)))) throw new SyncHeldException();
        var receipt = _store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync,
            new Impact(0, 0, rows.Count, 0, 0), _store.TrackedCount(), RiskReason.None, null,
            DateTimeOffset.UtcNow, plan: new(rows, from.Select(c => c.JournalId)),
            mutation: new(mapping.Target, SqliteMetadataStore.Evidence(rows)));
        if (receipt.State != GuardState.Executing) throw new SyncHeldException();
        try
        {
            await move().ConfigureAwait(false);
            if (!RootCurrent()) throw new SyncHeldException();
            _store.SettleMutation(receipt.Id, MutationResult.Accepted, SqliteMetadataStore.Evidence(mapping.Target), move: mapping);
        }
        catch (MoveRefusedException)
        {
            _store.SettleMutation(receipt.Id, MutationResult.Rejected, SqliteMetadataStore.Evidence(rows));
            throw;
        }
        finally { _store.HoldMutation(receipt.Id); }
    }

    private async Task MoveOrPreserveAsync(string fs, string source, string destination,
        FileRecord row, string target, string localPath)
    {
        try
        {
            await _rc!.MoveFileAsync(fs, source, destination).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            // Only a corroborated refusal can retire this rename. Let the
            // normal planner preserve the local name and restore the original.
            var original = await _rc!.LookupAsync(_remote, row.RemotePath, Listing(), true, default).ConfigureAwait(false);
            if (original is not { IsDirectory: false } || original.Size != row.Size ||
                DiffersFromServer(row, original) ||
                (row.Hash != null ? FileVersions.SameHash(row.Hash, original.Hash) != true :
                    !DateTimeOffset.TryParse(row.ModifiedUtc, out var time) || original.ModifiedTime != time) ||
                await _rc.StatAsync(_remote, target, Listing()).ConfigureAwait(false) != null ||
                !RootCurrent() || !KnownPath(localPath, directory: false) ||
                !SameRow(row, _store.GetByRemotePath(row.RemotePath))) throw new SyncHeldException();
            _changes.Changed(localPath);
            throw new MoveRefusedException();
        }
    }
}
