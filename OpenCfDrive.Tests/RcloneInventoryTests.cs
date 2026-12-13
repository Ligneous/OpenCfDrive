using System.Net;
using System.Text.Json;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed class RcloneInventoryTests
{
    private const string Hash = "900150983cd24fb0d6963f7d28e17f72";
    private const string FileList = """
        {"list":[{"Name":"item","Path":"base/item","IsDir":false,"Size":3,
                  "Hashes":{"md5":"900150983cd24fb0d6963f7d28e17f72"}}]}
        """;
    private const string Info = """
        {"Name":"sample","String":"koofr:example:","Hashes":["md5"],"Features":{"SlowHash":false}}
        """;

    private sealed class Recorder(string listing, string info = Info) : RcloneInventory.ReplayHandler
    {
        public List<string> Calls { get; } = [];
        public JsonElement Options { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Range);
            var endpoint = request.RequestUri!.AbsolutePath;
            Calls.Add(endpoint);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = body.RootElement;
            Assert.Equal("sample:", payload.GetProperty("fs").GetString());
            if (endpoint == "/operations/fsinfo")
            {
                Assert.Single(payload.EnumerateObject());
                return new(HttpStatusCode.OK) { Content = new StringContent(info) };
            }
            Assert.Equal("/operations/list", endpoint);
            Assert.Equal("base", payload.GetProperty("remote").GetString());
            Options = payload.GetProperty("opt").Clone();
            Assert.False(Options.GetProperty("recurse").GetBoolean());
            Assert.True(Options.GetProperty("noMimeType").GetBoolean());
            Assert.True(Options.GetProperty("noModTime").GetBoolean());
            return new(HttpStatusCode.OK) { Content = new StringContent(listing) };
        }
    }

    private static RcloneInventory Client(Recorder handler, bool verified = false, bool trusted = true) =>
        new(new RcloneEndpoint("http://localhost"), "sample:base", handler, trusted ? _ => ["item"] : null, verified);

    [Fact]
    public async Task DefaultListingRequestsNoHashesAndDoesNotProveAbsence()
    {
        var handler = new Recorder(FileList);
        using var client = Client(handler, trusted: false);
        var result = await client.ListAsync("", default);
        Assert.False(result.Complete);
        Assert.Null(Assert.Single(result.Items).Hash);
        Assert.Equal("/operations/list", Assert.Single(handler.Calls));
        Assert.False(handler.Options.TryGetProperty("showHash", out _));
        Assert.False(handler.Options.TryGetProperty("hashTypes", out _));
    }

    [Fact]
    public async Task OnlyReviewedNativeMetadataCanProvideMd5()
    {
        var handler = new Recorder(FileList);
        using var client = Client(handler, verified: true);
        var result = await client.ListAsync("", default);
        Assert.True(result.Complete);
        Assert.Equal("md5:" + Hash, Assert.Single(result.Items).Hash);
        Assert.Equal(["/operations/fsinfo", "/operations/list"], handler.Calls);
        Assert.True(handler.Options.GetProperty("showHash").GetBoolean());
        Assert.Equal("md5", Assert.Single(handler.Options.GetProperty("hashTypes").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("false", "true")]
    [InlineData("SlowHash", "Unknown")]
    [InlineData("koofr:", "other:")]
    [InlineData("md5", "unknown")]
    [InlineData("sample", "changed")]
    public async Task FailsClosedOnCapabilityDrift(string from, string to)
    {
        var handler = new Recorder(FileList, Info.Replace(from, to));
        using var client = Client(handler, verified: true);
        var result = await client.ListAsync("", default);
        Assert.Null(Assert.Single(result.Items).Hash);
        Assert.False(handler.Options.TryGetProperty("showHash", out _));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"list":null}""")]
    [InlineData("""{"list":[]}""")]
    [InlineData("""{"list":[{}]}""")]
    [InlineData("""{"list":[{"Name":"file","Path":"outside/file","IsDir":false,"Size":1}]}""")]
    [InlineData("""{"list":[{"Name":"file","Path":"base/file","IsDir":false}]}""")]
    [InlineData("""{"list":[{"Name":"file","Path":"base/file","IsDir":false,"Size":3}],"next":"page"}""")]
    public async Task RejectsMissingMalformedEmptyOrPartialListings(string listing)
    {
        using var client = Client(new Recorder(listing));
        Assert.False((await client.ListAsync("", default)).Complete);
    }

    [Theory]
    [InlineData("sample:../other")]
    [InlineData("sample,option=value:")]
    [InlineData(":local:")]
    [InlineData("sample:/absolute")]
    [InlineData("sample:folder//name")]
    public void RejectsArbitraryBackendSpecs(string spec) =>
        Assert.Throws<ArgumentException>(() => new RcloneInventory(new RcloneEndpoint("http://localhost"), spec, new Recorder(FileList)));

    [Fact]
    public async Task UsesExistingDisposableWebDavServerAndRealRcForNestedMetadata()
    {
        using var test = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["folder/file"] = "abc"u8.ToArray() });
        using var client = new RcloneInventory(new RcloneEndpoint(test.RcUrl), test.RemoteSpec,
            new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false },
            directory => directory == "" ? ["folder"] : ["file"]);
        var folders = await client.ListAsync("", default);
        Assert.True(folders.Complete);
        Assert.True(Assert.Single(folders.Items).IsDirectory);
        var listing = await client.ListAsync("folder", default);
        Assert.True(listing.Complete);
        var file = Assert.Single(listing.Items);
        Assert.Equal("folder/file", file.Path);
        Assert.Equal(3, file.Size);
        Assert.Null(file.Hash);
    }

    [Fact]
    public async Task OnlyAnIndependentEmptyManifestCanConfirmAnEmptyDirectory()
    {
        using var exact = new RcloneInventory(new("http://localhost"), "sample:base",
            new Recorder("""{"list":[]}"""), _ => []);
        Assert.True((await exact.ListAsync("", default)).Complete);
        using var omitted = new RcloneInventory(new("http://localhost"), "sample:base",
            new Recorder(FileList), _ => ["item", "silently-omitted"]);
        Assert.False((await omitted.ListAsync("", default)).Complete);
        using var unexpected = Client(new Recorder("""{"list":[]}"""));
        Assert.False((await unexpected.ListAsync("", default)).Complete);
    }

    [Fact]
    public void RejectsLiveHashTransportEvenWithAnOptIn()
    {
        using var transport = new HttpClientHandler();
        Assert.Throws<ArgumentException>(() => new RcloneInventory(new("http://localhost"), "sample:", transport,
            verifiedKoofrMetadata: true));
    }

    [Fact]
    public async Task DuplicateJsonPropertiesDoNotSelectTheLastAnswer()
    {
        using var client = Client(new Recorder("""{"list":[],"list":[]}"""));
        await Assert.ThrowsAsync<JsonException>(() => client.ListAsync("", default));
    }
}
