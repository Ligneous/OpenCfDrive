#if ADOPTION_FIXTURE
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Node = OpenCfDrive.Core.CloudFiles.ContinuousFiles.Node;

namespace OpenCfDrive.Core.CloudFiles;

public sealed partial class CloudSyncEngine
{
    // There is no provider autodetection. Legacy drives continue to use
    // their existing constructor. The experiment never creates an RC client.
    internal static ContinuousSync OpenNativeLab(SqliteMetadataStore store, ICloudBackend backend,
        Action request, NativeAdmission? admission = null)
    {
        if (backend is not NativeKoofrBackend || backend.Identity is not
            { Provider: Provider.KoofrNative, VerifiedAccount: true } id ||
            backend.Features.Ranges != RangeSupport.ExactPartialResponse ||
            !store.BindScope(id.ScopeDigest) || !store.StillCurrent(store.ExpectedGeneration) ||
            store.GetConfig(NativeRevision.Pending) != "" ||
            (admission == null && SqliteMetadataStore.HasAdoption(store.DbPath)) ||
            admission != null && !admission.Matches(store, backend))
            throw new IOException("Native scope unavailable.");
        return new ContinuousSync(store, id.ScopeDigest, request, admission);
    }
}

// Negative capability checks only. No caller-supplied flags can grant access.
// A different SID by itself proves neither token restriction nor network policy.
[Flags]
internal enum NativeBarrier
{
    Inventory = 1, ChangeFeed = 2, ImmutableRead = 4, ConditionalWrite = 8,
    Principal = 16, Egress = 32, IpcPolicy = 64, AntiRollback = 128,
    RootContinuity = 256, Pending = 512, Deployment = 1024, SoleCopy = 2048
}

internal enum NativeTier { Inspect, Adopt, Hydrate, Edit, Bidirectional }

internal static class NativeReadiness
{
    // Independent gates, not a cascade from the most privileged mode.
    // Inventory is required for destructive absence inference only.
    internal static NativeBarrier Blocking(NativeTier level, NativeBarrier missing)
    {
        var read = NativeBarrier.Principal | NativeBarrier.Egress | NativeBarrier.IpcPolicy |
            NativeBarrier.AntiRollback;
        var root = read | NativeBarrier.SoleCopy | NativeBarrier.RootContinuity |
            NativeBarrier.Pending | NativeBarrier.Deployment;
        return missing & (level switch
        {
            NativeTier.Inspect => read,
            NativeTier.Adopt => root,
            NativeTier.Hydrate => root | NativeBarrier.ImmutableRead,
            NativeTier.Edit => root | NativeBarrier.ConditionalWrite,
            NativeTier.Bidirectional => (NativeBarrier)(-1),
            _ => throw new ArgumentOutOfRangeException(nameof(level))
        });
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        uint access, out SafeAccessTokenHandle token);

    internal static bool SeparatePrincipal(System.Diagnostics.Process broker)
    {
        if (!OpenProcessToken(broker.SafeHandle, 8, out var token)) return false;
        using (token)
        using (var peer = new System.Security.Principal.WindowsIdentity(token.DangerousGetHandle()))
        using (var self = System.Security.Principal.WindowsIdentity.GetCurrent())
            return peer.User != null && self.User != null && !self.User.Equals(peer.User);
    }

    internal static NativeBarrier Missing(BackendFeatures features, bool distinctPrincipal, bool bound, bool pending)
    {
        var missing = NativeBarrier.Inventory | NativeBarrier.ChangeFeed | NativeBarrier.Egress |
            NativeBarrier.IpcPolicy | NativeBarrier.AntiRollback | NativeBarrier.Deployment | NativeBarrier.SoleCopy;
        if (!distinctPrincipal) missing |= NativeBarrier.Principal;
        if (!bound) missing |= NativeBarrier.RootContinuity;
        if (pending) missing |= NativeBarrier.Pending;
        if (features.Versions != VersionEvidence.ImmutableRevision) missing |= NativeBarrier.ImmutableRead;
        if (features.Conditions != ConditionSupport.VerifiedAtomic) missing |= NativeBarrier.ConditionalWrite;
        return missing;
    }
}

internal enum NativeRecovery { Hold, Register, Convert, Attach, Recall, Retire, VerifyOutside }

