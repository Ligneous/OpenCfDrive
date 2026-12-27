using System.Security.Cryptography;
using System.Text;
using System.Net.Http;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace PreflightPreview;

internal enum Library { WorkingCopy, Archive }
internal enum Folder { Documents, MissingPage, LargeCatalog, Observed, Ready, Koofr, Native }

/// <summary>The preview accepts only fixture IDs. Neither paths nor endpoints come from the UI.</summary>
internal static class Samples
{
    public static async Task<PreflightReport> ScanAsync(Library library, Folder folder,
        IProgress<ScanProgress>? progress, CancellationToken token, Action<PreflightRow>? append = null)
    {
        if (!Enum.IsDefined(library) || !Enum.IsDefined(folder) || folder is Folder.Koofr or Folder.Native) throw new ArgumentOutOfRangeException();
        var root = Directory.CreateTempSubdirectory("inventory-sample-");
        var files = new List<string>();
        void Add(string name, string text)
        {
            var path = Path.Combine(root.FullName, name);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            files.Add(path);
            stream.Write(Encoding.UTF8.GetBytes(text));
        }

        try
        {
            Add("Guide.txt", "first edition");
            Add("Draft.txt", library == Library.WorkingCopy ? "new" : "old");
            Add("Notes.txt", "local");
            Add("Cover.txt", "unknown");
            Add("Index.txt", "title");
            return await MigrationPreflight.ScanAsync(root.FullName, new Catalog(folder),
                onRow: append, progress: progress, cancellationToken: token).ConfigureAwait(false);
        }
        finally
        {
            // Never walk the tree during cleanup. Leave unexpected entries alone.
            root.Refresh();
            if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            foreach (var path in files) File.Delete(path);
            root.Delete(recursive: false);
        }
    }

    internal static string SampleName(int i) =>
        i == 0 ? new string('a', 168) + "-résumé.txt" : $"Sample-{i:D3}.txt";

    internal sealed class Catalog(Folder folder) : IRemoteInventory
    {
        private static CloudItem Item(string name, string text, bool digest = true)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return new CloudItem
            {
                Name = name, Path = name, Size = bytes.Length,
                Hash = digest ? "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)) : null
            };
        }

        public Task<InventoryListing> ListAsync(string directory, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (directory == "")
            {
                if (folder == Folder.Ready)
                    return Task.FromResult(new InventoryListing(Enumerable.Range(0, 130)
                        .Select(i => Item(SampleName(i), $"sample-{i}")).ToArray(), true));
                var items = new List<CloudItem>
                {
                    Item("Guide.txt", "first edition"), Item("Draft.txt", "old"),
                    Item("Cover.txt", "unknown", false), Item("index.txt", "title"),
                    Item("Schedule.txt", "remote")
                };
                if (folder == Folder.Observed)
                    return Task.FromResult(new InventoryListing(items, false, ObservationOnly: true, TrustedObservations: true));
                if (folder != Folder.Documents)
                {
                    var count = folder == Folder.LargeCatalog ? 100 : 1;
                    for (var i = 0; i < count; i++)
                    {
                        var name = $"Collection-{i:D3}";
                        items.Add(new CloudItem { Name = name, Path = name, IsDirectory = true });
                    }
                }
                return Task.FromResult(new InventoryListing(items, true));
            }
            if (folder != Folder.LargeCatalog)
                return Task.FromResult(new InventoryListing([], false));

            var entries = new CloudItem[1000];
            for (var i = 0; i < entries.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var name = $"Record-{i:D4}.txt";
                entries[i] = new CloudItem { Name = name, Path = directory + "/" + name, Size = 140 };
            }
            return Task.FromResult(new InventoryListing(entries, true));
        }
    }
}


// A closed-world generator for the isolated wizard and hosted native contract.
// Only these exact synthetic bytes are eligible. No caller-provided manifest.
internal sealed class KoofrSample : IKoofrMetadata, IRemoteInventory
{
    private static readonly KoofrScope Scope = new("fixture", "primary", "/sample/catalog", "koofr");
    private static readonly KoofrIdentity Identity = new(Scope, Scope.Account, "device", "hosted", true, false, true, true);
    internal static readonly DateTimeOffset Time = DateTimeOffset.FromUnixTimeMilliseconds(1700000000123);
    internal static (string Name, string Text)[] Payloads() =>
        [("empty", ""), ("original", "fixture-a"), ("résumé.txt", "example")];

    private readonly IRemoteInventory? _mapping;
    private readonly KoofrInventory _inventory;
    internal string Binding => _inventory.Binding;

