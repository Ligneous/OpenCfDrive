using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Backends;

// Synthetic, read-only session. No discovery, configuration loader, live
// credential provider, token refresh, daemon or alternative transport.
internal sealed class NativeKoofrBackend : ICloudBackend, INativeMetadata, IDisposable
{
    internal static readonly KoofrScope LabScope = new("sample", "native", "/sample/catalog", "koofr-native");
    private const string Mount = "/api/v2/mounts/native";
    private readonly HttpClient _http;
    private readonly Func<AuthenticationHeaderValue> _credential;
    private readonly SemaphoreSlim _reads = new(2);
    private readonly ConcurrentDictionary<string, NativeMember> _pins = new(StringComparer.Ordinal);
    private readonly KoofrInventory _inventory;
    internal abstract class OfflineHandler : HttpMessageHandler { }
    internal long BytesReceived => Interlocked.Read(ref _received);
    private long _received;
    public BackendIdentity Identity => new(Provider.KoofrNative, _inventory.Binding, State == ConnectionState.Ready);
    public BackendFeatures Features { get; } = new(RangeSupport.ExactPartialResponse,
        VersionEvidence.DigestAndTime, ConditionSupport.RequestOnly);
    internal ConnectionState State { get; private set; }

    internal NativeKoofrBackend(HttpMessageHandler handler, Uri origin, KoofrScope expected,
        Func<AuthenticationHeaderValue> credential)
    {
        if (expected != LabScope || origin.Scheme != "https" || origin.Host != "127.0.0.1" ||
            origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            handler is not OfflineHandler && handler is not SocketsHttpHandler
            {
                UseProxy: false, UseCookies: false, AllowAutoRedirect: false, ConnectCallback: not null,
                AutomaticDecompression: DecompressionMethods.None,
                SslOptions.RemoteCertificateValidationCallback: null
            }) throw new ArgumentException("Only synthetic transports are supported.");
        _http = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(20) };
        _credential = credential;
        _inventory = new(expected, this);
    }

    private static IOException Invalid() => new("Native evidence refused.");
    private static string Query(string relative)
    {
        if (relative != "" && (relative.Length > 1023 || relative.Contains('%') ||
            !relative.Split('/').All(MigrationPreflight.ValidName))) throw Invalid();
        return "?path=" + Uri.EscapeDataString(LabScope.Root + (relative == "" ? "" : "/" + relative))
            .Replace("%20", "+", StringComparison.Ordinal);
    }

    private HttpRequestMessage Request(string target)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = _credential();
        request.Headers.ConnectionClose = true;
        return request;
    }

    private async Task<byte[]> Metadata(string route, CancellationToken token, int limit = 16384)
    {
        using var request = Request(route);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            State = ConnectionState.AccessDenied;
            throw Invalid();
        }
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentType?.MediaType != "application/json" ||
            headers.Contains("Content-Range") || headers.Contains("Content-Encoding") || headers.ContentLength > limit ||
            response.Headers.Contains("Link")) throw Invalid();
        await response.Content.LoadIntoBufferAsync(limit, deadline.Token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
    }

    private static JsonDocument Document(byte[] data)
    {
        var doc = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
        try
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            Check(doc.RootElement);
            return doc;
        }
        catch { doc.Dispose(); throw; }

        static void Check(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Check(item);
            if (node.ValueKind != JsonValueKind.Object) return;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in node.EnumerateObject())
            {
                if (!keys.Add(field.Name)) throw Invalid();
                Check(field.Value);
            }
        }
    }

    private static JsonElement Field(JsonElement obj, string name, JsonValueKind kind) =>
        obj.TryGetProperty(name, out var f) && f.ValueKind == kind ? f : throw Invalid();
    private static string Text(JsonElement obj, string name) => Field(obj, name, JsonValueKind.String).GetString()!;
    private static long Number(JsonElement obj, string name) =>
        Field(obj, name, JsonValueKind.Number).TryGetInt64(out var n) ? n : throw Invalid();

    private async Task<KoofrIdentity> Authenticate(CancellationToken token)
    {
        State = ConnectionState.Unavailable;
        using var user = Document(await Metadata("/api/v2/user", token).ConfigureAwait(false));
        if (Text(user.RootElement, "id") != LabScope.Account) throw Invalid();
        using var mount = Document(await Metadata(Mount, token).ConfigureAwait(false));
        var m = mount.RootElement;
        if (Text(m, "id") != LabScope.Mount || Text(m, "origin") != "hosted" || Text(m, "type") != "device" ||
            Text(Field(m, "owner", JsonValueKind.Object), "id") != LabScope.Account) throw Invalid();
        Field(m, "online", JsonValueKind.True);
        Field(m, "isPrimary", JsonValueKind.True);
        Field(m, "isShared", JsonValueKind.False);
        Field(Field(m, "permissions", JsonValueKind.Object), "READ", JsonValueKind.True);
        State = ConnectionState.Ready;
        return new(LabScope, LabScope.Account, "device", "hosted", true, false, true, true);
    }

    public async Task<ConnectionState> CheckAsync(CancellationToken token)
    {
        await Authenticate(token).ConfigureAwait(false);
        return State;
    }

    public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
        _inventory.ListAsync(directory, token);

    internal Task<ObjectProbe> ProbeAsync(string directory, IReadOnlyList<string> selection, CancellationToken token) =>
        _inventory.ProbeAsync(directory, selection, token);

    public async Task<NativeListing> NativeAsync(string directory, CancellationToken token)
    {
        var target = Mount + "/files/list" + Query(directory);
        var identity = await Authenticate(token).ConfigureAwait(false);
        using var doc = Document(await Metadata(target, token, 32 << 20).ConfigureAwait(false));
        var files = Field(doc.RootElement, "files", JsonValueKind.Array);
        if (doc.RootElement.GetPropertyCount() != 1 || files.GetArrayLength() > MigrationPreflight.DirectoryLimit)
            throw Invalid();
        var parent = LabScope.Root + (directory.Length == 0 ? "" : "/" + directory);
        var rows = new List<NativeMember>(files.GetArrayLength());
        foreach (var row in files.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
            var name = Text(row, "name");
            var dir = Text(row, "type") switch { "file" => false, "dir" => true, _ => throw Invalid() };
            if (row.TryGetProperty("path", out _) && Text(row, "path") != parent + "/" + name) throw Invalid();
            rows.Add(new(parent, name, dir, dir ? null : Number(row, "size"),
                dir ? null : Text(row, "hash"), Number(row, "modified")));
        }
        return new(identity, parent, rows, true);
    }

    public async Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token)
    {
        var relative = query.RelativePath;
        var target = Mount + "/files/info" + Query(relative);
        if (relative.Length == 0 || target != query.RequestTarget) throw Invalid();
        var identity = await Authenticate(token).ConfigureAwait(false);
        var item = KoofrInventory.ParseInfo(await Metadata(target, token).ConfigureAwait(false));
        if (item.Parent + "/" + item.Name != LabScope.Root + "/" + relative) throw Invalid();
        return new(identity, ObjectSource.IndependentInfo, item);
    }

    public async Task<CloudItem> StatAsync(string path, CancellationToken token)
    {
        var obj = await InfoAsync(new(path, Mount + "/files/info" + Query(path)), token).ConfigureAwait(false);
        var item = KoofrInventory.ToItem(path.Contains('/') ? path[..path.LastIndexOf('/')] : "", obj.Member);
        if (_pins.GetOrAdd(path, obj.Member) != obj.Member)
        {
            State = ConnectionState.EvidenceChanged;
            throw Invalid();
        }
        return item;
    }

    async Task<CloudItem?> ICloudBackend.StatAsync(string path, CancellationToken token) =>
        await StatAsync(path, token).ConfigureAwait(false);

    // Hold a verified range on a private scratch handle until both the wire
    // length and the second FilesInfo agree. Never expose a partial receipt.
    public async Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default)
    {
        if (!_pins.TryGetValue(path, out var pin) || pin.Size is not long size ||
            offset < 0 || length <= 0 || length > size || offset > size - length) throw Invalid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await StatAsync(path, token).ConfigureAwait(false);
            using var request = Request("/content" + Mount + "/files/get" + Query(path));
            var last = offset + length - 1;
            request.Headers.Range = new RangeHeaderValue(offset, last);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            var h = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent || h.ContentRange is not { Unit: "bytes" } range ||
                range.From != offset || range.To != last || range.Length != size || h.ContentLength != length ||
                h.GetValues("Content-Range").Count() != 1 || h.Contains("Content-Encoding") ||
                response.Headers.TransferEncoding.Count != 0 ||
                h.ContentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true) throw Invalid();
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var output = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                var buffer = new byte[65536];
                while (output.Position < length)
                {
                    int got = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - output.Position)), token)
                        .ConfigureAwait(false);
                    if (got == 0) throw Invalid();
                    Interlocked.Add(ref _received, got);
                    if (length == size) hash.AppendData(buffer, 0, got);
                    await output.WriteAsync(buffer.AsMemory(0, got), token).ConfigureAwait(false);
                }
                if (await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0 ||
                    length == size && !string.Equals(pin.Md5, Convert.ToHexString(hash.GetHashAndReset()),
                        StringComparison.OrdinalIgnoreCase)) throw Invalid();
                await StatAsync(path, token).ConfigureAwait(false);
                output.Position = 0;
                return output;
            }
            catch { output.Dispose(); throw; }
        }
        finally { _reads.Release(); }
    }

    public void Dispose() => _http.Dispose();
}