// A saved ticket is necessary but insufficient. Never infer ownership
// from the presence of a registration or from a matching path alone.
internal static class NativeLifecycle
{
    internal static NativeRecovery Decide(string phase, bool registered, bool outside,
        bool activated, bool continuous, bool uncertain)
    {
        if (uncertain || !continuous || registered == outside) return NativeRecovery.Hold;
        return phase switch
        {
            "Register" when !activated => registered ? NativeRecovery.Convert : NativeRecovery.Register,
            "Convert" when registered => activated ? NativeRecovery.Attach : NativeRecovery.Convert,
            "Attached" when registered && activated => NativeRecovery.Attach,
            "Recall" when registered && activated => NativeRecovery.Recall,
            "Retire" when registered && activated => NativeRecovery.Retire,
            "Unregister" when activated => registered ? NativeRecovery.Retire : NativeRecovery.VerifyOutside,
            _ => NativeRecovery.Hold
        };
    }
}

internal sealed class NativeAdmission
{
    private readonly SqliteMetadataStore _store;
    private readonly ICloudBackend _backend;
    private readonly BackendIdentity _identity;
    private readonly Dictionary<string, FileRecord> _rows;
    private readonly Dictionary<string, FileRecord> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _arrivals = new(StringComparer.Ordinal);
    private static bool SafePath(string key) => key.Length <= 900 && key.Split('/').All(MigrationPreflight.ValidName);
    internal static string ArrivalKey(string key) =>
        "native-online/" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    private readonly string _root, _rootId, _approval;
    private readonly FileStream _lease;
    private readonly EventWaitHandle _ownership;
    private string? _binding;
    internal bool Initial { get; private set; }

    internal string Root => _root;

    private NativeAdmission(SqliteMetadataStore store, ICloudBackend backend, string approval,
        FileStream lease, EventWaitHandle ownership, bool initial, string? selectedRoot)
    {
        _store = store;
        _backend = backend;
        _identity = backend.Identity;
        _root = selectedRoot ?? Path.Combine(Path.GetDirectoryName(store.DbPath)!, "LabLocal");
        _approval = approval;
        _rootId = CloudPlaceholderService.RootIdentity(_root) ?? throw new IOException();
        _lease = lease;
        _ownership = ownership;
        Initial = initial;
        _rows = store.GetAll().ToDictionary(r => r.RemotePath, StringComparer.Ordinal);
        foreach (var folder in _rows.Values.Where(row => row.IsDirectory).ToArray())
        {
            var key = folder.RemotePath.TrimEnd('/');
            if (!SafePath(key) || folder.RemotePath != key + "/" || folder.FileIdentity != folder.RemotePath ||
                folder.LocalPath != ContinuousFiles.Full(_root, key) || folder.IsPlaceholder || !folder.InSync ||
                folder.FileId == 0 || !_rows.Remove(folder.RemotePath) || !_folders.TryAdd(key, folder))
                throw new IOException();
        }
        if (_folders.Count + _rows.Count > ContinuousFiles.MaxEntries) throw new IOException();
        if (store.ExpectedGeneration == null || _rows.Count is 0 or > ContinuousFiles.MaxEntries || _rows.Values.Any(row =>
            row.IsDirectory || !row.IsPlaceholder || !row.InSync || row.FileIdentity != row.RemotePath ||
            !SafePath(row.RemotePath) || row.LocalPath != ContinuousFiles.Full(_root, row.RemotePath)))
            throw new IOException();
    }

    internal static async Task<NativeAdmission> ReviewAsync(SqliteMetadataStore store, ICloudBackend backend,
        string approval, IAdoptionTarget target, FileStream lease, EventWaitHandle ownership,
        bool initial, CancellationToken token, string? arrival = null, string? selectedRoot = null)
    {
        if (backend is not NativeKoofrBackend || await backend.CheckAsync(token) != ConnectionState.Ready ||
            backend.Identity.ScopeDigest != target.Scope || store.PendingHold() != null ||
            !store.StillCurrent(store.ExpectedGeneration)) throw new IOException();
        var bound = new NativeAdmission(store, backend, approval, lease, ownership, initial, selectedRoot);
        foreach (var key in bound._rows.Keys.ToArray())
        {
            if (store.GetConfig(ArrivalKey(key)) == "") continue;
            if (initial || !bound._rows.Remove(key, out var attached)) throw new IOException();
            bound.AttachArrival(attached, false, true);
        }
        if (arrival != null)
        {
            if (initial || !bound.ValidArrival(arrival) || !bound._rows.Remove(arrival, out var row))
                throw new IOException();
            bound.AttachArrival(row, false);
        }
        if (initial) await store.CheckHandoffAsync(bound._root, approval, target, lease, token);
        return bound;
    }

