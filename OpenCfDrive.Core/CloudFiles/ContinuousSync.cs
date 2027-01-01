#if ADOPTION_FIXTURE
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using Node = OpenCfDrive.Core.CloudFiles.ContinuousFiles.Node;
using OpenCfDrive.Core.Backends;
using Mutation = OpenCfDrive.Core.Backends.Mutation;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.CloudFiles;

// An opt-in, bounded two-folder experiment. The catalog and the local
// adoption proof remain separate. No endpoint, caller path or cloud key.
internal sealed class ContinuousSync : IDisposable
{
    private const string Backend = SqliteMetadataStore.ContinuousBackend;
    private sealed record Pair(Node Local, Node Remote);
    private sealed record Change(string Path, bool Upload, Node? From, Node? Prior, string? To = null)
    {
        internal long Bytes => To == null ? From?.Size ?? 0 : 0;
        internal ActivityKind Kind => To != null
            ? PathPrefix(Path) == PathPrefix(To) ? ActivityKind.Rename : ActivityKind.Move
            : From == null ? Upload ? ActivityKind.RemoteDelete : ActivityKind.LocalDelete
            : From.Directory ? Upload ? ActivityKind.RemoteAdd : ActivityKind.LocalAdd
            : Upload ? ActivityKind.Upload : ActivityKind.Download;
        private static string PathPrefix(string name) => name[..(name.LastIndexOf('/') + 1)];
    }

    private readonly SqliteMetadataStore _store;
    internal static (string Path, Node Source, Node? Prior, string Operation) PendingUpload(
        SqliteMetadataStore store)
    {
        var queue = store.Continuous(store.GetConfig("desktop-roots"), false).Queue;
        var (proof, operation) = queue.Single();
        var change = JsonSerializer.Deserialize<Change>(proof) ?? throw new IOException();
        if (JsonSerializer.Serialize(change) != proof || !change.Upload || change.To != null ||
            change.From is not { Directory: false } source || change.Prior?.Directory == true ||
            !Guid.TryParseExact(operation, "N", out _)) throw new IOException();
        return (change.Path, source, change.Prior, operation);
    }

    internal static bool ReviewedUpload(SqliteMetadataStore store, string scope, string key, Node source, Node prior)
    {
        var saved = store.GetConfig(SaveKey(key));
        var db = store.Continuous(store.GetConfig("desktop-roots"), false);
        if (saved.Length == 0 || !db.Files.TryGetValue(key, out var item)) return false;
        var pair = JsonSerializer.Deserialize<Pair>(item);
        var review = JsonSerializer.Deserialize<Replacement>(saved);
        return review != null && pair != null && review.Scope == scope && review.Path == key &&
            review.Before == pair && review.After == source && pair.Remote == prior &&
            pair.Local.SameBytes(prior) && !SameObject(pair.Local.Stamp, source.Stamp);
    }

    internal static void SettleUpload(SqliteMetadataStore store, string scope,
        (string Path, Node Source, Node? Prior, string Operation) pending, Node remote, string snapshot)
    {
        if (!pending.Source.SameBytes(remote)) throw new IOException();
        var proof = JsonSerializer.Serialize(new Change(pending.Path, true, pending.Source, pending.Prior));
        store.ObserveSavedLabFile(scope, proof, Digest(proof),
            () => JsonSerializer.Serialize(new Pair(pending.Source, remote)), pending.Path, pending.Source.Size,
            pending.Operation, pending.Prior != null, snapshot);
    }

    internal static void RebaseRevision(SqliteMetadataStore store, string scope, string path,
        long id, string previous, Node local, Node remote)
    {
        var db = store.Continuous(store.GetConfig("desktop-roots"), false);
        if (db.Queue.Count != 0 || store.PendingHold() != null ||
            store.GetConfig(NativeRevision.Pending) == "" || local.Hash != Node.Deferred ||
            unchecked((long)local.Stamp.Id) != id || local.Size != remote.Size ||
            !db.Files.TryGetValue(path, out var raw) || JsonSerializer.Deserialize<Pair>(raw) is not { } old ||
            old.Remote.Hash != previous || unchecked((long)old.Local.Stamp.Id) != id ||
            old.Local.Hash != Node.Deferred && !old.Local.SameBytes(old.Remote)) throw new IOException();
        store.PrepareContinuous(db, new Dictionary<string, string?> { [path] =
            JsonSerializer.Serialize(new Pair(local, remote)) }, [], [], scope);
    }

    internal static void ReviewSave(SqliteMetadataStore store, string scope, Node local, Node prior, Func<Node> update)
    {
        var proof = JsonSerializer.Serialize(new Change("note.txt", true, local, prior));
        store.ObserveSavedLabFile(scope, proof, Digest(proof), () =>
        {
            var projected = update();
            return projected.SameBytes(local) ? JsonSerializer.Serialize(new Pair(local, projected)) : throw new IOException();
        });
    }
    internal static void ReviewCreate(SqliteMetadataStore store, string scope, Node local, Node? observed)
    {
        var proof = JsonSerializer.Serialize(new Change("note.txt", true, local, null));
        if (observed == null) store.ObserveUnsentLabCreate(scope, proof, Digest(proof));
        else if (observed.SameBytes(local)) store.ObserveCreatedLabFile(scope, proof, Digest(proof),
            JsonSerializer.Serialize(new Pair(local, observed)));
        else throw new IOException();
    }
    private readonly string _scope;
    private readonly ContinuousFiles _files;
    private readonly List<FileSystemWatcher> _watch = [];
    private DesktopProgress _progress = new("Checking for changes");
    private readonly object _control = new();
    private CancellationTokenSource? _inFlight;
    private bool _interrupt;
    public DesktopProgress Progress => Volatile.Read(ref _progress);
    internal Action<DesktopProgress>? Observe { get; init; }
    internal bool LoseReceipt { get; init; }
    // The opt-in scheduler probe may publish exactly one change through a
    // separate broker. Ordinary desktops have no such capability.
    internal ICloudWriter? EditWriter { get; init; }
    internal interface IBoundSession : ICloudWriter
    {
        IEnumerable<string> OnlinePaths => ["arrival.txt"];
        bool AdmitsResidentSave(string path) => false;
        long Minimum => 1;
        long Maximum => 4096;
        Task MakeFolder(string path, string operation, CancellationToken token) => throw new IOException();
        Node? OnlineNode(string path) => null;
        void CheckProjection(IReadOnlyDictionary<string, Node> remote);
        bool Allows(string path, bool upload, string? hash, string? previous);
    }
    internal IBoundSession? Session { get; set; }

