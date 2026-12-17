using System.Net;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed class RemoteListingSafetyTests
{
    private const string FileEntry = """{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"2025-01-01T00:00:00Z"}""";
    private const string Empty = """{"list":[]}""";
    private const string Missing = """{"item":null}""";

    private static IReadOnlyList<OpenCfDrive.Core.Models.CloudItem> Parse(params string[] paths)
    {
        var entries = paths.Select(p => new { Path = p, Name = p.Split('/').Last(), IsDir = false, Size = 1 });
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { list = entries }));
        return RcloneRcClient.ParseListing(doc.RootElement, "base", true, new ListingOptions(WithTimes: false));
    }

    [Theory]
    [InlineData("base/x", "base/x")]
    [InlineData("base/x", "base/X")]
    [InlineData("base/é", "base/e\u0301")]
    [InlineData("base/a/x", "base/A/y")]
    [InlineData("base/a/x", "base/a")]
    [InlineData("base/a", "elsewhere/a")]
    [InlineData("base/x", "base/../x")]
    [InlineData("base/x", "base/con.txt")]
    [InlineData("base/x", "base/dir\\item")]
    public void RejectsAmbiguousNamespace(string first, string second) =>
        Assert.Throws<InvalidDataException>(() => Parse(first, second));

    [Fact]
    public void RecursiveSiblingsAreValid() => Assert.Equal(2, Parse("base/d/x", "base/d/y").Count);

    [Fact]
    public async Task HandoffBackendConfirmsBothSidesOfRename()
    {
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["added.txt"] = "abc"u8.ToArray() });
        using var server = new TamperingServer(env.WebDavUrl);
        await UploadContractTests.AddRemoteAsync(env.RcUrl, "handoff", server.Url, "other");
        using var rc = new RcloneRcClient(env.RcUrl);
        var before = await rc.StatAsync("handoff:", "added.txt");
        Assert.NotNull(before);
        await env.RenameFixtureAsync();
        Assert.NotNull(await rc.StatAsync("handoff:", "renamed.txt"));
        Assert.Null(await rc.LookupAsync("handoff:", "added.txt", new ListingOptions(WithTimes: false), true, default));
        Assert.True(await rc.ConfirmsMissingDirectoryAsync("handoff:", "added.txt", default));
    }

    [SkippableFact]
    public async Task DirectProbeDistinguishesKnownAndAbsentOnIsolatedWebDav()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["d/x"] = "safe"u8.ToArray() });
        using var rc = new RcloneRcClient(env.RcUrl);
        var options = new ListingOptions(WithTimes: false);
        var found = await rc.LookupAsync(env.RemoteSpec, "d/x", options, true, default);
        Assert.Equal("d/x", found!.Path);
        Assert.Null(await rc.LookupAsync(env.RemoteSpec, "d/missing", options, true, default));
        Assert.Null(await rc.LookupAsync(env.RemoteSpec, "missing", options, false, default));
        Assert.True(await rc.ConfirmsMissingDirectoryAsync(env.RemoteSpec, "missing", default));
        Assert.Null(await rc.LookupAsync(env.RemoteSpec, "d", options, true, default));
        Assert.False(await rc.ConfirmsMissingDirectoryAsync(env.RemoteSpec, "d", default));
    }

    [SkippableFact]
    public async Task NestedRemovalDoesNotWalkUnplannedDirectories()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        using var rc = new RcloneRcClient(env.RcUrl);
        var (fs, prefix) = RcloneRcClient.SplitRemote(env.RemoteSpec);
        var parent = (prefix + "/tree").TrimStart('/');
        await rc.MakeDirectoryAsync(fs, parent + "/planned");
        await rc.MakeDirectoryAsync(fs, parent + "/unexpected");
        await Assert.ThrowsAsync<HttpRequestException>(() => rc.RequestRemovalAsync(fs, parent, true, ["planned"]));
        var retained = await rc.ListDirectoryAsync(env.RemoteSpec, "tree");
        Assert.Equal("tree/unexpected", Assert.Single(retained).Path);
        await rc.RequestRemovalAsync(fs, parent, true, ["unexpected"]);
        Assert.True(await rc.ConfirmsMissingDirectoryAsync(env.RemoteSpec, "tree", default));
        await rc.MakeDirectoryAsync(fs, parent + "/a space");
        await rc.RequestRemovalAsync(fs, parent, true, ["a space"]);
        Assert.True(await rc.ConfirmsMissingDirectoryAsync(env.RemoteSpec, "tree", default));
    }

    // No engine startup, registration, watcher, external remote or shell.
    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _temp;
        private readonly HttpListener _listener;

        // TCP port availability alone does not establish an HTTP.sys namespace
        // reservation. Acquire the actual loopback listener before running the
        // scenario. Never retry an engine, request, assertion or timeout.
        private static HttpListener BindFixture()
        {
            for (var attempt = 1; ; attempt++)
            {
                var candidate = new HttpListener();
                candidate.Prefixes.Add($"http://{IPAddress.Loopback}:{RcloneTestEnvironment.GetFreePort()}/");
                try
                {
                    candidate.Start();
                    return candidate;
                }
                catch (HttpListenerException error) when (attempt < 3 && error.NativeErrorCode is 5 or 183)
                {
                    candidate.Close();
                    Console.WriteLine("Fixture listener address unavailable. Selecting a fresh loopback address.");
                }
                catch { candidate.Close(); throw; }
            }
        }
        public readonly CloudSyncEngine Engine;
        public readonly SqliteMetadataStore Store;
        public string Root => Path.Combine(_temp.FullName, "root");
        public string Folder => Path.Combine(Root, "d");
        public string Sentinel => Path.Combine(Folder, "x");
        public int Port => new Uri(_listener.Prefixes.Single()).Port;
        public Task<HttpListenerContext> NextRequest() => _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30));

        public Fixture(RiskLimits? limits = null, Guid? probe = null)
        {
            if (probe is { } id)
            {
                var path = Path.Combine(Path.GetTempPath(), "sync-probe-" + id.ToString("N"));
                if (Path.Exists(path)) throw new IOException("Test directory collision.");
                _temp = Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "marker"), id.ToString("N"));
            }
            else _temp = Directory.CreateTempSubdirectory("listing-");
            Directory.CreateDirectory(Folder);
            Store = new SqliteMetadataStore(Path.Combine(_temp.FullName, "test.db"));
            Store.Initialize();
            Store.UpsertFile("d/", Folder, "d/", 0, false, true, 0, null);
            _listener = BindFixture();
            var url = _listener.Prefixes.Single();
            Engine = new CloudSyncEngine(Root, "test:", url, Store.DbPath, forceSimulation: true) { ReviewPolicy = limits, AllowFixtureRecovery = true };
            Engine.BindExecutionRoot();
        }

        public void Seed()
        {
            File.WriteAllText(Sentinel, "safe");
            Store.UpsertFile("d/x", Sentinel, "d/x", 0, false, false, 4, null);
            Store.AddPendingChange(PendingChangeKind.Delete, "pending", Path.Combine(Root, "pending"));
        }

        public async Task<string> Reply(string route, string json, int status = 200)
        {
            var context = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var response = context.Response;
            using var reader = new StreamReader(context.Request.InputStream);
            var request = await reader.ReadToEndAsync();
            response.StatusCode = status;
            await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
            Assert.Equal("/operations/" + route, context.Request.Url!.AbsolutePath);
            return request;
        }

        public async Task MissingFile()
        {
            var request = await Reply("stat", Missing);
            using var body = JsonDocument.Parse(request);
            var remote = body.RootElement.GetProperty("remote").GetString();
            Assert.True(body.RootElement.GetProperty("opt").GetProperty("filesOnly").GetBoolean());
            var confirmation = await Reply("list", JsonSerializer.Serialize(new
            {
                status = 404, error = "error in ListJSON: directory not found",
                input = new { fs = "test:", remote }, path = "operations/list"
            }), 404);
            using var probe = JsonDocument.Parse(confirmation);
            Assert.Equal(remote, probe.RootElement.GetProperty("remote").GetString());
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            await Engine.DisposeAsync();
            SqliteMetadataStore.Delete(Store.DbPath);
            _temp.Delete(true);
        }

        public async Task AssertRetained()
        {
            await Engine.ApplyServerChangesAsync("d");
            Assert.Equal("safe", File.ReadAllText(Sentinel));
            Assert.Equal(4, Store.GetByRemotePath("d/x")!.Size);
            Assert.Single(Store.GetChildren("d"));
            Assert.Single(Store.GetPendingChanges());
        }
    }

    [Theory]
    [InlineData("{}", 200)]
    [InlineData("{", 200)]
    [InlineData("""{"list":null}""", 200)]
    [InlineData("""{"list":{},"error":"bad"}""", 200)]
    [InlineData("""{"list":[],"next":"more"}""", 200)]
    [InlineData("""{"list":[],"list":[]}""", 200)]
    [InlineData("""{"list":[null]}""", 200)]
    [InlineData("""{"list":[{"Path":"d/x","Name":"x","IsDir":false}]}""", 200)]
    [InlineData("""{"list":[{"Path":"d/x","Name":"x","Size":-1,"IsDir":false}]}""", 200)]
    [InlineData("""{"list":[{"Path":"d/x","Name":"x","Size":0,"IsDir":true}]}""", 200)]
    [InlineData(Empty, 206)]
    [InlineData(Empty, 403)]
    [InlineData(Empty, 404)]
    [InlineData(Empty, 503)]
    public async Task InvalidObservationCannotCommit(string body, int status)
    {
        await using var f = new Fixture();
        f.Seed();
        var read = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", body, status);
        var error = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(error is JsonException or InvalidDataException or HttpRequestException, error?.GetType().Name);
        Assert.False(f.Store.WasListed("d"));
        await f.AssertRetained();
    }

    [Theory]
    [InlineData(Empty, "{}", 200)]
    [InlineData(Empty, """{"item":false}""", 200)]
    [InlineData(Empty, Missing, 404)]
    [InlineData(Empty, Missing, 403)]
    [InlineData(Empty, Missing, 500)]
    [InlineData(Empty, "{\"item\":" + FileEntry + "}", 200)]
    [InlineData("""{"list":[{"Path":"d/y","Name":"y","Size":0,"IsDir":true}]}""", "{\"item\":" + FileEntry + "}", 200)]
    public async Task EmptyAndPartialNeedIndependentEvidence(string listing, string stat, int status)
    {
        await using var f = new Fixture();
        f.Seed();
        var read = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", listing);
        var request = await f.Reply("stat", stat, status);
        Assert.Contains("\"filesOnly\":true", request);
        var error = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(error is InvalidDataException or HttpRequestException);
        Assert.False(f.Store.WasListed("d"));
        await f.AssertRetained();
    }

    [Fact]
    public async Task FailedRefreshInvalidatesAQueuedDeletion()
    {
        await using var f = new Fixture();
        f.Seed();
        var first = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", Empty);
        await f.MissingFile();
        Assert.Empty(await first);
        var next = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => next);
        await f.AssertRetained();
    }

    [Fact]
    public async Task CancellationDuringProbeLeavesJournalAndFilesIntact()
    {
        await using var f = new Fixture();
        f.Seed();
        using var stop = new CancellationTokenSource();
        var read = f.Engine.ListNewRemoteEntriesAsync("d", stop.Token);
        await f.Reply("list", Empty);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.False(f.Store.WasListed("d"));
        await f.AssertRetained();
    }

    [Fact]
    public async Task NewEmptyFolderIsListed()
    {
        await using var f = new Fixture();
        var read = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", Empty);
        Assert.Empty(await read);
        Assert.True(f.Store.WasListed("d"));
    }

    [Fact]
    public async Task LostMountOrMassOmissionCannotStartADeletion()
    {
        await using var f = new Fixture();
        f.Seed();
        for (var i = 0; i < 32; ++i)
            f.Store.UpsertFile($"d/{i}", Path.Combine(f.Folder, i.ToString()), $"d/{i}", 0, false, false, 1, null);
        foreach (var dir in new[] { "", "d" })
        {
            var read = f.Engine.ListNewRemoteEntriesAsync(dir, default);
            await f.Reply("list", Empty);
            await Assert.ThrowsAsync<InvalidDataException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
            await f.Engine.ApplyServerChangesAsync(dir);
        }
        Assert.False(f.Store.WasListed("d"));
        Assert.Equal(33, f.Store.GetChildren("d").Count);
        Assert.Equal("safe", File.ReadAllText(f.Sentinel));
        Assert.Single(f.Store.GetPendingChanges());
    }
}