    // A separate admission can project the snapshots onto the sealed selection only.
    // No arrival, rename, deletion, replacement or new key is authorized by this ticket.
    private AdoptionPlan? _selection;
    private readonly Dictionary<string,AdoptionEntry> _approved = new(StringComparer.Ordinal);
    internal IEnumerable<string> SelectedKeys => _approved.Keys;
    internal AdoptionEntry Current(string key) => _store.CurrentSelection(_approved[key]);
    internal void ReloadSelected(string key)
    {
        var row = _store.GetByRemotePath(key) ?? throw new IOException();
        var entry = Current(key);
        if (!row.IsPlaceholder || !row.InSync || row.FileId != unchecked((long)entry.Stamp.Id) ||
            row.RemotePath != key || row.LocalPath != ContinuousFiles.Full(_root,key) ||
            row.FileIdentity != key || row.Size != entry.Stamp.Size || row.Hash != entry.Digest)
            throw new IOException();
        _rows[key] = row;
    }
    private Action? _checkRegistration;
    internal int SelectionCount => _rows.Count + _folders.Count;
    internal bool Selective => _selection != null;
    internal bool InSelection(string key) => _rows.ContainsKey(key) || _folders.ContainsKey(key);
    internal bool AliasOfSelection(string key) => _rows.Keys.Concat(_folders.Keys)
        .Any(p => string.Equals(p.Normalize(), key.Normalize(), StringComparison.OrdinalIgnoreCase));

    internal static async Task<NativeAdmission> SelectedAsync(SqliteMetadataStore store, ICloudBackend backend,
        AdoptionPlan plan, FileStream lease, EventWaitHandle owner, string root, Action check, CancellationToken token)
    {
        check();
        if (plan.Header.Scope != "native:closed-selection" || plan.Excluded <= 0 ||
            backend is not NativeKoofrBackend || await backend.CheckAsync(token) != ConnectionState.Ready ||
            store.PendingHold() != null || !store.StillCurrent(store.ExpectedGeneration)) throw new IOException();
        var first = store.GetConfig("SelectionActive") == "";
        var result = new NativeAdmission(store, backend, plan.Approval, lease, owner, first, root)
            { _selection = plan, _checkRegistration = check };
        if (result._rootId != plan.RootId || result._rows.Count + result._folders.Count != plan.Header.Count)
            throw new IOException();
        foreach (var original in store.ReviewSelection(plan))
        {
            if (!original.Directory) result._approved.Add(original.Path, original);
            var entry = store.CurrentSelection(original);
            var row = (entry.Directory ? result._folders : result._rows)[entry.Path];
            if (row.FileId != unchecked((long)entry.Stamp.Id) ||
                !entry.Directory && (row.Size != entry.Stamp.Size || row.Hash != entry.Digest))
                throw new IOException();
        }
        return result;
    }

    internal bool Matches(SqliteMetadataStore store, ICloudBackend backend) =>
        store == _store && backend == _backend && backend.Identity == _identity;

    internal void Bind(string roots)
    {
        _binding = SqliteMetadataStore.Evidence(new { _identity, roots, _store.ExpectedGeneration,
            Files = _rows.Values.Concat(_folders.Values).OrderBy(x => x.RemotePath, StringComparer.Ordinal)
                .Select(x => new { FileId = _approved.TryGetValue(x.RemotePath, out var e) ? unchecked((long)e.Stamp.Id) : x.FileId, x.FileIdentity, x.RemotePath }).ToArray() });
        Verify(default);
    }

    internal void Verify(CancellationToken token)
    {
        if (_binding == null || _lease.SafeFileHandle.IsClosed || _ownership.SafeWaitHandle.IsClosed ||
            !_store.StillCurrent(_store.ExpectedGeneration) || _identity != _backend.Identity ||
            _store.GetConfig(NativeRevision.Pending) != "" ||
            !SyncRootRegistrar.IsSyncRoot(_root) || _store.PendingHold() != null)
            throw new IOException();
        if (_selection != null)
        {
            _checkRegistration!();
            _store.CheckSelection(_selection, _binding, Initial, false, token);
        }
        else if (!Initial) _store.CheckActivation(_root, _approval, _identity.ScopeDigest, _binding, false, token);
    }