    private readonly Func<InfoQuery, CancellationToken, Task<NativeMember>>? _lookup;

    internal KoofrSample(IRemoteInventory? mapping = null, Func<InfoQuery, CancellationToken, Task<NativeMember>>? lookup = null)
    {
        _mapping = mapping;
        _lookup = lookup;
        _inventory = new(Scope, this);
    }

    private static NativeMember Member((string Name, string Text) item)
    {
        var bytes = Encoding.UTF8.GetBytes(item.Text);
        return new(Scope.Root, item.Name, false, bytes.Length, Convert.ToHexStringLower(MD5.HashData(bytes)),
            Time.ToUnixTimeMilliseconds());
    }

    public Task<NativeListing> NativeAsync(string directory, CancellationToken token) =>
        Task.FromResult(new NativeListing(Identity, Scope.Root, Payloads().Select(Member).ToArray(), true));

    public async Task<MappedListing> MappingAsync(string directory, CancellationToken token)
    {
        if (_mapping != null)
        {
            var result = await _mapping.ListAsync(directory, token);
            if (!result.Complete || result.ObservationOnly || result.LimitReached) throw new IOException();
            return new(Binding, directory, result.Items);
        }
        var list = Payloads().Select(Member).Select(m => new
        {
            Path = m.Name, m.Name, IsDir = false, m.Size, Hashes = new { md5 = m.Md5 }, ModTime = Time
        });
        return MappedListing.Decode(Binding, directory, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { list }));
    }

    public async Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token)
    {
        var member = _lookup == null
            ? Member(Payloads().Single(p => p.Name == query.RelativePath))
            : await _lookup(query, token);
        return new(Identity, ObjectSource.IndependentInfo, member);
    }

    public async Task<InventoryListing> ListAsync(string directory, CancellationToken token)
    {
        if (directory != "") throw new IOException();
        var keys = Payloads().Select(p => p.Name).ToArray();
        var evidence = await _inventory.ProbeAsync(directory, keys, token);
        if (!keys.SequenceEqual(evidence.CheckedPaths) || evidence.Observed.Items.Count != keys.Length)
            throw new IOException();
        return new(evidence.Observed.Items, true);
    }
}

// Only the closed, independently seeded lab catalog may assert completeness.
// The native backend itself continues to expose observational listings.
internal sealed class NativeSample : IRemoteInventory, IDisposable
{
    internal static byte[] Body(string text) =>
#if LIBRARY_LAB
        Convert.FromBase64String(text);
    internal static CloudItem[]? Selection;
#else
        Encoding.UTF8.GetBytes(text);
#endif
    internal static string Primary =>
#if LIBRARY_LAB
        Payloads()[0].Name;
#else
        "original";
#endif
    internal static Func<string, DateTimeOffset> ObservedTime = _ => KoofrSample.Time;
#if LIVE_LAB
    internal static Func<string, byte[], CancellationToken, Task<byte[]>>? Download;
#endif
    private readonly NativeKoofrBackend _backend;
    internal string Binding => _backend.Identity.ScopeDigest;
    internal NativeKoofrBackend Backend => _backend;
    internal static (string Name, string Text)[] Payloads() =>
#if LIBRARY_LAB
        OpenCfDrive.App.LiveLibrary.Seeds;
#elif READ_ONLY_VISIT
        [("empty", ""), ("original", new string('v', 98327)), ("résumé.txt", "example")];
#else
        [("empty", ""), ("original", new string('x', 65536)), ("résumé.txt", "example")];
#endif

    internal NativeSample(NativeKoofrBackend? backend = null) =>
        _backend = backend ?? new(new Offline(), new Uri("https://127.0.0.1/"),
            NativeKoofrBackend.LabScope, () => new("Basic", "bGFiOmxhYg=="));

    public async Task<InventoryListing> ListAsync(string directory, CancellationToken token)
    {
#if LIBRARY_LAB
        if (Selection is { } bound)
        {
            token.ThrowIfCancellationRequested();
            // Complete only for the explicitly reviewed, closed subset.
            var prefix = directory.Length == 0 ? "" : directory + "/";
            if (prefix != "" && !bound.Any(x => x.IsDirectory && x.Path == directory)) throw new IOException();
            return new(bound.Where(x => x.Path == prefix + x.Name).ToArray(), true);
        }
#endif
        if (directory != "") throw new IOException();
        var expected = Payloads();
        var keys = expected.Select(p => p.Name).ToArray();
        var result = await _backend.ProbeAsync("", keys, token);
        if (!keys.SequenceEqual(result.CheckedPaths) || result.Observed.Items.Count != expected.Length)
            throw new IOException();
        foreach (var (name, text) in expected)
        {
            var data = Body(text);
            var match = result.Observed.Items.Single(i => i.Path == name);
            if (match.IsDirectory || match.Name != name || match.Size != data.Length ||
                match.ModifiedTime != ObservedTime(name) ||
                match.Hash != "md5:" + Convert.ToHexStringLower(MD5.HashData(data))) throw new IOException();
        }
        return new(result.Observed.Items, true);
    }

