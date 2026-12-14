using System.Net.Http.Json;
using System.Text.Json;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Core.Migration;

/// <summary>Internal adapter for isolated metadata transports. No production transport
/// is installed. Neither a remote name nor fsinfo authenticates a provider.</summary>
internal sealed class RcloneInventory : IRemoteInventory, IDisposable
{
    // Implemented only by offline response recorders in the contract tests.
    internal abstract class ReplayHandler : HttpMessageHandler { }

    private readonly HttpClient _http;
    private readonly string _fs, _prefix;
    private readonly Func<string, IReadOnlyCollection<string>?>? _manifest;
    private readonly bool _verifiedKoofr;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    internal RcloneInventory(RcloneEndpoint endpoint, string remote, HttpMessageHandler handler,
        Func<string, IReadOnlyCollection<string>?>? manifest = null, bool verifiedKoofrMetadata = false)
    {
        var uri = new Uri(endpoint.BaseUrl, UriKind.Absolute);
        if (!uri.IsLoopback || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("Expected a dedicated loopback RC endpoint.");
        (_fs, _prefix) = RcloneRcClient.SplitRemote(remote);
        if (!_fs.EndsWith(':') || _fs.Length < 3 || !_fs[..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            remote != _fs + _prefix || !ValidDirectory(_prefix))
            throw new ArgumentException("Expected a named remote and an optional relative prefix.");
        if (verifiedKoofrMetadata && handler is not ReplayHandler)
            throw new ArgumentException("Live hash requests are unavailable.");
        _http = new HttpClient(handler) { BaseAddress = uri, MaxResponseContentBufferSize = 32 * 1024 * 1024 };
        _http.DefaultRequestHeaders.Authorization = endpoint.Authorization;
        _manifest = manifest;
        _verifiedKoofr = verifiedKoofrMetadata;
    }

    private static bool ValidDirectory(string path) =>
        path.Length == 0 || path.Split('/').All(MigrationPreflight.ValidName);

    private async Task<bool> NativeMd5Async(CancellationToken token)
    {
        if (!_verifiedKoofr) return false;
        using var response = await _http.PostAsJsonAsync("operations/fsinfo", new { fs = _fs }, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false), Strict);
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
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false), Strict);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("list", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return new([], false);

        // The normal sync parser silently skips malformed entries. Preflight must retain uncertainty.
        var complete = root.EnumerateObject().Count() == 1;
        var expected = _manifest?.Invoke(directory);
        var items = new List<CloudItem>();
        foreach (var entry in list.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (items.Count >= MigrationPreflight.DirectoryLimit) return new(items, false, LimitReached: true);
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
        // A second identical response cannot disprove a stable omission. Require
        // independent evidence of the entire name set, including the empty set.
        var names = new HashSet<string>(items.Select(i => i.Name), StringComparer.Ordinal);
        complete &= names.Count == items.Count;
        var verified = complete && expected != null && expected.Count == names.Count && names.SetEquals(expected);
        return new(items, verified, ObservationOnly: complete && !verified, TrustedObservations: complete && md5);
    }

    public void Dispose() => _http.Dispose();
}
