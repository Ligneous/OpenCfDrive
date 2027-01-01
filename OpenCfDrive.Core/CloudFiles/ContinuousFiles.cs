#if ADOPTION_FIXTURE
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Migration;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenCfDrive.Core.CloudFiles;

// Each side of the desktop experiment is an ordinary generated folder.
// Hold the roots and each relevant chain of parents against replacement.
// Never follow a reparse point, hydrate a placeholder or copy a hard link.
internal sealed class ContinuousFiles : IDisposable
{
    internal sealed class PlaceholderReplacedException : IOException { }
    internal sealed class RetentionLimit : IOException { }

    internal const int MaxEntries = 2048;
    private const long MiB = 1024 * 1024;
    internal const long MaxBytes = 256 * MiB;
    internal sealed record Node(LocalInventory.Stamp Stamp, string? Hash)
    {
        internal const string Deferred = "offline";
        public bool Directory => Hash == null;
        public long Size => Directory ? 0 : Stamp.Size;
        public bool SameBytes(Node other) => Hash != Deferred && Hash == other.Hash && Size == other.Size;
        internal static Node Folder(LocalInventory.Stamp stamp) => new(stamp with { WriteTime = 0, Size = 0 }, null);
    }

    private readonly List<SafeFileHandle> _handles = [];
    internal string Local { get; }
    internal string Remote { get; }
    private string Vault { get; }
    public string Binding { get; }

    private readonly NativeAdmission? _admitted;
    public ContinuousFiles(string parent, bool initialize, NativeAdmission? admitted = null)
    {
        _admitted = admitted;
        Local = admitted?.Root ?? Path.Combine(parent, "LabLocal");
        Remote = Path.Combine(parent, admitted?.Selective == true ? "Cloud" : "LabRemote");
        Vault = Path.Combine(parent, "LabVault");
        using var safe = new LocalInventory(parent, null);
        try
        {
            var binding = new List<string>();
            foreach (var folder in new[] { Local, Remote, Vault })
            {
                bool create = initialize && (admitted == null || folder == Vault);
                if (create && !CreateDirectoryW(folder, IntPtr.Zero) &&
                    !(admitted?.Selective == true && folder == Vault && Directory.Exists(folder))) throw new IOException();
                var handle = LocalInventory.Open(folder, true);
                _handles.Add(handle);
                var stamp = admitted != null && folder == Local
                    ? LocalInventory.InspectCloudRoot(handle) : LocalInventory.Inspect(handle, true);
                if (stamp.Id == 0 || create && Directory.EnumerateFileSystemEntries(folder).Any())
                    throw new IOException();
                binding.Add($"{stamp.Volume:x}-{stamp.Id:x}-{stamp.Created:x}");
            }
            Binding = string.Join("/", binding);
        }
        catch { Dispose(); throw; }
    }

    // A separately approved pair of empty directories. The original
    // selection, including its exclusions, never expands by path inference.
    private const string AreaKey = "selection-new-area";
    private sealed record Area(string Name, Node Left, Node Right, string Approval);
    private Area? _area;
    internal string? NewArea => _area?.Name;
    internal bool InsideArea(string path) => _area is { } a &&
        path.StartsWith(a.Name + "/", StringComparison.Ordinal);

