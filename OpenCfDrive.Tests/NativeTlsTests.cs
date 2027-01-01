using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Abstractions;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed class NativeTlsTests(ITestOutputHelper output)
{
    private const string Sample = "a + café.dat";
    private static NativeTlsFixture Server() => new(new() { [Sample] = "abcdefghij"u8.ToArray(), ["empty"] = [] });

    [Theory]
    [InlineData("pathless-empty")]
    [InlineData("missing-path")]
    public async Task BoundObservationsDoNotAuthorizeContentOrImplyReturnedPaths(string fault)
    {
        await using var server = Server();
        server.Fault = fault;
        using var backend = server.Connect();
        var result = await backend.ObserveObjectsAsync("", ["empty", Sample], default);
        Assert.Equal(2, server.ListRequests);
        Assert.Equal(2, server.InfoRequests);
        Assert.False(result.Observed.Complete);
        Assert.Equal(PathBasis.BoundRequestAndParent, result.PathEvidence["empty"]);
        Assert.Null(result.Returned["empty"].Parent);
        Assert.Equal(fault == "missing-path" ? PathBasis.BoundRequestAndParent : PathBasis.Returned,
            result.PathEvidence[Sample]);
        await Refused(() => backend.StatAsync("empty", default));
        await Refused(() => backend.ProbeAsync("", ["empty"], default));
        await Refused(() => backend.BindVersionAsync(result.Observed.Items.Single(i => i.Path == "empty"), default));
        Assert.Equal(0, server.ContentRequests);
    }

    [Fact]
    public async Task BoundObservationsRequireUniqueStableParentsAndExactTargets()
    {
        foreach (var fault in new[] { "scope", "null-path", "wrong-type", "alias", "escaped",
            "wrong-size", "wrong-time", "wrong-hash", "duplicate", "duplicate-field", "redirect", "identity",
            "mount", "revoked", "lost", "omit-after", "swapped", "new-version" })
        {
            await using var server = Server();
            server.Fault = fault;
            using var backend = server.Connect();
            await Refused(() => backend.ObserveObjectsAsync("", ["empty"], default));
            Assert.Equal(0, server.ContentRequests + server.Rejected);
        }
        foreach (var other in new[] { "CAFÉ", "cafe\u0301" })
        {
            await using var server = new NativeTlsFixture(new() { ["café"] = [], [other] = [] });
            server.Fault = "missing-path";
            using var backend = server.Connect();
            await Refused(() => backend.ObserveObjectsAsync("", ["café"], default));
            Assert.Equal(0, server.InfoRequests);
        }
    }

    private sealed class WrongFolder(bool sameContent) : INativeMetadata
    {
        private static readonly KoofrScope Scope = NativeKoofrBackend.LabScope;
        private readonly KoofrIdentity _identity = new(Scope, Scope.Account, "device", "hosted", true, false, true, true);
        private readonly NativeMember _row = new(Scope.Root + "/left", "same", false, 0,
            "d41d8cd98f00b204e9800998ecf8427e", 1700000000123);
        public Task<NativeListing> NativeAsync(string directory, CancellationToken token) =>
            Task.FromResult(new NativeListing(_identity, _row.Parent!, [_row], true));
        public Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token) =>
            Task.FromResult(new KoofrObject(_identity, ObjectSource.IndependentInfo,
                _row with { Parent = null, Size = sameContent ? 0 : 1 },
                query with { RequestTarget = query.RequestTarget.Replace("left", "right") }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeverUseAnotherParentsReply(bool sameContent)
    {
        var inventory = new KoofrInventory(NativeKoofrBackend.LabScope, new WrongFolder(sameContent));
        await Refused(() => inventory.ProbeAsync("left", ["left/same"], default, allowBoundObservation: true));
    }

    private static async Task Refused(Func<Task> action)
    {
        var error = await Record.ExceptionAsync(action);
        Assert.True(error is IOException or InvalidDataException or JsonException or HttpRequestException,
            error?.GetType().Name ?? "Request unexpectedly succeeded.");
    }

    [Fact]
    public async Task BoundIdentityAndExactGoQueryReturnObservationsOnly()
    {
        await using var server = Server();
        using var backend = server.Connect();
        var list = await backend.ListAsync("", default);
        Assert.False(list.Complete);
        Assert.True(list.ObservationOnly);
        Assert.Equal(2, list.Items.Count);
        var empty = await backend.StatAsync("empty", default);
        Assert.Equal(0, empty.Size);
        Assert.Equal("md5:d41d8cd98f00b204e9800998ecf8427e", empty.Hash);
        var item = await backend.StatAsync(Sample, default);
        Assert.Equal(Sample, item.RelativePath);
        Assert.Equal(10, item.Size);
        Assert.Equal(1700000000123L, item.ModifiedTime?.ToUnixTimeMilliseconds());
        Assert.Equal("md5:" + Convert.ToHexStringLower(MD5.HashData("abcdefghij"u8)), item.Hash);
        Assert.True(server.Identities > 0 && server.Mounts > 0);
        Assert.Equal(0, server.ContentRequests);
        Assert.Equal(0, server.Rejected);

        await using var window = await backend.OpenRangeAsync(Sample, 3, 4);
        using var bytes = new MemoryStream();
        await window.CopyToAsync(bytes);
        Assert.Equal("defg"u8.ToArray(), bytes.ToArray());
        Assert.Equal(1, server.ContentRequests);
        Assert.Equal(4, server.BytesServed);
        Assert.Equal(0, server.Rejected);
    }

    [Fact]
    public async Task KnownOriginalSliceUsesOnlyTwoSyntheticBytes()
    {
        await using var server = new NativeTlsFixture(new() { ["original"] = "fixture-a"u8.ToArray() });
        using var backend = server.Connect();
        await Refused(() => backend.OpenRangeAsync("original", 1, 2));
        Assert.Equal(0, server.ContentRequests);
        var version = await backend.StatAsync("original", default);
        Assert.Equal(9, version.Size);
        Assert.Equal("md5:" + Convert.ToHexStringLower(MD5.HashData("fixture-a"u8)), version.Hash);
        await using var stream = await backend.OpenRangeAsync("original", 1, 2);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        Assert.Equal("ix"u8.ToArray(), bytes.ToArray());
        Assert.Equal(1, server.ContentRequests);
        Assert.Equal(2, server.BytesServed);
        Assert.Equal(0, server.Rejected);
    }

    [Fact]
    public async Task RandomReadsClipAtEofAndReuseOnlyAVerifiedCompleteVersion()
    {
        var payload = "fixture-a"u8.ToArray();
        var files = new Dictionary<string, byte[]> { ["original"] = payload, ["empty"] = [] };
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect();
        var page = new byte[16];
        await Refused(() => backend.ReadAtAsync("original", 1, page, default));
        await backend.StatAsync("original", default);
        await backend.StatAsync("empty", default);
        Assert.Equal(0, await backend.ReadAtAsync("empty", 0, page, default));
        Assert.Equal(0, await backend.ReadAtAsync("original", 9, page, default));
        Assert.Equal(0, await backend.ReadAtAsync("original", long.MaxValue, page, default));
        Assert.Equal(0, await backend.ReadAtAsync("original", 1, Memory<byte>.Empty, default));
        Assert.Equal(0, server.ContentRequests);
        foreach (var offset in new[] { 1, 0, 3, 7, 3, 8 })
        {
            var count = await backend.ReadAtAsync("original", offset, page.AsMemory(0, 2), default);
            Assert.Equal(Math.Min(9 - offset, 2), count);
            Assert.Equal(payload[offset..(offset + count)], page[..count]);
        }
        Assert.Equal(6, server.ContentRequests);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            var reader = new byte[16];
            Assert.Equal(9, await backend.ReadAtAsync("original", 0, reader, default));
            Assert.Equal(payload, reader[..9]);
            reader[0] = 0;
        }));
        Assert.Equal(7, server.ContentRequests);
        Assert.Equal(0, backend.ReservedBytes);
        files["original"] = "fixture-b"u8.ToArray();
        Array.Fill(page, (byte)42);
        await Refused(() => backend.ReadAtAsync("original", 1, page, default));
        Assert.All(page, b => Assert.Equal(42, b));
        Assert.Equal(7, server.ContentRequests);
    }

    [Fact]
    public async Task ColdBoundSliceRejectsCorruptionOutsideRequestedInterval()
    {
        await using var server = Server();
        using var backend = server.Connect();
        var reader = await backend.BindVersionAsync(await backend.StatAsync(Sample, default), default);
        server.Fault = "corrupt";
        await Refused(() => reader.OpenRangeAsync(Sample, 7, 2));
        Assert.Equal(0, backend.ReservedBytes);
        server.Fault = "";
        await using var slice = await reader.OpenRangeAsync(Sample, 7, 2);
        Assert.Equal(2, slice.Length);
        Assert.Equal('h', (char)slice.ReadByte());
        Assert.Equal(20, backend.BytesReceived);
    }

    [Fact]
    public async Task BoundCacheReadsTwoObjectsConcurrentlyAndKeepsReservationsUntilEviction()
    {
        var payload = new byte[(32 << 20) + 13];
        new Random(34).NextBytes(payload);
        await using var server = new NativeTlsFixture(new() { ["recording.wav"] = payload, ["archive.zip"] = payload });
        using var backend = server.Connect(scratchBudget: payload.LongLength * 2);
        var left = await backend.BindVersionAsync(await backend.StatAsync("recording.wav", default), default);
        var right = await backend.BindVersionAsync(await backend.StatAsync("archive.zip", default), default);
        server.HoldUntil = 2;
        var a = left.OpenRangeAsync("recording.wav", 0, 1);
        var b = right.OpenRangeAsync("archive.zip", 65532, 18);
        try
        {
            await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(payload.LongLength * 2, backend.ReservedBytes);
        }
        finally { server.Release.TrySetResult(); }
        using var first = await a;
        using var second = await b;
        Assert.Equal(payload[0], first.ReadByte());
        var data = new byte[18];
        await second.ReadExactlyAsync(data);
        Assert.Equal(payload[65532..65550], data);
        first.Dispose();
        backend.EvictVerified("recording.wav");
        Assert.Equal(payload.LongLength, backend.ReservedBytes);
        await using var again = await right.OpenRangeAsync("archive.zip", 29, 123);
        Assert.Equal(0, backend.BytesFromCache);
        using var abort = new CancellationTokenSource();
        abort.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again.ReadAsync(data, abort.Token).AsTask());
        Assert.Equal(0, again.Position);
        Assert.Equal(payload[29], again.ReadByte());
        Assert.Equal(1, backend.BytesFromCache);
        Assert.Equal(2, server.Peak);
        Assert.Equal(2, server.ContentRequests);
        Assert.Equal(2 * payload.LongLength, backend.BytesReceived);
        backend.EvictVerified("archive.zip");
        Assert.Equal(0, backend.ReservedBytes);
        Assert.Throws<IOException>(() => again.ReadByte());
        Assert.Throws<IOException>(() => second.Seek(0, SeekOrigin.Begin));
    }

    [Fact]
    public async Task BoundCacheCancellationUnblocksTheNextFillAndNeverRetiresOtherObjects()
    {
        var payload = new byte[(32 << 20) + 1];
        await using var server = new NativeTlsFixture(new() { ["document.pdf"] = payload });
        using var backend = server.Connect(scratchBudget: payload.LongLength);
        var reader = await backend.BindVersionAsync(await backend.StatAsync("document.pdf", default), default);
        using var stop = new CancellationTokenSource();
        server.HoldUntil = 1;
        var first = reader.OpenRangeAsync("document.pdf", 10, 2, stop.Token);
        try
        {
            await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(payload.Length, backend.ReservedBytes);
            var waiting = reader.OpenRangeAsync("document.pdf", 14, 2);
            backend.EvictVerified("unrelated");
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            server.Release.TrySetResult();
            using var next = await waiting;
            Assert.Equal(0, next.ReadByte());
            Assert.Equal(2, server.ContentRequests);
            Assert.Equal(payload.LongLength, backend.ReservedBytes);
            Assert.Equal(0, backend.BytesFromCache);
        }
        finally { server.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundCacheRejectsDamagedPagesBeforeDelivery(bool truncate)
    {
        byte[] data = new byte[VerifiedSlice.PageSize];
        new Random(35).NextBytes(data);
        using var file = NativeKoofrBackend.CreateScratch(Path.GetTempPath(), data.Length);
        file.Write(data);
        file.Flush();
        int rejected = 0, delivered = 0;
        using var slice = VerifiedSlice.Cached(file, 90, 3, data.Length, SHA256.HashData(data),
            () => rejected++, n => delivered += n);
        // Damage outside the requested three bytes on the same page. Only
        // the creator's private handle can modify the underlying cache file.
        if (truncate) file.SetLength(data.Length - 1);
        else RandomAccess.Write(file.SafeFileHandle, new byte[] { (byte)(data[0] ^ 1) }, 0);
        var buffer = new byte[] { 22, 33, 44 };
        await Assert.ThrowsAsync<IOException>(() => slice.ReadAsync(buffer).AsTask());
        Assert.Equal(new byte[] { 22, 33, 44 }, buffer);
        Assert.Equal(0, slice.Position);
        Assert.Equal(1, rejected);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task BoundCacheKeepsAdoptedPeerPinnedUntilSliceDisposal()
    {
        var name = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using (var output = new FileStream(name, FileMode.CreateNew))
        {
            output.SetLength(45L << 20);
            output.Position = output.Length - 1;
            output.WriteByte(18);
        }
        try
        {
            using var peer = File.OpenRead(name);
            using var slice = VerifiedSlice.Hold(peer, peer, 695, peer.Length - 695);
            Assert.Throws<IOException>(() => File.Open(name, FileMode.Open, FileAccess.Write).Dispose());
            Assert.Equal(VerifiedSlice.PageSize, await slice.ReadAsync(new byte[VerifiedSlice.PageSize + 1]));
            Assert.Equal(slice.Length - 1, slice.Seek(-1, SeekOrigin.End));
            Assert.Equal(18, slice.ReadByte());
            Assert.Equal(-1, slice.ReadByte());
            slice.Dispose();
            Assert.False(peer.CanRead);
            using var writer = File.Open(name, FileMode.Open, FileAccess.Write);
        }
        finally { File.Delete(name); }
    }

    [Fact]
    public async Task BoundCacheIsRemovedWhenItsProcessIsKilled()
    {
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Path.GetTempPath(), "sync-probe-" + id);
        var marker = Path.Combine(folder, "marker");
        var root = Path.Combine(folder, "root");
        Assert.False(Directory.Exists(folder));
        Directory.CreateDirectory(root);
        var journal = Path.Combine(folder, "test.db");
        using (File.Open(journal, FileMode.CreateNew)) { }
        using (var output = new FileStream(marker, FileMode.CreateNew))
            output.Write(System.Text.Encoding.ASCII.GetBytes(id));
        try
        {
            using var observer = new FileSystemWatcher(root) { NotifyFilter = NotifyFilters.FileName };
            var removed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.Deleted += (_, e) => removed.TrySetResult(e.Name);
            observer.Error += (_, e) => removed.TrySetException(e.GetException());
            observer.EnableRaisingEvents = true;
            var assembly = typeof(NativeTlsTests).Assembly.Location;
            using var child = Process.Start(new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, "runtimeconfig.json"),
                    "--depsfile", Path.ChangeExtension(assembly, "deps.json"), typeof(SyncCrashProbe.Probe).Assembly.Location }
            })!;
            try
            {
                child.StandardInput.WriteLine(id);
                child.StandardInput.WriteLine("1024");
                child.StandardInput.WriteLine("cache");
                string? name = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(Path.GetFileName(Assert.Single(Directory.EnumerateFiles(root))), name);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }
            // Process exit signals before NTFS necessarily publishes the
            // delete-on-close directory change. Observe the actual deletion.
            await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root);
            File.Delete(journal);
            File.Delete(marker);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task OversizeBoundRangesRetainOneChargedPrivateFileAndRefuseStaleHandles()
    {
        var bytes = new byte[(40 << 20) + 17];
        new Random(32).NextBytes(bytes);
        await using var server = new NativeTlsFixture(new() { ["recording"] = bytes });
        using var backend = server.Connect(scratchBudget: bytes.Length);
        var reader = await backend.BindVersionAsync(await backend.StatAsync("recording", default), default);
        var watch = Stopwatch.StartNew();
        await using var first = await reader.OpenRangeAsync("recording", bytes.Length - 17, 17);
        Assert.Equal(bytes[^17], (byte)first.ReadByte());
        var firstMs = watch.ElapsedMilliseconds;
        Assert.Equal(0, first.Seek(0, SeekOrigin.Begin));
        Assert.Equal(17, first.Length);
        Assert.Throws<IOException>(() => first.Seek(1, SeekOrigin.End));
        var offsets = new[] { 0, 777777, 8191, 777777, bytes.Length - 4096 };
        foreach (var i in offsets)
        {
            await using var next = await reader.OpenRangeAsync("recording", i, 4096);
            var actual = new byte[4096];
            await next.ReadExactlyAsync(actual);
            Assert.Equal(bytes.AsSpan(i, 4096).ToArray(), actual);
            Assert.Equal(-1, next.ReadByte());
        }
        Assert.Equal(bytes.Length, backend.ReservedBytes);
        Assert.Equal(1, server.ContentRequests);
        Assert.Equal(bytes.Length, backend.BytesReceived);
        Assert.Equal(5 * 4096, backend.BytesFromCache);
        output.WriteLine($"Synthetic disk fill to first byte {firstMs} ms, five further slices completed at {watch.ElapsedMilliseconds} ms.");
        bytes[0] ^= 1;
        await Refused(() => reader.OpenRangeAsync("recording", 512, 1));
        backend.EvictVerified("recording");
        Assert.Equal(0, backend.ReservedBytes);
        Assert.Throws<IOException>(() => first.ReadByte());
        using var limited = server.Connect(scratchBudget: bytes.Length - 1);
        var tighter = await limited.BindVersionAsync(await limited.StatAsync("recording", default), default);
        await Refused(() => tighter.OpenRangeAsync("recording", 3, 5));
        Assert.Equal(1, server.ContentRequests);
    }

    [Fact]
    public async Task LargeBoundCallbacksShareOnlyCompleteVerifiedBlocks()
    {
        var content = new byte[(4 << 20) + 9];
        new Random(31).NextBytes(content);
        var files = new Dictionary<string, byte[]> { ["video"] = content };
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect();
        var reader = await backend.BindVersionAsync(await backend.StatAsync("video", default), default);
        async Task Read(int offset, int count)
        {
            await using var stream = await reader.OpenRangeAsync("video", offset, count);
            var slice = new byte[count];
            await stream.ReadExactlyAsync(slice);
            Assert.Equal(-1, stream.ReadByte());
            Assert.Equal(content.AsSpan(offset, count).ToArray(), slice);
        }
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Read((i + 1) * 131072 - 7, 4096)));
        await Read(content.Length - 9, 9);
        Assert.Equal(1, server.ContentRequests);
        Assert.Equal(content.Length, backend.BytesReceived);
        Assert.Equal(9 * 4096 + 9, backend.BytesFromCache);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.OpenRangeAsync("video", 5, 10, stop.Token));
        await Refused(() => reader.OpenRangeAsync("video", content.Length, 1));
        backend.EvictVerified("video");
        await Read(0, 1024);
        Assert.Equal(2, server.ContentRequests);
        content[0] ^= 1;
        await Refused(() => reader.OpenRangeAsync("video", 131072, 2));
        Assert.Equal(0, backend.ReservedBytes);
        Assert.Equal(2, server.ContentRequests);
    }

    [Fact]
    public async Task BoundCacheSurvivesAlternatingFilesButNeverOverridesVersionOrLeaseChecks()
    {
        var files = new Dictionary<string, byte[]> { ["left"] = "fixture-a"u8.ToArray(), ["right"] = "fixture-b"u8.ToArray() };
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect();
        var readers = new Dictionary<string, IRangeSource>();
        foreach (var path in files.Keys)
        {
            var reader = await backend.BindVersionAsync(await backend.StatAsync(path, default), default);
            readers.Add(path, reader);
            await using var first = await reader.OpenRangeAsync(path, 0, 9);
        }
        foreach (var (path,reader) in readers)
        {
            await using var cached = await reader.OpenRangeAsync(path, 7, 2);
            Assert.Equal(2, cached.Length);
            Assert.Equal(0, cached.Position);
            Assert.Equal(2, backend.ReservedBytes);
            Assert.False(cached.CanWrite);
            Assert.Equal('-', (char)cached.ReadByte());
            Assert.Equal(files[path][8], cached.ReadByte());
            Assert.Equal(-1, cached.ReadByte());
        }
        Assert.Equal(0, backend.ReservedBytes);
        Assert.Equal(18, backend.BytesReceived);
        Assert.Equal(4, backend.BytesFromCache);
        files["left"] = "fixture-c"u8.ToArray();
        await Refused(() => readers["left"].OpenRangeAsync("left", 0, 2));
        Assert.Equal(2, server.ContentRequests);
        Assert.Equal(4, backend.BytesFromCache);
    }

    [Fact]
    public async Task FailedAndCancelledReadsNeverSeedTheCache()
    {
        await using var server = Server();
        using var backend = server.Connect();
        await backend.StatAsync(Sample, default);
        var buffer = new byte[10];
        server.Fault = "corrupt";
        await Refused(() => backend.ReadAtAsync(Sample, 0, buffer, default));
        Assert.All(buffer, b => Assert.Equal(0, b));
        server.Fault = "";
        Assert.Equal(10, await backend.ReadAtAsync(Sample, 0, buffer, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ReadAtAsync(Sample, 0, buffer, cancelled.Token));
        server.Fault = "revoked";
        await Refused(() => backend.ReadAtAsync(Sample, 0, buffer, default));
        Assert.Equal(2, server.ContentRequests);
    }

    [Fact]
    public async Task InvalidAuthenticationStopsBeforeMetadata()
    {
        await using var server = Server();
        using var backend = server.Connect(validAuth: false);
        await Refused(() => backend.ListAsync("", default));
        Assert.Equal(1, server.Rejected);
        Assert.Equal(0, server.Mounts + server.ListRequests + server.InfoRequests + server.ContentRequests);
    }

    [Fact]
    public async Task IdentityFailuresRedirectsAndMalformedEvidenceCannotAuthorizeReads()
    {
        await using var server = Server();
        foreach (var fault in new[] { "identity", "mount", "type", "origin", "offline", "secondary",
            "shared", "owner", "denied", "redirect" })
        {
            server.Fault = fault;
            using var backend = server.Connect();
            await Refused(() => backend.ListAsync("", default));
        }
        Assert.Equal(0, server.ListRequests);
        Assert.Equal(0, server.Rejected); // No request to the redirect target.
        server.Fault = "duplicate";
        using (var backend = server.Connect())
            await Refused(() => backend.ListAsync("", default));
        foreach (var fault in new[] { "scope", "bad-md5", "duplicate-field", "missing-name", "missing-type",
            "missing-size", "missing-hash", "missing-path", "missing-modified" })
        {
            server.Fault = fault;
            using var backend = server.Connect();
            await Refused(() => backend.StatAsync(Sample, default));
        }
        Assert.Equal(0, server.ContentRequests);
        Assert.Equal(0, server.Rejected);
    }

    [Fact]
    public async Task RejectInvalidPartialResponsesOrVersionDriftBeforeReturningAnyBytes()
    {
        await using var server = Server();
        foreach (var fault in new[] { "drift", "ignored", "absent", "start", "end", "total",
            "length", "compressed", "truncated", "extra" })
        {
            server.Fault = "";
            using var backend = server.Connect();
            await backend.StatAsync(Sample, default);
            var before = server.ContentRequests;
            server.Fault = fault;
            await Refused(async () =>
            {
                await using var stream = await backend.OpenRangeAsync(Sample, 2, 5);
            });
            Assert.Equal(before + 1, server.ContentRequests);
        }
        Assert.Equal(0, server.Rejected);
    }

    [Fact]
    public async Task CancellationDuringBodyWaitDoesNotRetry()
    {
        await using var server = Server();
        using var backend = server.Connect();
        await backend.StatAsync(Sample, default);
        server.HoldUntil = 1;
        using var stop = new CancellationTokenSource();
        var read = backend.OpenRangeAsync(Sample, 0, 3, stop.Token);
        await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, server.ContentRequests);
        Assert.Equal(0, server.BytesServed);
    }

    [Fact]
    public async Task ConcurrentContentReadsRemainBounded()
    {
        await using var server = Server();
        using var backend = server.Connect();
        await backend.StatAsync(Sample, default);
        server.HoldUntil = 2;
        var requests = Enumerable.Range(0, 8).Select(async offset =>
        {
            await using var stream = await backend.OpenRangeAsync(Sample, offset, 2);
            var bytes = new byte[2];
            await stream.ReadExactlyAsync(bytes);
            Assert.Equal("abcdefghij"u8.Slice(offset, 2).ToArray(), bytes);
        }).ToArray();
        try { await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { server.Release.TrySetResult(); }
        await Task.WhenAll(requests);
        Assert.Equal(2, server.Peak);
        Assert.Equal(8, server.ContentRequests);
        Assert.Equal(16, server.BytesServed);
        Assert.Equal(0, server.Rejected);
    }

    [Fact]
    public async Task BackendReadComparison()
    {
        // Same payloads, two local transports. Keep this outside the rclone-free job.
        var files = Enumerable.Range(0, 32).ToDictionary(i => $"item-{i}", i => BitConverter.GetBytes(i));
        var payload = files["data.bin"] = new byte[4 << 20];
        new Random(23).NextBytes(payload);
        await using var server = new NativeTlsFixture(files);
        using var client = server.Connect();
        await Measure(client);
        Assert.Equal(2, server.ContentRequests);
        Assert.Equal(payload.LongLength + 4096, server.BytesServed);
        Assert.True(Prerequisites.RcloneEnvironmentAvailable);
        using var env = RcloneTestEnvironment.Start(files);
        using var rc = new RcloneRcClient(env.RcUrl);
        using var serve = new RcloneServeClient(env.RcUrl, env.RemoteSpec);
        await Measure(new RcloneBackend(rc, serve, env.RemoteSpec, ListingOptions.Default));

        async Task Measure(ICloudBackend backend)
        {
            var start = Stopwatch.StartNew();
            var list = await backend.ListAsync("", default);
            var listed = start.Elapsed;
            Assert.Equal(files.Count, list.Items.Count);
            Assert.False(list.Complete);
            var item = await backend.StatAsync("data.bin", default);
            Assert.Equal(payload.LongLength, item!.Size);
            start.Restart();
            var page = new byte[4096];
            await using (var part = await backend.OpenRangeAsync("data.bin", 123, page.Length))
                await part.ReadExactlyAsync(page);
            var window = start.Elapsed;
            Assert.Equal(payload.AsSpan(123, page.Length).ToArray(), page);
            start.Restart();
            await using var full = await backend.OpenRangeAsync("data.bin", 0, payload.Length);
            var access = start.Elapsed;
            var digest = await SHA256.HashDataAsync(full);
            var read = start.Elapsed;
            Assert.Equal(SHA256.HashData(payload), digest);
            output.WriteLine($"{backend.Identity.Provider} list_ms={listed.TotalMilliseconds:F1} range_ms={window.TotalMilliseconds:F1} stream_ms={access.TotalMilliseconds:F1} full_ms={read.TotalMilliseconds:F1}");
        }
    }

    [Fact]
    public async Task NativeBatchAccountsForEveryRequestAndStillCannotProveAbsence()
    {
        var data = Enumerable.Range(0, 1024).ToDictionary(i => $"sample-{i}", i => BitConverter.GetBytes(i));
        await using var server = new NativeTlsFixture(data);
        using var backend = server.Connect(shareProbeIdentity: false);
        var keys = data.Keys.Take(128).ToArray();
        var timer = Stopwatch.StartNew();
        var evidence = await backend.ProbeAsync("", keys, default);
        Assert.Equal(keys, evidence.CheckedPaths);
        Assert.False(evidence.Observed.Complete);
        Assert.Equal(128, server.InfoRequests);
        Assert.Equal(2, server.ListRequests);
        Assert.Equal(130, server.Identities);
        Assert.Equal(130, server.Mounts);
        Assert.Equal(0, server.ContentRequests + server.Rejected);
        await Assert.ThrowsAsync<IOException>(() => backend.ProbeAsync("", data.Keys.Take(129).ToArray(), default));
        Assert.Equal(130, server.Identities);
        output.WriteLine($"probe_128_ms={timer.Elapsed.TotalMilliseconds:F1} metadata_bytes={server.MetadataBytes}");
    }

    [Theory]
    [InlineData(1000, false)]
    [InlineData(1000, true)]
    [InlineData(10000, false)]
    [InlineData(10000, true)]
    public async Task CompareOneProbeUnderTheSameWireContract(int count, bool shared)
    {
        var files = Enumerable.Range(0, count).ToDictionary(i => $"sample-{i:D5}", BitConverter.GetBytes);
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect(shareProbeIdentity: shared);
        var keys = files.Keys.Take(128).ToArray();
        var bytes = GC.GetTotalAllocatedBytes();
        var timer = Stopwatch.StartNew();
        var evidence = await backend.ProbeAsync("", keys, default);
        var probe = timer.Elapsed;
        var allocated = GC.GetTotalAllocatedBytes() - bytes;
        Assert.Equal(keys, evidence.CheckedPaths);
        Assert.Equal(count, evidence.Observed.Items.Count);
        Assert.False(evidence.Observed.Complete);
        Assert.Equal(128, server.InfoRequests);
        Assert.Equal(2, server.ListRequests);
        Assert.Equal(shared ? 2 : 130, server.Identities);
        Assert.Equal(shared ? 2 : 130, server.Mounts);
        Assert.Equal(shared ? 1 : 390, server.Connections);
        Assert.Equal(0, server.ContentRequests + server.Rejected);

        timer.Restart();
        using var report = new ReportStore();
        var summary = new PreflightReport();
        foreach (var item in evidence.Observed.Items)
        {
            var row = new PreflightRow(null, item.Path, null, false, null, item.Size,
                Finding.Unknown, "observation", RemoteHash: item.Hash);
            summary.Add(row, 0);
            report.Append(row);
        }
        report.Finish(summary);
        var store = timer.Elapsed;
        Assert.Equal(count, report.Read(Finding.Unknown, "", 0).Total);
        output.WriteLine($"batch count={count} shared={shared} probe_ms={probe.TotalMilliseconds:F1} " +
            $"metadata_bytes={server.MetadataBytes} allocated={allocated} report_ms={store.TotalMilliseconds:F1}");
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("lost")]
    [InlineData("revoked")]
    public async Task SharedProbeInvalidatesOnDisconnectPermissionLossOrChangedOwner(string fault)
    {
        await using var server = Server();
        using var backend = server.Connect();
        server.Fault = fault;
        await Refused(() => backend.ProbeAsync("", [Sample], default));
        Assert.False(backend.Identity.VerifiedAccount);
        Assert.Equal(fault == "disconnect" ? 0 : 1, server.InfoRequests);
        Assert.Equal(0, server.ContentRequests);
        server.Fault = "";
        var previous = server.Identities;
        var recovered = await backend.ProbeAsync("", [Sample], default);
        Assert.Equal([Sample], recovered.CheckedPaths);
        Assert.Equal(previous + 2, server.Identities);
        Assert.False(recovered.Observed.Complete);
    }

    [Fact]
    public async Task ChangedCredentialsAreStoppedBeforeNextRequest()
    {
        await using var server = Server();
        using var backend = server.Connect(valid: () => server.ListRequests == 0);
        await Refused(() => backend.ProbeAsync("", [Sample], default));
        Assert.Equal(1, server.ListRequests);
        Assert.Equal(0, server.InfoRequests + server.Rejected);
        Assert.False(backend.Identity.VerifiedAccount);
    }

    [Fact]
    public async Task RebindingCreatesAnIndependentReaderWithoutRefreshingAnOldPlaceholder()
    {
        var files = new Dictionary<string, byte[]> { [Sample] = "before"u8.ToArray() };
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect();
        var before = await backend.StatAsync(Sample, default);
        await using var first = await backend.OpenRangeAsync(Sample, 1, 3);
        files[Sample] = "change"u8.ToArray();
        await Refused(() => backend.BindVersionAsync(before, default));
        var after = Assert.Single((await backend.ListAsync("", default)).Items);
        var reader = await backend.BindVersionAsync(after, default);
        await Refused(() => backend.OpenRangeAsync(Sample, 1, 3));
        await Refused(() => reader.OpenRangeAsync("other", 1, 3));
        await using var second = await reader.OpenRangeAsync(Sample, 1, 3);
        var bytes = new byte[3];
        await first.ReadExactlyAsync(bytes);
        Assert.Equal("efo"u8.ToArray(), bytes);
        await second.ReadExactlyAsync(bytes);
        Assert.Equal("han"u8.ToArray(), bytes);
        Assert.Equal(2, server.ContentRequests);
    }

    [Fact]
    public async Task FullDigestAndSpaceLimitPreventInvalidOrUnboundedReads()
    {
        await using var server = Server();
        using var backend = server.Connect(scratchBudget: 10);
        await backend.StatAsync(Sample, default);
        server.Fault = "corrupt";
        await Refused(() => backend.OpenRangeAsync(Sample, 0, 10));
        Assert.Equal(0, backend.ReservedBytes);
        server.Fault = "";
        await using var full = await backend.OpenRangeAsync(Sample, 0, 10);
        await Refused(() => backend.OpenRangeAsync(Sample, 0, 1));
        Assert.Equal(10, backend.ReservedBytes);
        Assert.Equal(2, server.ContentRequests);
    }

    [Fact]
    public async Task ReaderSlotsAndReservedScratchOutliveTheDownload()
    {
        await using var server = Server();
        using var backend = server.Connect();
        await backend.StatAsync("empty", default);
        await using var empty = await backend.OpenRangeAsync("empty", 0, 0);
        Assert.Equal(-1, empty.ReadByte());
        Assert.Equal(0, server.ContentRequests);
        await backend.StatAsync(Sample, default);
        await using var first = await backend.OpenRangeAsync(Sample, 1, 3);
        await using var second = await backend.OpenRangeAsync(Sample, 3, 4);
        Assert.Equal(7, backend.ReservedBytes);
        Assert.False(first.CanWrite);
        using var stop = new CancellationTokenSource();
        var blocked = backend.OpenRangeAsync(Sample, 2, 5, stop.Token);
        Assert.False(blocked.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        Assert.Equal(2, server.ContentRequests);
        first.Dispose();
        first.Dispose();
        Assert.Equal(4, backend.ReservedBytes);
        await using var third = await backend.OpenRangeAsync(Sample, 0, 2);
        Assert.Equal(6, backend.ReservedBytes);
        backend.Dispose();
        Assert.False(second.CanRead);
        Assert.False(third.CanRead);
        Assert.Equal(0, backend.ReservedBytes);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(10000)]
    public async Task WideDirectoryMeasuresMetadataWithoutRecalls(int count)
    {
        var files = Enumerable.Range(0, count).ToDictionary(i => $"item-{i:D4}", i => BitConverter.GetBytes(i));
        await using var server = new NativeTlsFixture(files);
        using var backend = server.Connect();
        var started = Stopwatch.GetTimestamp();
        var list = await backend.ListAsync("", default);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.False(list.Complete);
        Assert.Equal(files.Count, list.Items.Count);
        Assert.Equal(files.Count, list.Items.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(list.Items, item =>
        {
            Assert.Equal(4, item.Size);
            Assert.Equal("md5:" + Convert.ToHexStringLower(MD5.HashData(files[item.Name])), item.Hash);
        });
        Assert.Equal(1, server.ListRequests);
        Assert.Equal(0, server.ContentRequests + server.Rejected);
        output.WriteLine($"Synthetic TLS listing count={list.Items.Count} elapsed_ms={elapsed.TotalMilliseconds:F1} " +
            $"metadata_bytes={server.MetadataBytes} identity={server.Identities} mount={server.Mounts} " +
            $"list={server.ListRequests} info={server.InfoRequests} content={server.ContentRequests}");
    }
}
