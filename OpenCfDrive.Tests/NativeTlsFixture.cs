using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.Tests;

// One ephemeral CA per fixture. Only the loopback client's chain policy trusts it.
// Match exact request targets on the wire, before any URI parser can normalize them.
internal sealed class NativeTlsFixture : IAsyncDisposable
{
    private const string Root = "/sample/catalog";
    private const string Mount = "/api/v2/mounts/native";
    private static readonly string Basic = Convert.ToBase64String("sample.invalid:synthetic"u8);
    private static readonly KoofrScope Scope = new("sample", "native", Root, "koofr-native");
    private readonly Dictionary<string, byte[]> _files;
    private readonly Dictionary<string, string> _paths;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _connections = [];
    private readonly X509Certificate2 _root, _leaf;
    private readonly Task _server;
    private readonly Uri _origin;
    private int _active, _peak;

    internal int ContentRequests, ListRequests, InfoRequests, Rejected, Identities, Mounts;
    internal long BytesServed, MetadataBytes;
    internal int Peak => Volatile.Read(ref _peak);
    internal TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int HoldUntil, Connections;
    internal string Fault = "";

    internal NativeTlsFixture(Dictionary<string, byte[]> files)
    {
        _files = files;
        _paths = files.Keys.ToDictionary(name => "?path=" + Uri.EscapeDataString(Root + "/" + name).Replace("%20", "+", StringComparison.Ordinal));
        (_root, _leaf) = Certificates();
        _listener.Start();
        _origin = new UriBuilder("https", IPAddress.Loopback.ToString(), ((IPEndPoint)_listener.LocalEndpoint).Port).Uri;
        _server = ListenAsync(_stop.Token);
    }

