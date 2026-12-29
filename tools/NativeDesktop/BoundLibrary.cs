using System.Diagnostics;
using ActivityKind = OpenCfDrive.Core.Control.ActivityKind;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using Mutation = OpenCfDrive.Core.Backends.Mutation;
using PreflightPreview;

namespace OpenCfDrive.App;

// One named, previously enrolled workspace. Only the gate can resolve its
// account, path prefix, network routes, counters and credentials.
internal sealed class LiveLibrary(SqliteMetadataStore store, NativeSample catalog) : ContinuousSync.IBoundSession
{
    private sealed record Entry(string Path, bool Dir, long Size, long Modified, string MD5, string SHA256)
    {
        internal string? Hash => Dir ? null : "sha256:" + SHA256;
        internal DateTimeOffset Time => DateTimeOffset.FromUnixTimeMilliseconds(Modified);
    }
    private sealed record Metrics(long Requests, long Connections, long Reused, long TLSms, long HTTPms, long ContentBytes);
    private readonly System.Collections.Concurrent.ConcurrentQueue<Metrics> _recent = new();
    private long _hits, _expiry;
    private volatile string? _hold;
    internal string? Hold => _hold ?? (Interlocked.Read(ref _expiry) is > 0 and var end &&
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= end ? "Lab authorization expired • Preserve files and renew" : null);
    internal string Report(bool bound, bool pending)
    {
        var missing = NativeReadiness.Missing(catalog.Backend.Features,
            _broker is { HasExited: false } peer && NativeReadiness.SeparatePrincipal(peer), bound, pending);
        return JsonSerializer.Serialize(new
        {
            Calls = _recent.ToArray(), CacheHits = Interlocked.Read(ref _hits), Missing = missing.ToString(),
            Barriers = Enum.GetValues<NativeTier>().ToDictionary(x => x.ToString(),
                x => NativeReadiness.Blocking(x, missing).ToString())
        });
    }

