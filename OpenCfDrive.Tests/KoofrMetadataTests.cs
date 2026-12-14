using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>Exercise the installed native backend against an in-process API fixture.
/// No RC socket, external endpoint, persisted remote or real credentials.</summary>
public sealed class KoofrMetadataTests
{
    private const string List = "/api/v2/mounts/test/files/list";

    [Theory]
    [InlineData("files")]
    [InlineData("large")]
    [InlineData("names")]
    [InlineData("empty")]
    [InlineData("failure")]
    [InlineData("broken")]
    [InlineData("continuation")]
    public async Task HashListingUsesMetadataOnly(string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = new UriBuilder("http", IPAddress.Loopback.ToString(), ((IPEndPoint)server.LocalEndpoint).Port).Uri;
        var calls = new List<string>();
        var response = scenario switch
        {
            "files" => """
                {"files":[
                {"name":"zero","type":"file","size":0,"hash":"d41d8cd98f00b204e9800998ecf8427e"},
                {"name":"abc","type":"file","size":3,"hash":"900150983cd24fb0d6963f7d28e17f72"},
                {"name":"other","type":"file","size":3,"hash":"d16fb36f0911f878998c136191af705e"},
                {"name":"missing","type":"file","size":7},
                {"name":"folder","type":"dir"}]}
                """,
            "large" => JsonSerializer.Serialize(new
            {
                files = Enumerable.Range(0, 10000).Select(i => new { name = $"item-{i}", type = "file", size = 10 })
            }),
            "names" => """{"files":[{"name":"Report","type":"file"},{"name":"report","type":"file"},{"name":"café","type":"file"}]}""",
            "broken" => "{",
            "continuation" => """{"files":[],"next":"another-page"}""",
            _ => """{"files":[]}"""
        };

        async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await server.AcceptTcpClientAsync(deadline.Token);
                    using var stream = client.GetStream();
                    using var input = new StreamReader(stream, leaveOpen: true);
                    var line = await input.ReadLineAsync(deadline.Token);
                    var target = line!.Split(' ');
                    var route = target[1].Split('?')[0];
                    calls.Add(target[0] + " " + route);
                    while (await input.ReadLineAsync(deadline.Token) is { Length: > 0 } header)
                        if (header.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) calls.Add("range");
                    var body = route switch
                    {
                        "/api/v2/mounts" => """{"mounts":[{"id":"wrong","isPrimary":true},{"id":"test"}]}""",
                        "/api/v2/mounts/test/files/info" => """{"type":"dir","name":"root"}""",
                        List when scenario != "failure" => response,
                        _ => null
                    };
                    var code = body == null ? "403 Forbidden" : "200 OK";
                    body ??= "{}";
                    var wire = $"HTTP/1.1 {code}\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(wire), deadline.Token);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }

        var serve = ServeAsync();
        try
        {
            var secret = await RunAsync(["obscure", "synthetic"], null);
            Assert.Equal(0, secret.Code);
            var result = await RunAsync(["rc", "--loopback", "operations/list", "--json",
                """{"fs":"sample:","remote":"","opt":{"showHash":true,"hashTypes":["md5"],"noMimeType":true,"noModTime":true}}"""],
                secret.Output.Trim());
            if (scenario is "failure" or "broken") Assert.NotEqual(0, result.Code);
            else
            {
                Assert.Equal(0, result.Code);
                using var doc = JsonDocument.Parse(result.Output);
                var entries = doc.RootElement.GetProperty("list").EnumerateArray()
                    .ToDictionary(item => item.GetProperty("Name").GetString()!);
                if (scenario == "files")
                {
                    Assert.Equal(5, entries.Count);
                    string? Md5(string name) => entries[name].GetProperty("Hashes").GetProperty("md5").GetString();
                    Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", Md5("zero"));
                    Assert.Equal("900150983cd24fb0d6963f7d28e17f72", Md5("abc"));
                    Assert.NotEqual(Md5("abc"), Md5("other"));
                    Assert.False(entries["missing"].TryGetProperty("Hashes", out var hashes) && hashes.TryGetProperty("md5", out _));
                    Assert.True(entries["folder"].GetProperty("IsDir").GetBoolean());
                }
                else if (scenario == "large") Assert.Equal(10000, entries.Count);
                else if (scenario == "names")
                {
                    Assert.Contains("Report", entries.Keys);
                    Assert.Contains("report", entries.Keys);
                    Assert.Contains("café", entries.Keys);
                }
                else Assert.Empty(entries);
            }
        }
        finally
        {
            await deadline.CancelAsync();
            await serve;
        }
        Assert.Equal(["GET /api/v2/mounts", "GET /api/v2/mounts/test/files/info", "GET " + List], calls);

        async Task<(int Code, string Output)> RunAsync(string[] args, string? secret)
        {
            var start = new ProcessStartInfo(Prerequisites.RcloneExe)
            {
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            start.Environment.Clear();
            foreach (var key in new[] { "SystemRoot", "TEMP", "TMP" })
                start.Environment[key] = Environment.GetEnvironmentVariable(key);
            start.ArgumentList.Add("--config");
            start.ArgumentList.Add(string.Empty);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            if (secret != null)
            {
                start.Environment["RCLONE_CONFIG_SAMPLE_TYPE"] = "koofr";
                start.Environment["RCLONE_CONFIG_SAMPLE_PROVIDER"] = "other";
                start.Environment["RCLONE_CONFIG_SAMPLE_ENDPOINT"] = endpoint.GetLeftPart(UriPartial.Authority);
                start.Environment["RCLONE_CONFIG_SAMPLE_MOUNTID"] = "test";
                start.Environment["RCLONE_CONFIG_SAMPLE_USER"] = "fixture";
                start.Environment["RCLONE_CONFIG_SAMPLE_PASSWORD"] = secret;
            }
            using var process = Process.Start(start)!;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(deadline.Token);
                await error;
                return (process.ExitCode, await output);
            }
            finally { if (!process.HasExited) process.Kill(); }
        }
    }
}