    // Closed-pair admission only. A peer revision has its own CFAPI and
    // journal receipt, never an ordinary file replacement or an upload.
    internal Func<string,Node,CancellationToken,Task<bool>>? SwitchPeer { get; set; }

    internal static string SelectedPair(AdoptionEntry next, Node peer)
    {
        var local = new Node(next.Stamp, next.Digest);
        if (next.Directory || !local.SameBytes(peer)) throw new IOException();
        return JsonSerializer.Serialize(new Pair(local, peer));
    }

    internal void CheckRetention(int entries, long bytes) => _files.Check(entries, bytes);

    private readonly NativeAdmission? _admitted;
    internal ContinuousSync(SqliteMetadataStore store, string scope, Action request, NativeAdmission? admitted = null)
    {
        _admitted = admitted;
        _store = store;
        var initialize = store.GetConfig("desktop-roots") == "";
        if (admitted != null && admitted.Initial != initialize && !(admitted.Selective && admitted.Initial && !initialize)) throw new IOException();
        _files = new ContinuousFiles(Path.GetDirectoryName(store.DbPath)!, initialize, admitted);
        _scope = Digest(scope + "/" + _files.Binding);
        try
        {
            admitted?.Bind(_files.Binding);
            _files.Check();
            store.Continuous(_files.Binding, initialize);
            if (admitted is { Selective:true, Initial:false }) _files.BindArea(store, false);
            foreach (var root in new[] { _files.Local, _files.Remote })
            {
                var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true };
                _watch.Add(watcher);
                // Events only accelerate a full rescan. No notification can
                // supply a trusted path, proof of deletion or transfer result.
                if (root == _files.Local && _admitted != null)
                {
                    watcher.Created += (_, e) => RememberTemp(e.FullPath, created:true);
                    watcher.Changed += (_, e) => RememberTemp(e.FullPath);
                    watcher.Renamed += (_, e) => NoteRename(e);
                    watcher.Error += (_, _) => { _writes.Clear(); _siblings.Clear(); _created.Clear(); };
                }
                watcher.Created += (_, _) => request();
                watcher.Deleted += (_, _) => request();
                watcher.Changed += (_, _) => request();
                watcher.Renamed += (_, _) => request();
                watcher.Error += (_, _) => request();
                watcher.EnableRaisingEvents = true;
            }
        }
        catch { Dispose(); throw; }
    }

    internal static AdoptionEntry VerifiedSelection(AdoptionEntry before, string serialized)
    {
        var pair = JsonSerializer.Deserialize<Pair>(serialized) ?? throw new IOException();
        if (pair.Local.Directory || !pair.Local.SameBytes(pair.Remote) ||
            pair.Local.Hash is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            pair.Local.Stamp.Volume != before.Stamp.Volume || pair.Local.Stamp.Id == 0) throw new IOException();
        return before with { Stamp = pair.Local.Stamp, Digest = digest, Modified = null };
    }

    internal static string SelectedHash(SqliteMetadataStore store, AdoptionEntry entry)
    {
        var state = store.Continuous(store.GetConfig("desktop-roots"), false);
        if (state.Queue.Count != 0 || store.PendingHold() != null ||
            !state.Files.TryGetValue(entry.Path, out var value) ||
            JsonSerializer.Deserialize<Pair>(value) is not { } pair ||
            !SameObject(entry.Stamp, pair.Local.Stamp) || !pair.Local.SameBytes(pair.Remote) ||
            pair.Local.Hash == null) throw new IOException();
        return pair.Local.Hash;
    }

    internal string? Exchange => _files.NewArea;
    internal void CreateExchange()
    {
        if (Session != null || EditWriter != null || _admitted is not { Selective:true, Initial:false })
            throw new IOException();
        _admitted.Verify(default);
        _files.Check();
        _files.BindArea(_store,true);
    }

    internal bool CanOpen()
    {
        _files.Check();
        return _store.GetConfig("desktop-roots") == _files.Binding;
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private void Show(DesktopProgress progress)
    {
        if (_files.Headroom is { } free)
            progress = progress with { RecoverySlots = free.Slots, RecoveryBytes = free.Bytes };
        Volatile.Write(ref _progress, progress);
        Observe?.Invoke(progress);
    }

    internal void Cancel()
    {
        lock (_control)
        {
            _interrupt = true;
            _inFlight?.Cancel();
        }
    }

    internal void Resume()
    {
        lock (_control) _interrupt = false;
    }

    internal async Task Run(CancellationToken stop)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lock (_control)
        {
            if (_interrupt) return;
            _inFlight = active;
        }
        try
        {
            if (!_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null)
            {
                Show(new("Paused • Independent review required", Blocked: true));
                return;
            }
            if (_store.GetConfig(SqliteMetadataStore.PairPause) == "yes") return;
            await Reconcile(active.Token);
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested)
        {
            Show(new("Paused by you", Paused: true));
        }
        catch (ContinuousFiles.RetentionLimit)
        {
            Show(new("Blocked • Recovery storage limit reached. Retain all copies for review.", Blocked: true));
            if (_admitted != null) throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Show(new("Waiting • Busy, changed or unsafe file", Blocked: true));
            if (_admitted != null) throw;
        }
        catch
        {
            Show(new("Blocked • Check history", Blocked: true));
            if (_admitted != null) throw;
        }
        finally { lock (_control) _inFlight = null; }
    }

    private sealed record SaveWitness(string Destination, LocalInventory.Stamp Old, LocalInventory.Stamp Temp,
        LocalInventory.Stamp Parent, long When);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SaveWitness> _writes = new();

    // Only a newly created sibling named after its destination qualifies.
    // A watcher provides correlation, never the content or the authorization.
    internal static string? SaveDestination(string name)
    {
        if (name.Length < 38 || !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return null;
        var i = name.LastIndexOf('.', name.Length - 5);
        if (i < 1 || !Guid.TryParseExact(name[(i + 1)..^4], "N", out _)) return null;
        return MigrationPreflight.ValidName(name[..i]) ? name[..i] : null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SaveWitness[]> _siblings = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,long> _created = new();
    internal bool ObservedTemporary(string file)
    {
        var key = Path.GetFullPath(file);
        return _writes.ContainsKey(key) || _siblings.ContainsKey(key);
    }

    // Anonymous Office scratch names require witnessing the original sibling
    // before the rename. Never infer the source from a changed destination ID.
    private void RememberSiblings(string path)
    {
        var admission = _admitted!;
        if (admission.Initial || _siblings.Count >= 64) return;
        string name = Path.GetFileName(path);
        bool office = name.Length == 8 && name.All(Uri.IsHexDigit) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
            (Guid.TryParseExact(name[..^4], "N", out _) || Guid.TryParseExact(name[..^4], "D", out _)) ||
            name.StartsWith("~", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
        if (!office || !MigrationPreflight.ValidName(name)) return;
        try
        {
            string parent = Path.GetDirectoryName(path)!;
            var relative = Path.GetRelativePath(_files.Local, path).Replace('\\','/');
            if (admission.InSelection(relative) || admission.AliasOfSelection(relative)) return;
            using var pin = LocalInventory.BoundRoot(_files.Local, admission, parent);
            using var dir = LocalInventory.Open(parent, true);
            var folder = parent == _files.Local ? admission.InspectRoot(parent, dir) : LocalInventory.Inspect(dir, true);
            using var file = LocalInventory.Open(path, false);
            var temp = LocalInventory.Inspect(file,false);
            if (Math.Abs((DateTime.UtcNow - DateTime.FromFileTimeUtc(temp.Created)).TotalSeconds)>10) return;
            var candidates = new List<SaveWitness>();
            foreach (var key in admission.SelectedKeys)
            {
                var dest = ContinuousFiles.Full(_files.Local, key);
                if (Path.GetDirectoryName(dest) != parent) continue;
                if (candidates.Count >= 64) return;
                using var handle = LocalInventory.Open(dest, false);
                var state = new CloudPlaceholderService().QueryState(dest);
                if (!state.IsPlaceholder || state.Partial || !state.InSync) continue;
                NativeAdmission.CheckIdentity(handle,state.FileId,key);
                var old = LocalInventory.InspectResident(handle,state.FileId);
                if (old.Volume == temp.Volume && old.Id != temp.Id)
                    candidates.Add(new(key,old,temp,folder,Environment.TickCount64));
            }
            if (pin.Unchanged() && candidates.Count>0) _siblings[path] = candidates.ToArray();
        }
        catch (Exception) { /* Preserve the prior witness until rename or expiry. */ }
    }

    private void RememberTemp(string path, bool created=false)
    {
        if (_admitted?.Selective == true)
        {
            var now=Environment.TickCount64;
            if (created)
            {
                foreach (var pair in _created)
                {
                    if (now-pair.Value<=30000) continue;
                    _created.TryRemove(pair.Key,out _);
                    _writes.TryRemove(pair.Key,out _);
                    _siblings.TryRemove(pair.Key,out _);
                }
                if (_created.Count>=128) return;
                _created[path]=now;
            }
            if (!_created.TryGetValue(path,out var since) || now-since>30000) return;
        }
        if (_admitted?.Selective == true && SaveDestination(Path.GetFileName(path)) == null)
        {
            RememberSiblings(path);
            return;
        }
        if (_admitted == null || _admitted.Initial || _writes.Count >= 128 ||
            SaveDestination(Path.GetFileName(path)) is not { } target) return;
        try
        {
            var folder = Path.GetDirectoryName(path)!;
            var prior = Path.Combine(folder, target);
            var key = Path.GetRelativePath(_files.Local, prior).Replace('\\', '/');
            if (!_admitted.Contains(key) || !_admitted.Selective && Session?.AdmitsResidentSave(key) != true) return;
            if (_admitted.Selective && _admitted.AliasOfSelection(Path.GetRelativePath(_files.Local,path).Replace('\\','/'))) return;
            using var parent = LocalInventory.BoundRoot(_files.Local, _admitted, folder);
            using var dir = LocalInventory.Open(folder, true);
            var d = folder == _files.Local ? _admitted.InspectRoot(folder, dir) : LocalInventory.Inspect(dir, true);
            using var h = LocalInventory.Open(path, false);
            var temp = LocalInventory.Inspect(h, false);
            using var old = LocalInventory.Open(prior, false);
            var state = new CloudPlaceholderService().QueryState(prior);
            if (state.Partial || state.IsPlaceholder && !state.InSync) return;
            var stamp = state.IsPlaceholder ? LocalInventory.InspectResident(old, state.FileId) : LocalInventory.Inspect(old, false);
            if (!parent.Unchanged() || temp.Volume != stamp.Volume || temp.Id == stamp.Id ||
                Math.Abs((DateTime.UtcNow - DateTime.FromFileTimeUtc(temp.Created)).TotalSeconds) > 10) return;
            _writes[path] = new(key, stamp, temp, d, Environment.TickCount64);
        }
        catch (Exception) { if (!_admitted.Selective) _writes.TryRemove(path, out _); }
    }

    internal string EditorState {get; private set;} = "idle";
    private void NoteRename(RenamedEventArgs args)
    {
        _created.TryRemove(args.OldFullPath,out _);
        EditorState="rename";
        if (_siblings.TryRemove(args.OldFullPath,out var potential))
            foreach (var item in potential)
                if (args.FullPath == ContinuousFiles.Full(_files.Local,item.Destination))
                    _writes[item.Destination]=item;
        if (_writes.TryRemove(args.OldFullPath, out var save) &&
            args.FullPath == ContinuousFiles.Full(_files.Local, save.Destination))
            _writes[save.Destination] = save;
    }

    internal async Task<bool> AutoSave(Func<CancellationToken, Task> revalidate, CancellationToken token)
    {
        if (_admitted == null || _writes.IsEmpty) return false;
        await ReviewReplacement(false, token);
        if (_candidate is not { } c || !_writes.TryRemove(c.Path, out var witness) ||
            Environment.TickCount64 - witness.When > 30000 || c.Before.Local.Stamp != witness.Old ||
            !SameObject(witness.Temp, c.After.Stamp) || c.After.Hash == c.Before.Remote.Hash) return false;
        var folder = Path.GetDirectoryName(ContinuousFiles.Full(_files.Local, c.Path))!;
        using var pin = LocalInventory.BoundRoot(_files.Local, _admitted, folder);
        using var dir = LocalInventory.Open(folder, true);
        var stamp = folder == _files.Local ? _admitted.InspectRoot(folder, dir) : LocalInventory.Inspect(dir, true);
        if (!SameObject(witness.Parent, stamp)) return false;
        await revalidate(token);
        if (!pin.Unchanged()) return false;
        await ReviewReplacement(true, token, automatic: true);
        return true;
    }

    // A path match cannot authorize an editor's replace-by-rename. Capture
    // both identities and both hashes, then re-open and compare them again
    // on the explicit review action. The old adoption seal remains intact.
    private sealed record Replacement(string Scope, string Path, Pair Before, Node After);
    private Replacement? _candidate;
    private static string SaveKey(string path) => "native-reviewed-save/" + Digest(path);

    internal async Task<string> ReviewReplacement(bool accept, CancellationToken token, bool automatic = false)
    {
        var admission = _admitted ?? throw new IOException();
        admission.Verify(token);
        _files.Check();
        var db = _store.Continuous(_files.Binding, false);
        if (db.Queue.Count != 0 || Session == null || admission.Initial ||
            _store.GetPendingChanges().Count != 0) throw new IOException();
        Replacement? current = null;
        foreach (var (path, value) in db.Files)
        {
            if (!admission.Contains(path) || !Session.AdmitsResidentSave(path)) continue;
            var pair = JsonSerializer.Deserialize<Pair>(value) ?? throw new IOException();
            var file = ContinuousFiles.Full(_files.Local, path);
            using var local = LocalInventory.BoundRoot(_files.Local, admission, Path.GetDirectoryName(file));
            if (new CloudPlaceholderService().QueryState(file).IsPlaceholder) continue;
            using var attr = LocalInventory.Open(file, false);
            var stamp = LocalInventory.Inspect(attr, false);
            if (stamp.Id == pair.Local.Stamp.Id) continue;
            if (current != null || stamp.Id == 0 || stamp.Volume != pair.Local.Stamp.Volume ||
                stamp.Size < Session.Minimum || stamp.Size > Session.Maximum ||
                !pair.Local.SameBytes(pair.Remote) || pair.Local.Hash == Node.Deferred) throw new IOException();
            var remote = ContinuousFiles.Full(_files.Remote, path);
            using var parent = new LocalInventory(Path.GetDirectoryName(remote)!, null);
            using var old = ContinuousFiles.Lock(remote, pair.Remote);
            await ContinuousFiles.Verify(old, pair.Remote, token);
            using var held = ContinuousFiles.Lock(file, new Node(stamp, ""));
            using var body = new FileStream(held, FileAccess.Read);
            var hash = "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(body, token));
            if (LocalInventory.Inspect(held, false) != stamp || !local.Unchanged() || !parent.Unchanged() ||
                !Session.Allows(path, true, hash, pair.Remote.Hash)) throw new IOException();
            current = new(_scope, path, pair, new Node(stamp, hash));
        }
        if (current == null) throw new IOException();
        if (!accept)
        {
            _candidate = current;
            return $"Replace {current.Path} • {current.Before.Local.Size} B → {current.After.Size} B";
        }
        var expected = _candidate;
        _candidate = null;
        if (expected != current) throw new IOException();
        admission.Verify(token);
        _store.SetConfig(SaveKey(current.Path), JsonSerializer.Serialize(current));
        _store.RecordActivity(Guid.NewGuid().ToString("N"), Backend, _scope, ActivityKind.Review,
            ActivityState.Waiting, current.Path, source: automatic ? ActivitySource.Engine : ActivitySource.User,
            reason: automatic ? "Editor save verified. Awaiting readback." : "Replacement reviewed. Awaiting reconciliation.");
        return "Reviewed • Waiting for reconciliation";
    }

    internal static bool SameObject(LocalInventory.Stamp a, LocalInventory.Stamp b) =>
        a.Id != 0 && a.Id == b.Id && a.Volume == b.Volume && a.Created == b.Created;

    private async Task VerifyEditorSave(string path, Pair old, SaveWitness witness, CancellationToken token)
    {
        var admission = _admitted!;
        var file = ContinuousFiles.Full(_files.Local,path);
        var folder = Path.GetDirectoryName(file)!;
        using var local = LocalInventory.BoundRoot(_files.Local, admission, folder);
        using var dir = LocalInventory.Open(folder,true);
        var parent = folder == _files.Local ? admission.InspectRoot(folder,dir) : LocalInventory.Inspect(dir,true);
        var expected = admission.Current(path);
        using var held = LocalInventory.Open(file,false);
        var stamp = LocalInventory.Inspect(held,false);
        EditorState="parent";
        if (!SameObject(witness.Parent,parent) || witness.Destination != path ||
            Environment.TickCount64-witness.When > 30000) throw new IOException();
        EditorState="prior";
        if (old.Local.Stamp != witness.Old || expected.Stamp != witness.Old || expected.Digest != old.Local.Hash ||
            !old.Local.SameBytes(old.Remote)) throw new IOException();
        EditorState="identity";
        if (!SameObject(stamp,witness.Temp) ||
            stamp.Size > ContinuousFiles.MaxBytes || stamp.Id == witness.Old.Id) throw new IOException();
        var peer = ContinuousFiles.Full(_files.Remote,path);
        using var remote = new LocalInventory(Path.GetDirectoryName(peer)!,null);
        using var prior = ContinuousFiles.Lock(peer,old.Remote);
        await ContinuousFiles.Verify(prior,old.Remote,token);
        using var input = File.OpenRead(file);
        var hash = "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token));
        if (hash == expected.Digest || LocalInventory.Inspect(input.SafeFileHandle,false) != stamp ||
            !local.Unchanged() || !remote.Unchanged()) throw new IOException();
        admission.Verify(token);
        _store.SetConfig(SaveKey(path),JsonSerializer.Serialize(new Replacement(_scope,path,old,new Node(stamp,hash))));
        EditorState="verified";
    }

    private async Task Reconcile(CancellationToken token)
    {
        _admitted?.Verify(token);
        _files.Check();
        var db = _store.Continuous(_files.Binding, false);
        var baseline = db.Files.ToDictionary(x => x.Key, x =>
            JsonSerializer.Deserialize<Pair>(x.Value) ?? throw new IOException(), StringComparer.OrdinalIgnoreCase);
        if (_admitted is { Initial: false })
            _admitted.RequireAll(_files.Original(baseline.ToDictionary(x => x.Key, x => x.Value.Local, StringComparer.Ordinal)), baseline: true);
        if (_admitted is { Selective:true, Initial:false } selected && db.Queue.Count == 0)
        {
            foreach (var key in selected.SelectedKeys)
                if (_writes.TryRemove(key, out var witness))
                    await VerifyEditorSave(key,baseline[key],witness,token);
        }
        var approved = new Dictionary<string, Node?>(StringComparer.Ordinal);
        var left = await _files.Snapshot(_files.Local, token, (path, stamp) =>
        {
            if (Session?.AdmitsResidentSave(path) != true && _admitted?.Selective != true || !baseline.TryGetValue(path, out var old) ||
                old.Local.Hash == Node.Deferred || _admitted == null) return false;
            if (SameObject(old.Local.Stamp, stamp) && _admitted.SameAdoptedFile(path, stamp)) return true;
            var text = _store.GetConfig(SaveKey(path));
            if (text == "") return false;
            var saved = JsonSerializer.Deserialize<Replacement>(text) ?? throw new IOException();
            if (saved.Scope != _scope || saved.Path != path || !SameObject(saved.After.Stamp, stamp)) return false;
            if (_admitted.Selective && (saved.Before != old || saved.After.Stamp != stamp)) return false;
            if (SameObject(old.Local.Stamp, stamp)) approved.Add(path, null);
            else if (saved.Before == old && saved.After.Stamp == stamp) approved.Add(path, saved.After);
            else return false;
            return true;
        });
        foreach (var (key, expected) in approved)
            if (expected != null && left[key] != expected) throw new IOException();
        var right = await _files.Snapshot(_files.Remote, token);
        if (_admitted?.Selective == true)
            foreach (var key in approved.Keys)
                if (right[key] != baseline[key].Remote) throw new IOException();
        Session?.CheckProjection(right);
        if (Session != null) foreach (var online in Session.OnlinePaths)
        {
            if (Session.OnlineNode(online) is { } node) right.Add(online, node);
            if (right.ContainsKey(online) && (!left.ContainsKey(online) || _admitted?.Contains(online) != true))
                throw new IOException();
        }
        if (EditWriter != null && (_admitted != null || left.Count != 1 || right.Count != 1 ||
            !left.ContainsKey("original") || !right.ContainsKey("original"))) throw new IOException();
        _admitted?.ValidateInitial(left, right);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in left.Keys.Concat(right.Keys).Concat(baseline.Keys))
        {
            var key = path.Normalize();
            if (!names.TryAdd(key, path) && names[key] != path) throw new IOException();
        }

        var matched = new Dictionary<string, string?>();
        var changes = new List<Change>();
        var conflicts = new List<GuardActivity>();
        // Detect a displaced identity even when the arrival is not a plain
        // addition. Otherwise a collision, a concurrent edit or two different
        // renames can silently turn the departure into a standalone deletion.
        var fenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((_admitted == null || Exchange != null) && Session == null && EditWriter == null)
        {
            FenceMoves(left, right, true);
            FenceMoves(right, left, false);
        }
        void FenceMoves(Dictionary<string, Node> source, Dictionary<string, Node> peer, bool upload)
        {
            var byId = source.ToDictionary(e => (e.Value.Stamp.Volume, e.Value.Stamp.Id), e => e.Key);
            foreach (var (path, pair) in baseline)
            {
                if (_admitted != null && !_files.InsideArea(path)) continue;
                var prior = upload ? pair.Local : pair.Remote;
                if (!byId.TryGetValue((prior.Stamp.Volume, prior.Stamp.Id), out var destination) ||
                    destination == path || !SameObject(prior.Stamp, source[destination].Stamp)) continue;
                var other = peer.GetValueOrDefault(path);
                var occupied = peer.GetValueOrDefault(destination);
                var arrived = source[destination];
                if (!source.ContainsKey(path) && prior == arrived && other == (upload ? pair.Remote : pair.Local)
                    && occupied == null && !baseline.ContainsKey(destination)) continue;

                fenced.Add(path);
                fenced.Add(destination);
                var proof = Digest(JsonSerializer.Serialize(new { path, destination, upload, pair, arrived, other, occupied }));
                conflicts.Add(new(proof, Backend, _scope, ActivityKind.Conflict, path, destination, null, 0, proof));
            }
        }
        foreach (var path in names.Values)
        {
            if (fenced.Contains(path) || Parents(path).Any(fenced.Contains)) continue;
            token.ThrowIfCancellationRequested();
            var a = left.GetValueOrDefault(path);
            var b = right.GetValueOrDefault(path);
            var old = baseline.GetValueOrDefault(path);
            if (_admitted is { Selective: true, Initial: false } partial && partial.Contains(path) &&
                SwitchPeer != null && old != null && a != null && b is { Directory: false } &&
                !b.SameBytes(old.Remote))
            {
                // A local change, a queued operation or a different parent
                // never authorizes a destructive reset of resident bytes.
                var parents = Parents(path).ToArray();
                if (db.Queue.Count == 0 && a.Stamp == old.Local.Stamp &&
                    (a == old.Local || a.Hash == Node.Deferred) && old.Local.SameBytes(old.Remote) &&
                    parents.All(p => baseline.TryGetValue(p, out var known) &&
                        known.Remote == right[p] && known.Local == left[p]))
                {
                    using var parent = _files.Parent(_files.Remote, path, right, out _);
                    if (await SwitchPeer(path, b, token)) continue;
                }
                conflicts.Add(new(Digest(JsonSerializer.Serialize(new { path, a, b, old })), Backend,
                    _scope, ActivityKind.Conflict, path, null, null, 0, "adopted"));
                continue;
            }
            if (a?.Hash == Node.Deferred)
            {
                if (Session?.OnlinePaths.Contains(path) == true && old == null &&
                    _admitted?.Contains(path) == true && b != null && a.Size == b.Size && db.Queue.Count == 0)
                {
                    matched.Add(path, JsonSerializer.Serialize(new Pair(a, b)));
                    continue;
                }
                // Do not accept new baseline bytes, settle a queued change
                // or treat the released file as missing. Other files can run.
                if (_admitted?.Contains(path) != true || old == null ||
                    db.Queue.Keys.Any(proof => JsonSerializer.Deserialize<Change>(proof) is not { } queued ||
                        queued.Path == path || queued.To == path)) throw new IOException();
                if (b != old.Remote)
                    conflicts.Add(new(Digest(JsonSerializer.Serialize(new { path, a, b, old })), Backend,
                        _scope, ActivityKind.Conflict, path, null, null, 0, "adopted"));
                continue;
            }
            if (a == old?.Local && b == old?.Remote) continue;
            if (a == null && b == null) { matched.Add(path, null); continue; }
            if (a != null && b != null && a.SameBytes(b))
            {
                matched.Add(path, JsonSerializer.Serialize(new Pair(a, b)));
                continue;
            }
            var upload = b == old?.Remote;
            if (Session != null && (!Session.Allows(path, upload, (upload ? a : b)?.Hash,
                    (upload ? b : a)?.Hash) || (upload ? a : b) == null))
            {
                conflicts.Add(new(Digest(JsonSerializer.Serialize(new { path, a, b, old })), Backend,
                    _scope, ActivityKind.Conflict, path, null, null, null, "outside approved transitions"));
                continue;
            }
            if (_admitted?.Contains(path) == true && (!upload || a == null || b == null))
            {
                // Never replace or remove an adopted object in response to
                // drift. Retain both versions until independent review.
                conflicts.Add(new(Digest(JsonSerializer.Serialize(new { path, a, b, old })), Backend,
                    _scope, ActivityKind.Conflict, path, null, null, 0, "adopted"));
                continue;
            }
            if ((!upload && a != old?.Local) || (a != null && b != null && a.Directory != b.Directory))
            {
                var stamp = Digest(JsonSerializer.Serialize(new { path, a, b, old }));
                conflicts.Add(new(stamp, Backend, _scope, ActivityKind.Conflict, path, null, null, null, stamp));
                continue;
            }
            changes.Add(new(path, upload, upload ? a : b, upload ? b : a));
        }

        // An unchanged NTFS object that moved can keep its peer's bytes.
        // Create parents first and retire old empty directories last.
        var additions = changes.Where(c => c is { From.Directory: false, Prior: null })
            .ToDictionary(c => (c.Upload, c.From!));
        var moves = new List<Change>();
        foreach (var remove in changes.Where(c => c is { From: null, Prior.Directory: false }).ToList())
        {
            var prior = baseline[remove.Path];
            if (!additions.Remove((remove.Upload, remove.Upload ? prior.Local : prior.Remote), out var arrival))
                continue;
            changes.Remove(remove);
            changes.Remove(arrival);
            moves.Add(remove with { From = arrival.From, To = arrival.Path });
        }
        changes.AddRange(moves);
        // A disappearance can also mean the file left the approved subtree.
        // Only witnessed moves inside it are eligible. Do not infer deletion.
        if (Exchange != null)
        {
            foreach (var c in changes.Where(c => _files.InsideArea(c.Path) && c.From == null))
                conflicts.Add(new(Digest(JsonSerializer.Serialize(c)), Backend, _scope,
                    ActivityKind.Conflict, c.Path, null, c.Prior?.Size, 0, "missing"));
            changes.RemoveAll(c => _files.InsideArea(c.Path) && c.From == null);
        }
        // A parent with divergent versions must not turn a descendant
        // into a one-sided deletion. Keep unrelated paths eligible.
        var blocked = conflicts.Select(c => c.Path).Concat(fenced).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static IEnumerable<string> Parents(string path)
        {
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1)) yield return path[..i];
        }
        foreach (var path in blocked) ancestors.UnionWith(Parents(path));
        changes.RemoveAll(c => ancestors.Contains(c.Path) || Parents(c.Path).Any(blocked.Contains) ||
            (c.To != null && Parents(c.To).Any(blocked.Contains)));
        // Include retained originals and a single in-flight staging file
        // before preparing the batch, not only on the next rescan.
        var retain = changes.Where(c => c.Prior is { Directory: false } && c.To == null).ToArray();
        var staged = changes.Where(c => c.From is { Directory: false } && c.To == null).ToArray();
        _files.Check(retain.Length + Math.Min(1, staged.Length),
            retain.Sum(c => c.Prior!.Size) + staged.Select(c => c.Bytes).DefaultIfEmpty().Max());
        var jobs = changes.OrderBy(c => c.From?.Directory == true ? 0 : c.From != null ? 1 : 2)
            .ThenBy(c => c.From == null ? -c.Path.Length : c.Path.Length)
            .Select(c =>
            {
                var proof = JsonSerializer.Serialize(c);
                var id = db.Queue.GetValueOrDefault(proof) ?? Guid.NewGuid().ToString("N");
                var activity = new GuardActivity(id, Backend, _scope, c.Kind, c.Path,
                    c.To, c.From?.Size ?? c.Prior?.Size, c.Bytes, Digest(proof));
                return (Change: c, Job: new ContinuousJob(activity, proof));
            }).ToArray();

        // Never schedule a copy that would put either destination beyond
        // the inventory bounds, even temporarily within the current batch.
        foreach (var upload in new[] { true, false })
        {
            var destination = upload ? right : left;
            var items = destination.Count;
            var bytes = destination.Values.Sum(node => node.Size);
            foreach (var (c, _) in jobs)
            {
                if (c.Upload != upload || c.To != null) continue;
                items += c.Prior == null ? 1 : c.From == null ? -1 : 0;
                bytes += (c.From?.Size ?? 0) - (c.Prior?.Size ?? 0);
                if (items > ContinuousFiles.MaxEntries || bytes > ContinuousFiles.MaxBytes)
                    throw new IOException();
            }
        }
        if (_admitted is { Selective: true } restricted &&
            (jobs.Any(j => !InExchange(j.Change) && (!restricted.Contains(j.Change.Path) || !j.Change.Upload ||
                j.Change.From is not { Directory: false } || j.Change.Prior == null || j.Change.To != null)) ||
             restricted.Initial && (db.Queue.Count != 0 || jobs.Length != 0 || conflicts.Count != 0)))
            throw new IOException();
        if (jobs.Length + conflicts.Count + matched.Count + db.Queue.Count != 0)
            _store.PrepareContinuous(db, matched, jobs.Select(j => j.Job).ToArray(), conflicts, _scope);
        _admitted?.Activate(token);
        var total = jobs.Sum(j => j.Change.Bytes);
        var outstanding = total;
        for (int i = 0; i < jobs.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (change, job) = jobs[i];
            var sw = Stopwatch.StartNew();
            var transfer = change.Kind is ActivityKind.Upload or ActivityKind.Download;
            var label = transfer ? change.Upload ? "Uploading" : "Downloading" : change.Kind switch
            {
                ActivityKind.LocalDelete or ActivityKind.RemoteDelete =>
                    change.Prior!.Directory ? "Removing empty folder" : "Retaining prior version",
                ActivityKind.Move or ActivityKind.Rename => "Moving",
                _ => "Creating folder"
            };
            void Progress(long copied) => Show(new(label,
                change.Path, change.Upload, copied, change.Bytes,
                sw.ElapsedMilliseconds >= 100 ? copied * 1000 / sw.ElapsedMilliseconds : 0,
                jobs.Length - i, outstanding - copied, transfer, false, false, jobs.Length, total,
                job.Activity.Operation));

            Progress(0);
            await Apply(approved.ContainsKey(change.Path), change, job.Activity, change.Upload ? left : right, change.Upload ? right : left, Progress, token);
            outstanding -= change.Bytes;
        }
        Show(conflicts.Count == 0 ? new("Watching both lab folders")
            : new("Needs attention • Conflicting edits", Blocked: true));
    }

    private bool InExchange(Change c) => Session == null && EditWriter == null && c.From != null &&
        _files.InsideArea(c.Path) && (c.To == null || _files.InsideArea(c.To));

    private async Task Apply(bool reviewed, Change c, GuardActivity activity, Dictionary<string, Node> source,
        Dictionary<string, Node> target, Action<long> progress, CancellationToken token)
    {
        var from = c.Upload ? _files.Local : _files.Remote;
        var into = c.Upload ? _files.Remote : _files.Local;
        var current = c.To ?? c.Path;
        using var a = _files.Parent(from, current, source, out var missing, c.From == null);
        using var b = _files.Parent(into, current, target, out _);
        using var oldSource = c.To == null ? null : _files.Parent(from, c.Path, source, out missing, true);
        using var oldTarget = c.To == null ? null : _files.Parent(into, c.Path, target, out _);
        var input = ContinuousFiles.Full(from, current);
        var prior = ContinuousFiles.Full(into, c.Path);
        var output = ContinuousFiles.Full(into, current);
        var adopted = _admitted?.Contains(current) == true;
        if (_admitted is { Selective: true } && !adopted && !InExchange(c)) throw new IOException();
        if (adopted && (!c.Upload || c.To != null || c.From == null || c.Prior == null)) throw new IOException();
        var plainSave = adopted && (Session?.AdmitsResidentSave(current) == true || _admitted!.Selective) &&
            (reviewed || _admitted!.SameAdoptedFile(current, c.From!.Stamp)) &&
            !new CloudPlaceholderService().QueryState(input).IsPlaceholder;
        using var src = c.From == null ? null : adopted && !plainSave
            ? _admitted!.LockResident(current, c.From.Stamp) : ContinuousFiles.Lock(input, c.From);
        using var previous = c.Prior == null ? null : ContinuousFiles.Lock(prior, c.Prior, true);
        if (previous != null)
        {
            await ContinuousFiles.Verify(previous, c.Prior!, token);
            if (c.Prior!.Directory && Directory.EnumerateFileSystemEntries(prior).Any()) throw new IOException();
        }

        using var staged = c.From is { Directory: false } && c.To == null
            ? await _files.Stage(src!, c.From, Session != null && c.Upload ? _ => { } : progress, token) : null;
        GuardReceipt reserved;
        try
        {
            if (c.To != null) await ContinuousFiles.Verify(src!, c.From!, token);
            if (c.To != null || c.From == null) ContinuousFiles.Absent(missing ?? ContinuousFiles.Full(from, c.Path));
            if (c.To != null || c.Prior == null) ContinuousFiles.Absent(output);
            if (!_store.StillCurrent(_store.ExpectedGeneration)) throw new IOException();
            _admitted?.Verify(token);
            token.ThrowIfCancellationRequested();
            var direction = c.Upload ? GuardDirection.Outgoing : GuardDirection.Incoming;
            var risk = c.From == null ? new Impact(1, 0, 0, 0, c.Prior!.Size) : c.To != null
                ? new Impact(0, 0, 1, 0, 0) : new Impact(0, 1, 0, 0, c.From.Size);
            reserved = _store.ReserveImpact(direction, GuardSource.Sync, risk,
                Math.Max(1, target.Count), RiskReason.None, null, DateTimeOffset.UtcNow, operation: activity);
            if (reserved.State != GuardState.Executing) throw new IOException();
        }
        catch
        {
            if (staged != null) ContinuousFiles.DropUnpublished(staged);
            throw;
        }

        // After dispatch, finish verification even on pause or shutdown.
        // An interruption leaves a durable guard. Never retry it from a scan.
        string? after = null;
        try
        {
            if (Session != null && c.Upload && c.From?.Directory == true)
            {
                if (_admitted == null || c.Prior != null || c.To != null || EditWriter != null ||
                    !Session.Allows(c.Path, true, null, null)) throw new IOException();
                await Session.MakeFolder(c.Path, activity.Operation, token);
            }
            else if (Session != null && c.Upload)
            {
                if (_admitted == null || EditWriter != null || c.To != null || staged == null ||
                    c.From is not { Directory: false } || c.From.Size < Session.Minimum || c.From.Size > Session.Maximum ||
                    !Session.Allows(c.Path, true, c.From.Hash, c.Prior?.Hash)) throw new IOException();
                var content = new byte[c.From.Size];
                if (RandomAccess.Read(staged, content, 0) != content.Length) throw new IOException();
                var priorItem = c.Prior == null ? null :
                    new CloudItem { Path = c.Path, Name = c.Path, Size = c.Prior.Size, Hash = c.Prior.Hash };
                var mutation = new Mutation(new(Provider.KoofrNative, _scope, true),
                    priorItem == null ? MutationKind.CreateFile : MutationKind.ReplaceFile,
                    c.Path, c.Path, priorItem, content.Length, c.From.Hash, activity.Operation);
                var receipt = await Session.ExecuteAsync(mutation, new MemoryStream(content, false), null, token);
                if (receipt is not { Dispatch: DispatchState.Answered, Outcome: Disposition.Confirmed,
                        Fault: RemoteFault.None, Actual: { IsDirectory: false } saved } ||
                    saved.Path != c.Path || saved.Name != c.Path || saved.Hash != c.From.Hash ||
                    saved.Size != c.From.Size || !_store.StillCurrent(_store.ExpectedGeneration))
                    throw new IOException();
            }
            if (EditWriter != null)
            {
                if (!c.Upload || c.Path != "original" || c.To != null || staged == null ||
                    c.Prior is not { Size: 9, Directory: false } || c.From is not { Size: 9, Directory: false })
                    throw new IOException();
                byte[] content = new byte[9];
                if (RandomAccess.Read(staged, content, 0) != content.Length) throw new IOException();
                var expected = new CloudItem { Path = c.Path, Name = c.Path, Size = 9, Hash = c.Prior.Hash };
                var plan = new Mutation(new(Provider.KoofrNative, _scope, false), MutationKind.ReplaceFile,
                    c.Path, c.Path, expected, 9, c.From.Hash, activity.Operation);
                var receipt = await EditWriter.ExecuteAsync(plan, new MemoryStream(content, false), null, token);
                if (receipt is not { Dispatch: DispatchState.Answered, Outcome: Disposition.Confirmed,
                    Fault: RemoteFault.None, Actual: { Path: "original", Name: "original", Size: 9, IsDirectory: false } } ||
                    receipt.Actual.Hash != c.From.Hash || !_store.StillCurrent(_store.ExpectedGeneration))
                    throw new IOException();
            }
            if (c.To != null) ContinuousFiles.Rename(previous!, output);
            else
            {
                if (c.Prior?.Directory == true) ContinuousFiles.RemoveEmpty(previous!);
                else if (previous != null) _files.Retain(previous, activity.Operation);
                if (c.From?.Directory == true) ContinuousFiles.NewFolder(output);
                else if (staged != null) ContinuousFiles.Rename(staged, output);
            }
            if (LoseReceipt) throw new IOException();
            if (c.From == null || c.To != null)
            {
                ContinuousFiles.Absent(missing ?? ContinuousFiles.Full(from, c.Path));
                ContinuousFiles.Absent(prior);
                target.Remove(c.Path);
            }
            if (c.From != null)
            {
                using var folder = c.From.Directory ? LocalInventory.Open(output, true) : null;
                var result = folder ?? staged ?? previous!;
                var actual = LocalInventory.Inspect(result, c.From.Directory);
                var node = c.From.Directory ? Node.Folder(actual) : new Node(actual, c.From.Hash);
                await ContinuousFiles.Verify(result, c.From, CancellationToken.None);
                target[current] = node;
                after = JsonSerializer.Serialize(c.Upload ? new Pair(c.From, node) : new Pair(node, c.From));
            }
        }
        catch
        {
            _store.RecordProgress(reserved.Id, 0, GuardState.Uncertain, activity);
            throw;
        }
        _store.RecordProgress(reserved.Id, 1, GuardState.Completed,
            activity with { LabReceipt = new ContinuousReceipt(after, InExchange(c)) });
    }

    public void Dispose()
    {
        foreach (var watch in _watch) watch.Dispose();
        _files.Dispose();
    }
}
#endif
