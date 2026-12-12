using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// TEMPORARY, with UnreadableItemsCleanup: the start removes the items that
/// versions before one placeholder per call left unreadable, and they come
/// back readable from the server. Delete this file with it.
/// </summary>
public sealed class UnreadableItemsCleanupTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Long enough a name that "a/&lt;it&gt;/" breaks the items made after it in the same call.</summary>
    private static readonly string Opener = new('o', 150);

    [SkippableFact]
    public void RemovesUnreadableItems_AndLeavesEverythingElse()
    {
        using var root = CorruptPlaceholdersContractTest.TestRoot.Start(output);
        var now = DateTimeOffset.UtcNow;
        new CloudPlaceholderService().CreatePlaceholders(
            root.Path,
            [
                new RcloneItemMetadata("online/", "online", 0, now, true),
                new RcloneItemMetadata("online.txt", "online.txt", 5, now, false),
            ]);
        File.WriteAllText(Path.Combine(root.Path, "here.txt"), "kept");
        Directory.CreateDirectory(Path.Combine(root.Path, "plain"));
        Skip.IfNot(CorruptPlaceholders.Make(root.Path, "broken-folder", isDirectory: true), CorruptPlaceholders.NotOnThisWindows);
        Assert.True(CorruptPlaceholders.Make(root.Path, "broken.txt", isDirectory: false));
        var before = Directory.GetFileSystemEntries(root.Path).Select(Path.GetFileName).ToList();

        var result = UnreadableItemsCleanup.Run(
            new[] { "online", "online.txt", "here.txt", "plain", "broken-folder", "broken.txt", "missing" }
                .Select(name => Path.Combine(root.Path, name)),
            output.WriteLine,
            problem: null);

        Assert.Equal(2, result.Removed);
        Assert.Empty(result.Problems);
        Assert.Equal(
            before.Except(["broken-folder", "broken.txt"]).Order(),
            Directory.GetFileSystemEntries(root.Path).Select(Path.GetFileName).Order());
        Assert.Equal("kept", File.ReadAllText(Path.Combine(root.Path, "here.txt")));
        Assert.True(new CloudPlaceholderService().QueryState(Path.Combine(root.Path, "online.txt")).IsPlaceholder);
    }

    /// <summary>
    /// As on a user's PC: unreadable items with rows (one folder's row says
    /// "not a placeholder", as a listing wrote it of an unreadable one). The
    /// start removes them, the folder's next listing makes them again,
    /// readable, and nothing reaches the server.
    /// </summary>
    [SkippableFact]
    public async Task TheStart_RemovesUnreadableItems_AndTheFoldersListingMakesThemAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(FolderA);
        var server = Path.Combine(env.TempRoot, "server-data");
        var folder = Path.Combine(Path.GetTempPath(), "opencfdrive-cleanup", Guid.NewGuid().ToString("N"));
        try
        {
            string a;
            await using (var before = await Drive.StartAsync(output, env, folder))
            {
                CorruptPlaceholdersContractTest.TestRoot.ListFromAnotherProgram(before.Root);
                a = Path.Combine(before.Root, "a");
                Skip.If(BreakItemsOfA(a).Count == 0, CorruptPlaceholders.NotOnThisWindows);
            }

            var store = new SqliteMetadataStore(Path.Combine(folder, "state.db"));
            var now = DateTimeOffset.UtcNow;
            store.UpsertFile("a/folder/", Path.Combine(a, "folder"), "a/folder/", 0, isPlaceholder: false, isDirectory: true, 0, now, inSync: false);
            store.UpsertFile("a/file.txt", Path.Combine(a, "file.txt"), "a/file.txt", 0, isPlaceholder: true, isDirectory: false, 6, now, inSync: true);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            await using (var drive = await Drive.StartAsync(output, env, folder))
            {
                Assert.Contains(drive.Lines, line => line.StartsWith("Removed 2 item(s) Windows could no longer read", StringComparison.Ordinal));
                Assert.False(CorruptPlaceholders.IsUnreadable(Path.Combine(a, "folder")));
                Assert.False(CorruptPlaceholders.IsUnreadable(Path.Combine(a, "file.txt")));

                // Windows asks the drive for the folder's contents.
                Assert.Equal(new[] { "file.txt", "folder", Opener }.Order(), CorruptPlaceholdersContractTest.TestRoot.ListFromAnotherProgram(a).Order());
                foreach (var name in new[] { "folder", "file.txt" })
                {
                    var path = Path.Combine(a, name);
                    Assert.False(CorruptPlaceholders.IsUnreadable(path), $"'{name}' is still unreadable.");
                    Assert.True(new CloudPlaceholderService().QueryState(path).IsPlaceholder, $"'{name}' is not a placeholder.");
                }

                Assert.Equal("server", ReadFromAnotherProgram(Path.Combine(a, "file.txt")));

                // Nothing was sent: the server has what it had.
                await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
                Assert.True(Directory.Exists(Path.Combine(server, "a", "folder")));
                Assert.Equal("server", File.ReadAllText(Path.Combine(server, "a", "file.txt")));
                Assert.Empty(drive.Problems);
            }
        }
        finally
        {
            // Left by a failed run: unregistering cannot walk past them.
            CorruptPlaceholders.Remove(Path.Combine(folder, "drive", "a", "folder"));
            CorruptPlaceholders.Remove(Path.Combine(folder, "drive", "a", "file.txt"));
            new SyncRootRegistrar().Unregister(Path.Combine(folder, "drive"));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: LeftoverTestDrives clears it later.
            }
        }
    }

    /// <summary>On the server: a/&lt;opener&gt;/, a/folder/ (each with a file), a/file.txt.</summary>
    private static readonly Dictionary<string, byte[]> FolderA = new()
    {
        [$"a/{Opener}/kept.txt"] = "kept"u8.ToArray(),
        ["a/folder/kept.txt"] = "kept"u8.ToArray(),
        ["a/file.txt"] = "server"u8.ToArray(),
    };

    /// <summary>
    /// Makes a's items as versions before one per call did, in one call:
    /// "folder" and "file.txt" come out unreadable. What came out so.
    /// </summary>
    private static IReadOnlyList<string> BreakItemsOfA(string a)
    {
        var now = DateTimeOffset.UtcNow;
        return CorruptPlaceholders.CreateInOneCall(a,
        [
            new PlaceholderEntry(Opener, true, 0, now, $"a/{Opener}/"),
            new PlaceholderEntry("folder", true, 0, now, "a/folder/"),
            new PlaceholderEntry("file.txt", false, 6, now, "a/file.txt"),
        ]);
    }

    private static string ReadFromAnotherProgram(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c type \"{path}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var content = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return content;
    }

    /// <summary>The engine on a drive folder of the test's, in this process, started as the service starts it (no background sync).</summary>
    private sealed class Drive : IAsyncDisposable
    {
        private readonly ITestOutputHelper _output;

        private Drive(ITestOutputHelper output, RcloneTestEnvironment env, string folder)
        {
            _output = output;
            Root = Path.Combine(folder, "drive");
            Directory.CreateDirectory(Root);
            Engine = new CloudSyncEngine(Root, env.RemoteSpec, new RcloneEndpoint(env.RcUrl), Path.Combine(folder, "state.db"), Log);
            Engine.ProblemReported += message =>
            {
                Problems.Enqueue(message);
                Log(message);
            };
        }

        public string Root { get; }

        public CloudSyncEngine Engine { get; }

        public ConcurrentQueue<string> Problems { get; } = new();

        public ConcurrentQueue<string> Lines { get; } = new();

        public static async Task<Drive> StartAsync(ITestOutputHelper output, RcloneTestEnvironment env, string folder)
        {
            var drive = new Drive(output, env, folder);
            try
            {
                var status = await drive.Engine.InitializeAsync().WaitAsync(Timeout);
                Assert.True(status.Registered && status.Connected, "the drive was not registered and connected");
                return drive;
            }
            catch
            {
                // Closes the store, so the test's folder can be deleted.
                await drive.DisposeAsync();
                throw;
            }
        }

        private void Log(string message)
        {
            Lines.Enqueue(message);
            try
            {
                _output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // After the test.
            }
        }

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }
}
