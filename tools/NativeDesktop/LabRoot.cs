using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Lab;
using PreflightPreview;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenCfDrive.App;

// Built only for a synthetic, temporary, per-worker desktop. There is no
// directory, account, endpoint or provider selection on this channel.
internal sealed class LabRoot(SqliteMetadataStore store, NativeSample catalog)
{
#if LIVE_LAB
    internal LiveLibrary Live { get; } = new(store, catalog);
#if LIBRARY_LAB
    internal LabSession? Session { get; set; }
    private void Phase(string value)
    {
        if (Session == null) return;
        Session.Verify(store);
        store.SetConfig("AlphaPhase", value);
        Require(store.GetConfig("AlphaPhase") == value);
    }
#endif
    private NativeAdmission? _admission;
#if LIBRARY_LAB
    internal void AcceptDirectory(string key)
    {
        Verify();
        Require(_active && _admission != null && store.PendingHold() == null);
        var path = ContinuousFiles.Full(_root, key);
        using var parent = LocalInventory.BoundRoot(_root, _admission!, Path.GetDirectoryName(path));
        if (!Directory.Exists(path)) ContinuousFiles.NewFolder(path);
        using var directory = LocalInventory.Open(path, true);
        _ = LocalInventory.Inspect(directory, true);
    }
    internal bool CanRotate(string key, long size, DateTimeOffset modified, string md5, string hash)
    {
        Verify();
        if (!_active || _switching || _admission == null || !_admission.Contains(key) ||
            store.PendingHold() != null || store.GetConfig(NativeRevision.Pending) != "" ||
            store.GetPendingChanges().Count != 0 ||
            store.Continuous(store.GetConfig("desktop-roots"), false).Queue.Count != 0) return false;
        var row = store.GetByRemotePath(key);
        var path = ContinuousFiles.Full(_root, key);
        if (row == null || row.LocalPath != path || !row.InSync || !row.IsPlaceholder ||
            row.LocalWriteUtc == null || !DateTimeOffset.TryParse(row.ModifiedUtc, out var observed) ||
            observed != modified || row.Hash != md5 || row.Size != size) return false;
        using var dir = LocalInventory.BoundRoot(_root, _admission, Path.GetDirectoryName(path));
        var state = _cloud.QueryState(path);
        if (!state.IsPlaceholder || state.FileId != row.FileId || !state.InSync ||
            (state.RawAttributes & 0x80000) != 0) return false;
        using var h = LocalInventory.Open(path, false);
        NativeAdmission.CheckIdentity(h, row.FileId, key);
        var stamp = LocalInventory.InspectOffline(h, row.FileId);
        if (stamp.Size != size || stamp.WriteTime != row.LocalWriteUtc.Value.ToFileTimeUtc()) return false;
        if (state.Partial) return CloudPlaceholderService.GetOnDiskSize(path) == 0 || Live.HasBody(key, hash);
        using var read = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(read)) == hash &&
            LocalInventory.InspectResident(read.SafeFileHandle, row.FileId) == stamp && dir.Unchanged();
    }

    // Rotate an entire connection generation, even for one file. No late
    // callback may read a newly published version through an older handle.
    internal async Task Rotate(string key, long size, DateTimeOffset modified, string md5, string hash,
        byte[] data, DateTimeOffset time, bool online, string operation, Func<Task> publish, CancellationToken token)
    {
        Require(CanRotate(key, size, modified, md5, hash));
        var old = store.GetByRemotePath(key) ?? throw new IOException();
        var path = old.LocalPath;
        var nextHash = "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data));
        var sha = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        var proof = System.Text.Json.JsonSerializer.Serialize(new { key, old.FileId, hash, md5, size, modified,
            time, nextHash, sha, data.Length, operation, store.ExpectedGeneration });
        var area = NativeWorker.DirectoryPath;
        using var anchor = new LocalInventory(area, null);
        var file = Path.Combine(area, Guid.NewGuid().ToString("N") + ".revision");
        using (var staged = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            staged.Write(data);
            staged.Flush(true);
        }
        Require(File.ReadAllBytes(file).SequenceEqual(data));
        // Keep a verified preimage whenever the old version was resident.
        if (!_cloud.QueryState(path).Partial || Live.HasBody(key, hash))
        {
            var prior = _cloud.QueryState(path).Partial ? Live.Preimage(key, hash) : File.ReadAllBytes(path);
            Require("sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(prior)) == hash);
            using var kept = new FileStream(file + ".prior", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            kept.Write(prior);
            kept.Flush(true);
        }
        await _reader!.DrainAsync(token);
        Require(CanRotate(key, size, modified, md5, hash) && _connection!.ActiveDownloads == 0);
        using var parent = LocalInventory.BoundRoot(_root, _admission!, Path.GetDirectoryName(path));
        var intent = System.Text.Json.JsonSerializer.Serialize(new { proof, file });
        Require(parent.Unchanged());
        store.SetConfig(NativeRevision.Pending, intent);
        Require(store.GetConfig(NativeRevision.Pending) == intent);
        store.RecordActivity(operation, "Koofr Native Lab", catalog.Binding, ActivityKind.Recovery,
            ActivityState.Running, key, reason: "Remote revision verified. Switching reader.");
        Verify();
        Require(CloudPlaceholderService.ReplaceResident(path, old.FileId,
            (size, old.LocalWriteUtc!.Value), data.LongLength, time) >= 0);
        await CompleteReader(old, data, time, online, operation, intent, file, hash, publish, token);
    }

    private sealed record SwitchIntent(string proof, string file);
    private sealed record VersionProof(string key, long FileId, string hash, string md5, long size,
        DateTimeOffset modified, DateTimeOffset time, string nextHash, string sha, int Length,
        string operation, string ExpectedGeneration);

    // Resume only the gap between the CF metadata update and SQLite settlement.
    // A different identity, dirty range, unobserved receipt or later remote edit
    // cannot be repaired by discarding the intent or retrying a modification.
    private async Task RecoverReader(string intent, CancellationToken token)
    {
        Verify();
        var value = System.Text.Json.JsonSerializer.Deserialize<SwitchIntent>(intent) ?? throw new IOException();
        var p = System.Text.Json.JsonSerializer.Deserialize<VersionProof>(value.proof) ?? throw new IOException();
        var dir = NativeWorker.DirectoryPath;
        Require(Path.GetDirectoryName(value.file) == dir && Path.GetExtension(value.file) == ".revision" &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(value.file), "N", out _) &&
            store.GetConfig("AlphaPhase") == "Attached" && p.ExpectedGeneration == store.ExpectedGeneration &&
            store.GetConfig("AdoptionActivated") != "" && _admission!.Contains(p.key) &&
            store.GetPendingChanges().Count == 0 && store.PendingHold() == null &&
            store.Continuous(store.GetConfig("desktop-roots"), false).Queue.Count == 0);
        using var management = new LocalInventory(dir, null);
        var old = store.GetByRemotePath(p.key) ?? throw new IOException();
        Require(old.LocalPath == ContinuousFiles.Full(_root, p.key) && old.FileId == p.FileId &&
            old.Size == p.size && old.Hash == p.md5 && old.InSync && old.IsPlaceholder &&
            DateTimeOffset.TryParse(old.ModifiedUtc, out var t) && t == p.modified);
        using var parent = LocalInventory.RecoveringRoot(_root, Path.GetDirectoryName(old.LocalPath)!, _plan!.RootId);
        using var file = LocalInventory.Open(value.file, false);
        Require(LocalInventory.Inspect(file, false).Size == p.Length && p.Length is > 0 and <= 33554432);
        var data = File.ReadAllBytes(value.file);
        Require(data.Length == p.Length &&
            "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)) == p.sha &&
            "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data)) == p.nextHash);
        await _reader!.DrainAsync(token);
        Require(parent.Unchanged() && _connection!.ActiveDownloads == 0);
        await CompleteReader(old, data, p.time, Live.IsOnline(p.key), p.operation, intent, value.file, p.hash,
            () => Live.RecoverReader(p.key, p.time, p.hash, p.operation, data, token), token);
    }

    private async Task CompleteReader(FileRecord old, byte[] data, DateTimeOffset time, bool online,
        string operation, string intent, string file, string hash, Func<Task> publish, CancellationToken token)
    {
        var key = old.RemotePath;
        var path = old.LocalPath;
        var nextHash = "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data));
        var sha = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        Verify();
        var state = _cloud.QueryState(path);
        Require(store.GetConfig(NativeRevision.Pending) == intent && state.FileId == old.FileId &&
            state.Partial && state.InSync && state.IsPlaceholder && (state.RawAttributes & 0x80000) == 0);
        using (var check = LocalInventory.Open(path, false))
        {
            NativeAdmission.CheckIdentity(check, old.FileId, key);
            var stamp = LocalInventory.InspectOffline(check, old.FileId);
            Require(stamp.Size == data.Length && stamp.WriteTime == time.UtcDateTime.ToFileTimeUtc());
            await publish();
            Verify();
            Require(LocalInventory.InspectOffline(check, old.FileId) == stamp && _cloud.QueryState(path).InSync);
            store.UpsertFile(key, path, key, old.FileId, true, false, data.Length, time, true,
                data.Length, time.UtcDateTime, nextHash);
            store.MarkDehydrated(key);
            _admission!.Advance(old, store.GetByRemotePath(key) ?? throw new IOException());
            ContinuousFiles.Node peer;
            if (online) peer = Live.OnlineNode(key) ?? throw new IOException();
            else
            {
                var dest = ContinuousFiles.Full(NativeWorker.RemotePath, key);
                using var folder = new LocalInventory(Path.GetDirectoryName(dest)!, null);
                using (var entry = LocalInventory.Open(dest, false))
                {
                    var previous = new ContinuousFiles.Node(LocalInventory.Inspect(entry, false), hash);
                    entry.Dispose();
                    using var held = ContinuousFiles.Lock(dest, previous, true);
                    await ContinuousFiles.Verify(held, previous, token);
                    ContinuousFiles.Rename(held, file + ".saved");
                }
                using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(data);
                output.Flush(true);
                File.SetLastWriteTimeUtc(output.SafeFileHandle, time.UtcDateTime);
                output.Dispose();
                using var current = LocalInventory.Open(dest, false);
                peer = new ContinuousFiles.Node(LocalInventory.Inspect(current, false), sha);
            }
            ContinuousSync.RebaseRevision(store, catalog.Binding, key, old.FileId, hash,
                new ContinuousFiles.Node(stamp, ContinuousFiles.Node.Deferred), peer);
        }
        store.ArmRevisionRead(store.GetByRemotePath(key) ?? throw new IOException(), catalog.Binding, intent);
        store.SetConfig(LiveLibrary.RevisionKey(key), intent);
        _connection!.Disconnect();
        _connection.Dispose();
        _reader!.Replace(new RecallWindow(this, _initialSource!, _expected));
        _connection = new SyncRootConnection(store, _reader) { NativeRangeAccepted = Accepted, MeasureFetch = Measure };
        Require(_connection.Connect(_root));
        Verify();
        store.RecordActivity(operation, "Koofr Native Lab", catalog.Binding, ActivityKind.Recovery,
            ActivityState.Succeeded, key, size: data.Length, transferred: data.Length, reason: "Verified remote revision installed");
        store.SetConfig(NativeRevision.Pending, "");
    }
    private IRangeSource? _initialSource;

    internal void AcceptOnline(string key, long length, string hash, DateTimeOffset modified)
    {
        Verify();
        Require(_active && _admission != null && key.Split('/').All(MigrationPreflight.ValidName) &&
            store.PendingHold() == null && store.GetByRemotePath(key) == null &&
            length is >= 0 and <= 33554432 && Live.IsOnline(key));
        var Arrival = key;
#else
    private const string Arrival = "arrival.txt";
    internal void AcceptArrival(byte[] bytes, DateTimeOffset modified)
    {
        Verify();
        Require(_active && _admission != null && bytes.AsSpan().SequenceEqual("cloud-created"u8) &&
            store.PendingHold() == null && store.GetByRemotePath(Arrival) == null);
        var length = bytes.Length;
        var hash = "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes));
#endif
        var path = ContinuousFiles.Full(_root, Arrival);
        var parentPath = Path.GetDirectoryName(path)!;
        using var parent = LocalInventory.BoundRoot(_root, _admission!, parentPath);
        ContinuousFiles.Absent(path);
        var created = _cloud.CreatePlaceholders(parentPath, [new(RemotePath: Arrival, RelativePath: Path.GetFileName(path), length, modified, false)]);
        Require(created.Created == 1 && created.Failed == 0);
        using var handle = LocalInventory.Open(path, false);
        var state = _cloud.QueryState(path);
        Require(state.IsPlaceholder && state.InSync && (length == 0 || state.Partial));
        NativeAdmission.CheckIdentity(handle, state.FileId, Arrival);
        var stamp = LocalInventory.InspectOffline(handle, state.FileId);
        Require(stamp.Size == length && stamp.WriteTime == modified.UtcDateTime.ToFileTimeUtc());
        store.UpsertFile(Arrival, path, Arrival, state.FileId, true, false, length,
            modified, true, length, modified.UtcDateTime, hash);
        var row = store.GetByRemotePath(Arrival) ?? throw new IOException();
#if LIBRARY_LAB
        _admission!.AttachArrival(row, true, true);
#else
        _admission!.AttachArrival(row, true);
#endif
        store.ObserveLabResidency(row, catalog.Binding, 0, false, 0, arrival: true);
    }
#endif
    private Guid _id = Guid.NewGuid(), _provider = Guid.NewGuid();
    private readonly CloudPlaceholderService _cloud = new();
    private readonly string _root = NativeWorker.LocalPath;
    private AdoptionPlan? _plan;
    private SafeFileHandle? _held;
    private FileStream? _lease;
    private EventWaitHandle? _ownership;
    private SyncRootConnection? _connection;
    private NativeEpoch? _reader;
    private bool _registered;
    private readonly System.Collections.Concurrent.ConcurrentQueue<long[]> _fetches = new();
    private void Measure(long start, long size, long delivered, long read, long record)
    {
        if (_fetches.Count < 4096) _fetches.Enqueue([start, size, delivered, read, record]);
    }
    internal string Fetches() => System.Text.Json.JsonSerializer.Serialize(_fetches.ToArray());
    private bool _detach;
#if READ_ONLY_VISIT
    private static readonly byte[] Purpose = "OpenCfDrive.LiveReader/22"u8.ToArray();
#elif LIBRARY_LAB
    private static readonly byte[] Purpose = "OpenCfDrive.ScopeLibrary/23"u8.ToArray();
#elif LIVE_LAB
    private static readonly byte[] Purpose = "OpenCfDrive.LiveTemporaryRoot/22"u8.ToArray();
#else
    private static readonly byte[] Purpose = "OpenCfDrive.TemporaryRoot/20"u8.ToArray();
#endif
    internal sealed record Resume(string Workspace, string Generation, Guid Root, Guid Provider, AdoptionPlan Plan, string? Directory = null);

    internal string Ticket(bool detach)
    {
        Verify();
        Require(store.PendingHold() == null && store.GetConfig(NativeRevision.Pending) == "" &&
            store.StillCurrent(store.ExpectedGeneration) && _connection?.ActiveDownloads == 0);
        _detach = detach;
        return Encode();
    }

    private string Encode()
    {
        var ticket = new Resume(Path.GetFileName(NativeWorker.DirectoryPath)["ocfd-native20-".Length..],
            store.ExpectedGeneration!, _id, _provider, _plan!, _root);
        var value = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ticket), Purpose,
            System.Security.Cryptography.DataProtectionScope.CurrentUser));
        return value;
    }

    internal static Resume Decode(string? line)
    {
        if (line is not { Length: > 64 and < 8192 }) throw new IOException();
        return System.Text.Json.JsonSerializer.Deserialize<Resume>(System.Security.Cryptography.ProtectedData.Unprotect(
            Convert.FromBase64String(line), Purpose, System.Security.Cryptography.DataProtectionScope.CurrentUser))
            ?? throw new IOException();
    }

    internal async Task<ContinuousSync> Reconnect(Resume saved, Action notify, CancellationToken token)
    {
#if LIBRARY_LAB
        if (Session != null)
        {
            Require(saved.Directory == _root);
            if (store.GetConfig("AlphaPhase") is "Register" or "Convert")
            {
                Require(store.PendingHold() == null && store.GetConfig("AdoptionActivated") == "");
                _id = saved.Root;
                _provider = saved.Provider;
                _plan = saved.Plan;
                _held = LocalInventory.Open(_root, true);
                Require(CloudPlaceholderService.RootIdentity(_root) == _plan.RootId);
                if (SyncRootRegistrar.RegistrationMatches(_root, _id, _provider))
                {
                    _registered = true;
                    Verify();
                }
                else
                {
                    Require(store.GetConfig("AlphaPhase") == "Register");
                    Outside(_root);
                    Register();
                }
                return await ConvertAndStart(_plan, notify, token);
            }
            Require(store.GetConfig("AlphaPhase") is "Attached" or "Recall");
        }
#endif
        _id = saved.Root;
        _provider = saved.Provider;
        _plan = saved.Plan;
        _held = LocalInventory.Open(_root, true);
        Require(store.PendingHold() == null &&
#if LIBRARY_LAB
            (store.GetConfig(NativeRevision.Pending) == "" || Session?.Saved == true && NativeWorker.Direct) &&
#else
            store.GetConfig(NativeRevision.Pending) == "" &&
#endif
            store.GetConfig("AdoptionActivated") != "" && store.StillCurrent(saved.Generation) &&
            CloudPlaceholderService.RootIdentity(_root) == _plan.RootId &&
            SyncRootRegistrar.RegistrationMatches(_root, _id, _provider));
        _ownership = SqliteMetadataStore.OwnRoot(_root);
        _lease = store.AcquireAdoption();
        var target = new HostedVerifier(_root, store.DbPath, _cloud, catalog, _plan, () => { })
            { Scope = catalog.Binding, VerifyTemporaryOwner = Verify };
        string? arrival = null;
#if LIVE_LAB && !LIBRARY_LAB
        if (Live.HasArrival) arrival = Arrival;
#endif
        var proof = await NativeAdmission.ReviewAsync(store, catalog.Backend, _plan.Approval,
            target, _lease, _ownership, false, token, arrival, _root);
        var pin = await catalog.Backend.StatAsync(Original, token);
        var row = store.GetByRemotePath(Original) ?? throw new IOException();
        if (row.Hash != pin.Hash
#if LIBRARY_LAB
            && !Live.Revised(Original)
#endif
            )
        {
            using var folder = new LocalInventory(NativeWorker.RemotePath, null);
            var path = Path.Combine(NativeWorker.RemotePath, Original);
            using var leaf = LocalInventory.Open(path, false);
            var stamp = LocalInventory.Inspect(leaf, false);
            Require(stamp.Size == row.Size && row.Size is > 0 and <= 4194304);
            _expected = File.ReadAllBytes(path);
            _revision = NativeSample.Revision(new UTF8Encoding(false, true).GetString(_expected),
                DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(
                    DateTime.FromFileTimeUtc(stamp.WriteTime)).ToUnixTimeMilliseconds()));
            pin = await _revision.StatAsync(Original, token);
            Require(pin.Hash == row.Hash && pin.ModifiedTime?.UtcDateTime == row.LocalWriteUtc);
        }
        var source = await (_revision ?? catalog.Backend).BindVersionAsync(pin, token);
