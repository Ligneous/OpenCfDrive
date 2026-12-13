using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Core.Migration;

/// <summary>Use a dedicated trusted RC instance with a reviewed named remote. No settings
/// lookup, daemon startup, redirects, RC file reads, hash commands or write operations.</summary>
public sealed class RcloneInventory : IRemoteInventory, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _fs, _prefix;
    private readonly bool _trustedListing, _verifiedKoofr;

    // Both opt-ins require independent verification of the mount and backend version.
    // A successful list alone cannot prove absence. Generic hash requests may fetch data.
    public RcloneInventory(RcloneEndpoint endpoint, string remote, bool trustedListing = false,
        bool verifiedKoofrMetadata = false)
        : this(endpoint, remote, trustedListing, verifiedKoofrMetadata,
            new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { }

    internal RcloneInventory(RcloneEndpoint endpoint, string remote, bool trustedListing,
        bool verifiedKoofrMetadata, HttpMessageHandler handler)
    {
        var uri = new Uri(endpoint.BaseUrl, UriKind.Absolute);
        if (!uri.IsLoopback || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("Expected a dedicated loopback RC endpoint.");
        (_fs, _prefix) = RcloneRcClient.SplitRemote(remote);
        if (!_fs.EndsWith(':') || _fs.Length < 3 || !_fs[..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            remote != _fs + _prefix || !ValidDirectory(_prefix))
            throw new ArgumentException("Expected a named remote and an optional relative prefix.");
        _http = new HttpClient(handler) { BaseAddress = uri, MaxResponseContentBufferSize = 32 * 1024 * 1024 };
        _http.DefaultRequestHeaders.Authorization = endpoint.Authorization;
        _trustedListing = trustedListing;
        _verifiedKoofr = verifiedKoofrMetadata;
    }

    private static bool ValidDirectory(string path) =>
        path.Length == 0 || path.Split('/').All(MigrationPreflight.ValidName);

    private async Task<bool> NativeMd5Async(CancellationToken token)
    {
        if (!_verifiedKoofr) return false;
        using var response = await _http.PostAsJsonAsync("operations/fsinfo", new { fs = _fs }, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var info = doc.RootElement;
        return info.TryGetProperty("Name", out var name) && name.GetString() + ":" == _fs &&
            info.TryGetProperty("String", out var description) &&
            description.GetString()?.StartsWith("koofr:", StringComparison.Ordinal) == true &&
            info.TryGetProperty("Features", out var features) &&
            features.TryGetProperty("SlowHash", out var slow) && slow.ValueKind == JsonValueKind.False &&
            RemoteCapabilities.FromFsInfo(info).HashType == "md5";
    }

    public async Task<InventoryListing> ListAsync(string directory, CancellationToken cancellationToken)
    {
        if (!ValidDirectory(directory)) throw new ArgumentException("Invalid relative directory.");
        var remote = string.Join('/', new[] { _prefix, directory }.Where(p => p.Length > 0));
        var md5 = await NativeMd5Async(cancellationToken).ConfigureAwait(false);
        var opt = new Dictionary<string, object> { ["recurse"] = false, ["noMimeType"] = true, ["noModTime"] = true };
        if (md5)
        {
            opt["showHash"] = true;
            opt["hashTypes"] = new[] { "md5" };
        }
        using var response = await _http.PostAsJsonAsync("operations/list", new { fs = _fs, remote, opt }, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("list", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return new([], false);

        // The normal sync parser silently skips malformed entries. Preflight must retain uncertainty.
        var complete = _trustedListing && root.EnumerateObject().Count() == 1 && list.GetArrayLength() > 0;
        var items = new List<CloudItem>();
        foreach (var entry in list.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (items.Count >= MigrationPreflight.DirectoryLimit) { complete = false; break; }
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("Name", out var n) || n.GetString() is not { Length: > 0 } name ||
                !entry.TryGetProperty("Path", out var p) || p.GetString() != (remote.Length == 0 ? name : remote + "/" + name) ||
                !entry.TryGetProperty("IsDir", out var d) || d.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                complete = false;
                continue;
            }
            var folder = d.GetBoolean();
            long size = -1;
            if (!folder && (!entry.TryGetProperty("Size", out var bytes) || !bytes.TryGetInt64(out size) || size < 0))
            {
                complete = false;
                size = -1;
            }
            string? hash = null;
            if (md5 && !folder && entry.TryGetProperty("Hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object &&
                hashes.TryGetProperty("md5", out var value) && value.ValueKind == JsonValueKind.String)
                hash = "md5:" + value.GetString();
            items.Add(new CloudItem
            {
                Path = directory.Length == 0 ? name : directory + "/" + name, Name = name,
                IsDirectory = folder, Size = size, Hash = hash
            });
        }
        return new(items, complete);
    }

    public void Dispose() => _http.Dispose();
}