    internal async Task CheckRangeAsync(CancellationToken token)
    {
        var path = Primary;
        var bytes = Body(Payloads().Single(p => p.Name == path).Text);
        var item = await _backend.StatAsync(path, token);
        if (item.Size != bytes.Length || item.ModifiedTime != ObservedTime(path) ||
            item.Hash != "md5:" + Convert.ToHexStringLower(MD5.HashData(bytes))) throw new IOException();
        var count = _backend.BytesReceived;
        var page = new byte[4096];
        if (await _backend.ReadAtAsync(path, 123, page, token) != page.Length) throw new IOException();
        if (_backend.BytesReceived - count != page.Length || !page.AsSpan().SequenceEqual(bytes.AsSpan(123, page.Length)))
            throw new IOException();
    }

    public void Dispose() => _backend.Dispose();

    internal static NativeKoofrBackend Revision(string data, DateTimeOffset version) =>
        new(new Offline(data, version), new Uri("https://127.0.0.1/"),
            NativeKoofrBackend.LabScope, () => new("Basic", "bGFiOmxhYg=="));

    private sealed class Offline(string? replacement = null, DateTimeOffset? version = null) : NativeKoofrBackend.OfflineHandler
    {
        private readonly Dictionary<string, (byte[] Body, string Md5)> _payloads = Payloads().ToDictionary(
            p => p.Name, p =>
            {
                var bytes = p.Name == Primary && replacement != null ? Encoding.UTF8.GetBytes(replacement) : Body(p.Text);
                return (bytes, Convert.ToHexStringLower(MD5.HashData(bytes)));
            });

        private static async Task<HttpResponseMessage> Slice(string name, byte[] file, long from, long to,
            CancellationToken token)
        {
#if LIVE_LAB
            file = await (Download ?? throw new IOException())(name, file, token);
#else
            await Task.CompletedTask;
#endif
            var block = new ByteArrayContent(file, (int)from, (int)(to - from + 1));
            block.Headers.ContentRange = new(from, to, file.Length);
            return new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = block };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            const string mount = "/api/v2/mounts/native";
            const string root = "/sample/catalog";
            var files = _payloads.Select(p => new
            {
                name = Path.GetFileName(p.Key), path = root + "/" + p.Key, type = "file",
                modified = (p.Key == Primary ? version ?? ObservedTime(p.Key) : ObservedTime(p.Key)).ToUnixTimeMilliseconds(),
                size = p.Value.Body.Length,
                hash = p.Value.Md5
            }).ToArray();
            if (request.Method != HttpMethod.Get) throw new IOException();
            if (request.RequestUri!.PathAndQuery.StartsWith("/content/", StringComparison.Ordinal) &&
                request.Headers.Range is { Unit: "bytes", Ranges.Count: 1 } range &&
                range.Ranges.Single() is { From: long from, To: long to } && from >= 0 && from <= to)
            {
                var payload = _payloads.Single(p => request.RequestUri.PathAndQuery ==
                    "/content" + mount + "/files/get?path=" + Uri.EscapeDataString(root + "/" + p.Key));
                var file = payload.Value.Body;
                if (to >= file.Length) throw new IOException();
                return Slice(payload.Key, file, from, to, token);
            }
            object data = request.RequestUri.PathAndQuery switch
            {
                "/api/v2/user" => new { id = "sample" },
                mount => new { id = "native", origin = "hosted", type = "device", owner = new { id = "sample" },
                    online = true, isPrimary = true, isShared = false, permissions = new { READ = true } },
                var route when files.Any(f => route == mount + "/files/list?path=" +
                    Uri.EscapeDataString(f.path[..f.path.LastIndexOf('/')])) =>
                    new { files = files.Where(f => route == mount + "/files/list?path=" +
                        Uri.EscapeDataString(f.path[..f.path.LastIndexOf('/')])).ToArray() },
                var route => files.Single(f => route == mount + "/files/info?path=" + Uri.EscapeDataString(f.path))
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
            });
        }
    }
}
