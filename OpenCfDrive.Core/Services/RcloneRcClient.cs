using System.Net.Http.Headers;
using System.Text.Json;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Services;

/// <summary>
/// What a listing or lookup returns besides names and sizes. Mime types are
/// never asked for: nothing uses them, and on some remotes (S3) each costs a
/// request per file.
/// </summary>
/// <param name="HashType">The hash to return with each file (rclone's name), or none.</param>
/// <param name="WithTimes">
/// Each file's time. On remotes where it costs a request per file (S3) a
/// listing without them is one request for the whole folder.
/// </param>
public sealed record ListingOptions(string? HashType = null, bool WithTimes = true)
{
    public static ListingOptions Default { get; } = new();
}

/// <summary>
/// Thin typed client over the rclone Remote Control API (rclone rcd).
///
/// Endpoint quirks verified against rclone v1.75.2:
///  - <c>operations/list</c> requires BOTH <c>fs</c> and <c>remote</c> keys.
///  - <c>operations/readfile</c> does not exist; raw bytes come from --rc-serve
///    (see <see cref="RcloneServeClient"/>).
///  - <c>operations/uploadfile</c> takes <c>fs</c>/<c>remote</c> as query
///    parameters and the payload in a multipart field named <c>file</c>. It is
///    rclone's rcat: a stream of unknown size.
///  - <c>operations/copyfile</c> takes the local folder as a remote of its own
///    (<see cref="LocalFolder"/>); with rclone's usual encoding for Windows a
///    name with a full-width ？ or ： is "object not found".
/// </summary>
public sealed partial class RcloneRcClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly HttpClient _uploads;
    private readonly TimeSpan _aliveInterval;
    private readonly string _rcUrl;
    private bool? _seesLocalFiles;

    public RcloneRcClient(string rcUrl)
        : this(new RcloneEndpoint(rcUrl))
    {
    }

    public RcloneRcClient(RcloneEndpoint endpoint)
        : this(endpoint, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1))
    {
    }

    /// <param name="requestTimeout">
    /// How long a request may take. Not an upload: however long the file takes
    /// on its way, rclone answers only then, and it gives up by itself on a
    /// server that takes nothing any more (its --timeout).
    /// </param>
    /// <param name="aliveInterval">How often rclone is asked, during an upload, whether it is still there; it has as long to answer.</param>
    internal RcloneRcClient(RcloneEndpoint endpoint, TimeSpan requestTimeout, TimeSpan aliveInterval)
    {
        _aliveInterval = aliveInterval;
        _rcUrl = endpoint.BaseUrl;
        _httpClient = endpoint.CreateHttpClient(requestTimeout);
        _uploads = endpoint.CreatePatientHttpClient();
    }

    public string RcUrl => _rcUrl;

    internal string? BackendStamp { get; private set; }

    internal async Task<bool> ConfirmsMissingDirectoryAsync(string remotePath, string path, CancellationToken token)
    {
        var (fs, prefix) = SplitRemote(remotePath);
        var remote = prefix.Length == 0 ? path : prefix + "/" + path;
        var opt = ListingOpt(new ListingOptions(WithTimes: false), false);
        using var body = new StringContent(JsonSerializer.Serialize(new { fs, remote, opt }), System.Text.Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync($"{_rcUrl}/operations/list", body, token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound || response.Content.Headers.ContentRange != null)
            return false;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var obj = doc.RootElement;
        return obj.ValueKind == JsonValueKind.Object &&
            obj.EnumerateObject().Select(p => p.Name).Distinct().Count() == obj.GetPropertyCount() &&
            obj.TryGetProperty("error", out var error) &&
            error.GetString() is "directory not found" or "error in ListJSON: directory not found" &&
            obj.TryGetProperty("status", out var status) && status.GetInt32() == 404 &&
            obj.TryGetProperty("path", out var route) && route.GetString() == "operations/list" &&
            obj.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
            input.EnumerateObject().Select(p => p.Name).Distinct().Count() == input.GetPropertyCount() &&
            input.GetProperty("fs").GetString() == fs &&
            input.GetProperty("remote").GetString() == remote;
    }

    public static (string Fs, string Remote) SplitRemote(string remotePath)
    {
        var value = remotePath.Trim();
        var colon = value.IndexOf(':');
        if (colon < 0)
        {
            return (value, string.Empty);
        }

        var fs = value[..(colon + 1)];
        var remote = value[(colon + 1)..].Trim('/');
        return (fs, remote);
    }

    /// <summary>
    /// Lists everything below <paramref name="remotePath"/>, recursively. Like
    /// <see cref="ListDirectoryAsync"/>, paths are relative to it.
    /// </summary>
    public async Task<IReadOnlyList<CloudItem>> ListFilesAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var (fs, remote) = SplitRemote(remotePath);
        return RelativeTo(remote, await ListAsync(fs, remote, recurse: true, ListingOptions.Default, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Lists one directory (files and subdirectories, not recursive). The
    /// returned paths are relative to <paramref name="remotePath"/>, like the
    /// paths the metadata store and the serve client use.
    /// </summary>
    public Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(
        string remotePath,
        string relativeDirectory,
        CancellationToken cancellationToken = default) =>
        ListDirectoryAsync(remotePath, relativeDirectory, ListingOptions.Default, cancellationToken);

    public async Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(
        string remotePath,
        string relativeDirectory,
        ListingOptions options,
        CancellationToken cancellationToken = default)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var directory = relativeDirectory.Replace('\\', '/').Trim('/');
        var remote = string.Join('/', new[] { baseRemote, directory }.Where(p => p.Length > 0));

        var items = await ListAsync(fs, remote, recurse: false, options, cancellationToken).ConfigureAwait(false);
        return RelativeTo(baseRemote, items);
    }

    /// <summary>The <c>opt</c> of operations/list and operations/stat.</summary>
    private static Dictionary<string, object> ListingOpt(ListingOptions options, bool recurse)
    {
        var opt = new Dictionary<string, object> { ["recurse"] = recurse, ["noMimeType"] = true };
        if (!options.WithTimes)
        {
            opt["noModTime"] = true;
        }

        if (options.HashType is { } hashType)
        {
            opt["showHash"] = true;
            opt["hashTypes"] = new[] { hashType };
        }

        return opt;
    }

    /// <summary>
    /// operations/list reports paths relative to the fs root, which includes a
    /// configured sub path ("remote:bucket" lists "bucket/file"). The rest of
    /// the client works with paths relative to the configured remote.
    /// </summary>
    private static IReadOnlyList<CloudItem> RelativeTo(string baseRemote, IReadOnlyList<CloudItem> items)
    {
        if (baseRemote.Length == 0)
        {
            return items;
        }

        var prefix = baseRemote + "/";
        return items
            .Select(item => item.Path.StartsWith(prefix, StringComparison.Ordinal)
                ? new CloudItem
                {
                    Path = item.Path[prefix.Length..],
                    Name = item.Name,
                    IsDirectory = item.IsDirectory,
                    Size = item.Size,
                    ModifiedTime = item.ModifiedTime,
                    MimeType = item.MimeType,
                    Hash = item.Hash,
                }
                : item)
            .ToList();
    }

    private async Task<IReadOnlyList<CloudItem>> ListAsync(
        string fs,
        string remote,
        bool recurse,
        ListingOptions options,
        CancellationToken cancellationToken)
    {
        // rclone v1.75 ignores a top-level "recursive" key: recursion is a
        // listing option and must be sent as opt.recurse, otherwise nested
        // files are silently omitted from the namespace.
        var payload = new
        {
            fs,
            remote,
            opt = ListingOpt(options, recurse),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/list")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var doc = await ReadInventoryAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseListing(doc.RootElement, remote, recurse, options);
    }

    /// <summary>
    /// One item's metadata (<c>operations/stat</c>), or null if there is
    /// nothing at that path. Costs the server one lookup, where listing the
    /// parent costs a read of the whole folder. The path is relative to
    /// <paramref name="remotePath"/>.
    /// </summary>
    public Task<CloudItem?> StatAsync(
        string remotePath,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        StatAsync(remotePath, relativePath, ListingOptions.Default, cancellationToken);

    public Task<CloudItem?> StatAsync(
        string remotePath,
        string relativePath,
        ListingOptions options,
        CancellationToken cancellationToken = default) =>
        LookupAsync(remotePath, relativePath, options, false, cancellationToken);

    internal async Task<CloudItem?> LookupAsync(string remotePath, string relativePath, ListingOptions options,
        bool filesOnly, CancellationToken cancellationToken)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var remote = string.Join('/', new[] { baseRemote, relativePath.Replace('\\', '/').Trim('/') }.Where(p => p.Length > 0));

        var opt = ListingOpt(options, recurse: false);
        if (filesOnly) opt["filesOnly"] = true;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs, remote, opt }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var doc = await ReadInventoryAsync(response, cancellationToken).ConfigureAwait(false);
        var element = OnlyField(doc.RootElement, "item");
        if (element.ValueKind == JsonValueKind.Null) return null;
        var item = ParseItem(element, options);
        if (item.Path != remote) throw InvalidInventory();
        return RelativeTo(baseRemote, [item])[0];
    }

    /// <summary>The name <see cref="CheckServerAsync"/> asks about.</summary>
    public const string CheckName = ".opencfdrive-check";

    /// <summary>
    /// One small request to the server, to tell whether it answers: a stat of
    /// one name in the drive's top folder. With filesOnly, rclone's
    /// operations/stat asks for that name alone and never lists a folder (a
    /// PROPFIND of depth 0 on WebDAV, a HEAD on S3), so it stays small however
    /// big the folder is. Whether the name is there does not matter. Throws
    /// when the server cannot be reached.
    /// </summary>
    public async Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var (fs, baseRemote) = SplitRemote(remotePath);
        var remote = baseRemote.Length == 0 ? CheckName : $"{baseRemote}/{CheckName}";

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs, remote, opt = new { filesOnly = true, noModTime = true, noMimeType = true } }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static InvalidDataException InvalidInventory() =>
        new("The remote metadata response is incomplete or ambiguous.");

    private static async Task<JsonDocument> ReadInventoryAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentRange != null)
            throw InvalidInventory();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private static JsonElement OnlyField(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 ||
            !root.TryGetProperty(name, out var field)) throw InvalidInventory();
        return field;
    }

    internal static IReadOnlyList<CloudItem> ParseListing(JsonElement root, string directory, bool recurse, ListingOptions options)
    {
        var list = OnlyField(root, "list");
        if (list.ValueKind != JsonValueKind.Array) throw InvalidInventory();

        var items = new List<CloudItem>(list.GetArrayLength());
        var prefix = directory.Length == 0 ? "" : directory + "/";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var identities = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list.EnumerateArray())
        {
            var item = ParseItem(entry, options);
            if (!item.Path.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(item.Path)) throw InvalidInventory();
            var relative = item.Path[prefix.Length..];
            if (!recurse && relative != item.Name) throw InvalidInventory();

            // Remember implicit parents too, even if the child was listed first.
            var parent = "";
            var segments = relative.Split('/');
            for (var i = 0; i < segments.Length; i++)
            {
                if (!Migration.MigrationPreflight.ValidName(segments[i])) throw InvalidInventory();
                parent = i == 0 ? segments[i] : parent + "/" + segments[i];
                var identity = (parent, i < segments.Length - 1 || item.IsDirectory);
                var key = parent.Normalize();
                if (identities.TryGetValue(key, out var previous) && previous != identity) throw InvalidInventory();
                identities[key] = identity;
            }
            items.Add(item);
        }
        return items;
    }

    private static CloudItem ParseItem(JsonElement entry, ListingOptions options)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("Path", out var p) || p.ValueKind != JsonValueKind.String || p.GetString() is not { Length: > 0 } path ||
            !entry.TryGetProperty("Name", out var n) || n.ValueKind != JsonValueKind.String || n.GetString() is not { } name ||
            !Migration.MigrationPreflight.ValidName(name) || path[(path.LastIndexOf('/') + 1)..] != name ||
            !entry.TryGetProperty("IsDir", out var d) || d.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !entry.TryGetProperty("Size", out var bytes) || bytes.ValueKind != JsonValueKind.Number ||
            !bytes.TryGetInt64(out var size) || size < (d.GetBoolean() ? -1 : 0))
            throw InvalidInventory();

        DateTimeOffset? modified = null;
        if (entry.TryGetProperty("ModTime", out var time))
        {
            if (time.ValueKind != JsonValueKind.String) throw InvalidInventory();
            if (time.TryGetDateTimeOffset(out var parsed)) modified = parsed;
            else if (options.WithTimes || time.GetString() != "") throw InvalidInventory();
        }
        if (options.WithTimes && !d.GetBoolean() && modified is null) throw InvalidInventory();

        string? hash = null;
        if (entry.TryGetProperty("Hashes", out var hashes))
        {
            if (hashes.ValueKind != JsonValueKind.Object) throw InvalidInventory();
            if (options.HashType is { } type && hashes.TryGetProperty(type, out var value))
            {
                if (value.ValueKind != JsonValueKind.String) throw InvalidInventory();
                if (value.GetString() is { Length: > 0 } digest) hash = $"{type}:{digest}";
            }
        }
        return new CloudItem
        {
            Path = path, Name = name, IsDirectory = d.GetBoolean(), Size = size,
            ModifiedTime = modified, Hash = hash,
            MimeType = entry.TryGetProperty("MimeType", out var mime) ? mime.GetString() : null
        };
    }

    /// <summary>
    /// Uploads a local file over whatever the server has at that path. With
    /// rclone's copy of one file (<c>operations/copyfile</c>) where rclone can
    /// read it itself: rclone then knows its size, so it makes no temporary
    /// copy first on servers that cannot take a stream, tries again after a
    /// lost connection, and keeps the file's time where the server does. An
    /// rclone on another PC is sent the bytes instead (<c>operations/uploadfile</c>).
    /// Until it is sent the file is held as it is: refused while a program has
    /// it open for writing, and no program can change it meanwhile.
    /// What arrived is the caller's to compare: rclone's own check deletes the
    /// file from the server if it differs, whoever wrote what is there.
    /// </summary>
    /// <param name="group">What <see cref="GetUploadProgressAsync"/> names this upload.</param>
    public async Task UploadFileAsync(
        string fs,
        string remoteDirectory,
        string localFilePath,
        CancellationToken cancellationToken = default,
        string? group = null)
    {
        await using var file = File.OpenRead(localFilePath);
        await UploadOpenedAsync(fs, remoteDirectory, file, cancellationToken, group).ConfigureAwait(false);
    }

    internal async Task UploadOpenedAsync(string fs, string remoteDirectory, FileStream file,
        CancellationToken cancellationToken, string? group)
    {
        var localFilePath = file.Name;
        if (await SeesLocalFilesAsync(cancellationToken).ConfigureAwait(false))
        {
            await CopyFileAsync(fs, remoteDirectory.Trim('/'), localFilePath, group, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SendFileAsync(fs, remoteDirectory.Trim('/'), file, Path.GetFileName(localFilePath), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether this rclone reads the files of this PC: one that runs on
    /// another PC (or in a container) is reached the same way, over 127.0.0.1
    /// too, and the same path there can be another file. So it is asked for a
    /// file just made here, under a name nothing else has. Asked until it
    /// says: an error may only be of the moment.
    /// </summary>
    public async Task<bool> SeesLocalFilesAsync(CancellationToken cancellationToken = default)
    {
        if (_seesLocalFiles is { } known)
        {
            return known;
        }

        var folder = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var name = $"opencfdrive-{Guid.NewGuid():N}.tmp";
        FileStream marker;
        try
        {
            marker = new FileStream(
                Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // cannot ask now: sent through it, which always works
        }

        await using var made = marker;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/stat")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { fs = LocalFolder(folder), remote = name }), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return false; // it did not say: sent through it, and asked again for the next
        }

        using var doc = JsonDocument.Parse(body);
        var sees = doc.RootElement.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object;
        _seesLocalFiles = sees;
        return sees;
    }

    /// <summary>
    /// A folder of this PC as rclone takes a remote: names as they are on
    /// disk. rclone's own encoding for Windows takes a full-width ？ or ： for
    /// the ? or : that Windows does not allow.
    /// </summary>
    private static object LocalFolder(string path) =>
        new Dictionary<string, string> { ["type"] = "local", ["encoding"] = "Raw", ["_root"] = path };

    private async Task CopyFileAsync(string fs, string remoteDirectory, string localFilePath, string? group, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(localFilePath);
        var name = Path.GetFileName(path);
        var payload = new
        {
            srcFs = LocalFolder(Path.GetDirectoryName(path)!),
            srcRemote = name,
            dstFs = fs,
            dstRemote = remoteDirectory.Length == 0 ? name : $"{remoteDirectory}/{name}",

            // The caller has compared the file with the server's: it is sent
            // whatever its size and time, without asking for the server's
            // again, and straight to its name (not under a temporary one that
            // others would see, on SFTP and the like). And without rclone's
            // check of what arrived (IgnoreSize, IgnoreChecksum). Once
            // (LowLevelRetries): sent again by itself it would go over
            // whatever another PC has put there meanwhile.
            _config = new { IgnoreTimes = true, NoCheckDest = true, Inplace = true, IgnoreSize = true, IgnoreChecksum = true, LowLevelRetries = 1 },
            _group = group ?? "opencfdrive",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/copyfile")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await SendWhileAliveAsync(request, cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, "operations/copyfile", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How many times in a row rclone may not say that it is there.</summary>
    private const int MissedAnswers = 5;

    /// <summary>
    /// An upload's request, for as long as it takes, but only while rclone is
    /// there: an rclone that hangs, or whose PC is gone, never answers, and
    /// nothing else would be synced again.
    /// </summary>
    private async Task<HttpResponseMessage> SendWhileAliveAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var interval = new PeriodicTimer(_aliveInterval);
        var upload = _uploads.SendAsync(request, gone.Token);
        var missed = 0;
        while (true)
        {
            var tick = interval.WaitForNextTickAsync(CancellationToken.None).AsTask();
            if (await Task.WhenAny(upload, tick).ConfigureAwait(false) == upload)
            {
                return await upload.ConfigureAwait(false);
            }

            missed = await IsAliveAsync(cancellationToken).ConfigureAwait(false) ? 0 : missed + 1;
            if (missed == MissedAnswers && !upload.IsCompleted)
            {
                await gone.CancelAsync().ConfigureAwait(false);
                await upload.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
                throw new HttpRequestException("rclone does not answer any more");
            }
        }
    }

    private async Task<bool> IsAliveAsync(CancellationToken cancellationToken)
    {
        using var inTime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        inTime.CancelAfter(_aliveInterval);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/rc/noop")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };

        try
        {
            // Whatever it answers, it is there.
            using var response = await _httpClient.SendAsync(request, inTime.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// How far each upload under way is, by its group (rclone's
    /// <c>core/stats</c>; it asks the server nothing). Those sent as a stream
    /// have none: rclone does not say what of it was really sent.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, (long Bytes, double Speed)>> GetUploadProgressAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/core/stats")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var progress = new Dictionary<string, (long, double)>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("transferring", out var transferring) && transferring.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in transferring.EnumerateArray())
            {
                if (item.TryGetProperty("group", out var group) && group.GetString() is { Length: > 0 } name &&
                    item.TryGetProperty("bytes", out var bytes) && bytes.TryGetInt64(out var sent))
                {
                    progress[name] = (sent, item.TryGetProperty("speed", out var speed) && speed.TryGetDouble(out var rate) ? rate : 0);
                }
            }
        }

        return progress;
    }

    private async Task SendFileAsync(string fs, string remoteDirectory, Stream file, string name, CancellationToken cancellationToken)
    {
        var url = $"{_rcUrl}/operations/uploadfile?fs={Uri.EscapeDataString(fs)}&remote={Uri.EscapeDataString(remoteDirectory)}";
        using var form = new MultipartFormDataContent();
        var fileContent = new StreamContent(file);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", name);

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        using var response = await SendWhileAliveAsync(request, cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, "operations/uploadfile", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string command, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var error = ErrorOf(body);
            throw new UploadFailedException($"{command} failed ({(int)response.StatusCode}): {error}", answered: StatusLine().IsMatch(error));
        }
    }

    // A server's answer as rclone quotes it: "413 Request Entity Too Large".
    [System.Text.RegularExpressions.GeneratedRegex(@"\b[45]\d\d [A-Z][a-z]")]
    private static partial System.Text.RegularExpressions.Regex StatusLine();

    /// <summary>
    /// rclone's answer to a failed call with only its error: it repeats the
    /// whole request too, and the text is shown to the user (the file's state
    /// in Explorer).
    /// </summary>
    internal static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } text)
            {
                return JsonSerializer.Serialize(new { error = text }, ErrorJson);
            }
        }
        catch (JsonException)
        {
            // Not rclone's own answer: as it is.
        }

        return body;
    }

    private static readonly JsonSerializerOptions ErrorJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task DeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default)
    {
        // The error body is what says "object not found"; TryDeleteFileAsync
        // needs it to treat a second delete of the same file as done.
        await PostAsync("operations/deletefile", new { fs, remote = remoteFile }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a remote object, treating "already gone" as success. Delete
    /// notifications are delivered by both cfapi and the filesystem watcher, so
    /// this has to be idempotent.
    /// </summary>
    public async Task<bool> TryDeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default)
    {
        try
        {
            await DeleteFileAsync(fs, remoteFile, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HttpRequestException ex) when (IsMissingObject(ex.Message))
        {
            return true;
        }
        catch (Exception ex) when (IsMissingObject(ex.Message))
        {
            return true;
        }
    }

    /// <summary>Moves/renames a remote object within the same remote.</summary>
    public async Task MoveFileAsync(
        string fs,
        string sourceRemote,
        string destinationRemote,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            srcFs = fs,
            srcRemote = sourceRemote,
            dstFs = fs,
            dstRemote = destinationRemote,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/movefile")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                (response.StatusCode == System.Net.HttpStatusCode.InternalServerError &&
                 ErrorOf(body).Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("Remote move denied.");
            throw new InvalidOperationException(
                $"operations/movefile failed ({(int)response.StatusCode}): {body}");
        }
    }

    /// <summary>
    /// What the remote keeps and what costs extra to read
    /// (<c>operations/fsinfo</c>): its hashes, how exact its times are, and
    /// whether it keeps a folder with nothing in it (bucket stores such as S3
    /// only have folders as parts of file names).
    /// </summary>
    public async Task<RemoteCapabilities> GetCapabilitiesAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var (fs, _) = SplitRemote(remotePath);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/fsinfo")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { fs }), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = doc.RootElement;
        BackendStamp = null;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("Name", out var name) && name.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(name.GetString()) &&
            root.TryGetProperty("Root", out var folder) && folder.ValueKind == JsonValueKind.String &&
            root.TryGetProperty("String", out var description) && description.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(description.GetString()))
            BackendStamp = Storage.SqliteMetadataStore.Evidence(new
            {
                name, folder, description,
                Backend = root.TryGetProperty("Type", out var type) ? type.ToString() : null
            });
        return RemoteCapabilities.FromFsInfo(doc.RootElement);
    }

    /// <summary>
    /// A local file's hash of the given type (<c>operations/hashsumfile</c>),
    /// lowercase hex, or null if rclone has none for it. rclone makes every
    /// type it knows, a remote's own (QuickXorHash, Dropbox's) included, so a
    /// local file can be compared with any remote.
    /// </summary>
    public async Task<string?> HashLocalFileAsync(string localPath, string hashType, CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            fs = LocalFolder(Path.GetDirectoryName(Path.GetFullPath(localPath))!),
            remote = Path.GetFileName(localPath),
            hashType,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/operations/hashsumfile")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"operations/hashsumfile failed ({(int)response.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("hash", out var hash) && hash.GetString() is { Length: > 0 } value
            ? value.ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Creates a folder and any missing parents (<c>operations/mkdir</c>); one
    /// that exists already is fine. Remotes without real folders (S3 without
    /// directory markers) accept it and keep nothing until a file is inside.
    /// </summary>
    public async Task MakeDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        await PostAsync("operations/mkdir", new { fs, remote = remoteDirectory }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a whole directory (<c>sync/move</c>). Uses the server's own
    /// directory move where it has one; otherwise rclone copies and deletes.
    /// </summary>
    public async Task MoveDirectoryAsync(string srcFs, string dstFs, CancellationToken cancellationToken = default)
    {
        // Empty folders move too: a folder made here is on the server even
        // with nothing in it, and must stay there under its new name.
        await PostAsync(
            "sync/move",
            new { srcFs = AsFolderRoot(srcFs), dstFs = AsFolderRoot(dstFs), createEmptySrcDirs = true, deleteEmptySrcDirs = true },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A folder named as the root of an fs, with a trailing slash, which tells
    /// rclone it is a folder. Without it rclone opens the path by asking for it
    /// as a file first (WebDAV: a PROPFIND without the slash), which a server
    /// behind a TLS proxy can answer with a redirect to http://; rclone refuses
    /// that ("would send credentials in cleartext"), and nothing at that path
    /// worked. So requests send the remote's root as the fs and the path on its
    /// own, wherever rclone allows it; where a folder must be the root (a
    /// folder move, a remote's free space), it goes through this. A remote's
    /// root ("remote:") and a local path are left as they are.
    /// </summary>
    public static string AsFolderRoot(string fs)
    {
        var value = fs.Trim();
        var isLocalPath = (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/') ||
                          value.StartsWith(@"\\", StringComparison.Ordinal) ||
                          !value.Contains(':');
        return isLocalPath || value.EndsWith(':') || value.EndsWith('/') ? value : value + "/";
    }

    /// <summary>
    /// Removes empty directories at and below a path (<c>operations/rmdirs</c>).
    /// A directory that still holds files is left alone, so this never
    /// deletes anything the client has not seen. Missing paths are fine.
    /// </summary>
    internal async Task TryRemoveOneDirectoryAsync(string fs, string remote)
    {
        try { await PostAsync("operations/rmdir", new { fs, remote }, default).ConfigureAwait(false); }
        catch (InvalidOperationException) { /* Missing or nonempty. No recursive fallback. */ }
    }

    public async Task RemoveEmptyDirectoriesAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            await PostAsync("operations/rmdirs", new { fs, remote = remoteDirectory, leaveRoot = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Best effort: missing, not a directory, or not empty all mean
            // there is nothing more to remove.
        }
    }

    internal async Task RequestRemovalAsync(string fs, string remote, bool emptyDirectories,
        IReadOnlyCollection<string>? descendants = null)
    {
        object payload = new { fs, remote };
        var method = emptyDirectories ? "rmdir" : "deletefile";
        if (descendants is { Count: > 0 })
        {
            if (!emptyDirectories || remote.Length == 0) throw InvalidInventory();
            // Only literal directory rules. A glob, escaped path or oversized
            // rule set cannot safely be sent to the filter parser.
            var paths = descendants.Select(d => remote + "/" + d).ToArray();
            if (paths.Length > 4096 || paths.Any(path =>
                path.Split('/').Any(part => part is "" or "." or "..") ||
                path.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))))
            {
                // No lossy quoting and no unfiltered fallback. Each request
                // names one directory and must succeed before its parent.
                if (paths.Any(path => path.Split('/').Any(part => part is "" or "." or ".." || part.Contains('\\'))))
                    throw InvalidInventory();
                foreach (var path in paths.OrderByDescending(path => path.Count(c => c == '/')))
                    await RequestRemovalAsync(fs, path, true).ConfigureAwait(false);
                await RequestRemovalAsync(fs, remote, true).ConfigureAwait(false);
                return;
            }
            // Rmdirs also tests each directory with a trailing slash
            // against FILE rules. Include its direct files (including a
            // zero-length suffix), never arbitrary subtrees.
            var rules = paths.Append(remote).Select(path => "+ /" + path + "/*").Append("- **").ToArray();
            payload = new { fs, remote, leaveRoot = false, _filter = new { FilterRule = rules, IgnoreCase = false } };
            method = "rmdirs";
        }
        using var body = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync($"{_rcUrl}/operations/{method}", body).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Some RC versions wrap the backend HTTP denial in an RC 500.
            // The caller must still reconcile against the original version.
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                (response.StatusCode == System.Net.HttpStatusCode.InternalServerError &&
                 ErrorOf(await response.Content.ReadAsStringAsync().ConfigureAwait(false))
                     .Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("The server refused removal.");
            response.EnsureSuccessStatusCode();
        }
        using var receipt = await ReadInventoryAsync(response, default).ConfigureAwait(false);
        if (receipt.RootElement.ValueKind != JsonValueKind.Object || receipt.RootElement.GetPropertyCount() != 0)
            throw new InvalidDataException("Unconfirmed remote operation.");
    }

    private async Task PostAsync(string command, object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_rcUrl}/{command}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{command} failed ({(int)response.StatusCode}): {body}");
        }
    }

    private static bool IsMissingObject(string message) =>
        message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("object not found", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("directory not found", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _httpClient.Dispose();
        _uploads.Dispose();
    }
}

/// <summary>An upload that rclone could not make.</summary>
/// <param name="answered">The server answered, and did not take it; else it was lost on its way.</param>
public sealed class UploadFailedException(string message, bool answered) : InvalidOperationException(message)
{
    public bool Answered { get; } = answered;
}
