using System.Diagnostics;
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

// The worker can select a transition, never an endpoint, body or account.
// The second process reconstructs the bytes, checks the before image and
// independently observes the entire authorized tree before acknowledging.
internal sealed class LiveLibrary(SqliteMetadataStore store, NativeSample catalog) : ContinuousSync.IBoundSession
{
    private sealed record Evidence(int Step, long[] Times, byte[]? Data);
    private readonly SemaphoreSlim _wire = new(1);
    private volatile Evidence? _observed;
    private volatile bool _blocked;
    internal volatile DesktopProgress? Transfer;
    private long _next;
    private readonly Dictionary<string, byte[]> _cache = new();
    private const string Gate = "C217C9B48E2434BD21EF84A6983F70206DC4545C2F233D2E3168CB4925DB39E6";
    private static readonly string[] Keys = ["original", "empty", "résumé.txt", "note.txt", "arrival.txt"];
    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Bytes(string key, int step) => Encoding.UTF8.GetBytes(key switch
    {
        "original" => step < 8 ? new string('x', 65536) : new string('v', 98327),
        "empty" => "",
        "résumé.txt" => "example",
        "arrival.txt" when step >= 7 => "cloud-created",
        "note.txt" when step >= 9 => "cloud-conflict",
        "note.txt" when step >= 6 => "second-sync",
        "note.txt" when step == 5 => "first-sync",
        _ => throw new IOException()
    });
    private static void Require(bool ok) { if (!ok) throw new IOException(); }
    private static int Count(int step) => step < 5 ? 3 : step < 7 ? 4 : 5;
    internal bool HasArrival => store.GetConfig("live-arrival-seal") != "";

