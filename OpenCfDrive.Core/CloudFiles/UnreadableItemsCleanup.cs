using System.Runtime.InteropServices;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// TEMPORARY. Removes the items that versions before one placeholder per
/// call left unreadable (see <see cref="CloudPlaceholderService.CreatePlaceholders"/>):
/// every open of one fails with "The cloud file metadata is corrupt and
/// unreadable" (363), and nothing else can remove it. Once removed, the
/// folder's next listing makes it again, readable: its row says the server
/// has it, and a known item missing here is handed out again.
/// <para>
/// Delete this file, and its one call in <see cref="CloudSyncEngine.InitializeAsync"/>,
/// once users have moved past those versions. Nothing else uses it.
/// </para>
/// </summary>
internal static class UnreadableItemsCleanup
{
    /// <param name="Removed">How many unreadable items were removed.</param>
    /// <param name="Problems">The unreadable items left, and why.</param>
    public sealed record Result(int Removed, IReadOnlyList<string> Problems);

    /// <summary>
    /// Looks at each of <paramref name="localPaths"/> (the database's rows:
    /// every item the app made has one, so nothing is listed or walked) and
    /// removes the unreadable ones. Runs at start, before the file watcher:
    /// it would take a removal for a delete made here.
    /// <para>
    /// One is removed by opening it for delete with delete-on-close: Windows
    /// refuses the open as corrupt, but only once the file system has opened
    /// it, and closing that open deletes it. No admin rights needed. Not
    /// documented, so best effort: what is left is a problem. Windows
    /// refuses it for a folder that holds anything, and a broken folder
    /// never does: nothing can be put in one. A file whose data is on this
    /// PC, as its folder's listing says, is left as it is: the data could be
    /// an edit not sent yet. Every unreadable item seen so far was online-only.
    /// </para>
    /// <para>
    /// The lookups are what costs: 0.2 ms or more each on a placeholder. One
    /// at a time, 10,000 rows took 2 s and 50,000 took 17 s; in parallel,
    /// 0.2 s and 5 s (measured on 12 cores). So they run in parallel; the
    /// removals, few, one at a time.
    /// </para>
    /// </summary>
    public static Result Run(IEnumerable<string> localPaths, Action<string>? log, Action<string>? problem)
    {
        var removed = 0;
        var problems = new List<string>();

        var unreadable = localPaths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsParallel()
            .AsOrdered()
            .Where(IsUnreadable)
            .ToList();

        foreach (var path in unreadable)
        {
            if (ListedAttributes(path) is not { } attributes)
            {
                continue;
            }

            if ((attributes & FileAttributeDirectory) == 0 &&
                (attributes & (FileAttributeRecallOnDataAccess | FileAttributeOffline)) == 0)
            {
                problems.Add($"Windows can no longer read '{path}', and its data is on this PC, so it was left as it is.");
                continue;
            }

            var handle = CreateFileW(
                path,
                Delete | Synchronize,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagDeleteOnClose | FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            // Opened after all (a Windows that lets such an open through):
            // the close deletes it, the documented way.
            if (handle != InvalidHandleValue)
            {
                CloseHandle(handle);
            }

            if (ListedAttributes(path) is null)
            {
                removed++;
            }
            else
            {
                problems.Add($"Windows can no longer read '{path}', and it could not be removed.");
            }
        }

        if (removed > 0)
        {
            log?.Invoke($"Removed {removed} item(s) Windows could no longer read; their folders' next listing makes them again.");
        }

        foreach (var message in problems)
        {
            log?.Invoke(message);
            problem?.Invoke(message);
        }

        return new Result(removed, problems);
    }

    /// <summary>Windows fails to look it up as corrupt (363); false if it is fine or not there.</summary>
    private static bool IsUnreadable(string path) =>
        !GetFileAttributesExW(path, 0, out _) && Marshal.GetLastWin32Error() == ErrorMetadataCorrupt;

    /// <summary>
    /// The item's attributes as its folder's listing has them, which does not
    /// open the item; null if it is not there.
    /// </summary>
    private static uint? ListedAttributes(string path)
    {
        var handle = FindFirstFileExW(path, FindExInfoBasic, out var data, FindExSearchNameMatch, IntPtr.Zero, 0);
        if (handle == InvalidHandleValue)
        {
            return null;
        }

        FindClose(handle);
        return data.FileAttributes;
    }

    private const int ErrorMetadataCorrupt = 363;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeOffline = 0x00001000;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;
    private const uint Delete = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagDeleteOnClose = 0x04000000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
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
        public uint Reserved0;
        public uint Reserved1;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFileAttributesExW(string fileName, int infoLevel, out Win32FileAttributeData data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileExW(
        string fileName,
        int infoLevel,
        out Win32FindData findData,
        int searchOp,
        IntPtr searchFilter,
        int additionalFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);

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
