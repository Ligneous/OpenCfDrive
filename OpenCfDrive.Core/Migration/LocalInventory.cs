using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;

namespace OpenCfDrive.Core.Migration;

/// <summary>Read only regular files. Hold ancestors against rename while enumerating and
/// hashing. Reject all reparse tags, including hydrated placeholders, before any data read.</summary>
internal sealed class LocalInventory : IDisposable
{
    private const uint OpenReparsePoint = 0x00200000, OpenNoRecall = 0x00100000, BackupSemantics = 0x02000000;
    private const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00400000 | (FileAttributes)0x00040000;
    private readonly List<SafeFileHandle> _parents = [];
    private readonly string _path;
    private readonly Stamp _start;
    internal readonly record struct Stamp(uint Volume, ulong Id, long Size, long WriteTime, long Created);
    internal sealed record Item(string Path, bool Directory, long? Size, Stamp? Snapshot)
    {
        internal bool Busy { get; init; }
    }
    internal sealed class BusyFile : IOException { }

    public LocalInventory(string path, Stamp? expected) : this(path, expected, null) { }

    private readonly Func<SafeFileHandle, Stamp>? _boundRoot;
    private readonly int _boundIndex = -1;
    private LocalInventory(string path, Stamp? expected, Func<SafeFileHandle, Stamp>? boundRoot, string? root = null)
    {
        _boundRoot = boundRoot;
        _path = path;
        try
        {
            var chain = new Stack<string>();
            for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
                chain.Push(current.FullName);
            foreach (var parent in chain)
            {
                var handle = OpenForScan(parent, directory: true);
                _parents.Add(handle);
                if (boundRoot != null && parent == root) _boundIndex = _parents.Count - 1;
                _start = InspectParent(_parents.Count - 1);
            }
            if (boundRoot != null && _boundIndex < 0) throw new IOException();
            if (expected.HasValue && _start != expected.Value)
                throw new IOException("Directory changed.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool Safe(FileAttributes attributes) => (attributes & Unsafe) == 0;

    private Stamp InspectParent(int index) =>
        index == _boundIndex ? _boundRoot!(_parents[index]) : Inspect(_parents[index], directory: true);

    public bool Unchanged()
    {
        for (var i = 0; i < _parents.Count - 1; i++) InspectParent(i);
        return InspectParent(_parents.Count - 1) == _start;
    }

    public IEnumerable<Item> Children(string relative, CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var entry in new DirectoryInfo(_path).EnumerateFileSystemInfos("*", options))
        {
            token.ThrowIfCancellationRequested();
            yield return ReadEntry(relative, entry);
        }
    }

    internal static Item ReadEntry(string relative, FileSystemInfo entry)
    {
        var path = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
        var directory = entry is DirectoryInfo;
        Stamp? snapshot = null;
        bool busy = false;
        if (Safe(entry.Attributes) && MigrationPreflight.ValidName(entry.Name))
        {
            try
            {
                using var handle = OpenForScan(entry.FullName, directory);
                snapshot = Inspect(handle, directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                busy = e is BusyFile;
                // Preserve the name as unknown. Inaccessibility is never absence.
            }
        }
        return new Item(path, directory, directory ? null : snapshot?.Size ?? (entry as FileInfo)?.Length, snapshot) { Busy = busy };
    }

    public static bool Current(string root, Item file)
    {
        try
        {
            using var handle = OpenForScan(Path.Combine(root, file.Path), file.Directory);
            return Inspect(handle, file.Directory) == file.Snapshot;
        }
        catch (IOException) { return false; }
    }

    internal static async Task<string> HashAsync(string root, Item file, string algorithm,
        Action<int> onRead, CancellationToken token)
    {
        // Reopen the checked object, not a path that could now name something else.
        using var metadata = OpenForScan(Path.Combine(root, file.Path), directory: false);
        if (Inspect(metadata, false) != file.Snapshot)
            throw new IOException("File changed.");
        // ReOpenFile rejects OPEN_NO_RECALL. The initial open uses it and rejects
        // every offline or reparse object before this same-object reopen.
        using var handle = ReOpenFile(metadata, 0x80000000u, FileShare.Read, OpenReparsePoint);
        if (handle.IsInvalid && Marshal.GetLastPInvokeError() is 32 or 33) throw new BusyFile();
        if (handle.IsInvalid || Inspect(handle, false) != file.Snapshot)
            throw new IOException("File changed.");
        using var digest = IncrementalHash.CreateHash(new HashAlgorithmName(algorithm.ToUpperInvariant()));
        using var stream = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) break;
                digest.AppendData(buffer, 0, count);
                onRead(count);
            }
            if (stream.Position != file.Size || Inspect(handle, false) != file.Snapshot)
                throw new IOException("File changed during hashing.");
            return algorithm + ":" + Convert.ToHexStringLower(digest.GetHashAndReset());
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static SafeFileHandle OpenForScan(string path, bool directory)
    {
        // CreateFileW can reject paths the managed enumerator returned.
        // Extended paths disable Win32 normalization. Admit only canonical
        // drive paths with individually validated components, never a device
        // path, stream, relative segment or aliased name.
        if (path.Length < 260) return Open(path, directory);
        var canonical = path.Replace('/', '\\');
        if (canonical.Length >= 32763 || !char.IsAsciiLetter(canonical[0]) ||
            canonical[1] != ':' || canonical[2] != '\\' ||
            !canonical[3..].Split('\\').All(MigrationPreflight.ValidName) ||
            Path.GetFullPath(canonical) != canonical)
            throw new IOException("Ambiguous long path.");
        return Open(@"\\?\" + canonical, directory);
    }

    internal static SafeFileHandle Open(string path, bool directory)
    {
        // FILE_READ_ATTRIBUTES for inventory, GENERIC_READ only for a verified hash candidate.
        var handle = CreateFileW(path, 0x80u,
            directory ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero, FileMode.Open,
            OpenReparsePoint | OpenNoRecall | BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error is 32 or 33) throw new BusyFile();
        throw new IOException("Cannot open safely.");
    }

    internal static Stamp Inspect(SafeFileHandle handle, bool directory)
        => InspectHandle(handle, directory, false);

#if ADOPTION_FIXTURE
    internal static LocalInventory BoundRoot(string root, CloudFiles.NativeAdmission proof,
        string? directory = null, Stamp? expected = null) =>
        new(directory ?? root, expected, handle => proof.InspectRoot(root, handle), root);

    internal static LocalInventory RecoveringRoot(string root, string directory, string expectedId) =>
        new(directory, null, h =>
        {
            var stamp = InspectCloudRoot(h);
            if ($"{stamp.Volume:X8}{stamp.Id:X16}{stamp.Created:X16}" != expectedId) throw new IOException();
            return stamp;
        }, root);

    internal static Stamp InspectCloudRoot(SafeFileHandle handle) => InspectHandle(handle, true, true);

    // Only for already admitted identities. Never used by inventory discovery.
    internal static Stamp InspectResident(SafeFileHandle handle, long expectedId)
    {
        var stamp = InspectHandle(handle, false, true);
        if (expectedId == 0 || unchecked((long)stamp.Id) != expectedId) throw new IOException();
        return stamp;
    }

    // Metadata only. Callers must separately verify the admission, provider
    // identity and actual placeholder state. Never hand this stamp to a copy.
    internal static Stamp InspectOffline(SafeFileHandle handle, long expectedId)
    {
        var stamp = InspectHandle(handle, false, true, offline: true);
        if (expectedId == 0 || unchecked((long)stamp.Id) != expectedId) throw new IOException();
        return stamp;
    }
#endif

    private static Stamp InspectHandle(SafeFileHandle handle, bool directory, bool resident, bool offline = false)
    {
        const FileAttributes recall = FileAttributes.Offline | (FileAttributes)0x00400000 | (FileAttributes)0x00040000;
        if (!GetFileInformationByHandle(handle, out var info) ||
            (resident && !directory && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)) ||
            !Safe(resident ? info.Attributes & ~(FileAttributes.ReparsePoint | (offline ? recall : 0)) : info.Attributes) ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory || (!directory && info.Links != 1))
            throw new IOException("Unsafe or inaccessible item.");
        static long Time(FILETIME t) => ((long)t.dwHighDateTime << 32) | (uint)t.dwLowDateTime;
        return new Stamp(info.Volume, ((ulong)info.IdHigh << 32) | info.IdLow,
            ((long)info.SizeHigh << 32) | info.SizeLow, Time(info.Write), Time(info.Creation));
    }

    public void Dispose()
    {
        foreach (var parent in _parents) parent.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
}
