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
        var operation = Console.ReadLine();
        var queue = store.GetPendingChanges();
        var directory = Path.Combine(root, "d");
        var source = Path.Combine(directory, "x");
        if (operation is "move" or "overwrite")
        {
            var target = operation == "move" ? Path.Combine(directory, "y") : source;
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
                store.GetByRemotePath("d/x")?.LocalPath != source ||
                File.ReadAllText(target) != "synthetic edit" || store.PendingHold() != null) return 4;
            if (operation == "move")
            {
                if (queue is not [{ Kind: PendingChangeKind.Rename, RemotePath: "d/x" } change] ||
                    change.LocalPath != source || change.NewLocalPath != target) return 4;
            }
            else if (queue.Count != 0) return 4;
        }
        else if (queue is not [{ Kind: PendingChangeKind.Delete, RemotePath: "d/x" or "d/" }])
            return 4;
        await using var engine = new CloudSyncEngine(root, "test:", $"http://{IPAddress.Loopback}:{port}/",
            path, forceSimulation: true) { AllowFixtureRecovery = true };
        engine.BindExecutionRoot();
        if (store.PendingHold() != null)
        {
            await engine.PrepareRecoveryAsync(default);
            return 5;
        }
        if (operation == "overwrite")
        {
            await engine.UploadAsync(source);
            return 6;
        }
        engine.LoadPendingOperations();
        await engine.SendLocalChangesAsync(default);
        return 0;
    }
}
