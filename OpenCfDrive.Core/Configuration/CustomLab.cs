using System.Diagnostics;
using Microsoft.Win32;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Windows.Storage.Provider;

namespace OpenCfDrive.Core.Configuration;

/// <summary>Custom development builds expose one private, local rclone alias only.</summary>
public static class CustomLab
{
    public const string Remote = "lab:";
    public const string MemoryConfig = "NUL";
    public static string Home => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenCfDriveCustom");
    public static string Drive => Path.Combine(Home, "Drive");
    public static string Server => Path.Combine(Home, "Server");

    public static DriveSettings Restrict(DriveSettings input) => new()
    {
        SyncRoot = Drive,
        Remote = input.Remote == Remote && input.SyncRoot == Drive ? Remote : null,
        ManageRclone = true,
        RcloneConfig = MemoryConfig,
        StartAtSignIn = input.StartAtSignIn ?? false,
        CheckForUpdates = false,
        Theme = input.Theme,
    };

    public static void ConfigureRclone(ProcessStartInfo info)
    {
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            info.Environment.Remove(name);
        }

        info.ArgumentList.Add("--config");
        info.ArgumentList.Add(MemoryConfig);
        info.Environment["RCLONE_CACHE_DIR"] = Path.Combine(Home, "cache");
        info.Environment["RCLONE_CONFIG_LAB_TYPE"] = "alias";
        info.Environment["RCLONE_CONFIG_LAB_REMOTE"] = Server;
    }

    public static bool Overlaps(string path, string other)
    {
        static string Normalize(string value) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)) + Path.DirectorySeparatorChar;
        var a = Normalize(path);
        var b = Normalize(other);
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    // Registration metadata only. Never enumerate a foreign drive to decide if it is empty.
    private static bool OwnsDrive()
    {
        var expected = SyncRootRegistrar.ShellSyncRootId(Drive);
        using var manager = Registry.LocalMachine.OpenSubKey(SyncRootRegistrar.ShellRegistryKey);
        if (manager is null)
        {
            return false;
        }

        var owned = false;
        foreach (var id in manager.GetSubKeyNames())
        {
            using var roots = manager.OpenSubKey(id + @"\UserSyncRoots");
            if (roots is null)
            {
                continue;
            }

            foreach (var user in roots.GetValueNames())
            {
                if (roots.GetValue(user) is not string path || string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                path = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
                if (id == expected && string.Equals(path, Drive, StringComparison.OrdinalIgnoreCase))
                {
                    owned = true;
                }
                else if (Path.IsPathFullyQualified(path) && Overlaps(Home, path))
                {
                    throw new InvalidOperationException("Another sync root overlaps the Custom workspace.");
                }
            }
        }
        if (!owned)
        {
            return false;
        }

        // A leftover Shell key alone cannot authorize registration or removal.
        var info = StorageProviderSyncRootManager.GetSyncRootInformationForId(expected);
        return info?.ProviderId == ProductIdentity.ProviderId &&
               string.Equals(info.Path?.Path, Drive, StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanUseDrive(string path, bool exists, bool owned, bool registered, bool unregister) =>
        string.Equals(path, Drive, StringComparison.OrdinalIgnoreCase) &&
        (exists ? owned && registered : !owned && !registered && !unregister);

    public static void ValidateWorkspace(bool unregister = false)
    {
        if (!Path.IsPathFullyQualified(Home))
        {
            throw new InvalidOperationException("Local application data is unavailable.");
        }

        var owned = OwnsDrive();
        foreach (var path in new[] { Home, Server, SyncStatePaths.StateRoot, Path.Combine(Home, "logs"),
                     Path.Combine(Home, "rclone"), Path.Combine(Home, "settings.json"), Path.Combine(Home, "cache") })
        {
            if (new FileInfo(path).LinkTarget is not null || (Path.Exists(path) &&
                ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || SyncRootRegistrar.HasDriverRegistration(path))))
            {
                throw new InvalidOperationException("Custom workspace cannot use redirected paths.");
            }
        }

        var exists = Path.Exists(Drive);
        if (new DirectoryInfo(Drive).LinkTarget is not null)
        {
            throw new InvalidOperationException("Custom drive cannot be a symlink or junction.");
        }
        if (!CanUseDrive(Drive, exists, owned, exists && SyncRootRegistrar.HasDriverRegistration(Drive), unregister))
        {
            throw new InvalidOperationException("Cannot verify ownership of the Custom drive.");
        }
    }
}
