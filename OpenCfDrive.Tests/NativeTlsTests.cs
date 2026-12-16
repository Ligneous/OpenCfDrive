using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Abstractions;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed class NativeTlsTests(ITestOutputHelper output)
{
    private const string Sample = "a + café.dat";
    private static NativeTlsFixture Server() => new(new() { [Sample] = "abcdefghij"u8.ToArray(), ["empty"] = [] });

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
            "length", "compressed", "truncated" })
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
        using var backend = server.Connect();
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