#if LIBRARY_LAB
        _initialSource = source;
#endif
        _reader = new NativeEpoch(new RecallWindow(this, source, _expected));
        _connection = new SyncRootConnection(store, _reader) { NativeRangeAccepted = Accepted, MeasureFetch = Measure };
        Require(_connection.Connect(_root));
#if LIBRARY_LAB
        if (store.GetConfig(NativeRevision.Pending) is { Length: > 0 } interrupted)
        {
            _registered = true;
            _admission = proof;
            await RecoverReader(interrupted, token);
        }
#endif
        var sync = CloudSyncEngine.OpenNativeLab(store, catalog.Backend, notify, proof);
#if LIVE_LAB
        sync.Session = Live;
        _admission = proof;
#endif
        _registered = true;
        _active = true;
        return sync;
    }
    private static string Original => NativeSample.Primary;
    private static void Require(bool ok) { if (!ok) throw new IOException(); }

    internal static void Outside(string path)
    {
        var status = CfApi.CfGetSyncRootInfoByPath(path, 0, out _, sizeof(long), out _);
        if (status != unchecked((int)0x80070186))
            throw new IOException("Expected an unregistered location.", status);
        Require(!SyncRootRegistrar.IsSyncRoot(path));
    }

    internal async Task<string> Scan(CancellationToken token)
    {
        Require(_plan == null);
        foreach (var side in new[] { _root, NativeWorker.RemotePath })
        {
#if LIBRARY_LAB
            if (Session != null && side == _root)
            {
                using var selected = new LocalInventory(side, null);
                Outside(side);
                continue;
            }
#endif
            ContinuousFiles.NewFolder(side);
            using var held = new LocalInventory(side, null);
            Outside(side);
#if LIBRARY_LAB
            foreach (var folder in LiveLibrary.Folders)
            {
                var sub = ContinuousFiles.Full(side, folder);
                using var parent = new LocalInventory(Path.GetDirectoryName(sub)!, null);
                ContinuousFiles.NewFolder(sub);
            }
#endif
            foreach (var (key, text) in NativeSample.Payloads())
            {
                var path = ContinuousFiles.Full(side, key);
                using var parent = new LocalInventory(Path.GetDirectoryName(path)!, null);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                file.Write(NativeSample.Body(text));
            }
        }
        var issues = new List<string>();
#if LIBRARY_LAB
        using var findings = new ReportStore();
#endif
        var (plan, report) = await store.PreviewAdoptionAsync(_root, catalog.Binding, catalog, token, row =>
        {
#if LIBRARY_LAB
            findings.Append(row);
#endif
            if (row.Finding is not (Finding.Identical or Finding.Directory))
                issues.Add($"{row.Finding} • {row.LocalPath ?? row.RemotePath} • {row.Reason}");
        });
#if LIBRARY_LAB
        findings.Finish(report);
        for (long page = 0; page * 20 < report.Entries; page++)
        {
            var result = findings.Read(null, "", page, 20);
            using var file = new FileStream(Path.Combine(NativeWorker.DirectoryPath, $"findings-{page}.txt"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file);
            foreach (var item in result.Rows)
                writer.WriteLine($"{item.Finding}    {item.LocalPath ?? item.RemotePath}    {item.Reason}");
        }
        if (Session != null && (issues.Count > 0 || plan.Excluded != 0))
        {
            var review = Path.Combine(NativeWorker.DirectoryPath, "Review.txt");
            using var output = new FileStream(review, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(output);
            foreach (var issue in issues) writer.WriteLine(issue);
            return $"Review required • {report.MatchedFiles} matched • {issues.Count} exceptions";
        }
#endif
#if LIBRARY_LAB
        Require(plan.Excluded == 0 && report.MatchedFiles == NativeSample.Payloads().Length &&
            report.ReusableBytes == NativeSample.Payloads().Sum(p => NativeSample.Body(p.Text).Length));
#elif READ_ONLY_VISIT
        Require(plan.Excluded == 0 && report.MatchedFiles == 3 && report.ReusableBytes == 98334);
#else
        Require(plan.Excluded == 0 && report.MatchedFiles == 3 && report.ReusableBytes == 65543);
#endif
        _plan = plan;
        return $"Matched {report.MatchedFiles} • Excluded 0 • {report.ReusableBytes:N0} bytes";
    }

    private void Register()
    {
        var identity = Encoding.UTF8.GetBytes($"opencfdrive:{_provider:D}:{_id:D}");
        var pin = GCHandle.Alloc(identity, GCHandleType.Pinned);
        try
        {
            var registration = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = $"NativeDesktop-{_provider:N}", ProviderVersion = "1.0",
                SyncRootIdentity = pin.AddrOfPinnedObject(), SyncRootIdentityLength = (uint)identity.Length
            };
            var policy = new CF_SYNC_POLICIES
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL },
                Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL }
            };
            Outside(_root);
            Require(CfApi.Succeeded(CfApi.CfRegisterSyncRoot(_root, ref registration, ref policy,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT)));
            _registered = true;
            Verify();
        }
        finally { pin.Free(); }
    }

    internal void Verify()
    {
        Require(_registered && _held is { IsClosed: false } && _plan != null &&
            CloudPlaceholderService.RootIdentity(_root) == _plan.RootId &&
            SyncRootRegistrar.RegistrationMatches(_root, _id, _provider));
    }

    internal async Task<ContinuousSync> Start(Action notify, CancellationToken token)
    {
        var plan = _plan ?? throw new IOException();
        Require(_held == null);
        _held = LocalInventory.Open(_root, true);
        _ = LocalInventory.Inspect(_held, true);
        Require(CloudPlaceholderService.RootIdentity(_root) == plan.RootId);
        using (var before = new LocalInventory(_root, null))
        {
#if LIBRARY_LAB
            var names = NativeSample.Payloads().Select(p => p.Name).Concat(LiveLibrary.Folders).ToHashSet(StringComparer.Ordinal);
            void Check(LocalInventory inventory, string folder)
            {
                foreach (var item in inventory.Children(folder, token))
                {
                    Require(names.Remove(item.Path) && item.Snapshot != null &&
                        item.Directory == LiveLibrary.Folders.Contains(item.Path));
                    if (!item.Directory) continue;
                    Outside(ContinuousFiles.Full(_root, item.Path));
                    using var sub = new LocalInventory(ContinuousFiles.Full(_root, item.Path), item.Snapshot);
                    Check(sub, item.Path);
                }
                Require(inventory.Unchanged());
            }
            Check(before, "");
            Require(names.Count == 0);
#else
            var all = before.Children("", token).ToArray();
            Require(all.Length == NativeSample.Payloads().Length && all.All(f => f.Snapshot != null && !f.Directory &&
                NativeSample.Payloads().Any(p => p.Name == f.Path)));
#endif
        }
        store.SaveAdoption(plan, plan.Approval);
#if LIBRARY_LAB
        if (Session != null)
        {
            Session.Save(store, Encode());
            Phase("Register");
        }
#endif
        Register();
        return await ConvertAndStart(plan, notify, token);
    }

    private async Task<ContinuousSync> ConvertAndStart(AdoptionPlan plan, Action notify, CancellationToken token)
    {
#if LIBRARY_LAB
        Phase("Convert");
#endif
        var pin = await catalog.Backend.StatAsync(Original, token);
        var source = await catalog.Backend.BindVersionAsync(pin, token);
#if LIBRARY_LAB
        _initialSource = source;
#endif
        _reader = new NativeEpoch(new RecallWindow(this, source, _expected));
        _connection = new SyncRootConnection(store, _reader) { NativeRangeAccepted = Accepted, MeasureFetch = Measure };
        Require(_connection.Connect(_root));
        var target = new HostedVerifier(_root, store.DbPath, _cloud, catalog, plan, () => { })
            { Scope = catalog.Binding, VerifyTemporaryOwner = Verify };
        var result = await store.AdoptAsync(_root, plan.Approval, target, null, token);
        Require(!result.Cancelled && result.Verified == plan.Header.Count && result.Failed == 0);
        _ownership = SqliteMetadataStore.OwnRoot(_root);
        _lease = store.AcquireAdoption();
        var proof = await NativeAdmission.ReviewAsync(store, catalog.Backend, plan.Approval,
            target, _lease, _ownership, true, token, selectedRoot: _root);
        var sync = CloudSyncEngine.OpenNativeLab(store, catalog.Backend, notify, proof);
#if LIVE_LAB
        sync.Session = Live;
        _admission = proof;
#endif
        try
        {
            await sync.Run(token);
            Require(!proof.Initial && !sync.Progress.Blocked && catalog.Backend.BytesReceived == 0);
#if LIBRARY_LAB
            Phase("Attached");
#endif
            _active = true;
            return sync;
        }
        catch { sync.Dispose(); throw; }
    }

    private volatile bool _active;
    private volatile bool _switching;
    private volatile string? _releasing;
    private NativeKoofrBackend? _revision;
    private byte[] _expected = NativeSample.Body(NativeSample.Payloads().Single(x => x.Name == Original).Text);

    internal async Task<string> ReviewRemote(CancellationToken token)
    {
        Verify();
        var row = store.GetByRemotePath(Original) ?? throw new IOException();
        var path = Path.Combine(_root, Original);
        var state = _cloud.QueryState(path);
        if (!state.InSync || state.FileId != row.FileId || (state.RawAttributes & 0x80000) != 0)
            return "Keep both copies • Local file pinned, changed or unavailable";
        using var peer = new LocalInventory(NativeWorker.RemotePath, null);
        var mirror = Path.Combine(NativeWorker.RemotePath, Original);
        using var guard = LocalInventory.Open(mirror, false);
        var snap = LocalInventory.Inspect(guard, false);
        if (snap.Size is < 1 or > 4194304) return "Keep both copies • Review supports small UTF-8 samples";
        var next = File.ReadAllBytes(mirror);
        if (_expected.SequenceEqual(next)) return "No change";
        // Finish this small frozen version first. Never let the new peer's
        // bytes fill a hole in the old file. Preserve the complete old
        // version before attempting any change to its metadata.
        if (state.Partial) await Task.Run(() => FinishCurrent(Original, _expected), token);
        await _reader!.Capture().WaitForIdle(token);
        var text = new UTF8Encoding(false, true).GetString(next);
        var candidate = NativeSample.Revision(text, DateTimeOffset.FromUnixTimeMilliseconds(
            new DateTimeOffset(DateTime.FromFileTimeUtc(snap.WriteTime)).ToUnixTimeMilliseconds()));
        var op = Guid.NewGuid().ToString("N");
        try
        {
            var item = await candidate.StatAsync(Original, token);
            Require(item.Size == next.Length && item.Hash ==
                "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(next)));
            var vault = Path.Combine(NativeWorker.DirectoryPath, "LabVault");
            using var safe = new LocalInventory(vault, null);
            using (var leaf = LocalInventory.Open(path, false))
            {
                var stamp = LocalInventory.InspectResident(leaf, row.FileId);
                if (stamp.Size != _expected.Length || stamp.WriteTime != row.LocalWriteUtc?.ToFileTimeUtc() ||
                    !File.ReadAllBytes(path).SequenceEqual(_expected)) return "Keep both copies • Local edit";
                using var saved = new FileStream(Path.Combine(vault, op + ".saved"), FileMode.CreateNew);
                saved.Write(_expected);
                saved.Flush(true);
            }
            store.RecordActivity(op, "native-desktop", catalog.Binding, ActivityKind.Download,
                ActivityState.Running, Original, size: next.Length, reason: "Review mirror revision");
            _switching = true;
            _connection = await NativeRevision.SwitchAsync(store, _root, catalog.Binding, item, candidate,
                _reader!, _connection!, Verify, source => new RecallWindow(this, source, next), token);
            _revision?.Dispose();
            _revision = candidate;
            _expected = next;
            var restored = await Task.Run(() => File.ReadAllBytes(path));
            await _reader.Capture().WaitForIdle(token);
            Verify();
            Require(restored.SequenceEqual(next) && !_cloud.QueryState(path).Partial &&
                candidate.BytesReceived == next.Length && LocalInventory.Inspect(guard, false) == snap);
            store.RecordActivity(op, "native-desktop", catalog.Binding, ActivityKind.Download,
                ActivityState.Succeeded, Original, size: next.Length, transferred: candidate.BytesReceived);
            store.SetConfig(NativeRevision.Pending, "");
            _connection.NativeRangeAccepted = Accepted;
            _connection.MeasureFetch = Measure;
            _switching = false;
            return $"Updated • Verified {next.Length:N0} bytes";
        }
        catch
        {
            _active = false;
            store.RecordActivity(op, "native-desktop", catalog.Binding, ActivityKind.Download,
                ActivityState.Unknown, Original, reason: "Review version before continuing");
            throw;
        }
        finally { if (_revision != candidate) candidate.Dispose(); }
    }
    private sealed class RecallWindow(LabRoot owner, IRangeSource source, byte[] original) : IRangeSource
    {
        private readonly string _pin = "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(original));
        public async Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken token = default)
        {
#if LIBRARY_LAB
            if (owner.Live.IsOnline(path) || owner.Live.Revised(path))
            {
                var (bytes, pin) = await owner.Live.ReadWindow(path, token);
                owner.CheckRead(path, bytes, pin);
                Require(offset >= 0 && length > 0 && length <= bytes.Length - offset);
                return new MemoryStream(bytes, (int)offset, (int)length, false);
            }
#endif
            var expected = path == Original ? original : owner.OtherSample(path);
            Require(offset >= 0 && length > 0 && length <= expected.Length - offset);
            owner.CheckRead(path, expected, path == Original ? _pin : null);
#if LIVE_LAB
            // Complete the broker's independent multi-request verification
            // before starting the per-range local adapter deadline.
            await owner.Live.Content(path, expected, token);
#endif
#if LIVE_LAB && !LIBRARY_LAB
            if (path == Arrival)
            {
                var payload = await owner.Live.Content(path, expected, token);
                owner.CheckRead(path, expected);
                return new MemoryStream(payload, (int)offset, (int)length, writable: false);
            }
#endif
            var reader = path == Original ? source : await owner.OtherSource(path, token);
            await using var range = await reader.OpenRangeAsync(path, offset, length, token);
            var buffer = new byte[(int)length];
            await range.ReadExactlyAsync(buffer, token);
            Require(range.ReadByte() == -1 && expected.AsSpan((int)offset, (int)length).SequenceEqual(buffer));
            owner.CheckRead(path, expected, path == Original ? _pin : null);
            return new MemoryStream(buffer, writable: false);
        }
    }

    private byte[] OtherSample(string key) =>
