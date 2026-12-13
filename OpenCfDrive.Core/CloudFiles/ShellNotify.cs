using System.Runtime.InteropServices;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Tells Explorer that a folder's contents changed. Placeholders made with
/// CfCreatePlaceholders, outside a request from Windows, raise no change that
/// Explorer sees: a window open on the folder keeps showing it as it was until
/// it is refreshed (seen on Windows 11). One SHCNE_UPDATEDIR has it read the
/// folder again. Told only once the folder is fully populated: a partial one
/// would have Windows ask for its listing again.
/// </summary>
public static class ShellNotify
{
    private const int SHCNE_UPDATEDIR = 0x00001000;
    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_FLUSHNOWAIT = 0x3000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static extern void SHChangeNotifyIdList(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributesIn, out uint attributesOut);

    /// <summary>Explorer reads <paramref name="folderPath"/> again; returns without waiting for it.</summary>
    public static void FolderChanged(string folderPath) =>
        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, folderPath, IntPtr.Zero);

    /// <summary>
    /// Explorer reads the navigation pane entry ::<paramref name="clsid"/>
    /// again: its name and icon. A drive registered again under a new name
    /// keeps its entry, and Explorer, every window of it, keeps showing the
    /// old name until told so, though the registry and a fresh look have the
    /// new one (seen on Windows 11). Returns without waiting for it.
    /// </summary>
    public static void NavigationEntryChanged(string clsid)
    {
        if (SHParseDisplayName($"::{clsid}", IntPtr.Zero, out var item, 0, out _) < 0)
        {
            return;
        }

        try
        {
            SHChangeNotifyIdList(SHCNE_UPDATEITEM, SHCNF_IDLIST | SHCNF_FLUSHNOWAIT, item, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
        }
    }
}
