extern alias preview;

using NativeSample = preview::PreflightPreview.NativeSample;
using KoofrSample = preview::PreflightPreview.KoofrSample;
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
        public int Metadata, Unexpected, Lookups;
        public bool ProbeEnabled;
        public long ReturnedBytes, Generation;
        public int Latency;
        public readonly string Session = Guid.NewGuid().ToString("N");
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
            Interlocked.Increment(ref Generation);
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
                if (ProbeEnabled && ctx.Request.HttpMethod == "GET" && ctx.Request.Url?.AbsolutePath == "/api/v2/mounts/primary/files/info" &&
                    ctx.Request.Headers["Range"] == null && !ctx.Request.HasEntityBody)
                {
                    const string infoPrefix = "/sample/catalog/";
                    var name = Items.Keys.SingleOrDefault(k => ctx.Request.RawUrl ==
                        "/api/v2/mounts/primary/files/info?path=" + Uri.EscapeDataString(infoPrefix + k));
                    if (name == null || Items[name] is not { Hash: { } hash, ModifiedTime: { } time } member ||
                        !hash.StartsWith("md5:", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref Unexpected);
                        response.StatusCode = 403;
                        continue;
                    }
                    var raw = JsonSerializer.SerializeToUtf8Bytes(new { name, path = infoPrefix + name, type = "file",
                        size = member.Size, hash = hash[4..], modified = time.ToUnixTimeMilliseconds() });
                    Interlocked.Increment(ref Lookups);
                    Interlocked.Add(ref ReturnedBytes, raw.Length);
                    response.ContentType = "application/json";
                    response.ContentLength64 = raw.Length;
                    await response.OutputStream.WriteAsync(raw);
                    continue;
                }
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
                Interlocked.Add(ref ReturnedBytes, payload.Length);
                if (Latency != 0) await Task.Delay(Latency);
                response.ContentType = "application/json";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload);
            }
        }

        public async Task<NativeMember> InfoAsync(InfoQuery query, CancellationToken token)
        {
            if (!KoofrSample.Payloads().Any(p => p.Name == query.RelativePath) ||
                query.RequestTarget != "/api/v2/mounts/primary/files/info?path=" +
                    Uri.EscapeDataString("/sample/catalog/" + query.RelativePath)) throw new IOException();
            using var response = await _client.GetAsync(Address.TrimEnd('/') + query.RequestTarget, token);
            if (response.StatusCode != HttpStatusCode.OK) throw new IOException();
            return KoofrInventory.ParseInfo(await response.Content.ReadAsByteArrayAsync(token));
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

    private sealed class Snapshot(Catalog catalog) : IRevisionInventory
    {
        public string Revision => catalog.Session + "/" + Interlocked.Read(ref catalog.Generation);
        public Task<InventoryListing> ListAsync(string folder, CancellationToken token) => catalog.ListAsync(folder, token);
    }

    private sealed class Handles : IDisposable
    {
        private readonly Stack<IDisposable> _all = new();
        public T Hold<T>(T handle) where T : IDisposable { _all.Push(handle); return handle; }
        public void Dispose() { while (_all.TryPop(out var h)) h.Dispose(); }
    }

    private sealed class NativeTarget(AdoptionContractTests lab, IRemoteInventory catalog, AdoptionPlan plan) : IAdoptionTarget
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
                    var folder = new SqliteMetadataStore(lab.Db).FolderEvidence(relative);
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
                    throw new IOException($"Unexpected local state at {phase}, flags {state.RawState:X}, attributes {state.RawAttributes:X}, tag {state.ReparseTag:X}.");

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

    private TimeSpan _resumedWrites;

    private async Task RunHostedAsync(Func<Catalog, Task> setup,
        Func<Catalog, SqliteMetadataStore, AdoptionPlan, NativeTarget, Task> exercise, bool revision = false, bool owned = false, bool koofr = false)
    {
        Assert.True(Probe.Hosted);
        Assert.False(Path.Exists(Folder));
        Directory.CreateDirectory(Root);
        using var remote = new Catalog();
        await setup(remote);
        var timer = Stopwatch.StartNew();
        IRemoteInventory source = revision ? new Snapshot(remote) : remote;
        var scope = "synthetic";
        if (koofr)
        {
            remote.ProbeEnabled = true;
            var adapter = new KoofrSample(remote, remote.InfoAsync);
            source = adapter;
            scope = adapter.Binding;
        }
        var store = new SqliteMetadataStore(Db);
        store.Initialize();
        var (plan, preview) = await store.PreviewAdoptionAsync(Root, scope, source, default);
        var previewTime = timer.Elapsed;
        store.SaveAdoption(plan, plan.Approval);
        var target = new NativeTarget(this, source, plan) { Scope = scope };
        long rootId;
        if (owned)
        {
            await using var template = new CloudSyncEngine(Root, "handoff:", remote.Address, Db);
            var ids = template.RegistrationIds;
            rootId = _cloud.QueryState(Root).FileId;
            Assert.NotEqual(0, rootId);
            Assert.False(SyncRootRegistrar.IsSyncRoot(Root));
            Assert.True(new SyncRootRegistrar().RegisterWithDriverOnly(Root, ids.Root, ids.Provider,
                allowUpdate: false).Success);
        }
        else rootId = Register();
        try
        {
            var memory = GC.GetTotalMemory(false);
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            timer.Restart();
            await exercise(remote, store, plan, target);
            timer.Stop();
            Assert.Equal(0, remote.Unexpected);
            Assert.True(remote.Metadata > 0);
            var disk = new DirectoryInfo(Folder).GetFiles("state.db*").Sum(f => f.Length);
            var peak = Process.GetCurrentProcess().PeakWorkingSet64;
            Console.WriteLine($"Preflight {preview.BytesHashed} bytes in {previewTime.TotalMilliseconds:F1} ms");
            if (plan.Header.Count >= 32)
            {
                var summary = FormattableString.Invariant(
                    $"Batch lab | revision {revision} | latency {remote.Latency} | wire {remote.ReturnedBytes} | CPU ms {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds:F1} | entries {plan.Header.Count} | scan bytes {preview.BytesHashed} | scan ms {previewTime.TotalMilliseconds:F1} | hash bytes {target.BytesRead} | hash ms {target.HashTime.TotalMilliseconds:F1} | conversions {_conversions} | native ms {target.ConvertTime.TotalMilliseconds:F1} | commit ms {(store.AdoptionWriteTime + _resumedWrites).TotalMilliseconds:F1} | total ms {timer.Elapsed.TotalMilliseconds:F1} | managed delta {GC.GetTotalMemory(false) - memory} | host peak {peak} | database bytes {disk} | metadata {remote.Metadata} | content {remote.Unexpected}");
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
    public async Task NativeWithoutRcloneResumesThenFetchesFromTls()
    {
        Assert.True(Probe.Hosted);
        Assert.False(Path.Exists(Folder));
        Directory.CreateDirectory(Root);
        string Local(string name) => Path.Combine(Root, name);
        var files = NativeSample.Payloads().ToDictionary(p => p.Name, p => System.Text.Encoding.UTF8.GetBytes(p.Text));
        foreach (var (name, bytes) in files) File.WriteAllBytes(Local(name), bytes);
        await using var server = new NativeTlsFixture(files);
        var backend = server.Connect();
        using var source = new NativeSample(backend);
        var store = new SqliteMetadataStore(Db);
        store.Initialize();
        var (plan, preview) = await store.PreviewAdoptionAsync(Root, source.Binding, source, default);
        Assert.Equal(files.Values.Sum(b => b.LongLength), preview.BytesHashed);
        Assert.Equal(0, plan.Excluded);
        store.SaveAdoption(plan, plan.Approval);
        var target = new NativeTarget(this, source, plan) { Scope = source.Binding };
        var rootId = Register();
        try
        {
            using var connection = new SyncRootConnection(store, backend);
            Assert.True(connection.Connect(Root));
            using var stop = new CancellationTokenSource();
            var part = await store.AdoptAsync(Root, plan.Approval, target, p =>
            {
                if (p.Verified == 1) stop.Cancel();
            }, stop.Token);
            Assert.True(part.Cancelled);
            Assert.Equal(1, part.Verified);
            var reopened = new SqliteMetadataStore(Db);
            var resumed = await reopened.AdoptAsync(Root, plan.Approval, target, null, default);
            Assert.Equal(3, resumed.Verified);
            Assert.Equal(0, resumed.Failed);
            using var lease = reopened.AcquireAdoption();
            await reopened.CheckHandoffAsync(Root, plan.Approval, target, lease, default);
            Assert.Equal(3, _conversions);
            Assert.Empty(reopened.GetPendingChanges());
            foreach (var (name, bytes) in files)
            {
                Assert.False(_cloud.QueryState(Local(name)).Partial);
                Assert.Equal(bytes, File.ReadAllBytes(Local(name)));
            }
            Assert.Equal(0, server.ContentRequests);
            Assert.True(server.ListRequests > 0 && server.InfoRequests > 0);

            // Explicit read exercise after handoff review. No scheduler or writer.
            const string key = "original";
            var pinned = await backend.StatAsync(key, default);
            Assert.Equal("md5:" + Convert.ToHexStringLower(MD5.HashData(files[key])), pinned.Hash);
            Assert.Equal(files[key].LongLength, pinned.Size);
            Assert.Equal(KoofrSample.Time, pinned.ModifiedTime);
            Assert.True(_cloud.Dehydrate(Local(key), pinned.Size));
            Assert.True(_cloud.QueryState(Local(key)).Partial);
            var read = await Task.Run(() => File.ReadAllBytes(Local(key))).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(files[key], read);
            Assert.True(server.ContentRequests > 0);
            Assert.Equal(pinned.Size, server.BytesServed);
            Assert.Equal(0, server.Rejected);
            Assert.False(_cloud.QueryState(Local(key)).Partial);
            Assert.Empty(reopened.GetPendingChanges());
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
    public Task KoofrSampleRechecksObjectsBeforeConversionResumeAndHandoff() => RunHostedAsync(remote =>
    {
        foreach (var (name, text) in KoofrSample.Payloads())
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            Seed(remote, name, bytes, "md5");
            remote.Put(name, bytes, "md5", KoofrSample.Time);
        }
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var provider = new Probe.Connection(Root);
        using var stop = new CancellationTokenSource();
        var partial = await store.AdoptAsync(Root, plan.Approval, target, p =>
        {
            if (p.Verified == 1) stop.Cancel();
        }, stop.Token);
        Assert.True(partial.Cancelled);
        Assert.Equal(1, partial.Verified);
        Assert.Equal(1, _conversions);
        var reopened = new SqliteMetadataStore(Db);
        var resumed = await reopened.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(3, resumed.Verified);
        Assert.Equal(0, resumed.Failed);
        using var lease = reopened.AcquireAdoption();
        await reopened.CheckHandoffAsync(Root, plan.Approval, target, lease, default);
        remote.Put("original", "fixture-b"u8.ToArray(), "md5", KoofrSample.Time);
        await Assert.ThrowsAsync<IOException>(() =>
            reopened.CheckHandoffAsync(Root, plan.Approval, target, lease, default));
        Assert.Equal(3, _conversions);
        Assert.True(remote.Lookups > 0);
        Assert.Equal(0, provider.Requests);
        Assert.Empty(reopened.GetPendingChanges());
    }, koofr: true);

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
        Assert.Equal(4, plan.Header.Count);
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

        // A foreign registration never supplies trusted directory evidence.
        var folder = Directory.CreateDirectory(Path.Combine(Root, "parent")).FullName;
        bool Missing(string name) => store.MissingFile(Root,
            new FileRecord { LocalPath = Path.GetFullPath(Path.Combine(Root, name)), RemotePath = name });
        Assert.NotNull(CloudPlaceholderService.RootIdentity(Root));
        Assert.True(Missing("gone"));
        Assert.True(Missing("parent/gone"));
        Assert.True(_cloud.ConvertToPlaceholder(folder, CloudPlaceholderService.BuildFileIdentity("parent/"), true));
        Assert.True(_cloud.QueryState(folder).IsPlaceholder);
        Assert.False(Missing("parent/gone"));
        store.UpsertFile("parent/", folder, "parent/", _cloud.QueryState(folder).FileId, true, true, 0, null, true);
        Assert.False(Missing("parent/gone"));
        Assert.Equal(0, connection.Requests);
    });

    [Fact]
    public Task OwnedDirectoryRequiresMatchingParentReceipt() => RunHostedAsync(_ => Task.CompletedTask,
        (_, store, _, _) =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "parent")).FullName;
        Assert.True(new SyncRootRegistrar().RegisterWithDriverOnly(Root, Guid.NewGuid(),
            CloudSyncEngine.RegistrationProvider).Success);
        using var connection = new Probe.Connection(Root);
        Assert.True(_cloud.ConvertToPlaceholder(folder, CloudPlaceholderService.BuildFileIdentity("parent/"), true));
        var file = new FileRecord { RemotePath = "parent/gone", LocalPath = Path.Combine(folder, "gone") };
        Assert.False(store.MissingFile(Root, file));
        var id = _cloud.QueryState(folder).FileId;
        store.UpsertFile("parent/", folder, "parent/", id + 1, true, true, 0, null, true);
        Assert.False(store.MissingFile(Root, file));
        store.UpsertFile("parent/", folder, "parent/", id, true, true, 0, null, true);
        Assert.True(store.MissingFile(Root, file));
        File.WriteAllText(file.LocalPath, "kept");
        Assert.False(store.MissingFile(Root, file));
        Assert.Equal(0, connection.Requests);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 15)]
    [InlineData(true, 15)]
    public Task MeasureBoundedBatch(bool revision, int delay) => RunHostedAsync(remote =>
    {
        remote.Latency = delay;
        for (var i = 0; i < 64; i++) Seed(remote, $"small-{i}", new byte[1024 + i]);
        Seed(remote, "large", new byte[16 * 1024 * 1024], "md5");
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(65, result.Verified);
        Assert.Equal(65, _conversions);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, connection.Requests);
        Assert.Equal((16L * 1024 * 1024 + Enumerable.Range(0, 64).Sum(i => 1024 + i)) * 2, target.BytesRead);
        Assert.Equal(revision ? 2 : 197, remote.Metadata);
    }, revision);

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
            await using var engine = new CloudSyncEngine(Root, "life:", env.RcUrl, Db)
            {
                ReviewedAdoption = new(plan.Approval, "life:", env.RcUrl, target,
                    async ct => (await rc.StatAsync("life:", name, ct))?.ModifiedTime == observed.ModifiedTime)
            };
            await engine.AdmitAsync(default);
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
        }, owned: true);
    }

    [Fact]
    public Task CrossPageCancellationAndReopen() => RunHostedAsync(remote =>
    {
        for (var i = 0; i < 4101; i++) Seed(remote, $"row-{i:D5}", BitConverter.GetBytes(i));
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        Assert.Equal(4101, plan.Header.Count);
        using var cancel = new CancellationTokenSource();
        var part = await store.AdoptAsync(Root, plan.Approval, target,
            p => { if (p.Processed == 129) cancel.Cancel(); }, cancel.Token);
        Assert.True(part.Cancelled);
        Assert.Equal(129, store.Count());
        var reopened = new SqliteMetadataStore(Db);
        var result = await reopened.AdoptAsync(Root, plan.Approval, target, null, default);
        _resumedWrites = reopened.AdoptionWriteTime;
        Assert.Equal(4101, result.Verified);
        Assert.Equal(0, result.Failed);
        Assert.Equal(4101 * 4, result.VerifiedBytes);
        Assert.Equal(4101, _conversions);
        Assert.Equal(4101, reopened.Count());
        Assert.Equal(0, connection.Requests);
        Assert.Equal(2, remote.Metadata);
    }, revision: true);

    [Theory]
    [InlineData("member")]
    [InlineData("case")]
    [InlineData("directory")]
    [InlineData("replace")]
    public Task RevisionLossStopsBeforeMutation(string change) => RunHostedAsync(remote =>
    {
        Seed(remote, "a", [1]);
        return Task.CompletedTask;
    }, async (remote, store, plan, target) =>
    {
        using var connection = new Probe.Connection(Root);
        target.AfterHash = _ => remote.Put(change switch { "member" => "new", "case" => "A", _ => "a" },
            change == "directory" ? null : [2]);
        var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, store.Count());
        Assert.Equal(0, _conversions);
        Assert.Equal(0, connection.Requests);
    }, revision: true);

    [Fact]
    public async Task RealWatcherSchedulerAndFetchAfterReview()
    {
        Assert.True(Probe.Hosted);
        var content = System.Text.Encoding.UTF8.GetBytes("original");
        const string first = "first.txt", second = "second.txt";
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { [first] = content, [second] = content });
        using var wire = new TamperingServer(env.WebDavUrl);
        await UploadContractTests.AddRemoteAsync(env.RcUrl, "handoff", wire.Url, "other");
        const string remote = "handoff:";
        using var rc = new OpenCfDrive.Core.Services.RcloneRcClient(env.RcUrl);
        var expected = await rc.ListDirectoryAsync(remote, "", default(CancellationToken));
        Assert.Equal(2, expected.Count);
        string ServerPath(string name) => Path.Combine(env.TempRoot, "server-data", name);
        async Task<bool> Backend(CancellationToken token)
        {
            var current = await rc.ListDirectoryAsync(remote, "", token);
            return current.Count == 2 && expected.All(x => current.Any(y => y.Name == x.Name &&
                y.Size == x.Size && x.ModifiedTime == y.ModifiedTime && !y.IsDirectory) &&
                File.ReadAllBytes(ServerPath(x.Name)).SequenceEqual(content));
        }

        await RunHostedAsync(catalog =>
        {
            foreach (var name in new[] { first, second })
            {
                Seed(catalog, name, content);
                catalog.Put(name, content, stamp: expected.Single(x => x.Name == name).ModifiedTime);
            }
            return Task.CompletedTask;
        }, async (catalog, store, plan, target) =>
        {
            CloudSyncEngine Reviewed(Probe.Connection? transition = null) => new(Root, remote, env.RcUrl, Db)
            {
                ReviewedAdoption = new(plan.Approval, remote, env.RcUrl, target, async token =>
                {
                    if (!await Backend(token)) return false;
                    if (transition != null)
                    {
                        transition.Dispose();
                        Assert.Equal(0, transition.Requests);
                    }
                    return true;
                })
            };
            string Local(string name) => Path.Combine(Root, name);
            await using (var plain = new CloudSyncEngine(Root, remote, env.RcUrl, Db))
                await Assert.ThrowsAnyAsync<IOException>(() => plain.InitializeAsync());
            await using (var pending = Reviewed())
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending.InitializeAsync());
            // Keep the conversion provider attached through the last local
            // checks. Disconnect only at the verified boundary before normal sync.
            using var transition = new Probe.Connection(Root);
            {
                var result = await store.AdoptAsync(Root, plan.Approval, target, null, default);
                Assert.Equal(2, result.Verified);
                Assert.Equal(0, transition.Requests);
                File.WriteAllText(Local("unplanned"), "extra");
                await using var changed = Reviewed();
                await Assert.ThrowsAsync<InvalidOperationException>(() => changed.InitializeAsync());
                File.Move(Local("unplanned"), Path.Combine(Folder, "preserved"));
            }

            async Task Start(CloudSyncEngine engine)
            {
                var status = await engine.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.True(status.Registered && status.Connected);
                engine.StartWatcher();
                engine.StartBackgroundSync();
                // Trigger Explorer-style enumeration from outside the provider.
                var assembly = typeof(AdoptionContractTests).Assembly.Location;
                using var browser = Process.Start(new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, "runtimeconfig.json"),
                        "--depsfile", Path.ChangeExtension(assembly, "deps.json"), typeof(Probe).Assembly.Location }
                })!;
                browser.StandardInput.WriteLine(_id.ToString("N"));
                browser.StandardInput.WriteLine(long.MinValue);
                browser.StandardInput.WriteLine(_cloud.QueryState(Root).FileId);
                await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(75));
                Assert.Equal(0, browser.ExitCode);
                Assert.Contains(Local(first), Directory.GetFiles(Root));
                for (var i = 0; i < 2; i++) await engine.SyncNowAsync().WaitAsync(TimeSpan.FromSeconds(45));
                Assert.Empty(wire.DataMethods);
                Assert.True(store.GetByRemotePath(first)!.InSync);
                Assert.True(engine.FoldersKeptCurrent >= 1, $"Root is not polled: {_cloud.QueryState(Root).RawState}");
            }
            await using (var engine = Reviewed(transition))
            {
                await Start(engine);
                await using var duplicate = Reviewed();
                await Assert.ThrowsAnyAsync<IOException>(() => duplicate.InitializeAsync());
            }
            var before = target.BytesRead;
            var assemblyPath = typeof(AdoptionContractTests).Assembly.Location;
            using (var child = Process.Start(new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(assemblyPath, "runtimeconfig.json"),
                    "--depsfile", Path.ChangeExtension(assemblyPath, "deps.json"), typeof(Probe).Assembly.Location }
            })!)
            {
                child.StandardInput.WriteLine(_id.ToString("N"));
                child.StandardInput.WriteLine(long.MinValue + 1);
                child.StandardInput.WriteLine(_cloud.QueryState(Root).FileId);
                child.StandardInput.WriteLine(env.RcPort);
                child.StandardInput.WriteLine(plan.Approval);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
                Assert.Equal(0, child.ExitCode);
            }
            Assert.Empty(wire.DataMethods);
            await using (var wrong = new CloudSyncEngine(Root, remote, env.RcUrl, Db)
                { ActivatedAdoption = new(plan.Approval, "other", Backend) })
                await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.InitializeAsync());
            await using var restarted = new CloudSyncEngine(Root, remote, env.RcUrl, Db)
                { ActivatedAdoption = new(plan.Approval, target.Scope, Backend) };
            await Start(restarted);
            Assert.Equal(before, target.BytesRead);
            Assert.Equal(2, _conversions);
            var path = Local(first);
            void Pin(int mode)
            {
                using var handle = CreateFileW(path, 0x40080, FileShare.ReadWrite | FileShare.Delete,
                    IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
                Check(CfSetPinState(handle, mode, 0, IntPtr.Zero));
            }
            async Task Until(Func<bool> reached, string step)
            {
                var deadline = Stopwatch.StartNew();
                while (!reached())
                {
                    Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(65),
                        $"{step}, folders {restarted.FoldersKeptCurrent}, held {store.PendingHold()?.State}, queued {store.GetPendingChanges().Count}");
                    await Task.Delay(300);
                    await restarted.SyncNowAsync().WaitAsync(TimeSpan.FromSeconds(40));
                }
            }
            Pin(1);
            await restarted.SyncNowAsync();
            Assert.False(_cloud.QueryState(path).Partial);
            Pin(2);
            await Until(() => _cloud.QueryState(path).Partial, "release");
            Assert.Empty(wire.DataMethods);
            Assert.Equal(content, await File.ReadAllBytesAsync(path).WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Contains("GET", wire.DataMethods);
            Assert.DoesNotContain("DELETE", wire.DataMethods);
            Pin(0);
            File.AppendAllText(path, "-edited");
            await Until(() => wire.Uploads.Count != 0 && File.ReadAllText(ServerPath(first)) == "original-edited", "upload");
            Assert.Single(wire.Uploads);
            RcloneTestEnvironment.PutFile(env.WebDavUrl, "added.txt", "new"u8.ToArray());
            await Until(() => File.Exists(Local("added.txt")), "incoming create");
            Assert.Equal("new", File.ReadAllText(Local("added.txt")));
            RcloneTestEnvironment.PutFile(env.WebDavUrl, "added.txt", "changed"u8.ToArray());
            await Until(() => store.GetByRemotePath("added.txt")?.Size == 7, "incoming update");
            Assert.Equal("changed", File.ReadAllText(Local("added.txt")));
            await env.RenameFixtureAsync();
            await Until(() => File.Exists(Local("renamed.txt")) && !File.Exists(Local("added.txt")), "incoming rename");
            Assert.Equal("changed", File.ReadAllText(Local("renamed.txt")));
            Assert.Equal("original-edited", File.ReadAllText(path));
            Assert.Equal(content, File.ReadAllBytes(Local(second)));
            Assert.Single(wire.Uploads);
        }, owned: true);
    }
}
