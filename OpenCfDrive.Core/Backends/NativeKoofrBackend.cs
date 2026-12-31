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
    // Retain at most four complete digest-verified small files in this session.
    // A partial response never becomes a reusable block or a version proof.
    private sealed record CachedFile(string Path, NativeMember Pin, byte[] Bytes);
    private readonly List<CachedFile> _verified = [];
    private long _cached;
    internal long BytesFromCache => Interlocked.Read(ref _cached);

    // All calls hold _leases. Each hit still needs fresh metadata evidence.
    private CachedFile? Lookup(string path, NativeMember pin) =>
        _verified.Find(f => f.Path == path && f.Pin == pin);

    // Coalesce adjacent and overlapping requests into a single complete
    // validation. Never populate a version from independent partial replies.
    private const int BlockSize = 128 * 1024;
    private const int MaxBound = 32 * 1024 * 1024;
    private sealed record VerifiedBlocks(string Path, NativeMember Pin, byte[][] Blocks)
    {
        internal MemoryStream Slice(long start, int count)
        {
            var bytes = new byte[count];
            for (var done = 0; done < count;)
            {
                var part = Blocks[(start + done) / BlockSize];
                int skip = (int)((start + done) % BlockSize);
                int n = Math.Min(count - done, part.Length - skip);
                part.AsSpan(skip, n).CopyTo(bytes.AsSpan(done));
                done += n;
            }
            return new MemoryStream(bytes, writable: false);
        }
    }
    private readonly SemaphoreSlim _fill = new(1, 1);
    private VerifiedBlocks? _large;
    private sealed record VerifiedDisk(string Path, NativeMember Pin, FileStream File, long Size);
    private readonly List<VerifiedDisk> _disk = new(2);

    // Keep the complete, exclusively opened delete-on-close file charged
    // until eviction. Ranges never copy or reopen it by name. Eviction
    // closes the old handle, so existing slices cannot follow a new pin.
    private void DropDisk(VerifiedDisk old)
    {
        if (!_disk.Remove(old)) return;
        old.File.Dispose();
        _reserved -= old.Size;
    }

    private Lease DiskLease(VerifiedDisk disk, long start, long count)
    {
        var lease = new Lease(this, new DiskSlice(disk.File, start, count), 0, disk);
        _leases.Add(lease);
        return lease;
    }

    private sealed class DiskSlice(FileStream source, long start, long count) : Stream
    {
        private long _at;
        private bool _closed;
        public override bool CanRead => !_closed && source.CanRead;
        public override bool CanSeek => CanRead;
        public override bool CanWrite => false;
        public override long Length => count;
        public override long Position { get => _at; set => Seek(value, SeekOrigin.Begin); }
        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!CanRead) throw Invalid();
            long next = checked(offset + (origin switch
            {
                SeekOrigin.Begin => 0, SeekOrigin.Current => _at, SeekOrigin.End => count, _ => throw Invalid()
            }));
            if (next < 0 || next > count) throw Invalid();
            return _at = next;
        }
        private int Limit(int length)
        {
            if (!CanRead) throw Invalid();
            return (int)Math.Min(length, count - _at);
        }
        public override int Read(byte[] buffer, int offset, int length) => Read(buffer.AsSpan(offset, length));
        public override int Read(Span<byte> buffer)
        {
            var n = Limit(buffer.Length);
            if (n == 0) return 0;
            int read = RandomAccess.Read(source.SafeFileHandle, buffer[..n], start + _at);
            if (!CanRead || read == 0) throw Invalid();
            _at += read;
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var n = Limit(buffer.Length);
            if (n == 0) return 0;
            int read = await RandomAccess.ReadAsync(source.SafeFileHandle, buffer[..n], start + _at, token).ConfigureAwait(false);
            if (!CanRead || read == 0) throw Invalid();
            _at += read;
            return read;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int length) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { _closed = true; base.Dispose(disposing); }
    }
    private long _epoch;

    internal void EvictVerified(string path)
    {
        lock (_leases)
        {
            _epoch++;
            _verified.RemoveAll(f => f.Path == path);
            if (_large?.Path == path) _large = null;
            foreach (var disk in _disk.FindAll(d => d.Path == path)) DropDisk(disk);
        }
    }

    private void Remember(string path, NativeMember pin, byte[] bytes)
    {
        _verified.RemoveAll(f => f.Path == path);
        if (_verified.Count == 4) _verified.RemoveAt(0);
        _verified.Add(new(path, pin, bytes));
    }
    private readonly SemaphoreSlim _smallRead = new(1, 1);
    private readonly SemaphoreSlim _probes = new(1);
    private readonly bool _shareProbeIdentity;
    private AuthenticationHeaderValue? _sessionAuth;
    private readonly long _scratchBudget;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Lease> _leases = [];
    private long _reserved;
    private const long MaxScratch = 512L << 20;
    internal long ReservedBytes { get { lock (_leases) return _reserved; } }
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
        Func<AuthenticationHeaderValue> credential, bool shareProbeIdentity = true, long scratchBudget = MaxScratch)
    {
        if (expected != LabScope || origin.Scheme != "https" || origin.Host != "127.0.0.1" ||
            origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            handler is not OfflineHandler && handler is not SocketsHttpHandler
            {
                UseProxy: false, UseCookies: false, AllowAutoRedirect: false, ConnectCallback: not null,
                AutomaticDecompression: DecompressionMethods.None,
                SslOptions.RemoteCertificateValidationCallback: null
            }) throw new ArgumentException("Only synthetic transports are supported.");
        if (scratchBudget is < 0 or > MaxScratch) throw new ArgumentOutOfRangeException(nameof(scratchBudget));
        _scratchBudget = scratchBudget;
        _shareProbeIdentity = shareProbeIdentity;
        if (shareProbeIdentity && handler is SocketsHttpHandler sockets)
        {
            // Never allow a continuation to reconnect under earlier identity
            // evidence, even if the HTTP handler retries a stale connection.
            var connect = sockets.ConnectCallback!;
            sockets.ConnectCallback = (context, token) =>
            {
                if (context.InitialRequestMessage.Options.TryGetValue(Continuation, out _))
                    throw Invalid();
                return connect(context, token);
            };
        }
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

    private static readonly HttpRequestOptionsKey<bool> Continuation = new("NativeProbeContinuation");

    private HttpRequestMessage Request(string target, Batch? batch = null)
    {
        var auth = _credential() ?? throw Invalid();
        // Replacing credentials requires a new backend, including new pins.
        // Reject a change between identity, metadata and content requests.
        if (Interlocked.CompareExchange(ref _sessionAuth, auth, null) is { } bound && !bound.Equals(auth))
        {
            State = ConnectionState.AccessDenied;
            _stop.Cancel();
            throw Invalid();
        }
        _stop.Token.ThrowIfCancellationRequested();
        var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = auth;
        if (batch == null) request.Headers.ConnectionClose = true;
        else batch.Bind(request);
        return request;
    }

    private async Task<byte[]> Metadata(string route, CancellationToken token, int limit = 16384, Batch? batch = null)
    {
        using var request = Request(route, batch);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (request.RequestUri?.PathAndQuery != route || request.RequestUri.GetLeftPart(UriPartial.Authority) !=
            _http.BaseAddress!.GetLeftPart(UriPartial.Authority) || request.Method != HttpMethod.Get ||
            response.RequestMessage is { } message && !ReferenceEquals(message, request)) throw Invalid();
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            State = ConnectionState.AccessDenied;
            throw Invalid();
        }
        if (batch != null && response.Headers.ConnectionClose is true) throw Invalid();
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentType?.MediaType != "application/json" ||
            headers.Contains("Content-Range") || headers.Contains("Content-Encoding") || headers.ContentLength > limit ||
            response.Headers.Contains("Link") || response.Headers.Contains("Location")) throw Invalid();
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

    private async Task<KoofrIdentity> Authenticate(CancellationToken token, Batch? batch = null)
    {
        State = ConnectionState.Unavailable;
        using var user = Document(await Metadata("/api/v2/user", token, batch: batch).ConfigureAwait(false));
        if (Text(user.RootElement, "id") != LabScope.Account) throw Invalid();
        using var mount = Document(await Metadata(Mount, token, batch: batch).ConfigureAwait(false));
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

    // Neither identity nor authority escapes a single bounded read-only
    // probe. KoofrInventory still compares both lists and every object.
    private sealed class Batch(NativeKoofrBackend owner, bool observations) : INativeMetadata
    {
        private KoofrIdentity? _identity;
        private int _requests;

        internal void Bind(HttpRequestMessage request)
        {
            if (++_requests > 134) throw Invalid();
            if (_requests > 1) request.Options.Set(Continuation, true);
        }

        internal async Task VerifyAsync(CancellationToken token) =>
            _identity = await owner.Authenticate(token, this).ConfigureAwait(false);

        public async Task<NativeListing> NativeAsync(string directory, CancellationToken token)
        {
            if (_identity == null) await VerifyAsync(token).ConfigureAwait(false);
            return await owner.ListMembers(directory, _identity!, this, token).ConfigureAwait(false);
        }

        public Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token) =>
            owner.ReadInfo(query, _identity ?? throw Invalid(), this, token, observations);
    }

    internal Task<ObjectProbe> ProbeAsync(string directory, IReadOnlyList<string> selection, CancellationToken token) =>
        ProbeCore(directory, selection, token, false);

    // Only the bounded, bracketed observation route accepts an omitted wire path.
    // It cannot pin a version for content access or grant adoption approval.
    internal Task<ObjectProbe> ObserveObjectsAsync(string directory, IReadOnlyList<string> selection, CancellationToken token) =>
        ProbeCore(directory, selection, token, true);

    private async Task<ObjectProbe> ProbeCore(string directory, IReadOnlyList<string> selection, CancellationToken token, bool observations)
    {
        if (!_shareProbeIdentity && observations) throw Invalid();
        if (!_shareProbeIdentity)
            return await _inventory.ProbeAsync(directory, selection, token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        await _probes.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            var session = new Batch(this, observations);
            var result = await new KoofrInventory(LabScope, session)
                .ProbeAsync(directory, selection, deadline.Token, observations).ConfigureAwait(false);
            await session.VerifyAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (State != ConnectionState.AccessDenied) State = ConnectionState.Unavailable;
            throw;
        }
        finally { _probes.Release(); }
    }

    public Task<NativeListing> NativeAsync(string directory, CancellationToken token) =>
        ListMembers(directory, null, null, token);

    private async Task<NativeListing> ListMembers(string directory, KoofrIdentity? identity, Batch? batch, CancellationToken token)
    {
        var target = Mount + "/files/list" + Query(directory);
        identity ??= await Authenticate(token).ConfigureAwait(false);
        using var doc = Document(await Metadata(target, token, 32 << 20, batch).ConfigureAwait(false));
        var files = Field(doc.RootElement, "files", JsonValueKind.Array);
        if (doc.RootElement.GetPropertyCount() != 1 || files.GetArrayLength() > MigrationPreflight.DirectoryLimit)
            throw Invalid();
        var parent = LabScope.Root + (directory.Length == 0 ? "" : "/" + directory);
        var rows = new List<NativeMember>(files.GetArrayLength());
        foreach (var row in files.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Any(KoofrInventory.Aliased)) throw Invalid();
            var name = Text(row, "name");
            var dir = Text(row, "type") switch { "file" => false, "dir" => true, _ => throw Invalid() };
            if (row.TryGetProperty("path", out _) && Text(row, "path") != parent + "/" + name) throw Invalid();
            rows.Add(new(parent, name, dir, dir ? null : Number(row, "size"),
                dir ? null : Text(row, "hash"), Number(row, "modified"),
                KoofrInventory.Hint(row, "id"), KoofrInventory.Hint(row, "version")));
        }
        return new(identity, parent, rows, true);
    }

    public Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token) =>
        ReadInfo(query, null, null, token);

    private async Task<KoofrObject> ReadInfo(InfoQuery query, KoofrIdentity? identity, Batch? batch, CancellationToken token,
        bool observations = false)
    {
        var relative = query.RelativePath;
        var target = Mount + "/files/info" + Query(relative);
        if (relative.Length == 0 || target != query.RequestTarget) throw Invalid();
        identity ??= await Authenticate(token).ConfigureAwait(false);
        var item = KoofrInventory.ParseInfo(await Metadata(target, token, batch: batch).ConfigureAwait(false), observations);
        if (item.Name != relative[(relative.LastIndexOf('/') + 1)..] ||
            item.Parent != null && item.Parent + "/" + item.Name != LabScope.Root + "/" + relative) throw Invalid();
        return new(identity, ObjectSource.IndependentInfo, item, query);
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

    // The old path-based pins stay immutable. A reviewed replacement gets
    // its own reader. Attaching it to a refreshed placeholder is a separate
    // decision that must retire prior callbacks first.
    internal async Task<IRangeSource> BindVersionAsync(CloudItem expected, CancellationToken token)
    {
        var path = expected.Path;
        var slash = path.LastIndexOf('/');
        var folder = slash >= 0 ? path[..slash] : "";
        var probe = await ProbeAsync(folder, [path], token).ConfigureAwait(false);
        var item = probe.Observed.Items.Single(row => row.Path == path);
        if (item.IsDirectory || expected.IsDirectory || expected.Size != item.Size ||
            expected.Name != item.Name || expected.Hash != item.Hash || expected.ModifiedTime != item.ModifiedTime)
            throw Invalid();
        return new BoundReader(this, path, probe.Returned[path]);
    }

    private sealed class BoundReader(NativeKoofrBackend owner, string bound, NativeMember pin) : IRangeSource
    {
        public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
            path == bound ? owner.ReadRange(path, pin, offset, length, cancellationToken, bound: true) : throw Invalid();
    }

    private async Task VerifyVersion(string path, NativeMember pin, CancellationToken token)
    {
        var actual = await InfoAsync(new(path, Mount + "/files/info" + Query(path)), token).ConfigureAwait(false);
        if (actual.Member != pin)
        {
            EvictVerified(path);
            State = ConnectionState.EvidenceChanged;
            throw Invalid();
        }
    }

    // Random-access adapter for clients that read past EOF. CFAPI still
    // requires the exact, non-clipped OpenRangeAsync contract below.
    internal async Task<int> ReadAtAsync(string path, long offset, Memory<byte> destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _stop.Token.ThrowIfCancellationRequested();
        if (!_pins.TryGetValue(path, out var pin) || pin.Directory || pin.Size is not long size || offset < 0)
            throw Invalid();
        if (offset >= size || destination.IsEmpty) return 0;
        int length = (int)Math.Min(Math.Min(size - offset, destination.Length), 1024 * 1024);
        bool small = size <= Math.Min(_scratchBudget, 256 * 1024);
        if (small) await _smallRead.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CachedFile? cached;
            lock (_leases) cached = small ? Lookup(path, pin) : null;
            if (cached != null)
            {
                await VerifyVersion(path, pin, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_leases)
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    cached.Bytes.AsMemory((int)offset, length).CopyTo(destination);
                    Interlocked.Add(ref _cached, length);
                }
                return length;
            }
            await using var stream = await ReadRange(path, pin, offset, length, token).ConfigureAwait(false);
            var buffer = new byte[length];
            await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_leases)
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (small && length == size) Remember(path, pin, buffer);
                buffer.AsMemory().CopyTo(destination);
            }
            return length;
        }
        catch
        {
            if (small) lock (_leases) _verified.RemoveAll(f => f.Path == path);
            throw;
        }
        finally { if (small) _smallRead.Release(); }
    }

    // Hold a verified range on a private scratch handle until both the wire
    // length and the second FilesInfo agree. Never expose a partial receipt.
    public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
        _pins.TryGetValue(path, out var pin) ? ReadRange(path, pin, offset, length, cancellationToken) : throw Invalid();

    private async Task<Stream> ReadRange(string path, NativeMember pin, long offset, long length, CancellationToken cancellationToken, bool bound = false)
    {
        if (pin.Size is not long size || offset < 0 || length < 0 || length == 0 && size != 0 ||
            length > size || offset > size - length || length > _scratchBudget) throw Invalid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await _reads.WaitAsync(token).ConfigureAwait(false);
        bool reserved = false, handedOff = false, filling = false;
        long requested = length, start = offset, epoch;
        bool blocks = bound && size > 256 * 1024;
        bool disk = bound && size > MaxBound;
        try
        {
            lock (_leases) epoch = _epoch;
            if (bound)
            {
                if (size > _scratchBudget) throw Invalid();
                await _fill.WaitAsync(token).ConfigureAwait(false);
                filling = true;
            }
            await VerifyVersion(path, pin, token).ConfigureAwait(false);
            if (size == 0)
            {
                if (!string.Equals(pin.Md5, Convert.ToHexString(MD5.HashData([])), StringComparison.OrdinalIgnoreCase))
                    throw Invalid();
                return Stream.Null;
            }
            var temp = Path.GetTempPath();
            lock (_leases)
            {
                if (epoch != _epoch) throw Invalid();
                if (disk && _disk.Find(d => d.Path == path && d.Pin == pin) is { } pinned)
                {
                    token.ThrowIfCancellationRequested();
                    var slice = DiskLease(pinned, start, requested);
                    Interlocked.Add(ref _cached, requested);
                    handedOff = true;
                    return slice;
                }
                var warm = blocks && _large?.Path == path && _large.Pin == pin;
                if (bound && !warm && Lookup(path, pin) == null) { offset = 0; length = size; }
                // Do not close a handle in use by a different reader to make space.
                foreach (var idle in _disk.ToArray())
                {
                    if (length <= _scratchBudget - _reserved && (!disk || _disk.Count < 2)) break;
                    if (!_leases.Any(l => ReferenceEquals(l.Backing, idle))) DropDisk(idle);
                }
                if (length > _scratchBudget - _reserved ||
                    new DriveInfo(Path.GetPathRoot(temp)!).AvailableFreeSpace < length + _reserved + (64L << 20))
                    throw Invalid();
                _reserved += length;
                reserved = true;
                if (warm)
                {
                    token.ThrowIfCancellationRequested();
                    var ready = new Lease(this, _large!.Slice(start, (int)requested), requested);
                    _leases.Add(ready);
                    Interlocked.Add(ref _cached, requested);
                    handedOff = true;
                    return ready;
                }
                if (bound && Lookup(path, pin) is { } hit)
                {
                    token.ThrowIfCancellationRequested();
                    var slice = new MemoryStream(hit.Bytes, (int)offset, (int)length, writable:false, publiclyVisible:false);
                    var lease = new Lease(this, slice, length);
                    _leases.Add(lease);
                    Interlocked.Add(ref _cached, length);
                    handedOff = true;
                    return lease;
                }
            }
            using var request = Request("/content" + Mount + "/files/get" + Query(path));
            var last = offset + length - 1;
            request.Headers.Range = new RangeHeaderValue(offset, last);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                State = ConnectionState.AccessDenied;
                throw Invalid();
            }
            var h = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent || h.ContentRange is not { Unit: "bytes" } range ||
                range.From != offset || range.To != last || range.Length != size || h.ContentLength != length ||
                h.GetValues("Content-Range").Count() != 1 || h.GetValues("Content-Length").Count() != 1 ||
                h.Contains("Content-Encoding") || response.Headers.Contains("Location") || response.Headers.Contains("Link") ||
                response.Headers.TransferEncoding.Count != 0 ||
                h.ContentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true) throw Invalid();
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var output = new FileStream(Path.Combine(temp, Path.GetRandomFileName()), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                BufferSize = 65536, PreallocationSize = length,
                Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
            });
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
                await VerifyVersion(path, pin, token).ConfigureAwait(false);
                output.Position = 0;
                if (disk)
                {
                    lock (_leases)
                    {
                        token.ThrowIfCancellationRequested();
                        if (epoch != _epoch || _disk.Count >= 2) throw Invalid();
                        var verified = new VerifiedDisk(path, pin, output, size);
                        var result = DiskLease(verified, start, requested);
                        _disk.Add(verified);
                        handedOff = true;
                        return result;
                    }
                }
                if (blocks)
                {
                    var parts = new byte[(size + BlockSize - 1) / BlockSize][];
                    for (int i = 0; i < parts.Length; i++)
                    {
                        parts[i] = new byte[Math.Min(BlockSize, size - (long)i * BlockSize)];
                        await output.ReadExactlyAsync(parts[i], token).ConfigureAwait(false);
                    }
                    output.Dispose();
                    var version = new VerifiedBlocks(path, pin, parts);
                    var slice = version.Slice(start, (int)requested);
                    lock (_leases)
                    {
                        token.ThrowIfCancellationRequested();
                        if (epoch != _epoch) throw Invalid();
                        _large = version;
                        var result = new Lease(this, slice, requested);
                        _leases.Add(result);
                        _reserved -= length - requested;
                        handedOff = true;
                        return result;
                    }
                }
                byte[]? complete = null;
                if (bound && length == size && length <= 256 * 1024)
                {
                    complete = new byte[(int)length];
                    await output.ReadExactlyAsync(complete, token).ConfigureAwait(false);
                    output.Position = 0;
                }
                lock (_leases)
                {
                    token.ThrowIfCancellationRequested();
                    if (epoch != _epoch) throw Invalid();
                    if (complete != null)
                    {
                        Remember(path, pin, complete);
                        output.Dispose();
                        var slice = new MemoryStream(complete, (int)start, (int)requested, writable:false, publiclyVisible:false);
                        var result = new Lease(this, slice, requested);
                        _leases.Add(result);
                        _reserved -= length - requested;
                        handedOff = true;
                        return result;
                    }
                    var lease = new Lease(this, output, length);
                    _leases.Add(lease);
                    handedOff = true;
                    return lease;
                }
            }
            catch { output.Dispose(); throw; }
        }
        finally
        {
            if (filling) _fill.Release();
            if (!handedOff)
            {
                if (reserved) lock (_leases) _reserved -= length;
                _reads.Release();
            }
        }
    }

    // Keep both limits until the reader actually leaves the caller's hands.
    private sealed class Lease(NativeKoofrBackend owner, Stream file, long length, VerifiedDisk? disk = null) : Stream
    {
        internal VerifiedDisk? Backing { get; } = disk;
        public override bool CanRead => file.CanRead;
        public override bool CanSeek => file.CanSeek;
        public override bool CanWrite => false;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => file.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => file.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            file.ReadAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                file.Dispose();
                lock (owner._leases)
                {
                    if (owner._leases.Remove(this))
                    {
                        owner._reserved -= length;
                        owner._reads.Release();
                    }
                }
            }
            base.Dispose(disposing);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _http.Dispose();
        Lease[] open;
        lock (_leases)
        {
            _verified.Clear();
            _large = null;
            foreach (var disk in _disk.ToArray()) DropDisk(disk);
            open = [.. _leases];
        }
        foreach (var lease in open) lease.Dispose();
    }
}
