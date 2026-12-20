#if ADOPTION_FIXTURE
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.CloudFiles;

// A lab caller owns the root and serializes the scheduler. After a crash a
// nonempty fence blocks continuation, including the initial activation path.
internal static class NativeRevision
{
    internal const string Pending = "native-revision-pending";

    internal static async Task<SyncRootConnection> SwitchAsync(
        SqliteMetadataStore store, string root, string scope, CloudItem expected,
        NativeKoofrBackend backend, NativeEpoch epoch, SyncRootConnection previous,
        Action verifyOwner, Func<IRangeSource, IRangeSource> restrict, CancellationToken token)
    {
        var cloud = new CloudPlaceholderService();
        var key = expected.Path;
        if (key != "original" || expected.Name != key || expected.Size is <= 0 or > 4194304 ||
            expected.ModifiedTime == null || expected.Hash == null || backend.Identity.ScopeDigest != scope ||
            store.GetConfig(Pending) != "" || store.PendingHold() != null ||
            !store.StillCurrent(store.ExpectedGeneration)) throw new IOException();
        var file = Path.Combine(root, key);
        var old = store.GetByRemotePath(key) ?? throw new IOException();
        if (!old.InSync || old.LocalPath != file || old.FileIdentity != key || !old.IsPlaceholder ||
            old.FileId == 0 || old.LocalWriteUtc == null || old.Hash == null ||
            old.Hash == expected.Hash || store.GetPendingChanges().Count != 0) throw new IOException();
        verifyOwner();
        var source = await backend.BindVersionAsync(expected, token).ConfigureAwait(false);
        await epoch.DrainAsync(token).ConfigureAwait(false);
        verifyOwner();
        var local = CloudPlaceholderService.LocalVersion(file);
        var state = cloud.QueryState(file);
        if (local == null || state.Partial || local.Value.Length != old.Size || local.Value.WriteUtc != old.LocalWriteUtc ||
            !state.InSync || !state.IsPlaceholder || state.FileId != old.FileId ||
            (state.RawAttributes & 0x80000) != 0 || previous.ActiveDownloads != 0 ||
            store.GetByRemotePath(key)?.Hash != old.Hash) throw new IOException();
        token.ThrowIfCancellationRequested();
        store.SetConfig(Pending, SqliteMetadataStore.Evidence(new { scope, key, old.FileId, old.Hash, expected }));
        if (CloudPlaceholderService.ReplaceResident(file, old.FileId, local.Value,
                expected.Size, expected.ModifiedTime.Value) < 0)
            throw new IOException();
        verifyOwner();
        var refreshed = cloud.QueryState(file);
        var version = CloudPlaceholderService.LocalVersion(file);
        if (!refreshed.Partial || !refreshed.InSync || refreshed.FileId != old.FileId ||
            version?.Length != expected.Size || version.Value.WriteUtc != expected.ModifiedTime.Value.UtcDateTime)
            throw new IOException();
        await backend.BindVersionAsync(expected, token).ConfigureAwait(false);
        store.UpsertFile(key, file, key, old.FileId, true, false, expected.Size, expected.ModifiedTime,
            true, expected.Size, version.Value.WriteUtc, expected.Hash);
        store.MarkDehydrated(key);
        previous.Disconnect();
        epoch.Replace(restrict(source));
        var next = new SyncRootConnection(store, epoch);
        try
        {
            if (!next.Connect(root)) throw new IOException();
            verifyOwner();
            // The caller must retain the hold through the first verified
            // resident read. Connection success alone proves no content.
            return next;
        }
        catch { epoch.Retire(); next.Dispose(); throw; }
    }
}
#endif
