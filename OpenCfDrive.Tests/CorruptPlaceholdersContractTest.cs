using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Items Windows writes unreadable ("The cloud file metadata is corrupt and
/// unreadable", 363) when it is given several in one call: once one has a
/// long identity, every later one with a shorter identity comes out so,
/// though the call reports success (pinned below, skipped on a Windows that
/// does not). What is pinned: items are made one per call, by
/// CfCreatePlaceholders and by a listing for Windows, which never breaks one.
/// </summary>
public class CorruptPlaceholdersContractTest(ITestOutputHelper output)
{
    [SkippableFact]
    public void SeveralItemsInOneCall_AfterALongIdentity_AreUnreadable_MadeOnePerCall_NoneIs()
    {
        using var root = TestRoot.Start(output);
        var now = DateTimeOffset.UtcNow;
        PlaceholderEntry[] items =
        [
            new("long-folder", true, 0, now, CorruptPlaceholders.LongIdentity("long-folder/")),
            new("folder", true, 0, now, "folder/"),
            new("long-file.txt", false, 5, now, CorruptPlaceholders.LongIdentity("long-file.txt")),
            new("file.txt", false, 5, now, "file.txt"),
            new("another.txt", false, 5, now, "another.txt"),
        ];

        var inOneCall = Path.Combine(root.Path, "in-one-call");
        Directory.CreateDirectory(inOneCall);
        var broken = CorruptPlaceholders.CreateInOneCall(inOneCall, items);
        output.WriteLine($"In one call, unreadable: {string.Join(", ", broken.Select(Path.GetFileName))}");
        Skip.If(broken.Count == 0, CorruptPlaceholders.NotOnThisWindows);
        Assert.Equal(["folder", "file.txt", "another.txt"], broken.Select(Path.GetFileName!));

        var onePerCall = Path.Combine(root.Path, "one-per-call");
        var made = new CloudPlaceholderService().CreatePlaceholders(
            onePerCall,
            items.Select(i => new RcloneItemMetadata(i.FileIdentity, i.RelativeName, i.Size, i.ModifiedUtc, i.IsDirectory)).ToList());

        Assert.Equal(items.Length, made.Created);
        Assert.All(items, item => Assert.False(
            CorruptPlaceholders.IsUnreadable(Path.Combine(onePerCall, item.RelativeName)),
            $"'{item.RelativeName}' was made unreadable."));
    }

    /// <summary>A folder's listing for Windows (FETCH_PLACEHOLDERS) hands its items out one per call too.</summary>
    [SkippableFact]
    public void AListingForWindows_LeavesNoItemUnreadable()
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<PlaceholderEntry> listing =
        [
            new("long-folder", true, 0, now, CorruptPlaceholders.LongIdentity("listed/long-folder/")),
            new("folder", true, 0, now, "listed/folder/"),
            new("long-file.txt", false, 5, now, CorruptPlaceholders.LongIdentity("listed/long-file.txt")),
            new("file.txt", false, 5, now, "listed/file.txt"),
        ];
        using var root = TestRoot.Start(output, directory => directory switch
        {
            "" => [new PlaceholderEntry("listed", true, 0, now, "listed/"), new PlaceholderEntry("check", true, 0, now, "check/")],
            "listed" => listing,
            _ => [],
        });

        TestRoot.ListFromAnotherProgram(root.Path);
        Skip.IfNot(
            CorruptPlaceholders.Make(Path.Combine(root.Path, "check"), "broken", isDirectory: true),
            CorruptPlaceholders.NotOnThisWindows);

        var listed = TestRoot.ListFromAnotherProgram(Path.Combine(root.Path, "listed"));

        Assert.Equal(listing.Select(e => e.RelativeName).Order(), listed.Order());
        Assert.All(listing, item => Assert.False(
            CorruptPlaceholders.IsUnreadable(Path.Combine(root.Path, "listed", item.RelativeName)),
            $"'{item.RelativeName}' was made unreadable."));
    }

    /// <summary>A registered sync root, connected in this process (which Windows lets make placeholders).</summary>
    internal sealed class TestRoot : IDisposable
    {
        private readonly string _folder;
        private readonly SqliteMetadataStore _store;
        private readonly RcloneServeClient _serve;
        private readonly SyncRootConnection _connection;
        private bool _connected;

        private TestRoot(string folder, ITestOutputHelper output, Func<string, IReadOnlyList<PlaceholderEntry>>? listing)
        {
            _folder = folder;
            Path = System.IO.Path.Combine(folder, "drive");
            Directory.CreateDirectory(Path);
            _store = new SqliteMetadataStore(System.IO.Path.Combine(folder, "state.db"));
            _store.Initialize();
            _serve = new RcloneServeClient("http://127.0.0.1:1", "unused:");
            _connection = new SyncRootConnection(
                _store,
                _serve,
                message =>
                {
                    try
                    {
                        output.WriteLine(message);
                    }
                    catch (InvalidOperationException)
                    {
                        // After the test.
                    }
                },
                listDirectory: listing is null
                    ? null
                    : (directory, _, _) => Task.FromResult<SyncRootConnection.DirectoryListing?>(
                        new SyncRootConnection.DirectoryListing(listing(directory), Listed: true)),
                listingReuseWindow: TimeSpan.Zero);
        }

        public string Path { get; }

        public static TestRoot Start(ITestOutputHelper output, Func<string, IReadOnlyList<PlaceholderEntry>>? listing = null)
        {
            Skip.IfNot(Prerequisites.CloudFilesAvailable, $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
            var root = new TestRoot(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opencfdrive-corrupt", Guid.NewGuid().ToString("N")), output, listing);
            var registration = new SyncRootRegistrar().Register(root.Path, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(registration.Success, registration.Message);
            Assert.True(root._connection.Connect(root.Path), "CfConnectSyncRoot failed.");
            root._connected = true;
            if (listing is not null)
            {
                Assert.True(new CloudPlaceholderService().EnableOnDemandPopulation(root.Path));
            }

            return root;
        }

        /// <summary>
        /// A folder's names as another program lists them (Windows asks this
        /// process, the provider, for a listing; its own never do).
        /// </summary>
        public static IReadOnlyList<string> ListFromAnotherProgram(string folder)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c dir /b \"{folder}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var names = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return names.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        }

        public void Dispose()
        {
            if (_connected)
            {
                // The tests' unreadable items: unregistering cannot walk past them.
                CorruptPlaceholders.RemoveAll(Path);
                _connection.Disconnect();
                _connected = false;
            }

            _connection.Dispose();
            _serve.Dispose();
            new SyncRootRegistrar().Unregister(Path);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // LeftoverTestDrives clears it later.
            }
        }
    }
}