    internal void Activate(CancellationToken token)
    {
        if (!Initial) return;
        Verify(token);
        if (_selection != null) _store.CheckSelection(_selection, _binding!, true, true, token);
        else _store.CheckActivation(_root, _approval, _identity.ScopeDigest, _binding!, true, token);
        Initial = false;
    }

    // The original approval remains sealed. A later, independently
    // observed placeholder has a separate binding and cannot replace an
    // adopted member or become an outgoing transfer source.
    private bool ValidArrival(string name) => _store.GetConfig("library-arrival") is { Length: > 0 } saved
        ? saved == name && MigrationPreflight.ValidName(name)
        : name == "arrival.txt";

    internal void AttachArrival(FileRecord row, bool first, bool dynamic = false)
    {
        if (Initial || _arrivals.ContainsKey(row.RemotePath) || !(dynamic ? SafePath(row.RemotePath) : ValidArrival(row.RemotePath)) ||
            _rows.ContainsKey(row.RemotePath) || !row.IsPlaceholder || row.IsDirectory ||
            !row.InSync || (dynamic ? row.Size is < 0 or > 33554432 : _store.GetConfig("library-arrival") == "" ? row.Size != 13 : row.Size is <= 0 or > 4194304) || row.FileIdentity != row.RemotePath ||
            row.LocalPath != ContinuousFiles.Full(_root, row.RemotePath) || row.Hash == null ||
            row.FileId == 0 || _store.PendingHold() != null || !_store.StillCurrent(_store.ExpectedGeneration))
            throw new IOException();
        using var held = LocalInventory.Open(row.LocalPath, false);
        CheckIdentity(held, row.FileId, row.RemotePath);
        var seal = SqliteMetadataStore.Evidence(new { _approval, _rootId, row.FileId, row.Hash,
            row.LocalWriteUtc, row.Size, row.RemotePath, _store.ExpectedGeneration });
        var key = dynamic ? ArrivalKey(row.RemotePath) : "live-arrival-seal";
        if (first && !_store.BindEvidence(key, seal) || _store.GetConfig(key) != seal)
            throw new IOException();
        _arrivals.Add(row.RemotePath, row);
    }
    internal void Advance(FileRecord prior, FileRecord next)
    {
        var key = prior.RemotePath;
        if (Initial || prior.FileId != next.FileId || prior.LocalPath != next.LocalPath ||
            key != next.RemotePath || !next.IsPlaceholder || !next.InSync || next.Hash == null ||
            Row(key).FileId != prior.FileId || Row(key).Hash != prior.Hash) throw new IOException();
        using var handle = LocalInventory.Open(next.LocalPath, false);
        CheckIdentity(handle, next.FileId, key);
        if (!_arrivals.ContainsKey(key)) { _rows[key] = next; return; }
        string Seal(FileRecord row) => SqliteMetadataStore.Evidence(new { _approval, _rootId,
            row.FileId, row.Hash, row.LocalWriteUtc, row.Size, row.RemotePath, _store.ExpectedGeneration });
        if (_store.GetConfig(ArrivalKey(key)) != Seal(prior)) throw new IOException();
        _store.SetConfig(ArrivalKey(key), Seal(next));
        _arrivals[key] = next;
    }

    // A truncate-in-place save can strip the placeholder tag without
    // replacing the NTFS object. A replacement needs separate review.
    internal bool SameAdoptedFile(string path, LocalInventory.Stamp stamp)
    {
        if (Initial || !_rows.TryGetValue(path, out var original) ||
            unchecked((long)stamp.Id) != original.FileId) return false;
        var prior = Selective ? Current(path).Stamp : _store.AdoptedFileStamp(path);
        return prior.Id == stamp.Id && prior.Created == stamp.Created && prior.Volume == stamp.Volume;
    }

