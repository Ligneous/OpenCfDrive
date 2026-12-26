using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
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

    private async Task<Evidence> Call(string command, CancellationToken token)
    {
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
        finally { _wire.Release(); }
    }

    internal async Task Bind(bool initial, CancellationToken token)
    {
        var v = await Call("observe22", token);
        Require(!initial || v.Step == 4);
        if (_observed is { } old)
            Require(old.Step == v.Step && old.Times.SequenceEqual(v.Times));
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
            var bytes = await Fetch(key, view, token);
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
        Require(!_blocked && remote.Count == Count(v.Step));
        foreach (var key in Keys.Take(remote.Count))
            Require(remote[key].Hash == Digest(Bytes(key, v.Step)));
    }

    public bool Allows(string path, bool upload, string? hash, string? previous)
    {
        var step = _observed?.Step ?? 0;
        if (!upload) return path == "arrival.txt" && previous == null && step >= 7 && hash == Digest(Bytes(path, step));
        return path == "note.txt" && step is 4 or 5 && hash == Digest(Bytes(path, step+1)) &&
            previous == (step == 4 ? null : Digest(Bytes(path, step)));
    }

    public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token)
    {
        var step = _observed?.Step ?? 0;
        Require(plan.Identity == catalog.Backend.Identity && plan.Source == plan.Target &&
            plan.Kind == (step == 4 ? MutationKind.CreateFile : MutationKind.ReplaceFile) &&
            Allows(plan.Source, true, plan.BodySha256, plan.Expected?.Hash) && body is MemoryStream stream &&
            stream.ToArray().SequenceEqual(Bytes(plan.Source, step+1)) && plan.BodyLength == stream.Length);
        var receipt = await Call(step == 4 ? "create22" : "save22", token);
        Require(receipt.Step == step + 1);
        _observed = receipt;
        progress?.Report(plan.BodyLength);
        return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None,
            new CloudItem { Name = plan.Source, Path = plan.Source, Size = plan.BodyLength, Hash = plan.BodySha256 });
    }
}