    internal NativeKoofrBackend Connect(bool validAuth = true, bool shareProbeIdentity = true, Func<bool>? valid = null,
        long scratchBudget = 512L << 20)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, token) =>
            {
                if (context.DnsEndPoint.Host != _origin.Host || context.DnsEndPoint.Port != _origin.Port)
                    throw new IOException("Unexpected test destination.");
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, _origin.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions = new()
            {
                CertificateChainPolicy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { _root },
                    ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") },
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck
                }
            }
        };
        return new NativeKoofrBackend(handler, _origin, Scope,
            () => new AuthenticationHeaderValue("Basic", (valid?.Invoke() ?? validAuth)
                ? Basic : Convert.ToBase64String("sample.invalid:other"u8)), shareProbeIdentity, scratchBudget);
    }

    private static (X509Certificate2, X509Certificate2) Certificates()
    {
        using var key = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Native test root", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var issuer = ca.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var tls = RSA.Create(2048);
        var request = new CertificateRequest("CN=Loopback", tls, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var cert = request.Create(issuer, now.AddHours(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var signed = cert.CopyWithPrivateKey(tls);
        // Schannel requires a private key usable by the server. Do not persist the key or install a certificate.
        return (X509CertificateLoader.LoadCertificate(issuer.RawData),
            X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pfx), null));
    }

    private async Task ListenAsync(CancellationToken token)
    {
        try
        {
            while (true)
                _connections.Add(ServeAsync(await _listener.AcceptTcpClientAsync(token), token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var tls = new SslStream(client.GetStream()))
        try
        {
            client.NoDelay = true;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _leaf }, token);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            Interlocked.Increment(ref Connections);
            while (await reader.ReadLineAsync(token) is string start)
            {
                if (!await Respond(start, reader, tls, token)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { /* The reader may reject a response before its body arrives. */ }
    }

    private async Task<bool> Respond(string start, StreamReader reader, SslStream tls, CancellationToken token)
    {
        var line = start.Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
        {
            var parts = header.Split(':', 2);
            if (parts.Length != 2 || !headers.TryAdd(parts[0], parts[1].Trim())) throw new InvalidDataException();
        }

        bool close = headers.GetValueOrDefault("Connection") == "close";
        async Task Reply(string code, byte[] body, string extra = "", bool content = false)
        {
            var type = content ? "application/octet-stream" : "application/json";
            var wire = $"HTTP/1.1 {code}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n{extra}Connection: {(close ? "close" : "keep-alive")}\r\n\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(wire), token);
            if (content && Fault == "truncated") body = body[..^1];
            if (content) Interlocked.Add(ref BytesServed, body.Length);
            else Interlocked.Add(ref MetadataBytes, body.Length);
            await tls.WriteAsync(body, token);
        }

        if (line is not ["GET", var target, "HTTP/1.1"] || headers.GetValueOrDefault("Host") != _origin.Authority ||
            headers.ContainsKey("Transfer-Encoding") || headers.GetValueOrDefault("Content-Length", "0") != "0" ||
            headers.GetValueOrDefault("Authorization") != "Basic " + Basic)
        {
            Interlocked.Increment(ref Rejected);
            await Reply("401 Unauthorized", []);
            return false;
        }

        var route = target.Split('?', 2)[0];
        if (route == "/content" + Mount + "/files/get" && _paths.TryGetValue(target[route.Length..], out var path) &&
            RangeHeaderValue.TryParse(headers.GetValueOrDefault("Range"), out var range) &&
            range.Unit == "bytes" && range.Ranges.Single() is { From: long first, To: long last } &&
            first >= 0 && first <= last && last < _files[path].Length)
        {
            Interlocked.Increment(ref ContentRequests);
            var active = Interlocked.Increment(ref _active);
            lock (_connections) _peak = Math.Max(_peak, active);
            try
            {
                if (HoldUntil > 0)
                {
                    if (active >= HoldUntil) Holding.TrySetResult();
                    await Release.Task.WaitAsync(token);
                }
                var file = _files[path];
                if (Fault == "ignored") await Reply("200 OK", file, content: true);
                else
                {
                    var body = file[(int)first..((int)last + 1)];
                    var exact = $"Content-Range: bytes {first}-{last}/{file.Length}\r\n";
                    var extra = Fault switch
                    {
                        "start" => $"Content-Range: bytes {first - 1}-{last}/{file.Length}\r\n",
                        "end" => $"Content-Range: bytes {first}-{last + 1}/{file.Length}\r\n",
                        "total" => $"Content-Range: bytes {first}-{last}/{file.Length + 1}\r\n",
                        "absent" => "",
                        "compressed" => exact + "Content-Encoding: gzip\r\n",
                        _ => exact
                    };
                    if (Fault == "length") body = body[..^1];
                    if (Fault == "extra") body = [.. body, 0];
                    if (Fault == "corrupt") body[0] ^= 1;
                    await Reply("206 Partial Content", body, extra, true);
                }
            }
            finally { Interlocked.Decrement(ref _active); }
            return false;
        }

        if (!headers.ContainsKey("Range") && Metadata(route, target) is string json)
        {
            if (Fault == "redirect") await Reply("302 Found", [], "Location: /forbidden\r\n");
            else if (Fault == "revoked" && InfoRequests > 0) await Reply("403 Forbidden", []);
            else await Reply("200 OK", Encoding.UTF8.GetBytes(json));
            return !close && !(Fault == "disconnect" && ListRequests > 0);
        }
        Interlocked.Increment(ref Rejected);
        await Reply("403 Forbidden", []);
        return false;
    }

    private string? Metadata(string route, string target)
    {
        if (target == "/api/v2/user")
        {
            Interlocked.Increment(ref Identities);
            return Fault == "identity" ? """{"id":"other"}""" : """{"id":"sample","email":"sample.invalid"}""";
        }
        if (target == Mount)
        {
            Interlocked.Increment(ref Mounts);
            return JsonSerializer.Serialize(new
            {
                id = Fault == "mount" ? "other" : "native",
                type = Fault == "type" ? "external" : "device",
                origin = Fault == "origin" ? "external" : "hosted",
                online = Fault != "offline", isPrimary = Fault != "secondary", isShared = Fault == "shared",
                owner = new { id = Fault == "owner" ? "other" : "sample" }, permissions = new { READ = Fault != "denied" && !(Fault == "lost" && InfoRequests > 0) }
            });
        }
        if (target == Mount + "/files/list?path=" + Uri.EscapeDataString(Root))
        {
            Interlocked.Increment(ref ListRequests);
            var rows = _files.Keys.Select(name => Row(name, false)).ToList();
            if (Fault == "duplicate") rows.Add(rows[0]);
            if (Fault == "omit-after" && ListRequests == 2) rows.RemoveAt(0);
            return JsonSerializer.Serialize(new { files = rows });
        }
        if (route == Mount + "/files/info" && _paths.TryGetValue(target[route.Length..], out var key))
        {
            Interlocked.Increment(ref InfoRequests);
            var json = JsonSerializer.Serialize(Row(key, true));
            return Fault == "duplicate-field" ? "{\"name\":\"shadow\"," + json[1..] : json;
        }
        return null;
    }

    private Dictionary<string, object> Row(string name, bool info)
    {
        var file = _files[name];
        var data = new Dictionary<string, object>
        {
            ["name"] = name, ["type"] = "file", ["size"] = file.Length,
            ["modified"] = Fault == "drift" && ContentRequests > 0 ? 1700000000124L : 1700000000123L,
            ["hash"] = Fault == "bad-md5" ? "invalid" : Convert.ToHexStringLower(MD5.HashData(file))
        };
        if (info) data["path"] = (Fault == "scope" ? "/other" : Root) + "/" + name;
        if (Fault == "swapped") data["id"] = info ? "replacement" : "initial";
        if (Fault == "new-version") data["version"] = ListRequests == 1 ? 1 : 2;
        if (info)
        {
            switch (Fault)
            {
                case "pathless-empty" when name == "empty": data.Remove("path"); break;
                case "null-path": data["path"] = null!; break;
                case "wrong-type": data["path"] = false; break;
                case "alias": data.Remove("path"); data["Path"] = name; break;
                case "wrong-size": data["size"] = file.Length + 1; break;
                case "wrong-time": data["modified"] = 1700000000124L; break;
                case "wrong-hash": data["hash"] = new string('0', 32); break;
                case "escaped": data["path"] = Root + "%252f" + name; break;
            }
        }
        if (Fault.StartsWith("missing-", StringComparison.Ordinal)) data.Remove(Fault[8..]);
        return data;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _server;
        _listener.Stop();
        await Task.WhenAll(_connections);
        _stop.Dispose();
        _root.Dispose();
        _leaf.Dispose();
    }
}