#if LIBRARY_LAB
        Live.IsOnline(key) || Live.Revised(key) ? Live.OnlineBytes(key, default).GetAwaiter().GetResult() :
#elif LIVE_LAB
        key == Arrival ? "cloud-created"u8.ToArray() :
#endif
        NativeSample.Body(NativeSample.Payloads().Single(item => item.Name == key && key != Original).Text);

    private async Task<IRangeSource> OtherSource(string key, CancellationToken token)
    {
        var pin = await catalog.Backend.StatAsync(key, token);
        return await catalog.Backend.BindVersionAsync(pin, token);
    }

    private void CheckRead(string key, byte[] expected, string? pinned = null)
    {
        Verify();
        var row = store.GetByRemotePath(key) ?? throw new IOException();
        Require(_active && key != _releasing && store.StillCurrent(store.ExpectedGeneration) && store.PendingHold() == null &&
            (_switching || store.GetConfig(NativeRevision.Pending) == "") &&
            row.LocalPath == ContinuousFiles.Full(_root, key) && row.FileIdentity == key && row.InSync &&
            row.Size == expected.Length && row.Hash ==
                (pinned ?? "md5:" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(expected))));
    }

    private void Accepted(string key, long delivered, bool resident)
    {
        var row = store.GetByRemotePath(key) ?? throw new IOException();
        store.ObserveLabResidency(row, catalog.Binding, delivered, resident);
    }

    private void FinishCurrent(string key, byte[] expected)
    {
        CheckRead(key, expected);
        var row = store.GetByRemotePath(key) ?? throw new IOException();
        var path = row.LocalPath;
        using var held = LocalInventory.Open(path, false);
        NativeAdmission.CheckIdentity(held, row.FileId, key);
        var stamp = LocalInventory.InspectOffline(held, row.FileId);
        Require(stamp.Size == row.Size && stamp.WriteTime == row.LocalWriteUtc?.ToFileTimeUtc() &&
            _cloud.QueryState(path).InSync && CfApi.Succeeded(_cloud.Hydrate(path)));
        Require(LocalInventory.InspectResident(held, row.FileId) == stamp && !_cloud.QueryState(path).Partial &&
            File.ReadAllBytes(path).SequenceEqual(expected));
        store.MarkHydrated(key);
    }

    internal Task<string> Release(CancellationToken token) => Release(Original, token);

    internal async Task<string> ReleaseSamples(CancellationToken token)
    {
        int released = 0;
        foreach (var (key, text) in NativeSample.Payloads())
        {
            if (text.Length == 0) continue;
            if ((await Release(key, token)).StartsWith("Released", StringComparison.Ordinal))
                released++;
        }
        return $"Released {released} • {NativeSample.Payloads().Count(x => x.Text.Length > 0) - released} retained. Open the samples to download again.";
    }

    // Dehydrate only admitted generated objects. Reject writers and stale
    // identities on the very handle used for the change. No metadata reset.
    private async Task<string> Release(string key, CancellationToken token)
    {
        Verify();
        var row = store.GetByRemotePath(key) ?? throw new IOException();
        var path = ContinuousFiles.Full(_root, key);
        var expected =
#if LIBRARY_LAB
            Live.Revised(key) ? OtherSample(key) :
#endif
            key == Original ? _expected : OtherSample(key);
        var state = _cloud.QueryState(path);
        if (!state.InSync || state.Partial || state.FileId != row.FileId || (state.RawAttributes & 0x80000) != 0 ||
            store.PendingHold() != null || store.GetPendingChanges().Count != 0 ||
            store.Continuous(store.GetConfig("desktop-roots"), false).Queue.Count != 0)
            return "Keep resident • File pinned, edited or unavailable";
        var copy = ContinuousFiles.Full(NativeWorker.RemotePath, key);
        using var peer = new LocalInventory(Path.GetDirectoryName(copy)!, null);
        using var guard = LocalInventory.Open(copy, false);
        if (LocalInventory.Inspect(guard, false).Size != expected.Length ||
            !File.ReadAllBytes(copy).SequenceEqual(expected)) return "Keep resident • Review mirror change first";
#if LIBRARY_LAB
        await Live.Revalidate(key, expected, token);
#endif
#if LIBRARY_LAB
        if (!Live.Revised(key))
#endif
        {
            var source = key == Original ? _revision ?? catalog.Backend : catalog.Backend;
            var pinned = await source.StatAsync(key, token);
            Require(pinned.Size == expected.Length && pinned.Hash == row.Hash);
        }
        CheckRead(key, expected);
        _releasing = key;
        try
        {
            await _reader!.Capture().WaitForIdle(token);
            return Dehydrate(key, row, path, expected);
        }
        finally { _releasing = null; }
    }

    private string Dehydrate(string key, FileRecord row, string path, byte[] expected)
    {
        var before = CloudPlaceholderService.GetOnDiskSize(path);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var handle = file.SafeFileHandle;
            NativeAdmission.CheckIdentity(handle, row.FileId, key);
            var stamp = LocalInventory.InspectResident(handle, row.FileId);
            Require(stamp.Size == expected.Length && stamp.WriteTime == row.LocalWriteUtc?.ToFileTimeUtc());
            var actual = new byte[expected.Length];
            file.ReadExactly(actual);
            var checkedState = _cloud.QueryState(path);
            Require(actual.SequenceEqual(expected) && checkedState.InSync && !checkedState.Partial &&
                (checkedState.RawAttributes & 0x80000) == 0 && store.StillCurrent(store.ExpectedGeneration));
            Verify();
            Require(CfApi.Succeeded(CfApi.CfDehydratePlaceholder(handle.DangerousGetHandle(), 0, -1,
                CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE, IntPtr.Zero)));
            GC.KeepAlive(handle);
        }
        var after = CloudPlaceholderService.GetOnDiskSize(path);
        Require(after >= 0 && (before > after || key != Original && before == after) &&
            _cloud.QueryState(path).Partial);
        store.ObserveLabResidency(row, catalog.Binding, 0, false, before - after);
        return before > after ? $"Released • {before - after:N0} bytes" : "Released • Allocation unchanged";
    }

    internal async Task<string> Partial(CancellationToken token)
    {
        Require(_expected.Length >= 65536);
        var released = await Release(token);
        if (!released.StartsWith("Released", StringComparison.Ordinal)) return released;
        var path = Path.Combine(_root, Original);
        var row = store.GetByRemotePath(Original) ?? throw new IOException();
        using var file = CreateFileW(path, 0x40080, FileShare.Read, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        NativeAdmission.CheckIdentity(file, row.FileId, Original);
        Require(CfApi.Succeeded(CfApi.CfHydratePlaceholder(file.DangerousGetHandle(), 0, 4096,
            CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero)));
        await _reader!.Capture().WaitForIdle(token);
        long[] ranges = new long[128];
        Require(CfApi.Succeeded(HostedVerifier.CfGetPlaceholderRangeInfo(file, 1, 0, _expected.Length,
            ranges, 1024, out var returned)) && returned == 16 && ranges[0] == 0 &&
            ranges[1] >= 4096 && ranges[1] < _expected.Length && _cloud.QueryState(path).Partial &&
            store.GetByRemotePath(Original)?.IsHydrated == false);
        return $"Partial • {ranges[1]} of {_expected.Length} bytes";
    }

    internal async Task<string> Recall(CancellationToken token, bool cached = false)
    {
        var path = Path.Combine(_root, Original);
        var expected = _expected;
        var source = _revision ?? catalog.Backend;
        // The explicit cold-recall diagnostic must exercise the full upstream
        // fetch even if a previous version check has already warmed this pin.
        if (!cached) source.EvictVerified(Original);
        var hits = source.BytesFromCache;
        var count = source.BytesReceived;
        var released = await Release(token);
        if (!released.StartsWith("Released", StringComparison.Ordinal)) return released;
        var restored = await Task.Run(() => File.ReadAllBytes(path));
        await _reader!.Capture().WaitForIdle(token);
        Verify();
        Require(restored.SequenceEqual(expected) && !_cloud.QueryState(path).Partial);
        if (cached)
        {
            Require(source.BytesReceived == count && source.BytesFromCache - hits == expected.Length);
            return $"Cached • Verified {expected.Length:N0} bytes via CFAPI";
        }
        Require(source.BytesReceived - count == expected.Length && source.BytesFromCache == hits);
        return $"Restored • Verified {expected.Length:N0} bytes via CFAPI";
    }

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfRevertPlaceholder(SafeFileHandle file, uint flags, IntPtr overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint attributes, IntPtr template);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, uint bytes, out uint returned);

    private void RestoreOrdinary(string path, long expectedId, long catalogSize, byte[] expected)
    {
        // Unregistration may silently skip a placeholder. Restore only this
        // admission's resident file, with writers and renames excluded.
        Verify();
        var key = Path.GetRelativePath(_root, path).Replace('\\', '/');
        Require(!_cloud.QueryState(path).Partial);
        // WRITE_DAC and FILE_READ_ATTRIBUTES, no data-access handle during revert.
        using var handle = CreateFileW(path, 0x40080, FileShare.Read, IntPtr.Zero,
            FileMode.Open, 0x00300000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Cannot lock placeholder.", Marshal.GetHRForLastWin32Error());
        var stamp = LocalInventory.InspectResident(handle, expectedId);
        var identity = CloudPlaceholderService.BuildFileIdentity(key);
        var info = new byte[8192];
        Require(CfApi.Succeeded(CfGetPlaceholderInfo(handle, 0, info, (uint)info.Length, out var count)) &&
            count >= 28 + identity.Length && BitConverter.ToInt32(info, 24) == identity.Length &&
            BitConverter.ToInt64(info, 8) == expectedId && info.AsSpan(28, identity.Length).SequenceEqual(identity));
        Require(!_cloud.QueryState(path).Partial);
        using (var data = File.OpenRead(path))
        {
            Require(data.Length == stamp.Size && System.Security.Cryptography.SHA256.HashData(data).SequenceEqual(expected));
            var initial =
#if LIBRARY_LAB
                Session != null && store.GetConfig("AlphaPhase") == "Retire" ? null :
#endif
                key == Original ? _expected : OtherSample(key);
            if (initial == null || data.Length != catalogSize || !_cloud.QueryState(path).InSync ||
                !System.Security.Cryptography.SHA256.HashData(initial).SequenceEqual(expected))
            {
                // An edit can leave the provider length stale. Keep an independent
                // copy before reconciling it. Never acknowledge an unsent edit.
                using var parent = new LocalInventory(NativeWorker.DirectoryPath, null);
                var copy = Path.Combine(NativeWorker.DirectoryPath, Guid.NewGuid().ToString("N") + ".retained");
                using var backup = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                data.Position = 0;
                data.CopyTo(backup);
                backup.Flush(true);
                backup.Position = 0;
                Require(System.Security.Cryptography.SHA256.HashData(backup).SequenceEqual(expected));
            }
        }
        // Update the current length only, on the same locked object. No
        // dehydration, mark-in-sync flag or change of placeholder identity.
        var metadata = Marshal.AllocHGlobal(Marshal.SizeOf<CF_FS_METADATA>());
        var pin = GCHandle.Alloc(identity, GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(new CF_FS_METADATA { FileSize = stamp.Size }, metadata, false);
            Require(CfApi.Succeeded(CfApi.CfUpdatePlaceholder(handle.DangerousGetHandle(), metadata,
                pin.AddrOfPinnedObject(), (uint)identity.Length, IntPtr.Zero, 0,
                CF_UPDATE_FLAGS.CF_UPDATE_FLAG_NONE, out _, IntPtr.Zero)));
        }
        finally { pin.Free(); Marshal.FreeHGlobal(metadata); }
        Require(!_cloud.QueryState(path).Partial);
        using (var verified = File.OpenRead(path))
            Require(System.Security.Cryptography.SHA256.HashData(verified).SequenceEqual(expected));
        var status = CfRevertPlaceholder(handle, 0, IntPtr.Zero);
        if (status != 0) throw new IOException("Placeholder restoration failed.", status);
        var after = LocalInventory.Inspect(handle, false);
        using var restored = File.OpenRead(path);
        Require(after.Id == stamp.Id && after.Volume == stamp.Volume && after.Size == stamp.Size &&
            System.Security.Cryptography.SHA256.HashData(restored).SequenceEqual(expected));
    }

#if LIBRARY_LAB
    private string? _archived;
    internal void PrepareArchive(Resume resume)
    {
        // No handoff, connection, queue change, success event or guard
        // clearance. Only retire this ticket's fully resident registration.
        _id = resume.Root;
        _provider = resume.Provider;
        _plan = resume.Plan;
        _held = LocalInventory.Open(_root, true);
        _ownership = SqliteMetadataStore.OwnRoot(_root);
        _lease = store.AcquireAdoption();
        var job = ContinuousSync.PendingUpload(store);
        Require(store.GetConfig("restricted-operation") == job.Operation &&
            store.StillCurrent(resume.Generation) && store.GetAll().All(f =>
                f.LocalPath == Path.Combine(_root, f.RemotePath) && !_cloud.QueryState(f.LocalPath).Partial));
        _archived = job.Operation;
        _registered = true;
        Verify();
    }
#endif
#if LIBRARY_LAB
    // A disconnect is a separate operation from exiting the worker. The
    // manifest is durable before the first revert. Only a fully resident,
    // matching object can be resumed, including after a partial revert.
    private sealed record Retiring(long Id, long Size, byte[] Hash);
    private bool _retiring;
    internal void ResumeRetirement(Resume saved)
    {
        Require(Session != null && saved.Directory == _root && store.PendingHold() == null &&
            store.GetPendingChanges().Count == 0 && store.GetConfig(NativeRevision.Pending) == "" &&
            store.Continuous(store.GetConfig("desktop-roots"), false).Queue.Count == 0);
        _held = LocalInventory.Open(_root, true);
        Require(CloudPlaceholderService.RootIdentity(_root) == saved.Plan.RootId);
        _id = saved.Root;
        _provider = saved.Provider;
        _plan = saved.Plan;
        _ownership = SqliteMetadataStore.OwnRoot(_root);
        _lease = store.AcquireAdoption();
        _registered = SyncRootRegistrar.RegistrationMatches(_root, _id, _provider);
        if (!_registered)
        {
            Require(store.GetConfig("AlphaPhase") == "Unregister");
            Outside(_root);
        }
        _retiring = true;
    }

    private void Retire(Dictionary<string, Retiring> items)
    {
        Require(Session != null && _plan != null && store.PendingHold() == null);
        var pending = new HashSet<string>(items.Keys, StringComparer.Ordinal);
        int count = 0;
        void Walk(string dir, int depth, bool restore)
        {
            Require(depth <= 24);
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                Require(++count <= ContinuousFiles.MaxEntries);
                if (Directory.Exists(path))
                {
                    using var folder = LocalInventory.Open(path, true);
                    _ = LocalInventory.Inspect(folder, true);
                    Walk(path, depth + 1, restore);
                    continue;
                }
                var key = Path.GetRelativePath(_root, path).Replace('\\', '/');
                if (items.TryGetValue(key, out var expected))
                {
                    Require(pending.Remove(key) && store.GetByRemotePath(key)?.FileId == expected.Id);
                    if (_cloud.QueryState(path).IsPlaceholder)
                    {
                        Require(restore && _registered && store.GetConfig("AlphaPhase") == "Retire");
                        RestoreOrdinary(path, expected.Id, expected.Size, expected.Hash);
                    }
                }
                using var file = LocalInventory.Open(path, false);
                var stamp = LocalInventory.Inspect(file, false);
                if (expected == null) continue;
                using var body = File.OpenRead(path);
                Require(unchecked((long)stamp.Id) == expected.Id &&
                    System.Security.Cryptography.SHA256.HashData(body).SequenceEqual(expected.Hash) &&
                    LocalInventory.Inspect(body.SafeFileHandle, false) == stamp);
            }
        }
        Walk(_root, 0, true);
        Require(pending.Count == 0);
        _connection?.Dispose();
        _connection = null;
        if (_registered)
        {
            Verify();
            Phase("Unregister");
            Require(CfApi.CfUnregisterSyncRoot(_root) == 0);
            _registered = false;
        }
        Outside(_root);
        count = 0;
        pending.UnionWith(items.Keys);
        Walk(_root, 0, false);
        Require(pending.Count == 0);
    }
