using System.Net;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace SyncCrashProbe;

// Only a fresh synthetic journal prepared by the parent test. No service,
// watcher, registration, daemon, account, configuration or cleanup.
public static class Probe
{
    public static async Task<int> Main()
    {
        if (!Console.IsInputRedirected || !Guid.TryParseExact(Console.ReadLine(), "N", out var id) ||
            !ushort.TryParse(Console.ReadLine(), out var port) || port < 1024) return 2;
        var temp = Path.Combine(Path.GetTempPath(), "sync-probe-" + id.ToString("N"));
        var root = Path.Combine(temp, "root");
        var path = Path.Combine(temp, "test.db");
        if (new[] { temp, root, path }.Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) ||
            File.ReadAllText(Path.Combine(temp, "marker")) != id.ToString("N")) return 3;
        var store = new SqliteMetadataStore(path);
        if (store.GetPendingChanges() is not [{ Kind: PendingChangeKind.Delete, RemotePath: "d/x" or "d/" }])
            return 4;
        await using var engine = new CloudSyncEngine(root, "test:", $"http://{IPAddress.Loopback}:{port}/",
            path, forceSimulation: true);
        engine.BindExecutionRoot();
        if (store.PendingHold() != null)
        {
            await engine.PrepareRecoveryAsync(default);
            return 5;
        }
        engine.LoadPendingOperations();
        await engine.SendLocalChangesAsync(default);
        return 0;
    }
}
