using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Stands between rclone and a WebDAV server and passes everything on, except
/// what a test asks it to do to an upload (PUT): lose the connection half way,
/// hold it half way, refuse it, keep something else of it, misreport its size,
/// or put another PC's version in its place; and to refuse other requests.
/// </summary>
internal sealed class TamperingServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly string _target;
    private readonly ConcurrentDictionary<string, byte> _misreported = new(StringComparer.Ordinal);
    private int _loseConnections;
    private readonly ConcurrentDictionary<string, string> _sums = new(StringComparer.Ordinal);
    private int _misreport;
    private Func<byte[], byte[]>? _keep;
    private byte[]? _replacement;
    private int _refuse;
    private readonly ConcurrentDictionary<string, byte> _refused = new(StringComparer.Ordinal);
    private volatile TaskCompletionSource? _hold;
    private readonly ConcurrentDictionary<string, UploadHold> _holdsByPath = new(StringComparer.Ordinal);

    public TamperingServer(string target)
    {
        _target = target.TrimEnd('/');
        Url = $"http://127.0.0.1:{RcloneTestEnvironment.GetFreePort()}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url { get; }

    private readonly ConcurrentQueue<string> _lookups = new();

    /// <summary>How often a file was asked for by itself.</summary>
    public int Lookups(string path) => _lookups.Count(p => p == path);

    /// <summary>The paths of the uploads that began, in order.</summary>
    public ConcurrentQueue<string> Uploads { get; } = new();

    /// <summary>Completes when a held upload is half way.</summary>
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The next uploads lose their connection half way. What is there stays,
    /// as with <see cref="RefuseUploads"/>; with <see cref="ReplaceNextUpload"/>
    /// another PC's version is put there then.
    /// </summary>
    public void LoseConnections(int count) => Volatile.Write(ref _loseConnections, count);

    /// <summary>
    /// The delete that rclone's WebDAV sends after an upload that failed is
    /// passed on, as by a real server. Otherwise what was there stays.
    /// </summary>
    public bool PassesOnDeletes { get; set; }

    /// <summary>Requests of this kind (MOVE, DELETE) are refused; null for none.</summary>
    public string? Refuses { get; set; }

    /// <summary>
    /// After the next upload, a file asked for by itself is refused, once
    /// rclone has had the one answer that ends its upload.
    /// </summary>
    public void RefuseLookupsAfterNextUpload() => Volatile.Write(ref _refuseLookups, 1);

    /// <summary>Lookups are answered again.</summary>
    public void AnswerLookups() => Volatile.Write(ref _refuseLookups, 0);

    /// <summary>How many lookups were refused.</summary>
    public int RefusedLookups => Volatile.Read(ref _refusedLookups);

    private int _refuseLookups; // 1: after the next upload; 2: after the next lookup; 3: now
    private int _refusedLookups;

    /// <summary>The paths of the deletes asked for, in order.</summary>
    public ConcurrentQueue<string> Deletes { get; } = new();

    /// <summary>Says a SHA-1 and an MD5 of what it keeps of each upload, as ownCloud does: the engine asks for the first, rclone's own check compares the second.</summary>
    public bool SaysChecksums { get; set; }

    /// <summary>The next upload's size is misreported when rclone asks, until the file is sent again or deleted.</summary>
    public void MisreportNextUpload() => Volatile.Write(ref _misreport, 1);

    /// <summary>Takes the next upload, and keeps this of it.</summary>
    public void KeepOfNextUpload(Func<byte[], byte[]> keep) => Volatile.Write(ref _keep, keep);

    /// <summary>Right after the next upload, before it is answered, another PC puts its own version there.</summary>
    public void ReplaceNextUpload(string content) => Volatile.Write(ref _replacement, System.Text.Encoding.UTF8.GetBytes(content));

    /// <summary>
    /// The next uploads are refused: too large. What was there stays, as on
    /// storage that replaces a file whole (S3): rclone's WebDAV deletes the
    /// file after an upload that failed, and that is not passed on.
    /// Unless it <see cref="PassesOnDeletes"/>.
    /// </summary>
    public void RefuseUploads(int count) => Volatile.Write(ref _refuse, count);

    /// <summary>Uploads stop half way until <see cref="Release"/>.</summary>
    public void Hold() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => Interlocked.Exchange(ref _hold, null)?.TrySetResult();

    /// <summary>
    /// Uploads to this path stop half way until the returned hold is
    /// released; uploads of other files go on.
    /// </summary>
    public UploadHold HoldUploadsOf(string path) => _holdsByPath[path] = new UploadHold();

    /// <summary>Uploads of one path held half way (<see cref="HoldUploadsOf"/>).</summary>
    public sealed class UploadHold
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when an upload is held half way.</summary>
        public Task Reached => _reached.Task;

        /// <summary>Whether held uploads went on.</summary>
        public bool IsReleased => _released.Task.IsCompleted;

        public void Release() => _released.TrySetResult();

        internal Task HoldAsync()
        {
            _reached.TrySetResult();
            return _released.Task;
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(context).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or HttpRequestException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    context.Response.Abort(); // the client left, or the test ended
                }
            });
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var path = Uri.UnescapeDataString(request.Url!.AbsolutePath);
        var body = new MemoryStream();
        if (request.HttpMethod == "PUT")
        {
            Uploads.Enqueue(path);
            var buffer = new byte[64 * 1024];
            var half = Math.Max(1, request.ContentLength64 / 2);
            var lose = Interlocked.Decrement(ref _loseConnections) >= 0;
            var hold = _hold;
            _holdsByPath.TryGetValue(path, out var pathHold);
            int read;
            while ((read = await request.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                body.Write(buffer, 0, read);
                if (body.Length < half)
                {
                    continue;
                }

                if (lose)
                {
                    _refused[path] = 0;
                    await PutReplacementAsync(request).ConfigureAwait(false);
                    context.Response.Abort();
                    return;
                }

                if (hold is not null)
                {
                    Held.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                    hold = null;
                }

                if (pathHold is not null)
                {
                    await pathHold.HoldAsync().ConfigureAwait(false);
                    pathHold = null;
                }
            }

            if (Interlocked.Decrement(ref _refuse) >= 0)
            {
                _refused[path] = 0;
                context.Response.StatusCode = 413;
                context.Response.StatusDescription = "Payload Too Large";
                context.Response.Close();
                return;
            }

            // A client that left sent less than it said.
            if (body.Length < request.ContentLength64)
            {
                context.Response.Abort();
                return;
            }

            _misreported.TryRemove(path, out _);
            if (Interlocked.Exchange(ref _misreport, 0) == 1)
            {
                _misreported[path] = 0;
            }

            if (Interlocked.Exchange(ref _keep, null) is { } keep)
            {
                body = new MemoryStream(keep(body.ToArray()));
            }

            if (SaysChecksums)
            {
                var kept = body.ToArray();
                _sums[path] = $"SHA1:{Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(kept))} MD5:{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(kept))}";
            }
        }
        else
        {
            if (request.HttpMethod == "PROPFIND")
            {
                _lookups.Enqueue(path);
            }

            var refusedLookup = request.HttpMethod == "PROPFIND" && Volatile.Read(ref _refuseLookups) == 3;
            if (refusedLookup || request.HttpMethod == Refuses)
            {
                if (refusedLookup)
                {
                    Interlocked.Increment(ref _refusedLookups);
                }

                context.Response.StatusCode = 403;
                context.Response.StatusDescription = "Forbidden";
                context.Response.Close();
                return;
            }

            if (request.HttpMethod == "PROPFIND")
            {
                Interlocked.CompareExchange(ref _refuseLookups, 3, 2);
            }

            if (request.HttpMethod == "DELETE")
            {
                Deletes.Enqueue(path);
            }

            await request.InputStream.CopyToAsync(body).ConfigureAwait(false);
            if (request.HttpMethod == "DELETE" && _refused.TryRemove(path, out _) && !PassesOnDeletes)
            {
                context.Response.StatusCode = 204;
                context.Response.Close();
                return;
            }
        }

        using var message = new HttpRequestMessage(new HttpMethod(request.HttpMethod), _target + request.RawUrl);
        if (body.Length > 0 || request.HttpMethod == "PUT")
        {
            message.Content = new ByteArrayContent(body.ToArray());
        }

        foreach (var name in request.Headers.AllKeys.OfType<string>())
        {
            if (name is "Host" or "Content-Length" or "Connection" or "Transfer-Encoding" or "Expect" or "Accept-Encoding")
            {
                continue;
            }

            var value = request.Headers[name]!.Replace(Url, _target, StringComparison.OrdinalIgnoreCase); // a move's Destination
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var answer = await _http.SendAsync(message).ConfigureAwait(false);
        var bytes = await answer.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (request.HttpMethod == "DELETE")
        {
            _misreported.TryRemove(path, out _);
        }
        else if (request.HttpMethod == "PROPFIND" && _misreported.ContainsKey(path))
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(Regex.Replace(text, @"(getcontentlength>)\d+(<)", "${1}1${2}"));
        }
        else if (request.HttpMethod == "PROPFIND" && _sums.TryGetValue(path, out var sum))
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            bytes = System.Text.Encoding.UTF8.GetBytes(new Regex(@"(<\w+:prop>)").Replace(
                text, $"$1<checksums xmlns=\"http://owncloud.org/ns\"><checksum>{sum}</checksum></checksums>", 1));
        }
        else if (request.HttpMethod == "PUT")
        {
            Interlocked.CompareExchange(ref _refuseLookups, 2, 1);
            await PutReplacementAsync(request).ConfigureAwait(false);
        }

        context.Response.StatusCode = (int)answer.StatusCode;
        foreach (var header in answer.Headers.Concat(answer.Content.Headers))
        {
            if (header.Key is not ("Transfer-Encoding" or "Content-Length" or "Connection" or "Keep-Alive" or "Date" or "Server"))
            {
                context.Response.Headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        if (request.HttpMethod != "HEAD")
        {
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }

        context.Response.Close();
    }

    private async Task PutReplacementAsync(HttpListenerRequest request)
    {
        if (Interlocked.Exchange(ref _replacement, null) is not { } replacement)
        {
            return;
        }

        using var other = new HttpRequestMessage(HttpMethod.Put, _target + request.RawUrl) { Content = new ByteArrayContent(replacement) };
        other.Headers.TryAddWithoutValidation("Authorization", request.Headers["Authorization"]);
        other.Headers.TryAddWithoutValidation("X-OC-Mtime", "1000000000"); // in 2001
        using var put = await _http.SendAsync(other).ConfigureAwait(false);
        put.EnsureSuccessStatusCode();
    }

    public void Dispose()
    {
        Release();
        foreach (var hold in _holdsByPath.Values)
        {
            hold.Release();
        }

        _listener.Close();
        _http.Dispose();
    }
}