#endif

    internal void Close(bool retain = false)
    {
        try
        {
            if (_active && store.GetConfig(NativeRevision.Pending) == "")
                _reader!.Capture().WaitForIdle(default).GetAwaiter().GetResult();
#if LIBRARY_LAB
            if (_retiring && !retain)
            {
                var proof = store.GetConfig("AlphaRetirement");
                Retire(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Retiring>>(proof) ?? throw new IOException());
                return;
            }
#endif
            if (!_registered || _detach || retain) return;
            Verify();
#if LIBRARY_LAB
            if (_archived != null)
                Require(!_active && ContinuousSync.PendingUpload(store).Operation == _archived &&
                    store.GetConfig("restricted-operation") == _archived &&
                    store.PendingHold() is { State: GuardState.Uncertain, Direction: GuardDirection.Outgoing });
            else
#endif
                Require(store.PendingHold() == null);
            Require(store.GetConfig(NativeRevision.Pending) == "" && store.GetPendingChanges().Count == 0);
            foreach (var (key, _) in NativeSample.Payloads())
                if (_cloud.QueryState(Path.Combine(_root, key)).Partial)
                    FinishCurrent(key,
#if LIBRARY_LAB
                        Live.Revised(key) ? OtherSample(key) :
#endif
                        key == Original ? _expected : OtherSample(key));
            var rows = store.GetAll().ToDictionary(x => x.RemotePath, StringComparer.Ordinal);
#if LIBRARY_LAB
            foreach (var online in Live.OnlinePaths)
                if (_cloud.QueryState(ContinuousFiles.Full(_root, online)).Partial)
                    FinishCurrent(online, OtherSample(online));
#elif LIVE_LAB
            if (rows.ContainsKey(Arrival) && _cloud.QueryState(Path.Combine(_root, Arrival)).Partial)
                FinishCurrent(Arrival, OtherSample(Arrival));
#endif
            var checkedFiles = new Dictionary<string, byte[]>();
            int inspected = 0;
            void CheckOrdinaryFolder(string directory, int depth)
            {
                Require(depth <= 24);
                using var parent = LocalInventory.Open(directory, true);
                var stamp = LocalInventory.Inspect(parent, true);
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    Require(++inspected <= ContinuousFiles.MaxEntries);
                    if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                        CheckOrdinaryFolder(entry, depth + 1);
                    else CheckFile(entry);
                }
                Require(LocalInventory.Inspect(parent, true) == stamp);
            }
            foreach (var path in Directory.EnumerateFileSystemEntries(_root))
            {
                Require(++inspected <= ContinuousFiles.MaxEntries);
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                {
                    CheckOrdinaryFolder(path, 1);
                    continue;
                }
                CheckFile(path);
            }
            void CheckFile(string path)
            {
                var key = Path.GetRelativePath(_root, path).Replace('\\', '/');
                using var held = LocalInventory.Open(path, false);
                var state = _cloud.QueryState(path);
                if (!state.IsPlaceholder)
                {
                    _ = LocalInventory.Inspect(held, false);
                    return;
                }
                var row = rows[key];
                var stamp = LocalInventory.InspectResident(held, row.FileId);
                Require(state.FileId == row.FileId && stamp.Size <= 128L << 20 && !state.Partial);
                using var data = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Require(LocalInventory.InspectResident(data.SafeFileHandle, row.FileId) == stamp);
                var digest = System.Security.Cryptography.SHA256.HashData(data);
                Require(data.Position == stamp.Size && LocalInventory.InspectResident(data.SafeFileHandle, row.FileId) == stamp);
                checkedFiles.Add(path, digest);
            }
            Require(_connection?.ActiveDownloads is null or 0);
            _reader?.Capture().WaitForIdle(default).GetAwaiter().GetResult();
            _reader?.DrainAsync(default).GetAwaiter().GetResult();
#if LIBRARY_LAB
            if (Session != null)
            {
                var items = checkedFiles.ToDictionary(pair => Path.GetRelativePath(_root, pair.Key).Replace('\\', '/'),
                    pair =>
                    {
                        var row = rows[Path.GetRelativePath(_root, pair.Key).Replace('\\', '/')];
                        return new Retiring(row.FileId, row.Size, pair.Value);
                    }, StringComparer.Ordinal);
                store.SetConfig("AlphaRetirement", System.Text.Json.JsonSerializer.Serialize(items));
                Phase("Retire");
                Retire(items);
                return;
            }
#endif
            foreach (var (path, hash) in checkedFiles)
            {
                var row = rows[Path.GetRelativePath(_root, path).Replace('\\', '/')];
                RestoreOrdinary(path, row.FileId, row.Size, hash);
            }
            _connection?.Dispose();
            _connection = null;
            Verify();
            Require(CfApi.CfUnregisterSyncRoot(_root) == 0);
            _registered = false;
            Outside(_root);
            foreach (var (path, hash) in checkedFiles)
            {
                using var handle = LocalInventory.Open(path, false);
                var stamp = LocalInventory.Inspect(handle, false);
                Require(unchecked((long)stamp.Id) == rows[Path.GetRelativePath(_root, path).Replace('\\', '/')].FileId);
                using var stream = File.OpenRead(path);
                Require(System.Security.Cryptography.SHA256.HashData(stream).SequenceEqual(hash));
            }
        }
        finally
        {
            _active = false;
#if LIBRARY_LAB
            Live.CloseBroker();
#endif
            _connection?.Dispose();
            _reader?.Dispose();
            _revision?.Dispose();
            _lease?.Dispose();
            _ownership?.Dispose();
            _held?.Dispose();
        }
    }
}
