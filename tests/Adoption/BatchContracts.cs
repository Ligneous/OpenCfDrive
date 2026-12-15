using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AdoptionProbe;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed partial class AdoptionContractTests
{
    private sealed class Catalog : IRemoteInventory, IDisposable
    {
        public readonly Dictionary<string, CloudItem> Items = [];
        public int Metadata, Unexpected;
        private readonly HttpListener _listener = new();
        private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        private readonly Task _loop;
        private volatile bool _stopping;
        public string Address { get; } = $"http://{IPAddress.Loopback}:{RcloneTestEnvironment.GetFreePort()}/";

        public Catalog()
        {
            _listener.Prefixes.Add(Address);
            _listener.Start();
            _loop = ServeAsync();
        }

        public void Put(string name, byte[]? bytes, string algorithm = "sha256", DateTimeOffset? stamp = null)
        {
            Items[name] = new CloudItem
            {
                Path = name, Name = Path.GetFileName(name), IsDirectory = bytes == null, Size = bytes?.Length ?? 0,
                ModifiedTime = stamp ?? DateTimeOffset.UnixEpoch,
                Hash = bytes == null || algorithm == "" ? null : algorithm + ":" +
                    Convert.ToHexStringLower(algorithm == "md5" ? MD5.HashData(bytes) : SHA256.HashData(bytes))
            };
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception e) when (_stopping && e is HttpListenerException or ObjectDisposedException) { break; }
                using var response = ctx.Response;
                if (ctx.Request.HttpMethod != "GET" || ctx.Request.Url?.AbsolutePath != "/list" ||
                    ctx.Request.Headers["Range"] != null || ctx.Request.HasEntityBody)
                {
                    Interlocked.Increment(ref Unexpected);
                    response.StatusCode = 403;
                    continue;
                }
                var folder = ctx.Request.QueryString["folder"]!;
                var prefix = folder.Length == 0 ? "" : folder + "/";
                var children = Items.Values.Where(i => i.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                    !i.Path[prefix.Length..].Contains('/')).ToArray();
                Interlocked.Increment(ref Metadata);
                var payload = JsonSerializer.SerializeToUtf8Bytes(children);
                response.ContentType = "application/json";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload);
            }
        }

        public async Task<InventoryListing> ListAsync(string folder, CancellationToken token) =>
            new((await _client.GetFromJsonAsync<CloudItem[]>(Address + "list?folder=" +
                Uri.EscapeDataString(folder), token))!, true);

        public void Dispose()
        {
            _client.Dispose();
            _stopping = true;
            _listener.Close();
            _loop.GetAwaiter().GetResult();
        }
    }

    private sealed class Handles : IDisposable
    {
        private readonly Stack<IDisposable> _all = new();
        public T Hold<T>(T handle) where T : IDisposable { _all.Push(handle); return handle; }
        public void Dispose() { while (_all.TryPop(out var h)) h.Dispose(); }
    }

    private sealed class NativeTarget(AdoptionContractTests lab, Catalog catalog, AdoptionPlan plan) : IAdoptionTarget
    {
        public string Scope { get; set; } = "synthetic";
        public IRemoteInventory Inventory => catalog;
        public Func<Task>? Interrupt;
        public Action<string>? AfterHash;
        public long BytesRead;
        public TimeSpan HashTime, ConvertTime;

        public async Task<IDisposable> VerifyAsync(AdoptionEntry entry, AdoptionPhase phase, Func<Task> arm, CancellationToken token)
        {
            if (!Probe.Hosted) throw new InvalidOperationException();
            var held = new Handles();
            try
            {
                var root = lab.Root;
                held.Hold(LocalInventory.Open(root, true));
                if (CloudPlaceholderService.RootIdentity(root) != plan.RootId) throw new IOException();
                var path = root;
                var relative = "";
                foreach (var part in entry.Path.Split('/'))
                {
                    path = Path.Combine(path, part);
                    relative = relative == "" ? part : relative + "/" + part;
                    if (!entry.Directory && relative == entry.Path) break;
                    var folder = plan.Entries.Single(e => e.Directory && e.Path == relative);
                    var current = LocalInventory.Inspect(held.Hold(LocalInventory.Open(path, true)), true);
                    if (current.Id != folder.Stamp.Id || current.Volume != folder.Stamp.Volume ||
                        current.Created != folder.Stamp.Created) throw new IOException();
                }
                if (entry.Directory) { await arm(); return held; }

                var metadata = held.Hold(LocalInventory.Open(path, false));
                var state = lab._cloud.QueryState(path);
                var id = unchecked((long)entry.Stamp.Id);
                var identity = CloudPlaceholderService.BuildFileIdentity(entry.Path);
                if (!state.Exists || state.FileId != id || state.Partial ||
                    (state.RawAttributes & 0x005C1000u) != 0) throw new IOException();
                if (state.IsPlaceholder)
                {
                    if (phase == AdoptionPhase.Planned || !state.InSync ||
                        !lab.Resident(path, identity, id, entry.Stamp.Size)) throw new IOException();
                }
                else if (phase == AdoptionPhase.Committed || LocalInventory.Inspect(metadata, false) != entry.Stamp)
                    throw new IOException();

                var input = held.Hold(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                async Task VerifyBytes()
                {
                    if (input.Length != entry.Stamp.Size || File.GetLastWriteTimeUtc(input.SafeFileHandle).ToFileTimeUtc() !=
                        entry.Stamp.WriteTime || lab._cloud.QueryState(path).FileId != id) throw new IOException();
                    var timer = Stopwatch.StartNew();
                    input.Position = 0;
                    var algorithm = entry.Digest.Split(':')[0];
                    using HashAlgorithm hash = algorithm switch
                    {
                        "md5" => MD5.Create(), "sha1" => SHA1.Create(), "sha256" => SHA256.Create(),
                        _ => throw new IOException()
                    };
                    var bytes = await hash.ComputeHashAsync(input, token);
                    BytesRead += input.Position;
                    HashTime += timer.Elapsed;
                    if (FileVersions.SameHash(entry.Digest, algorithm + ":" + Convert.ToHexStringLower(bytes)) != true)
                        throw new IOException();
                }
                await VerifyBytes();
                if (!state.IsPlaceholder)
                {
                    token.ThrowIfCancellationRequested();
                    AfterHash?.Invoke(entry.Path);
                    await arm();
                    if (entry.Path == Probe.Name && Interrupt != null)
                    {
                        await Interrupt();
                        throw new IOException("Process interrupted");
                    }
                    var timer = Stopwatch.StartNew();
                    if (!lab._cloud.ConvertToPlaceholder(path, identity, true)) throw new IOException();
                    ConvertTime += timer.Elapsed;
                    lab._conversions++;
                    var after = lab._cloud.QueryState(path);
                    if (!after.IsPlaceholder || !after.InSync || after.Partial || after.FileId != id ||
                        !lab.Resident(path, identity, id, entry.Stamp.Size)) throw new IOException();
                    await VerifyBytes();
                }
                return held;
            }
            catch { held.Dispose(); throw; }
        }
    }

    private void Seed(Catalog catalog, string name, byte[] bytes, string algorithm = "sha256")
    {
        var file = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
        catalog.Put(name, bytes, algorithm);
    }

    private async Task RunHostedAsync(Func<Catalog, Task> setup,
        Func<Catalog, SqliteMetadataStore, AdoptionPlan, NativeTarget, Task> exercise)
    {
        Assert.True(Probe.Hosted);
        Assert.False(Path.Exists(Folder));
        Directory.CreateDirectory(Root);
        using var remote = new Catalog();
        await setup(remote);
        var timer = Stopwatch.StartNew();
        var (plan, preview) = await SqliteMetadataStore.PreviewAdoptionAsync(Root, "synthetic", remote, default);
        var previewTime = timer.Elapsed;
        var store = new SqliteMetadataStore(Db);
        store.Initialize();
        store.SaveAdoption(plan, plan.Approval);
        var target = new NativeTarget(this, remote, plan);
        var rootId = Register();
        try
        {
            var memory = GC.GetTotalMemory(false);
            timer.Restart();
            await exercise(remote, store, plan, target);
            timer.Stop();
            Assert.Equal(0, remote.Unexpected);
            Assert.True(remote.Metadata > 0);
            var disk = new DirectoryInfo(Folder).GetFiles("state.db*").Sum(f => f.Length);
            var peak = Process.GetCurrentProcess().PeakWorkingSet64;
            Console.WriteLine($"Preflight {preview.BytesHashed} bytes in {previewTime.TotalMilliseconds:F1} ms");
            if (plan.Entries.Length >= 32)
            {
                var summary = FormattableString.Invariant(
                    $"Batch lab | entries {plan.Entries.Length} | scan bytes {preview.BytesHashed} | scan ms {previewTime.TotalMilliseconds:F1} | hash bytes {target.BytesRead} | hash ms {target.HashTime.TotalMilliseconds:F1} | conversions {_conversions} | native ms {target.ConvertTime.TotalMilliseconds:F1} | commit ms {store.AdoptionWriteTime.TotalMilliseconds:F1} | total ms {timer.Elapsed.TotalMilliseconds:F1} | managed delta {GC.GetTotalMemory(false) - memory} | host peak {peak} | database bytes {disk} | metadata {remote.Metadata} | content {remote.Unexpected}");
                File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!, summary + Environment.NewLine);
            }
        }
        finally
        {
            Assert.Equal(rootId, _cloud.QueryState(Root).FileId);
            Check(CfApi.CfUnregisterSyncRoot(Root));
            SqliteMetadataStore.Delete(Db);
            Directory.Delete(Folder, true);
        }
    }

    [Fact]
    public Task NestedMixedBatchPreservesExceptionsAndChecksEveryReceipt() => RunHostedAsync(remote =>
    {
        remote.Put("nested", null);
        remote.Put("nested/empty", null);
        Directory.CreateDirectory(Path.Combine(Root, "nested", "empty"));
        Seed(remote, "nested/résumé-🙂", Probe.Payload, "md5");
        Seed(remote, "zero", []);
        Seed(remote, "different", [1, 2]);
        remote.Put("different", [1, 3]);
        Seed(remote, "unknown", [4], "");
        remote.Put("remote", [1]);
        File.WriteAllText(Path.Combine(Root, "local"), "local");
        File.WriteAllText(Path.Combine(Root, "Case"), "capital");
        remote.Put("case", [1]);
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        Assert.Equal(5, plan.Excluded);
        Assert.Equal(4, plan.Entries.Length);
        var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(0, result.Failed);
        Assert.Equal(4, result.Verified);
        Assert.Equal(Probe.Payload.Length, result.VerifiedBytes);
        Assert.Equal(2, _conversions);
        Assert.True(store.GetByRemotePath("nested/empty/")!.IsDirectory);
        Assert.Equal(0, store.GetByRemotePath("zero")!.Size);
        Assert.StartsWith("md5:", store.GetByRemotePath("nested/résumé-🙂")!.Hash);
        Assert.Equal(Probe.Payload, File.ReadAllBytes(Path.Combine(Root, "nested/résumé-🙂")));
        foreach (var name in new[] { "different", "unknown", "local", "Case" })
        {
            Assert.Null(store.GetByRemotePath(name));
            Assert.False(_cloud.QueryState(Path.Combine(Root, name)).IsPlaceholder);
        }
        Assert.False(Path.Exists(Path.Combine(Root, "remote")));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(Root, "different")));
        Assert.Equal(0, connection.Requests);
    });

    [Fact]
    public Task ChangedEvidenceNeverAdopts() => RunHostedAsync(remote =>
    {
        foreach (var name in new[] { "same", "short", "replaced", "busy", "drift", "algorithm", "offline", "during" })
            Seed(remote, name, Probe.Payload);
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        string Local(string name) => Path.Combine(Root, name);
        var bytes = Probe.Payload;
        bytes[0]++;
        var stamp = File.GetLastWriteTimeUtc(Local("same"));
        File.WriteAllBytes(Local("same"), bytes);
        File.SetLastWriteTimeUtc(Local("same"), stamp);
        File.WriteAllBytes(Local("short"), [0]);
        File.Move(Local("replaced"), Local("old"));
        File.WriteAllBytes(Local("replaced"), Probe.Payload);
        using var busy = File.Open(Local("busy"), FileMode.Open, FileAccess.Read, FileShare.None);
        remote.Put("drift", bytes);
        remote.Put("algorithm", Probe.Payload, "md5");
        target.AfterHash = name =>
        {
            if (name != "during") return;
            Assert.Throws<IOException>(() => File.WriteAllBytes(Local(name), bytes));
            remote.Put(name, bytes);
        };
        Assert.True(_cloud.ConvertToPlaceholder(Local("offline"), "offline"u8.ToArray(), true));
        Assert.True(_cloud.Dehydrate(Local("offline")));
        var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(8, result.Failed);
        Assert.Equal(Probe.Payload, File.ReadAllBytes(Local("during")));
        Assert.Equal(0, result.VerifiedBytes);
        Assert.Equal(0, store.Count());
        Assert.Equal(0, _conversions);
        Assert.Equal(0, connection.Requests);
        Assert.Equal(bytes, File.ReadAllBytes(Local("same")));
    });

    [Fact]
    public Task InterruptedBatchReconcilesPerObject() => RunHostedAsync(remote =>
    {
        foreach (var name in new[] { "a", "b", Probe.Name, "z" }) Seed(remote, name, Probe.Payload);
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var first = new Probe.Connection(Root);
        using var cancel = new CancellationTokenSource();
        var stopped = await store.AdoptAsync(Root, plan.Approval, target, _ => cancel.Cancel(), cancel.Token);
        Assert.True(stopped.Cancelled);
        Assert.Equal(1, store.Count());
        Sql("CREATE TRIGGER fault BEFORE INSERT ON Files WHEN NEW.RemotePath='b' BEGIN SELECT RAISE(ABORT,'injected'); END;");
        using var interrupted = new CancellationTokenSource();
        target.Interrupt = async () =>
        {
            first.Dispose();
            await Interrupt(_cloud.QueryState(Path.Combine(Root, Probe.Name)).FileId);
            interrupted.Cancel();
            throw new OperationCanceledException(interrupted.Token);
        };
        var partial = await store.AdoptAsync(Root, plan.Approval, target, null, interrupted.Token);
        Assert.True(partial.Cancelled);
        Assert.Equal(1, partial.Failed);
        Assert.Equal(1, store.Count());
        Assert.Equal(0, first.Requests);
        using var after = await ReconnectAfterExit(_cloud.QueryState(Root).FileId);
        Assert.True(_cloud.QueryState(Path.Combine(Root, "b")).IsPlaceholder);
        Assert.True(_cloud.QueryState(Path.Combine(Root, Probe.Name)).IsPlaceholder);
        Sql("DROP TRIGGER fault");
        target.Interrupt = null;
        var fresh = new SqliteMetadataStore(Db);
        for (var i = 0; i < 2; i++)
        {
            var finished = await fresh.AdoptAsync(Root, plan.Approval, target, null, default);
            Assert.Equal(4, finished.Verified);
            Assert.Equal(0, finished.Failed);
            Assert.Equal(3, _conversions);
            Assert.Equal(4, fresh.Count());
        }
        Assert.Equal(0, after.Requests);
    });

    [Fact]
    public Task CommitSurvivesLostProgressAndParentChecksStayConservative() => RunHostedAsync(remote =>
    {
        Seed(remote, "entry", Probe.Payload);
        return Task.CompletedTask;
    }, async (_, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        await Assert.ThrowsAsync<IOException>(() => store.AdoptAsync(Root, plan.Approval, target,
            _ => throw new IOException("Lost notification"), default));
        var reopened = new SqliteMetadataStore(Db);
        var result = await reopened.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(1, result.Verified);
        Assert.Equal(1, _conversions);
        Assert.Equal(1, reopened.Count());

        // Characterize the separate P0.2 settlement gate. A nested cloud
        // directory cannot currently supply absence evidence.
        var folder = Directory.CreateDirectory(Path.Combine(Root, "parent")).FullName;
        var missing = typeof(SqliteMetadataStore).GetMethod("MissingFile", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Missing(string name) => (bool)missing.Invoke(null, [Root,
            new FileRecord { LocalPath = Path.GetFullPath(Path.Combine(Root, name)), RemotePath = name }])!;
        Assert.NotNull(CloudPlaceholderService.RootIdentity(Root));
        Assert.True(Missing("gone"));
        Assert.True(Missing("parent/gone"));
        Assert.True(_cloud.ConvertToPlaceholder(folder, CloudPlaceholderService.BuildFileIdentity("parent/"), true));
        Assert.True(_cloud.QueryState(folder).IsPlaceholder);
        Assert.False(Missing("parent/gone"));
        Assert.Equal(0, connection.Requests);
    });

    [Fact]
    public Task MeasureBoundedBatch() => RunHostedAsync(remote =>
    {
        for (var i = 0; i < 64; i++) Seed(remote, $"small-{i}", new byte[1024 + i]);
        Seed(remote, "large", new byte[16 * 1024 * 1024], "md5");
        return Task.CompletedTask;
    }, async (_, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(65, result.Verified);
        Assert.Equal(65, _conversions);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, connection.Requests);
        Assert.Equal(plan.Entries.Sum(e => e.Stamp.Size) * 2, target.BytesRead);
    });

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfSetPinState(SafeFileHandle file, int state, uint flags, IntPtr overlapped);

    [Fact]
    public async Task DiscoveryPinFreeReadAndEditUseTheAdoptedRecord()
    {
        Assert.True(Probe.Hosted);
        const string name = "life.txt";
        var original = new string('x', 65536);
        var bytes = System.Text.Encoding.ASCII.GetBytes(original);
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { [name] = bytes });
        using var server = new TamperingServer(env.WebDavUrl);
        await UploadContractTests.AddRemoteAsync(env.RcUrl, "life", server.Url, "other");
        using var rc = new OpenCfDrive.Core.Services.RcloneRcClient(env.RcUrl);
        var observed = await rc.StatAsync("life:", name);
        Assert.NotNull(observed);
        Assert.Equal(bytes.Length, observed.Size);
        await RunHostedAsync(remote =>
        {
            Seed(remote, name, bytes);
            remote.Put(name, bytes, stamp: observed.ModifiedTime);
            return Task.CompletedTask;
        }, async (catalog, store, plan, target) =>
        {
            var path = Path.Combine(Root, name);
            var enableRead = false;
            using var connection = new Probe.Connection(Root, () =>
                Volatile.Read(ref enableRead) ? System.Text.Encoding.ASCII.GetBytes(
                    RcloneTestEnvironment.GetFile(server.Url + "/", name)) : throw new IOException());
            var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
            Assert.Equal(0, plan.Excluded);
            Assert.Equal(1, result.Verified);
            Assert.Equal(0, result.Failed);
            await using var engine = new CloudSyncEngine(Root, "life:", env.RcUrl, Db);
            engine.BindExecutionRoot();
            void Invoke(string method, params object[] args) =>
                typeof(CloudSyncEngine).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine, args);
            void Pin(int state)
            {
                using var file = CreateFileW(path, 0x40080, FileShare.ReadWrite | FileShare.Delete,
                    IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
                Check(CfSetPinState(file, state, 0, IntPtr.Zero));
            }

            // Invoke the real startup discovery and dispatch paths without starting a service.
            Invoke("DiscoverLocalChanges");
            await engine.SendLocalChangesAsync(default);
            Assert.False(await engine.UploadAsync(path));
            Assert.Empty(store.GetPendingChanges());
            Assert.Empty(server.DataMethods);
            Assert.Equal(0, connection.Requests);

            Pin(1);
            Invoke("ApplyPinStateNow", path, false);
            Assert.False(_cloud.QueryState(path).Partial);
            Assert.True(store.GetByRemotePath(name)!.IsHydrated);
            Pin(2);
            Invoke("ApplyPinStateNow", path, false);
            Assert.True(_cloud.QueryState(path).Partial);
            Assert.False(store.GetByRemotePath(name)!.IsHydrated);
            Assert.Empty(server.DataMethods);
            Assert.Equal(0, connection.Requests);
            Volatile.Write(ref enableRead, true);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path).WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.True(connection.Requests > 0);
            Assert.Contains("GET", server.DataMethods);
            Assert.DoesNotContain("DELETE", server.DataMethods);
            Assert.Empty(server.Uploads);
            Assert.False(_cloud.QueryState(path).Partial);
            store.MarkHydrated(name);
            Pin(0);
            File.AppendAllText(path, "edit");
            Invoke("ApplyPinStateNow", path, false);
            Assert.False(_cloud.QueryState(path).Partial);
            Assert.Equal(original + "edit", File.ReadAllText(path));
            Assert.Empty(server.Uploads);
            Assert.True(await engine.UploadAsync(path));
            Assert.Single(server.Uploads);
            Assert.Equal(original + "edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, name));
            Assert.Equal(bytes.Length + 4, store.GetByRemotePath(name)!.Size);
        });
    }
}