    internal void BindArea(Storage.SqliteMetadataStore store, bool create)
    {
        if (_admitted is not { Selective:true, Initial:false } || _area != null) throw new IOException();
        var text = store.GetConfig(AreaKey);
        if (!create && text == "") return;
        var active = store.GetConfig("SelectionActive");
        if (active == "" || create && (text != "" || store.PendingHold() != null ||
            store.Continuous(Binding, false).Queue.Count != 0)) throw new IOException();
        var prior = create ? null : System.Text.Json.JsonSerializer.Deserialize<Area>(text) ?? throw new IOException();
        var name = prior?.Name ?? "Exchange-" + Guid.NewGuid().ToString("N");
        if (name == null || name.Length != 41 || !name.StartsWith("Exchange-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[9..], "N", out _) || _admitted.AliasOfSelection(name))
            throw new IOException();

        Node Pin(string root)
        {
            var path = Full(root, name);
            if (create) NewFolder(path);
            var handle = LocalInventory.Open(path, true);
            _handles.Add(handle);
            var stamp = LocalInventory.Inspect(handle, true);
            if (stamp.Id == 0 || stamp.Created <= 0 || create && Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException();
            return Node.Folder(stamp);
        }
        var left = Pin(Local);
        var right = Pin(Remote);
        var approved = new Area(name, left, right, Storage.SqliteMetadataStore.Evidence(
            new { active, Binding, name, left, right, store.ExpectedGeneration }));
        var value = System.Text.Json.JsonSerializer.Serialize(approved);
        if (create ? !store.BindEvidence(AreaKey, value) : prior != approved || text != value)
            throw new IOException();
        _area = approved;
    }

    internal Dictionary<string, Node> Original(Dictionary<string, Node> tree) => _area == null ? tree :
        tree.Where(e => e.Key != NewArea && !InsideArea(e.Key)).ToDictionary(e => e.Key, e => e.Value, tree.Comparer);

    internal (int Slots, long Bytes)? Headroom { get; private set; }

    internal void Check(int reserveEntries = 0, long reserveBytes = 0)
    {
        Headroom = null;
        for (int i = 0; i < _handles.Count; i++)
            if (i == 0 && _admitted != null) _admitted.InspectRoot(Local, _handles[i]);
            else LocalInventory.Inspect(_handles[i], true);
        long retained = reserveBytes;
        int count = reserveEntries;
        if (count < 0 || retained < 0) throw new ArgumentOutOfRangeException();
        if (count > 4096 || retained > 512 * MiB) throw new RetentionLimit();
        using var vault = new LocalInventory(Vault, null);
        foreach (var file in vault.Children("", default))
        {
            if (file.Snapshot == null || file.Size == null) throw new IOException();
            if (++count > 4096 || (retained = checked(retained + file.Size.Value)) > 512 * MiB)
                throw new RetentionLimit();
        }
        Headroom = (4096 - count, 512 * MiB - retained);
    }

    internal async Task<Dictionary<string, Node>> Snapshot(string root, CancellationToken token,
        Func<string, LocalInventory.Stamp, bool>? approvedSave = null)
    {
        // Retry only the read phase. Discard every partial observation and release
        // handles before waiting. Never retry a mutation or reinterpret access denied.
        for (int attempt = 0; ; attempt++)
        {
            try { return await SnapshotOnce(root, token, approvedSave); }
            catch (LocalInventory.BusyFile) when (attempt < 3)
            {
                await Task.Delay(25 << attempt, token);
            }
        }
    }

    private async Task<Dictionary<string, Node>> SnapshotOnce(string root, CancellationToken token,
        Func<string, LocalInventory.Stamp, bool>? approvedSave)
    {
        var all = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        var forms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        async Task Scan(string path, LocalInventory.Stamp? expected, int depth)
        {
            if (depth > 24) throw new IOException();
            using var folder = _admitted != null && root == Local
                ? LocalInventory.BoundRoot(root, _admitted, Path.Combine(root, path), expected)
                : new LocalInventory(Path.Combine(root, path), expected);
            foreach (var entry in folder.Children(path, token))
            {
                if (_admitted is { Selective: true } && !_admitted.InSelection(entry.Path))
                {
                    if (_admitted.AliasOfSelection(entry.Path)) throw new IOException();
                    if (_area == null) continue;
                    if (entry.Path != _area.Name && !InsideArea(entry.Path))
                    {
                        if (string.Equals(entry.Path.Normalize(), _area.Name, StringComparison.OrdinalIgnoreCase))
                            throw new IOException();
                        continue;
                    }
                    // Lock and staging files do not grant a sync operation.
                    var leaf = Path.GetFileName(entry.Path);
                    if (!entry.Directory && (leaf.StartsWith("~$", StringComparison.Ordinal) ||
                        leaf.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))) continue;
                    // Old objects moved into the new directory need review.
                    var boundary = root == Local ? _area.Left : _area.Right;
                    if (entry.Snapshot is not { } seen || seen.Created < boundary.Stamp.Created ||
                        entry.Path == _area.Name && (!entry.Directory || Node.Folder(seen) != boundary))
                        throw new IOException();
                }
                if (entry.Busy) throw new LocalInventory.BusyFile();
                if (_admitted != null && root == Local && _admitted.Contains(entry.Path) &&
                    !(entry.Snapshot is { } ordinary && !entry.Directory && approvedSave?.Invoke(entry.Path, ordinary) == true))
                {
                    if (!entry.Directory && entry.Snapshot != null)
                        throw new PlaceholderReplacedException();
                    if (entry.Directory || all.Count >= MaxEntries ||
                        !forms.Add(entry.Path.Normalize())) throw new IOException();
                    var resident = await _admitted.ReadResident(entry.Path, token);
                    if (resident.Size > 128 * MiB || (bytes += resident.Size) > MaxBytes) throw new IOException();
                    all.Add(entry.Path, resident);
                    continue;
                }
                if (entry.Snapshot is not { } stamp || stamp.Id == 0 || all.Count >= MaxEntries ||
                    entry.Path.Length > 900 || !forms.Add(entry.Path.Normalize())) throw new IOException();
                if (entry.Directory)
                {
                    all.Add(entry.Path, Node.Folder(stamp));
                    await Scan(entry.Path, stamp, depth + 1);
                    continue;
                }
                if (stamp.Size < 0 || stamp.Size > 128 * MiB || (bytes += stamp.Size) > MaxBytes)
                    throw new IOException();
                var digest = await LocalInventory.HashAsync(root, entry, "sha256", _ => { }, token);
                all.Add(entry.Path, new(stamp, digest));
            }
            if (!folder.Unchanged()) throw new IOException();
        }

        await Scan("", null, 0);
        if (_admitted != null && (root == Local || _admitted.Selective))
        {
            if (_area != null && !all.ContainsKey(_area.Name)) throw new IOException();
            var original = Original(all);
            if (root == Local) _admitted.RequireAll(original);
            else if (original.Count != _admitted.SelectionCount) throw new IOException();
        }
        return all;
    }

    internal static string Full(string root, string path)
    {
        if (!path.Split('/').All(MigrationPreflight.ValidName)) throw new IOException();
        return Path.Combine(root, path.Replace('/', '\\'));
    }

    // Existing parent IDs must still match the snapshot. New directories
    // enter the map only after verified creation. A removed source subtree
    // requires independent absence starting at its first missing ancestor.
    internal LocalInventory Parent(string root, string path, Dictionary<string, Node> tree,
        out string? missing, bool allowMissing = false)
    {
        missing = null;
        var at = root;
        var relative = "";
        var parents = new List<(string Path, Node Expected)>();
        foreach (var component in path.Split('/').SkipLast(1))
        {
            relative = relative.Length == 0 ? component : relative + "/" + component;
            if (!tree.TryGetValue(relative, out var expected))
            {
                if (!allowMissing) throw new IOException();
                missing = Full(root, relative);
                break;
            }
            at = Full(root, relative);
            parents.Add((at, expected));
        }
        // Hold the whole verified chain continuously from the identity
        // checks until the dispatch has been settled. Never probe descendants
        // of a missing directory that might now contain a junction.
        var chain = _admitted != null && root == Local
            ? LocalInventory.BoundRoot(root, _admitted, at) : new LocalInventory(at, null);
        try
        {
            foreach (var parent in parents)
            {
                using var directory = LocalInventory.Open(parent.Path, true);
                if (Node.Folder(LocalInventory.Inspect(directory, true)) != parent.Expected)
                    throw new IOException();
            }
            if (missing != null) Absent(missing);
            return chain;
        }
        catch { chain.Dispose(); throw; }
    }

    internal static void Absent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException();
    }

    private const uint Read = 0x80000000, Delete = 0x10000;
    private static SafeFileHandle Open(string path, uint access, bool create = false)
    {
        var handle = CreateFileW(path, access, FileShare.Read, IntPtr.Zero,
            create ? FileMode.CreateNew : FileMode.Open, 0x02300000, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new IOException("Cannot lock lab entry.");
    }

    internal static SafeFileHandle Lock(string path, Node node, bool changing = false)
    {
        var handle = Open(path, (node.Directory ? 0x80 : Read) | (changing ? Delete : 0));
        try
        {
            var stamp = LocalInventory.Inspect(handle, node.Directory);
            if (node.Directory ? Node.Folder(stamp) != node : stamp != node.Stamp) throw new IOException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static async Task Verify(SafeFileHandle handle, Node expected, CancellationToken token)
    {
        if (expected.Directory) return;
        await Copy(handle, expected, null, _ => { }, token);
    }

    private static async Task Copy(SafeFileHandle source, Node expected, SafeFileHandle? destination,
        Action<long> progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long position = 0;
        while (position < expected.Size)
        {
            token.ThrowIfCancellationRequested();
            var count = await RandomAccess.ReadAsync(source, buffer.AsMemory(0,
                (int)Math.Min(expected.Size - position, buffer.Length)), position, token);
            if (count == 0) throw new IOException();
            hash.AppendData(buffer, 0, count);
            if (destination != null)
                await RandomAccess.WriteAsync(destination, buffer.AsMemory(0, count), position, token);
            position += count;
            progress(position);
        }
        if (RandomAccess.GetLength(source) != expected.Size ||
            "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()) != expected.Hash)
            throw new IOException();
    }

    internal async Task<SafeFileHandle> Stage(SafeFileHandle source, Node expected, Action<long> progress,
        CancellationToken token)
    {
        var path = Path.Combine(Vault, $"{Guid.NewGuid():N}.part");
        var staged = Open(path, Read | 0x40000000 | Delete, true);
        try
        {
            await Copy(source, expected, staged, progress, token);
            RandomAccess.FlushToDisk(staged);
            await Verify(staged, expected, token);
            return staged;
        }
        catch
        {
            // Only the temporary object on the originally created handle.
            // A refused cleanup leaves a bounded, non-dispatched .part.
            DropUnpublished(staged);
            staged.Dispose();
            throw;
        }
    }

    internal static void DropUnpublished(SafeFileHandle file) =>
        SetFileInformationByHandle(file, 4, [1, 0, 0, 0], 4);

    internal void Retain(SafeFileHandle handle, string operation)
    {
        if (!Guid.TryParseExact(operation, "N", out var id) || id.ToString("N") != operation)
            throw new IOException();
        Rename(handle, Path.Combine(Vault, operation + ".saved"));
    }

    internal static void Rename(SafeFileHandle handle, string destination)
    {
        // FILE_RENAME_INFO with ReplaceIfExists = FALSE. Never move by a
        // stale source name, follow links, or replace an unexpected arrival.
        var name = Encoding.Unicode.GetBytes(destination);
        var info = new byte[IntPtr.Size * 2 + 4 + name.Length + 8];
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(IntPtr.Size * 2), name.Length);
        name.CopyTo(info, IntPtr.Size * 2 + 4);
        if (!SetFileInformationByHandle(handle, 3, info, (uint)info.Length)) throw new IOException();
    }

    internal static void NewFolder(string path)
    {
        if (!CreateDirectoryW(path, IntPtr.Zero)) throw new IOException();
    }

    internal static void RemoveEmpty(SafeFileHandle folder)
    {
        // A separate emptiness check followed by a rename to the vault
        // could move an intervening child. Ask the file system to remove
        // precisely this empty directory; a populated one must fail.
        LocalInventory.Inspect(folder, true);
        if (!SetFileInformationByHandle(folder, 4, [1, 0, 0, 0], 4)) throw new IOException();
        folder.Dispose();
    }

    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string name, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, byte[] data, uint size);
}
#endif