    private sealed record Removal(string ID, Entry Before, long Dispatch, long Deleted);
    private sealed record Reply(string State, string ID, Dictionary<string, Entry> Members, byte[]? Data, int Remaining, string[]? Restricted, int OpenObjects, int ChangesLeft, long Expires, Metrics? Stats, Removal[]? Retired, bool WriteHold);
    private volatile bool _writeHold;
    internal const string Gate = "1963A15EED4ACC71C923698F82AC41D630AD1668B2F6FED1F28967FF3CB83DE0";
    private static string Digest(byte[] data) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));
    private static void Require(bool ok) { if (!ok) throw new IOException(); }
    private readonly SemaphoreSlim _wire = new(1);
    private readonly SemaphoreSlim _read = new(1);
    private volatile Dictionary<string, Entry> _seen = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Entry, byte[]> _cache = new();
    internal bool HasBody(string path, string hash) => _seen.TryGetValue(path, out var entry) &&
        entry.Hash == hash && _cache.ContainsKey(entry);
    internal byte[] Preimage(string path, string hash)
    {
        Require(HasBody(path, hash));
        return _cache[_seen[path]];
    }
    private long _next;
    private int _interval = 90;
    private Reply? _startup;
    private long _startupUntil;
    private volatile bool _blocked;
    internal volatile DesktopProgress? Transfer;
    private string Scope => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        catalog.Binding + "/" + store.GetConfig("desktop-roots"))));

    internal static readonly string Prefix = ReadPrefix();
    internal static readonly List<string> Folders = [];
    private static string ReadPrefix()
    {
        var path = Environment.GetEnvironmentVariable("OCFD_TEST_SUBTREE") ?? "";
        if (path == "") return "";
        Require(Valid(path));
        return path + "/";
    }

    internal static readonly (string Name, string Text)[] Seeds = ReadSelection();
    private static (string, string)[] ReadSelection()
    {
        // Immutable seed evidence stays outside the chosen root. Older
        // packages may still use an adjacent fixture for regression.
        var dir = LabLocation.Resolve()?.Proof ?? (Prefix == "" ? Path.Combine(AppContext.BaseDirectory, "adopt") :
            ContinuousFiles.Full(Path.Combine(AppContext.BaseDirectory, "pairs"), Prefix.TrimEnd('/')));
        var selection = new List<(string Name, string Text)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        void Visit(string relative, LocalInventory.Stamp? expected)
        {
            using var inventory = new LocalInventory(Path.Combine(dir, relative), expected);
            foreach (var item in inventory.Children(relative, default))
            {
                Require(paths.Count < 89 && Valid(Prefix + item.Path) && paths.Add(item.Path.Normalize()) &&
                    item.Snapshot != null);
                if (item.Directory)
                {
                    Folders.Add(item.Path);
                    Visit(item.Path, item.Snapshot);
                    continue;
                }
                Require(item.Snapshot is { Size: >= 0 and <= 33554432 } &&
                    (bytes += item.Snapshot.Value.Size) <= 64L << 20);
                using var stream = File.Open(ContinuousFiles.Full(dir, item.Path), FileMode.Open, FileAccess.Read, FileShare.Read);
                Require(LocalInventory.Inspect(stream.SafeFileHandle, false) == item.Snapshot);
                var data = new byte[stream.Length];
                stream.ReadExactly(data);
                Require(LocalInventory.Inspect(stream.SafeFileHandle, false) == item.Snapshot);
                selection.Add((item.Path, Convert.ToBase64String(data)));
            }
            Require(inventory.Unchanged());
        }
        Visit("", null);
        Require(selection.Count > 0);
        return selection.OrderByDescending(x => x.Text.Length).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    // A receipt lookup cannot choose a new target or dispatch a mutation.
    // Keep a denied body in the original queue. The broker permanently
    // excludes it, even when the temporary registration is later retired.
    internal async Task Resolve(LabRoot.Resume resume, bool retain, CancellationToken token)
    {
        Require(store.StillCurrent(resume.Generation) && store.GetConfig("AdoptionActivated") != "" &&
            CloudPlaceholderService.RootIdentity(NativeWorker.LocalPath) == resume.Plan.RootId &&
            SyncRootRegistrar.RegistrationMatches(NativeWorker.LocalPath, resume.Root, resume.Provider) &&
            store.PendingHold() is { Direction: GuardDirection.Outgoing, State: GuardState.Uncertain, Completed: 0 });
        using var owner = SqliteMetadataStore.OwnRoot(NativeWorker.LocalPath);
        using var lease = store.AcquireAdoption();
        var job = ContinuousSync.PendingUpload(store);
        var adopted = Seeds.Any(p => p.Name == job.Path);
        Require(Valid(job.Path) && !IsOnline(job.Path) && store.GetConfig(NativeAdmission.ArrivalKey(job.Path)) == "");
        // Only a reviewed replacement with the original queue proof and an
        // unchanged ordinary source may settle an interrupted adopted save.
        if (adopted)
            Require(!retain && NativeWorker.Direct && store.GetConfig("AlphaPhase") == "Attached" &&
                job.Prior != null && ContinuousSync.ReviewedUpload(store, Scope, job.Path, job.Source, job.Prior));
        using var parent = NativeWorker.Direct ? LocalInventory.RecoveringRoot(NativeWorker.LocalPath,
            Path.GetDirectoryName(ContinuousFiles.Full(NativeWorker.LocalPath, job.Path))!, resume.Plan.RootId) : null;
        using var held = ContinuousFiles.Lock(ContinuousFiles.Full(NativeWorker.LocalPath, job.Path), job.Source);
        await ContinuousFiles.Verify(held, job.Source, token);
        var before = JsonSerializer.Deserialize<Dictionary<string, Entry>>(store.GetConfig("library-snapshot"))
            ?? throw new IOException();
        if (adopted) Require(before.TryGetValue(job.Path, out var old) && old.Hash == job.Prior!.Hash &&
            old.Size == job.Prior.Size && parent!.Unchanged());
        var reply = await Call(retain ? "retain" : "review", token, id: job.Operation);
        Require(parent == null || parent.Unchanged());
        Require(Matches(before, reply.Members, job.Path) &&
            reply.Members[job.Path].Hash == job.Source.Hash && reply.Members[job.Path].Size == job.Source.Size &&
            store.StillCurrent(resume.Generation) && ContinuousSync.PendingUpload(store) == job);
        await ContinuousFiles.Verify(held, job.Source, token);
        if (retain)
        {
            Require(job.Prior == null && !before.ContainsKey(job.Path) &&
                reply.Restricted?.Contains(job.Path) == true && store.BindEvidence("restricted-operation", job.Operation));
            store.RecordActivity("retained/" + job.Operation, "Koofr Native Lab", catalog.Binding,
                ActivityKind.Review, ActivityState.Blocked, job.Path, reason: "Metadata only. Body unavailable. Keep both copies.");
            return;
        }
        using var pin = new LocalInventory(Path.GetDirectoryName(ContinuousFiles.Full(NativeWorker.RemotePath,job.Path))!, null);
        var target = ContinuousFiles.Full(NativeWorker.RemotePath, job.Path);
        if (job.Prior != null && File.Exists(target))
        {
            using var prior = ContinuousFiles.Lock(target, job.Prior, true);
            await ContinuousFiles.Verify(prior, job.Prior, token);
            ContinuousFiles.Rename(prior, Path.Combine(NativeWorker.DirectoryPath, Guid.NewGuid().ToString("N") + ".saved"));
        }
        if (!File.Exists(target))
        {
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = new byte[job.Source.Size];
            if (RandomAccess.Read(held, bytes, 0) != bytes.Length || Digest(bytes) != job.Source.Hash) throw new IOException();
            output.Write(bytes);
            output.Flush(true);
        }
        using var peer = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        var stamp = LocalInventory.Inspect(peer.SafeFileHandle, false);
        await ContinuousFiles.Verify(peer.SafeFileHandle, job.Source, token);
        ContinuousSync.SettleUpload(store, Scope, job, new(stamp, job.Source.Hash), JsonSerializer.Serialize(reply.Members));
    }

    private async Task ObserveTransfer(Process process)
    {
        var timer = Stopwatch.StartNew();
        while (await process.StandardError.ReadLineAsync() is string line)
        {
            if (line == "end") return;
            var parts = line.Split(' ');
            if (parts.Length != 3 || parts[0] != "bytes" || !bool.TryParse(parts[1], out var sent) ||
                !long.TryParse(parts[2], out var done)) throw new IOException();
            if (Transfer is not { } view || sent != view.Upload) continue;
            Require(done >= view.Done && done <= view.Size);
            Transfer = view with { Done = done, RemainingBytes = view.Size - done,
                Speed = done * 1000 / Math.Max(1, timer.ElapsedMilliseconds) };
        }
    }

    private Process? _broker;
    internal volatile string Allowance = "";
    internal void CloseBroker()
    {
        if (_broker is not { } process) return;
        _broker = null;
        try { process.StandardInput.Close(); process.WaitForExit(5000); }
        finally { process.Dispose(); }
    }

    private readonly HashSet<string> _deferred = new(StringComparer.OrdinalIgnoreCase);
    internal volatile int ReviewCount;
    private readonly HashSet<string> _restricted = new(StringComparer.OrdinalIgnoreCase);
    private async Task<Reply> Call(string kind, CancellationToken token, string path = "",
        Entry? prior = null, string id = "", byte[]? data = null)
    {
        await _wire.WaitAsync(token);
        try
        {
            Require(!_blocked && Hold == null && store.StillCurrent(store.ExpectedGeneration));
            var dir = InspectionChannel.BrokerFolder();
            using var pin = new LocalInventory(dir, null);
            var exe = Path.Combine(dir, "gate.exe");
            using var file = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            Require(Convert.ToHexString(SHA256.HashData(file)) == Gate);
            using var policy = File.Open(Path.Combine(dir, "policy.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var seal = Digest(SHA256.HashData(policy));
            if (!store.BindEvidence("sealed-live-policy", seal))
            {
                Require(kind == "retain");
                using var old = File.OpenRead(Path.Combine(dir, "previous.json"));
                Require(store.GetConfig("sealed-live-policy") == Digest(SHA256.HashData(old)) &&
                    store.BindEvidence("retention-policy", seal));
            }
            var info = new ProcessStartInfo(exe, "stream24")
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
            };
            info.Environment.Clear();
            foreach (var k in new[] {"SystemRoot","USERPROFILE","LOCALAPPDATA","ProgramFiles","TEMP","TMP","WINDIR","APPDATA","SystemDrive"})
                if (Environment.GetEnvironmentVariable(k) is string s) info.Environment[k] = s;
            if (data != null || kind == "get")
            {
                long size = data?.Length ?? prior!.Size;
                Transfer = new(data != null ? "Uploading • Awaiting verification" : "Reading • Checking version",
                    path, data != null, Size: size, Remaining: 1, RemainingBytes: size, Active: true, TotalFiles: 1, TotalBytes: size, OperationId: id);
            }
            Require(store.BindEvidence("lab-subtree", Digest(Encoding.UTF8.GetBytes(Prefix))));
            var remote = path == "" ? "" : Prefix + path;
            Require(remote == "" || Valid(remote));
            var request = JsonSerializer.Serialize(new { Kind = kind, Path = remote,
                Prior = prior == null ? null : prior with { Path = remote }, ID = id, Data = data,
                SHA256 = data == null ? "" : Digest(data)[7..] });
            token.ThrowIfCancellationRequested();
            if (_broker is { HasExited: true }) CloseBroker();
            var process = _broker ??= Process.Start(info) ?? throw new IOException();
            var output = process.StandardOutput.ReadLineAsync();
            var errors = ObserveTransfer(process);
            await process.StandardInput.WriteLineAsync(request);
            await process.StandardInput.FlushAsync();
            var response = await output;
            await errors;
            Require(response != null && response.Length < 46 << 20);
            var result = JsonSerializer.Deserialize<Reply>(response!) ?? throw new IOException();
            Require(result.State == (kind == "retain" ? "restricted" : id == "" ? "observed" : "confirmed") && result.ID == id &&
                result.Members.Count <= 100 && result.Members.All(p => Valid(p.Key) && p.Key == p.Value.Path));
            if (kind == "get")
            {
                Require(prior != null && result.Members.Count == 1 &&
                    result.Members.TryGetValue(remote, out var body) &&
                    (body with { Path = path }) == prior);
                result = result with { Members = new() { [path] = prior! } };
            }
            else if (Prefix != "")
            {
                Require(result.Members.TryGetValue(Prefix.TrimEnd('/'), out var folder) && folder.Dir);
                var children = result.Members.Where(p => p.Key.StartsWith(Prefix, StringComparison.Ordinal))
                    .ToDictionary(p => p.Key[Prefix.Length..], p => p.Value with { Path = p.Key[Prefix.Length..] });
                result = result with { Members = children, Restricted = result.Restricted?
                    .Where(k => k.StartsWith(Prefix, StringComparison.Ordinal)).Select(k => k[Prefix.Length..]).ToArray() };
            }
            foreach (var key in result.Restricted ?? [])
            {
                Require(result.Members.ContainsKey(key));
                _restricted.Add(key);
                if (kind != "retain") result.Members.Remove(key);
            }
            // A historical observation is not an instruction to unlink a local file.
            foreach (var receipt in result.Retired ?? [])
            {
                Require(kind == "list" && Guid.TryParseExact(receipt.ID, "N", out _) &&
                    Valid(receipt.Before.Path) && !receipt.Before.Dir && receipt.Before.Size > 0 &&
                    receipt.Dispatch > 0 && receipt.Deleted / 1000 >= receipt.Dispatch &&
                    receipt.Deleted / 1000 <= receipt.Dispatch + 60);
                if (Prefix == "" || !receipt.Before.Path.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                var deleted = DateTimeOffset.FromUnixTimeMilliseconds(receipt.Deleted);
                store.RecordActivity("removal/" + receipt.ID, "Koofr Native Lab", catalog.Binding,
                    ActivityKind.RemoteDelete, ActivityState.Succeeded, receipt.Before.Path[Prefix.Length..],
                    size: receipt.Before.Size, source: OpenCfDrive.Core.Control.ActivitySource.Remote,
                    reason: $"Observed deletion at {deleted:O}. Verified receipt, absence and trash reference. No local removal.");
            }
            if (result.Stats is { } metrics)
            {
                _recent.Enqueue(metrics);
                while (_recent.Count > 64) _recent.TryDequeue(out _);
            }
            Interlocked.Exchange(ref _expiry, result.Expires);
            if (result.Remaining <= 0) _hold = "Request budget exhausted • Keep this folder for recovery";
            var expiry = DateTimeOffset.FromUnixTimeSeconds(result.Expires).ToLocalTime();
            _writeHold |= result.WriteHold;
            Allowance = _writeHold
                ? $"Read only • Unresolved deletion receipt • {result.Remaining:N0} requests"
                : $"Lab • {result.Remaining:N0} requests • {result.OpenObjects} slots • until {expiry:MMM d HH:mm}";
            return result;
        }
        catch { _blocked = true; CloseBroker(); throw; }
        finally { Transfer = null; _wire.Release(); }
    }

    private static bool Valid(string path) => Encoding.UTF8.GetByteCount(path) <= 200 && path.Split('/') is { Length: <= 5 } parts &&
        parts.All(s => MigrationPreflight.ValidName(s) &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z0-9_\-\u4e00-\u9fff][A-Za-z0-9_ .\-\u4e00-\u9fff]{0,79}\z"));
    private static bool Matches(Dictionary<string, Entry> a, Dictionary<string, Entry> b, string? except = null) =>
        a.Where(x => x.Key != except).All(x => b.GetValueOrDefault(x.Key) == x.Value) &&
        b.Keys.All(k => k == except || a.ContainsKey(k));

    private void Schedule(Reply r, bool idle)
    {
        _interval = idle ? Math.Min(1800, _interval * 2) : 90;
        _next = r.Remaining < 140 ? long.MaxValue : Environment.TickCount64 + 1000L * _interval;
    }
    internal void Invalidate()
    {
        _startup = null;
        _next = 0;
    }
    // Check all pinned readers before publishing any new metadata. Treat an
    // omission as uncertainty, even if other entries have valid newer data.
    private void CheckPins(Dictionary<string, Entry> prior, Dictionary<string, Entry> current)
    {
        foreach (var (path, old) in prior)
        {
            var next = current.GetValueOrDefault(path);
            if (next == old || next != null && !old.Dir && !next.Dir) continue;
            _blocked = true;
            _hold = next == null ? "Remote evidence missing • Preserve local data" :
                "Remote version changed • Reader rebinding needs review";
            var proof = JsonSerializer.SerializeToUtf8Bytes(new { old, next });
            var key = Digest(proof);
            store.SetConfig("native-review/" + key, Encoding.UTF8.GetString(proof));
            store.RecordActivity(key, SqliteMetadataStore.ContinuousBackend, Scope,
                ActivityKind.Conflict, ActivityState.Blocked, path, source: OpenCfDrive.Core.Control.ActivitySource.Remote, reason: _hold);
            throw new IOException();
        }
    }

    internal async Task Bind(bool initial, CancellationToken token)
    {
        var result = await Call("list", token);
        var members = result.Members;
        Require(Folders.All(name => members.TryGetValue(name, out var dir) && dir.Dir));
        var baseline = initial ? null : JsonSerializer.Deserialize<Dictionary<string, Entry>>(store.GetConfig("library-snapshot"));
        if (baseline != null)
        {
            // Reopen the sealed local version first. The scheduler reconciles
            // independently observed newer entries after reader activation.
            CheckPins(baseline, members);
            members = baseline;
        }
        foreach (var (name, text) in Seeds)
        {
            var file = members[name];
            Require(!file.Dir && (initial ? file.Hash == Digest(NativeSample.Body(text)) :
                baseline != null && baseline[name] == file));
        }
        Require(_seen.Count == 0 || Matches(_seen, members));
        NativeSample.Selection = Seeds.Select(seed =>
        {
            var observed = members[seed.Name];
            return new CloudItem { Path = observed.Path, Name = Path.GetFileName(observed.Path), Size = observed.Size,
                ModifiedTime = observed.Time, Hash = "md5:" + observed.MD5 };
        }).Concat(Folders.Select(folder => new CloudItem
        {
            Path = folder, Name = Path.GetFileName(folder), IsDirectory = true
        })).ToArray();
        _seen = members;
        NativeSample.ObservedTime = name => members[name].Time;
        Schedule(result, false);
        if (!initial)
            foreach (var row in store.GetAll())
                if (store.GetConfig(NativeAdmission.ArrivalKey(row.RemotePath)) != "")
                {
                    Require(members.ContainsKey(row.RemotePath) && _online.TryAdd(row.RemotePath, 0));
                    _ = OnlineNode(row.RemotePath);
                }
        if (members.Count > Seeds.Length + Folders.Count || !initial)
        {
            _next = 0;
            _startupUntil = Environment.TickCount64 + 5000;
            _startup = result;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _online = new(StringComparer.Ordinal);
    public IEnumerable<string> OnlinePaths => _online.Keys;
    internal async Task RecoverReader(string path, DateTimeOffset time, string hash,
        string operation, byte[] data, CancellationToken token)
    {
        var old = _seen[path];
        var current = _startup ?? throw new IOException();
        var next = current.Members[path];
        Require(!old.Dir && !next.Dir && old != next && next.Time == time &&
            old.Hash == hash && next.Hash == Digest(data) && data.LongLength == next.Size &&
            Digest(JsonSerializer.SerializeToUtf8Bytes(new { Scope, old, next })) == operation);
        var reply = await Call("get", token, path, next);
        Require(reply.Data != null && reply.Data.SequenceEqual(data) && reply.Members[path] == next);
        await PublishRevision(path, old, next, data, token);
    }

    private async Task PublishRevision(string path, Entry old, Entry next, byte[] data, CancellationToken token)
    {
        await _read.WaitAsync(token);
        try
        {
            _cache.TryRemove(old, out _);
            if (_cache.Keys.Sum(k => k.Size) + data.LongLength > 16 << 20) _cache.Clear();
            _cache[next] = data;
            var seen = new Dictionary<string, Entry>(_seen) { [path] = next };
            store.SetConfig("library-snapshot", JsonSerializer.Serialize(seen));
            _seen = seen;
        }
        finally { _read.Release(); }
    }

    internal static string RevisionKey(string path) => "library-revision/" + Digest(Encoding.UTF8.GetBytes(path));
    internal bool Revised(string path) => store.GetConfig(RevisionKey(path)) != "";
    internal bool IsOnline(string key) => _online.ContainsKey(key);
    public ContinuousFiles.Node? OnlineNode(string name)
    {
        {
            var row = store.GetByRemotePath(name) ?? throw new IOException();
            var v = _seen[name];
            Require(row.Hash == "md5:" + v.MD5 && row.Size == v.Size && row.LocalWriteUtc == v.Time.UtcDateTime);
            // Virtual peer for an online-only item. Never stage a fabricated body.
            return new(new(0, unchecked((ulong)row.FileId), v.Size, v.Modified, 0), v.Hash);
        }
    }

    internal async Task<(byte[] Data, string Pin)> ReadWindow(string path, CancellationToken token)
    {
        Require(IsOnline(path) || Revised(path));
        var version = _seen[path];
        var bytes = await Fetch(version, token);
        Require(_seen[path] == version && !_blocked);
        return (bytes, "md5:" + version.MD5);
    }

    internal async Task<byte[]> OnlineBytes(string path, CancellationToken token)
    {
        Require(IsOnline(path) || Revised(path));
        var entry = _seen[path];
        return await Fetch(entry, token);
    }
    private async Task<byte[]> Fetch(Entry entry, CancellationToken token)
    {
        await _read.WaitAsync(token);
        try
        {
            Require(!_blocked && _seen[entry.Path] == entry);
            if (_cache.TryGetValue(entry, out var hit))
            {
                Interlocked.Increment(ref _hits);
                return hit;
            }
            var result = await Call("get", token, entry.Path, entry);
            var data = result.Data ?? throw new IOException();
            Require(_seen[entry.Path] == entry && result.Members[entry.Path] == entry &&
                entry.Hash == Digest(data) && entry.Size == data.LongLength &&
                entry.MD5 == Convert.ToHexStringLower(MD5.HashData(data)));
            if (_cache.Keys.Sum(k => k.Size) + data.LongLength > 16 << 20) _cache.Clear();
            _cache[entry] = data;
            return data;
        }
        finally { _read.Release(); }
    }
    internal Task<byte[]> Content(string key, byte[] expected, CancellationToken token)
    {
        var entry = _seen[key];
        Require(entry.Hash == Digest(expected));
        return Fetch(entry, token);
    }
    internal async Task RevalidateSelection(CancellationToken token)
    {
        var current = await Call("list", token);
        Require(Matches(_seen, current.Members));
    }

    internal async Task Revalidate(string key, byte[] data, CancellationToken token)
    {
        var result = await Call("list", token);
        Require(Matches(_seen, result.Members) && result.Members[key].Hash == Digest(data));
        await _read.WaitAsync(token);
        try { _cache.TryRemove(_seen[key], out _); }
        finally { _read.Release(); }
    }

    private void Commit(Reply result)
    {
        store.SetConfig("library-snapshot", JsonSerializer.Serialize(result.Members));
        _seen = result.Members;
        Schedule(result, false);
    }

    internal async Task Refresh(LabRoot root, CancellationToken token)
    {
        Require(!_blocked);
        if (Environment.TickCount64 < _next) return;
        var previous = store.GetConfig("library-snapshot");
        var before = previous == "" ? Seeds.Select(x => x.Name).Concat(Folders).ToDictionary(x => x, x => _seen[x]) :
            JsonSerializer.Deserialize<Dictionary<string, Entry>>(previous) ?? throw new IOException();
        // Reuse the just-completed connection inventory once for discovery.
        // Mutations still perform a fresh independent precondition check.
        var first = Interlocked.Exchange(ref _startup, null);
        var result = first != null && Environment.TickCount64 <= _startupUntil ? first : await Call("list", token);
        var rows = result.Members;
        CheckPins(before, rows);
        Require(before.Keys.All(rows.ContainsKey));
        _deferred.RemoveWhere(path => rows.TryGetValue(path, out var latest) && before.GetValueOrDefault(path) == latest);
        ReviewCount = _deferred.Count;
        if (Matches(rows, before))
        {
            if (previous == "") Commit(result);
            Schedule(result, true);
            return;
        }
        try
        {
            var rotated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (path, old) in before)
            {
                var next = rows[path];
                if (old == next || old.Dir || !IsOnline(path) && !Seeds.Any(s => s.Name == path)) continue;
                // Get the complete revision before retiring the old connection.
                // A partial, locally changed or pinned file must pass the same fence.
                var id = Digest(JsonSerializer.SerializeToUtf8Bytes(new { Scope, old, next }));
                if (!root.CanRotate(path, old.Size, old.Time, "md5:" + old.MD5, old.Hash!) || next.Size == 0)
                {
                    store.RecordActivity(id, SqliteMetadataStore.ContinuousBackend, Scope, ActivityKind.Conflict,
                        ActivityState.Blocked, path, source: OpenCfDrive.Core.Control.ActivitySource.Remote,
                        reason: "Keep local copy. Changed or pinned during remote update.");
                    _deferred.Add(path);
                    ReviewCount = _deferred.Count;
                    rows[path] = old;
                    continue;
                }
                var resultBody = await Call("get", token, path, next);
                var data = resultBody.Data ?? throw new IOException();
                Require(data.LongLength == next.Size && Digest(data) == next.Hash &&
                    Convert.ToHexStringLower(MD5.HashData(data)) == next.MD5);
                await root.Rotate(path, old.Size, old.Time, "md5:" + old.MD5, old.Hash!, data, next.Time,
                    IsOnline(path), id, () => PublishRevision(path, old, next, data, token), token);
                rotated.Add(path);
                _deferred.Remove(path);
                ReviewCount = _deferred.Count;
            }
            _seen = rows;
            foreach (var (key, entry) in rows.OrderBy(p => p.Key.Length))
            {
                using var directory = new LocalInventory(NativeWorker.RemotePath, null);
                var old = before.GetValueOrDefault(key);
                if (old == entry || rotated.Contains(key)) continue;
                Require(!IsOnline(key) && !Seeds.Any(x => x.Name == key) && directory.Unchanged() &&
                    store.StillCurrent(store.ExpectedGeneration) && store.PendingHold() == null);
                var target = ContinuousFiles.Full(NativeWorker.RemotePath, key);
                if (old == null && !entry.Dir && !File.Exists(ContinuousFiles.Full(NativeWorker.LocalPath, key)))
                {
                    Require(_online.TryAdd(key, 0));
                    root.AcceptOnline(key, entry.Size, "md5:" + entry.MD5, entry.Time);
                    continue;
                }
                using var parent = new LocalInventory(Path.GetDirectoryName(target)!, null);
                if (entry.Dir)
                {
                    Require(old == null);
                    ContinuousFiles.NewFolder(target);
                    root.AcceptDirectory(key);
                    continue;
                }
                var bytes = await Fetch(entry, token);
                Require(parent.Unchanged());
                if (old != null)
                {
                    using var held = LocalInventory.Open(target, false);
                    var stamp = LocalInventory.Inspect(held, false);
                    var prior = new ContinuousFiles.Node(stamp, old.Hash);
                    held.Dispose();
                    using var locked = ContinuousFiles.Lock(target, prior, true);
                    await ContinuousFiles.Verify(locked, prior, token);
                    ContinuousFiles.Rename(locked, Path.Combine(NativeWorker.DirectoryPath, Guid.NewGuid().ToString("N") + ".saved"));
                }
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(bytes);
                output.Flush(true);
                File.SetLastWriteTimeUtc(output.SafeFileHandle, entry.Time.UtcDateTime);
            }
            Commit(result);
        }
        catch { _blocked = true; throw; }
    }

    public void CheckProjection(IReadOnlyDictionary<string, ContinuousFiles.Node> remote)
    {
        if (store.GetConfig("library-snapshot") == "" && remote.Count == Seeds.Length + Folders.Count)
            _seen = Seeds.Select(x => x.Name).Concat(Folders).ToDictionary(x => x, x => _seen[x]);
        Require(!_blocked && remote.Count == _seen.Count - _online.Count);
        foreach (var (key, node) in remote)
            Require(!IsOnline(key) && _seen[key].Hash == node.Hash && node.Size == _seen[key].Size);
        if (store.GetConfig("library-snapshot") == "")
            store.SetConfig("library-snapshot", JsonSerializer.Serialize(_seen));
    }

    public bool AdmitsResidentSave(string path) => !_blocked && Seeds.Any(x => x.Name == path) &&
        _seen.TryGetValue(path, out var prior) && !prior.Dir && !_restricted.Contains(path);

    public long Minimum => 0;
    public long Maximum => 32 << 20;
    public bool Allows(string path, bool upload, string? hash, string? previous)
    {
        if (upload && _writeHold) return false;
        if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || _blocked || _deferred.Contains(path) || _restricted.Contains(path) || !Valid(Prefix + path) ||
            path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || IsOnline(path) || Folders.Contains(path)) return false;
        if (Seeds.Any(x => x.Name == path) && (!upload || hash == null || previous == null)) return false;
        var current = _seen.GetValueOrDefault(path);
        if (!upload) return current != null && hash == current.Hash;
        // Legacy objects and the workspace itself consume eleven slots.
        // The gate independently enforces every cumulative counter.
        if (current == null && _seen.Count + _restricted.Count >= 89) return false;
        return current == null ? previous == null : !current.Dir && hash != null && current.Hash == previous;
    }

    public async Task MakeFolder(string path, string operation, CancellationToken token)
    {
        Require(!_seen.ContainsKey(path) && Allows(path, true, null, null));
        var result = await Call("mkdir", token, path, id: operation);
        Require(result.Members[path].Dir && Matches(_seen, result.Members, path));
        Commit(result);
    }

    public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token)
    {
        var old = _seen.GetValueOrDefault(plan.Source);
        Require(plan.Identity == (catalog.Backend.Identity with { ScopeDigest = Scope }) &&
            plan.Identity.VerifiedAccount && plan.Source == plan.Target &&
            plan.Kind == (old == null ? MutationKind.CreateFile : MutationKind.ReplaceFile) &&
            Allows(plan.Source, true, plan.BodySha256, plan.Expected?.Hash) &&
            plan.Expected?.Size == old?.Size && plan.BodyLength is >= 0 and <= 33554432);
        var data = (body as MemoryStream ?? throw new IOException()).ToArray();
        Require(data.Length == plan.BodyLength && Digest(data) == plan.BodySha256);
        var result = await Call(old == null ? "create" : "replace", token, plan.Source, old, plan.Permit, data);
        var saved = result.Members[plan.Source];
        Require(saved.Hash == plan.BodySha256 && saved.Size == plan.BodyLength && Matches(_seen, result.Members, plan.Source));
        Commit(result);
        return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None,
            new CloudItem { Name = plan.Source, Path = plan.Source, Size = saved.Size, Hash = saved.Hash });
    }
}
