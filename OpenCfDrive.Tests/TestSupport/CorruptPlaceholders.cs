using System.Runtime.InteropServices;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Makes items Windows cannot read ("The cloud file metadata is corrupt and
/// unreadable", 363), as it writes them when given several in one call: once
/// one has a long identity (133 bytes or more for a file, 148 for a folder),
/// every later one with a shorter identity comes out so, while the call
/// reports success. Must run in the process connected to the sync root.
/// </summary>
internal static class CorruptPlaceholders
{
    public const string NotOnThisWindows = "This Windows writes no unreadable placeholders when given several in one call.";

    private const int ErrorMetadataCorrupt = 363;

    /// <summary>An identity long enough to break the items after it in the same call.</summary>
    public static string LongIdentity(string tail) => new string('x', 200 - tail.Length) + tail;

    /// <summary>
    /// True if Windows can no longer read the item: looking up its attributes
    /// fails with "The cloud file metadata is corrupt and unreadable".
    /// </summary>
    public static bool IsUnreadable(string path) =>
        !GetFileAttributesExW(path, 0, out _) && Marshal.GetLastWin32Error() == ErrorMetadataCorrupt;

    /// <summary>
    /// Creates <paramref name="items"/> in <paramref name="folder"/> in one
    /// CfCreatePlaceholders call, as versions before one per call did; the
    /// paths that came out unreadable.
    /// </summary>
    public static IReadOnlyList<string> CreateInOneCall(string folder, IReadOnlyList<PlaceholderEntry> items)
    {
        var pointers = new List<IntPtr>();
        try
        {
            var infos = items.Select(entry =>
            {
                var identity = CloudPlaceholderService.BuildFileIdentity(entry.FileIdentity);
                var pointer = Marshal.AllocHGlobal(identity.Length);
                pointers.Add(pointer);
                Marshal.Copy(identity, 0, pointer, identity.Length);
                return CloudPlaceholderService.BuildCreateInfo(entry, pointer, (uint)identity.Length);
            }).ToArray();
            var hr = CfApi.CfCreatePlaceholders(folder, infos, (uint)infos.Length, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out _);
            if (!CfApi.Succeeded(hr))
            {
                throw new InvalidOperationException($"CfCreatePlaceholders failed in '{folder}': 0x{hr:X8}");
            }
        }
        finally
        {
            pointers.ForEach(Marshal.FreeHGlobal);
        }

        return items
            .Select(item => Path.Combine(folder, item.RelativeName))
            .Where(IsUnreadable)
            .ToList();
    }

    /// <summary>
    /// An unreadable folder or online-only file named <paramref name="name"/>
    /// in <paramref name="folder"/>, after a folder with a long identity made
    /// in the same call (it comes out readable). False if this Windows wrote
    /// it readable.
    /// </summary>
    public static bool Make(string folder, string name, bool isDirectory)
    {
        var now = DateTimeOffset.UtcNow;
        var opener = name + "-opener";
        var broken = CreateInOneCall(folder,
        [
            new PlaceholderEntry(opener, true, 0, now, LongIdentity(opener + "/")),
            new PlaceholderEntry(name, isDirectory, isDirectory ? 0 : 5, now, name + (isDirectory ? "/" : "")),
        ]);
        return broken.Contains(Path.Combine(folder, name));
    }

    /// <summary>
    /// Removes every unreadable item under <paramref name="folder"/>: a
    /// test's leftovers, which unregistering cannot walk past. Such an item
    /// can be neither renamed nor deleted the usual way; opened for delete
    /// with delete-on-close it goes: Windows refuses the open as corrupt,
    /// but only once the file system has opened it, and that open's close
    /// deletes it. Not documented, so only for cleaning up after tests.
    /// </summary>
    public static void RemoveAll(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (!Remove(entry) && Directory.Exists(entry))
            {
                RemoveAll(entry);
            }
        }
    }

    /// <summary>
    /// Removes the item at <paramref name="path"/> if it is unreadable (see
    /// <see cref="RemoveAll"/>); false if it is not.
    /// </summary>
    public static bool Remove(string path)
    {
        if (!IsUnreadable(path))
        {
            return false;
        }

        var handle = CreateFileW(
            path,
            DELETE | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_DELETE_ON_CLOSE | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle != INVALID_HANDLE_VALUE)
        {
            CloseHandle(handle);
        }

        return true;
    }

    private const uint DELETE = 0x00010000;
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_DELETE_ON_CLOSE = 0x04000000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_FILE_ATTRIBUTE_DATA
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFileAttributesExW(string fileName, int infoLevel, out WIN32_FILE_ATTRIBUTE_DATA data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