    internal bool Contains(string key) => _rows.ContainsKey(key) || _arrivals.ContainsKey(key);
    private FileRecord Row(string key) => _arrivals.TryGetValue(key, out var row) ? row : _rows[key];
    internal LocalInventory.Stamp InspectRoot(string path, SafeFileHandle handle)
    {
        if (path != _root) throw new IOException();
        Verify(default);
        var stamp = LocalInventory.InspectCloudRoot(handle);
        var id = $"{stamp.Volume:X8}{stamp.Id:X16}{stamp.Created:X16}";
        if (_rootId != id || CloudPlaceholderService.RootIdentity(path) != id) throw new IOException();
        return stamp;
    }
    internal void RequireAll(Dictionary<string, Node> side, bool baseline = false)
    {
        // Arrivals are registered before their first baseline transaction.
        // A live snapshot must still account for every attached identity.
        if (Selective && side.Count != _rows.Count + _folders.Count) throw new IOException();
        if (_folders.Any(pair => !side.TryGetValue(pair.Key, out var item) || !item.Directory ||
            unchecked((long)item.Stamp.Id) != pair.Value.FileId) ||
            _rows.Keys.Any(key => !side.ContainsKey(key)) ||
            !baseline && _arrivals.Keys.Any(key => !side.ContainsKey(key))) throw new IOException();
    }

    internal void ValidateInitial(Dictionary<string, Node> local, Dictionary<string, Node> remote)
    {
        if (!Initial) return;
        if (local.Count != _rows.Count + _folders.Count || remote.Count != local.Count ||
            local.Any(p => !remote.TryGetValue(p.Key, out var other) || !p.Value.SameBytes(other)))
            throw new IOException();
    }

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, uint length, out uint returned);

    internal SafeFileHandle LockResident(string key, LocalInventory.Stamp? expected = null)
    {
        var row = Row(key);
        using var held = LocalInventory.Open(row.LocalPath, false);
        var stamp = LocalInventory.InspectResident(held, row.FileId);
        if (stamp.Size > 128L << 20 || expected != null && stamp != expected ||
            new CloudPlaceholderService().QueryState(row.LocalPath) is not
                { Exists: true, IsPlaceholder: true, Partial: false } state || state.FileId != row.FileId ||
            (Initial && !state.InSync)) throw new IOException();
        CheckIdentity(held, row.FileId, key);
        var file = File.OpenHandle(row.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (LocalInventory.InspectResident(file, row.FileId) != stamp) throw new IOException();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static void CheckIdentity(SafeFileHandle held, long fileId, string key)
    {
        var identity = CloudPlaceholderService.BuildFileIdentity(key);
        var info = new byte[8192];
        if (CfGetPlaceholderInfo(held, 0, info, (uint)info.Length, out var count) < 0 ||
            count < 28 + identity.Length || BitConverter.ToInt64(info, 8) != fileId ||
            BitConverter.ToInt32(info, 24) != identity.Length ||
            !info.AsSpan(28, identity.Length).SequenceEqual(identity)) throw new IOException();
    }

    internal async Task<Node> ReadResident(string key, CancellationToken token)
    {
        var row = Row(key);
        // Do not let the scan recall bytes on behalf of the user. This is
        // presence evidence only, never a content match or a transfer source.
        if (!Initial && new CloudPlaceholderService().QueryState(row.LocalPath) is
            { IsPlaceholder: true, Partial: true, InSync: true } state && state.FileId == row.FileId)
        {
            using var held = LocalInventory.Open(row.LocalPath, false);
            CheckIdentity(held, row.FileId, key);
            var metadata = LocalInventory.InspectOffline(held, row.FileId);
            var current = _store.GetByRemotePath(key);
            if (current == null || current.FileId != row.FileId || current.Size != metadata.Size ||
                current.LocalWriteUtc?.ToFileTimeUtc() != metadata.WriteTime) throw new IOException();
            return new Node(metadata, Node.Deferred);
        }
        using var handle = LockResident(key);
        var stamp = LocalInventory.InspectResident(handle, row.FileId);
        using var file = new FileStream(handle, FileAccess.Read);
        var hash = "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        if (Initial)
        {
            file.Position = 0;
            var digest = Selective ? hash : "md5:" + Convert.ToHexStringLower(await MD5.HashDataAsync(file, token));
            if (row.Size != stamp.Size || row.Hash != digest ||
                row.LocalWriteUtc?.ToFileTimeUtc() != stamp.WriteTime) throw new IOException();
        }
        return LocalInventory.InspectResident(handle, row.FileId) == stamp ? new(stamp, hash) : throw new IOException();
    }
}
#endif