    private string SessionScope => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        catalog.Binding + "/" + store.GetConfig("desktop-roots"))));

    // A dedicated review action, never invoked by startup or a file event.
    // Step four cannot be observed while either journal has a reservation
    // for create. The broker cannot send before writing both reservations.
    internal async Task ReviewNote(LabRoot.Resume resume, int step, CancellationToken token)
    {
        var sent = step != 4;
        Require(store.StillCurrent(resume.Generation) && store.GetConfig("AdoptionActivated") != "" &&
            CloudPlaceholderService.RootIdentity(NativeWorker.LocalPath) == resume.Plan.RootId &&
            SyncRootRegistrar.RegistrationMatches(NativeWorker.LocalPath, resume.Root, resume.Provider));
        using var owner = SqliteMetadataStore.OwnRoot(NativeWorker.LocalPath);
        using var lease = store.AcquireAdoption();
        var observation = await Call(sent ? "read-note22" : "observe22", token);
        Require(observation.Step == step);
        using var remote = new LocalInventory(NativeWorker.RemotePath, null);
        const string key = "note.txt";
        Require(remote.Children("", token).Count(f => f.Path.Equals(key, StringComparison.OrdinalIgnoreCase)) == (sent ? 1 : 0));
        var path = Path.Combine(NativeWorker.LocalPath, key);
        using var held = LocalInventory.Open(path, false);
        var stamp = LocalInventory.Inspect(held, false);
        var expected = Bytes(key, Math.Max(5, step));
        Require(stamp.Size == expected.Length && File.ReadAllBytes(path).SequenceEqual(expected));
        using var pin = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(LocalInventory.Inspect(pin.SafeFileHandle, false) == stamp && remote.Unchanged());
        if (step == 6)
        {
            Require(observation.Data != null && observation.Data.SequenceEqual(expected));
            var previous = Bytes(key, 5);
            var target = Path.Combine(NativeWorker.RemotePath, key);
            LocalInventory.Stamp old;
            using (var entry = LocalInventory.Open(target, false)) old = LocalInventory.Inspect(entry, false);
            var prior = new ContinuousFiles.Node(old, Digest(previous));
            using var locked = ContinuousFiles.Lock(target, prior, true);
            await ContinuousFiles.Verify(locked, prior, token);
            token.ThrowIfCancellationRequested();
            ContinuousSync.ReviewSave(store, SessionScope, new(stamp, Digest(expected)), prior, () =>
            {
                ContinuousFiles.Rename(locked, Path.Combine(NativeWorker.DirectoryPath, "prior-note.saved"));
                using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(expected);
                    file.Flush(true);
                }
                using var current = LocalInventory.Open(target, false);
                var result = LocalInventory.Inspect(current, false);
                Require(result.Size == expected.Length && File.ReadAllBytes(target).SequenceEqual(expected));
                return new(result, Digest(expected));
            });
            return;
        }
        using var peer = sent ? LocalInventory.Open(Path.Combine(NativeWorker.RemotePath, key), false) : null;
        ContinuousFiles.Node? checkedNode = null;
        if (peer != null)
        {
            var other = LocalInventory.Inspect(peer, false);
            Require(other.Size == expected.Length && observation.Data != null && observation.Data.SequenceEqual(expected) &&
                File.ReadAllBytes(Path.Combine(NativeWorker.RemotePath, key)).SequenceEqual(expected));
            checkedNode = new(other, Digest(expected));
        }
        token.ThrowIfCancellationRequested();
        ContinuousSync.ReviewCreate(store, SessionScope, new(stamp, Digest(expected)), checkedNode);
    }

    private async Task<Evidence> Call(string command, CancellationToken token)
    {
#if READ_ONLY_VISIT
        Require(command is "observe22" or "read-original22" or "read-accent22");
#endif
        await _wire.WaitAsync(token);
        try
        {
            Require(!_blocked && store.StillCurrent(store.ExpectedGeneration));
            var dir = Path.Combine(AppContext.BaseDirectory, "private");
            using var pin = new LocalInventory(dir, null);
            var exe = Path.Combine(dir, "gate.exe");
            using var file = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            Require(Convert.ToHexString(SHA256.HashData(file)) == Gate);
            using var policy = File.Open(Path.Combine(dir,"policy.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var binding = Digest(SHA256.HashData(policy));
            const string key = "sealed-live-policy";
            if (store.GetConfig(key) == "" && _observed == null && store.GetAll().Count == 0)
                store.SetConfig(key, binding);
            Require(store.GetConfig(key) == binding);
            var info = new ProcessStartInfo(exe, command)
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
            };
            info.Environment.Clear();
            foreach (var k in new[] {"SystemRoot","USERPROFILE","LOCALAPPDATA","ProgramFiles","TEMP","TMP","WINDIR","APPDATA","SystemDrive"})
                if (Environment.GetEnvironmentVariable(k) is string s) info.Environment[k] = s;
            var upload = command is "create22" or "save22";
            if (upload || command.StartsWith("read-", StringComparison.Ordinal))
            {
                var name = command switch { "read-original22" => "original", "read-accent22" => "résumé.txt",
                    "read-arrival22" => "arrival.txt", _ => "note.txt" };
                var size = Bytes(name, upload ? command == "save22" ? 6 : 5 : _observed?.Step ?? 6).Length;
                Transfer = new(upload ? "Uploading • Awaiting cloud verification" : "Downloading • Checking cloud version",
                    name, upload, Size: size, Remaining: 1, RemainingBytes: size, Active: true,
                    TotalFiles: 1, TotalBytes: size);
            }
            using var process = Process.Start(info) ?? throw new IOException();
            // A cancelled caller must not kill a dispatched write. The broker
            // has its own deadline and keeps an interrupted reservation.
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Require(process.ExitCode == 0 && output.Length < 150000);
            var view = JsonSerializer.Deserialize<Evidence>(output) ?? throw new IOException();
            Require(view.Step is >= 4 and <= 9 && view.Times.Length == 5 &&
                view.Times.Take(Count(view.Step)).All(x => x > 0) &&
                view.Times.Skip(Count(view.Step)).All(x => x == 0));
            token.ThrowIfCancellationRequested();
            return view;
        }
        catch { _blocked = true; throw; }
        finally { Transfer = null; _wire.Release(); }
    }

    internal async Task Bind(bool initial, CancellationToken token)
    {
        var v = await Call("observe22", token);
#if READ_ONLY_VISIT
        Require(v.Step == 9);
#else
        Require(!initial || v.Step == 4);
#endif
        if (_observed is { } old)
            Require(old.Step == v.Step && old.Times.SequenceEqual(v.Times));
        if (!initial && v.Step == 7 && !HasArrival)
        {
            // An addition made while the client was offline must pass
            // through the same intake path as one seen during a poll.
            _observed = v with { Step = 6 };
            NativeSample.ObservedTime = name => DateTimeOffset.FromUnixTimeMilliseconds(v.Times[Array.IndexOf(Keys, name)]);
            Invalidate();
            return;
        }
        _observed = v;
        NativeSample.ObservedTime = name => DateTimeOffset.FromUnixTimeMilliseconds(v.Times[Array.IndexOf(Keys, name)]);
        _next = Environment.TickCount64 + 600_000;
    }

    internal void Invalidate() => _next = 0;

    internal async Task Refresh(LabRoot root, CancellationToken token)
    {
        Require(!_blocked);
        if (Environment.TickCount64 < _next) return;
        var prior = _observed ?? throw new IOException();
        var view = await Call("observe22", token);
        Require(view.Step >= prior.Step);
        if (view.Step != prior.Step)
        {
            Require(view.Step == prior.Step + 1 && view.Step >= 7);
            var key = view.Step switch { 7 => "arrival.txt", 8 => "original", _ => "note.txt" };
            // The shadow index for an online-only arrival uses the closed
            // fixture's known fingerprint. Only FETCH_DATA receives bytes.
            var bytes = view.Step == 7 ? Bytes(key, 7) : await Fetch(key, view, token);
            using var directory = new LocalInventory(NativeWorker.RemotePath, null);
            var path = Path.Combine(NativeWorker.RemotePath, key);
            if (view.Step != 7)
            {
                using var held = LocalInventory.Open(path, false);
                var stamp = LocalInventory.Inspect(held, false);
                var previous = Bytes(key, prior.Step);
                Require(stamp.Size == previous.Length && File.ReadAllBytes(path).SequenceEqual(previous));
                held.Dispose();
                using var handle = ContinuousFiles.Lock(path, new(stamp, Digest(previous)), true);
                await ContinuousFiles.Verify(handle, new(stamp, Digest(previous)), token);
                ContinuousFiles.Rename(handle, Path.Combine(NativeWorker.DirectoryPath, "retained-" + view.Step));
            }
            using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(bytes);
                f.Flush(true);
                File.SetLastWriteTimeUtc(f.SafeFileHandle,
                    DateTimeOffset.FromUnixTimeMilliseconds(view.Times[Array.IndexOf(Keys,key)]).UtcDateTime);
            }
            _observed = view;
            if (key == "arrival.txt")
                root.AcceptArrival(bytes, DateTimeOffset.FromUnixTimeMilliseconds(view.Times[4]));
            if (key == "original")
                Require((await root.ReviewRemote(token)).StartsWith("Updated", StringComparison.Ordinal));
        }
        _next = Environment.TickCount64 + 600_000;
    }

    private async Task<byte[]> Fetch(string key, Evidence state, CancellationToken token)
    {
        var cmd = key switch { "original" => "read-original22", "résumé.txt" => "read-accent22",
            "arrival.txt" => "read-arrival22", "note.txt" => "read-note22", _ => throw new IOException() };
        var report = await Call(cmd, token);
        var data = report.Data ?? throw new IOException();
        Require(state.Step == report.Step && state.Times.SequenceEqual(report.Times) && data.SequenceEqual(Bytes(key, state.Step)));
        lock (_cache) _cache[Digest(data)] = data;
        return data;
    }

    private readonly SemaphoreSlim _read = new(1);
    internal async Task<byte[]> Content(string key, byte[] version, CancellationToken token)
    {
        await _read.WaitAsync(token);
        try
        {
            var id = Digest(version);
            lock (_cache) if (_cache.TryGetValue(id, out var hit)) return hit;
            var v = _observed ?? throw new IOException();
            Require(version.SequenceEqual(Bytes(key, v.Step)));
            return await Fetch(key, v, token);
        }
        finally { _read.Release(); }
    }

    public void CheckProjection(IReadOnlyDictionary<string, ContinuousFiles.Node> remote)
    {
        var v = _observed ?? throw new IOException();
#if READ_ONLY_VISIT
        Require(!_blocked && v.Step == 9 && remote.Count == 3);
#else
        Require(!_blocked && remote.Count == Count(v.Step));
#endif
        foreach (var key in Keys.Take(remote.Count))
            Require(remote[key].Hash == Digest(Bytes(key, v.Step)));
    }

    public bool Allows(string path, bool upload, string? hash, string? previous)
    {
#if READ_ONLY_VISIT
        return false;
#else
        var step = _observed?.Step ?? 0;
        if (!upload) return path == "arrival.txt" && previous == null && step >= 7 && hash == Digest(Bytes(path, step));
        return path == "note.txt" && step is 4 or 5 && hash == Digest(Bytes(path, step+1)) &&
            previous == (step == 4 ? null : Digest(Bytes(path, step)));
#endif
    }

    public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token)
    {
        var step = _observed?.Step ?? 0;
        Require(plan.Identity == (catalog.Backend.Identity with { ScopeDigest = SessionScope }) &&
            plan.Identity.VerifiedAccount && plan.Source == plan.Target &&
            plan.Kind == (step == 4 ? MutationKind.CreateFile : MutationKind.ReplaceFile) &&
            Allows(plan.Source, true, plan.BodySha256, plan.Expected?.Hash) && body is MemoryStream stream &&
            stream.ToArray().SequenceEqual(Bytes(plan.Source, step+1)) && plan.BodyLength == stream.Length);
        token.ThrowIfCancellationRequested();
        // After dispatch cancellation must not discard a verified receipt.
        var receipt = await Call(step == 4 ? "create22" : "save22", CancellationToken.None);
        Require(receipt.Step == step + 1);
        _observed = receipt;
        progress?.Report(plan.BodyLength);
        return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None,
            new CloudItem { Name = plan.Source, Path = plan.Source, Size = plan.BodyLength, Hash = plan.BodySha256 });
    }
}
