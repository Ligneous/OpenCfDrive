using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// What becomes of an upload when something goes wrong on its way, with real
/// rclone against a WebDAV server that can be made to misbehave; and, through
/// the engine on a real drive, that no local change is lost by it.
/// </summary>
public sealed class UploadContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A connection lost half way: the file is sent again at once, twice at
    /// most, each time after a look at what the server has; rclone by itself
    /// would send it without. After that it waits as any that failed.
    /// </summary>
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AConnectionLostHalfWay_IsTriedAgain(int times)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.LoseConnections(times);
        var ends = drive.Next(times > 2 ? "Upload failed for" : "Uploaded 'big.txt'");
        var content = new string('x', 2_000_000);
        File.WriteAllText(drive.PathOf("big.txt"), content);
        await ends.WaitAsync(Timeout);

        Assert.Equal(Math.Min(times + 1, 3), server.Uploads.Count);
        Assert.True(server.Lookups("/big.txt") >= server.Uploads.Count, "It was sent again without a look at the server.");
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        if (times <= 2)
        {
            Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "big.txt"));
            Assert.Equal(TransferState.Done, line.State);
            Assert.Empty(drive.Problems);
            return;
        }

        Assert.Equal(TransferState.Failed, line.State);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);
        Assert.Single(drive.Problems);
        Assert.True(drive.Engine.IsOnline);
    }

    /// <summary>
    /// Another PC's version lands while a file lost on its way is about to be
    /// sent again: it is found first, and both are kept.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud")]
    [InlineData("other")]
    public async Task AnotherPcsVersion_BeforeAFileIsSentAgain_IsKept(string vendor)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.LoseConnections(1);
        server.ReplaceNextUpload("another PC's");
        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await copySent.WaitAsync(Timeout);

        AssertBothAreKept(env, drive);
    }

    /// <summary>
    /// Another PC's version lands while a failed upload waits for its retry
    /// (the server refused it, or what arrived was cut off): both are kept.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", "refused")]
    [InlineData("owncloud", "cut")]
    [InlineData("other", "refused")]
    [InlineData("other", "cut")]
    public async Task AnotherPcsVersion_WhileARetryWaits_IsKept(string vendor, string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        if (how == "refused")
        {
            server.RefuseUploads(1000);
        }
        else
        {
            server.KeepOfNextUpload(bytes => bytes[..6]);
        }

        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "another PC's"u8.ToArray());

        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await copySent.WaitAsync(Timeout);

        AssertBothAreKept(env, drive);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.All((await drive.Engine.GetTransfersAsync()).Recent, t => Assert.Equal(TransferState.Done, t.State));
    }

    private static void AssertBothAreKept(RcloneTestEnvironment env, Drive drive)
    {
        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("this PC's edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy).Trim());
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(drive.PathOf("note.txt")));
    }

    /// <summary>
    /// A file that failed and is deleted here, alone or with its folder, is no
    /// line any more, and nothing of it is sent; renamed, it is sent under its
    /// new name.
    /// </summary>
    [SkippableTheory]
    [InlineData("deleted")]
    [InlineData("folder deleted")]
    [InlineData("renamed")]
    public async Task AFailedFileThatIsGone_IsNoLine(string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        Directory.CreateDirectory(drive.PathOf("folder"));

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf(@"folder\new.txt"), "new");
        await failed.WaitAsync(Timeout);
        Assert.Equal(TransferState.Failed, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);
        server.RefuseUploads(0);

        if (how == "renamed")
        {
            var sent = drive.Next("Uploaded 'folder/other.txt'");
            File.Move(drive.PathOf(@"folder\new.txt"), drive.PathOf(@"folder\other.txt"));
            await sent.WaitAsync(Timeout);
            Assert.Equal(("folder/other.txt", TransferState.Done), Assert.Single((await drive.Engine.GetTransfersAsync()).Recent) is var line ? (line.Path, line.State) : default);
            return;
        }

        var uploads = server.Uploads.Count;
        var deleted = drive.Next(" 1 delete(s)");
        Run(how == "deleted" ? $"/c del \"{drive.PathOf(@"folder\new.txt")}\"" : $"/c rmdir /s /q \"{drive.PathOf("folder")}\"");
        await deleted.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Empty((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.Equal(uploads, server.Uploads.Count);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// An edit that failed, of a file renamed here before it is tried again,
    /// or just when it is: it is sent under the new name. One added to the
    /// file (not a file written anew) was not sent before its next change,
    /// and nothing in Explorer said so. (Due only where Cloud Files reports
    /// the rename, before it is done: the rename of a file written anew comes
    /// from the file watcher, maybe after the run that is asked for here.)
    /// </summary>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFailedEditOfAFileRenamed_IsSentUnderTheNewName(bool added, bool due)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Run($"/c echo second version{(added ? ">>" : ">")} \"{drive.PathOf("note.txt")}\"");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);

        sent = drive.Next("Uploaded 'other.txt'");
        Run($"/c ren \"{drive.PathOf("note.txt")}\" other.txt");
        if (due)
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        await sent.WaitAsync(Timeout);
        Assert.Equal(added ? "firstsecond version" : "second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "other.txt").Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Assert.Equal(["other.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.DoesNotContain((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
    }

    /// <summary>
    /// A file that failed, in a folder renamed here: it stays a failed one,
    /// and does not say that it is tried again. The next start sends it.
    /// </summary>
    [SkippableFact]
    public async Task AFailedFileInAFolderRenamed_StaysAFailedOne_UntilTheNextStart()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'folder/fine.txt'");
        Directory.CreateDirectory(drive.PathOf("folder"));
        File.WriteAllText(drive.PathOf(@"folder\fine.txt"), "fine");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf(@"folder\new.txt"), "new");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);

        var renamed = drive.Next("Renamed remote folder");
        Run($"/c ren \"{drive.PathOf("folder")}\" other");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
        Assert.Equal(("folder/new.txt", null), (line.Path, line.RetryAt));

        sent = drive.Next("Uploaded 'other/new.txt'");
        await drive.StopAsync();
        await drive.StartAsync();
        await sent.WaitAsync(Timeout);
        Assert.DoesNotContain((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
    }

    /// <summary>
    /// The server keeps the file's own time, where it keeps times, as
    /// Nextcloud's and OneDrive's clients have it; a stream got the time of
    /// its upload.
    /// </summary>
    [SkippableFact]
    public async Task TheFilesTime_GoesWithIt()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        var file = MakeFile(env.TempRoot, "old.txt", 100);
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, time);

        using var rc = new RcloneRcClient(env.RcUrl);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);

        var item = Assert.Single(await rc.ListDirectoryAsync("probe:", ""));
        Assert.Equal(time, item.ModifiedTime?.UtcDateTime);
    }

    /// <summary>
    /// Whatever rclone finds on the server after an upload, it deletes
    /// nothing: its own check would, whoever wrote what is there.
    /// </summary>
    [SkippableFact]
    public async Task AnUploadThatArrivesWrong_IsNotDeletedByRclone()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        var file = MakeFile(env.TempRoot, "wrong.bin", 5000);
        using var rc = new RcloneRcClient(env.RcUrl);

        server.MisreportNextUpload();
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        server.KeepOfNextUpload(bytes => bytes[..100]);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        Assert.Equal(new string('x', 100), RcloneTestEnvironment.GetFile(env.WebDavUrl, "wrong.bin"));

        // As many bytes, but others: rclone would tell by the server's hash.
        server.KeepOfNextUpload(bytes => [.. bytes.Select(_ => (byte)'y')]);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        var item = await rc.StatAsync("probe:", "wrong.bin", new ListingOptions("sha1"));
        Assert.Equal("sha1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(new string('y', 5000)))), item?.Hash);

        Assert.Empty(server.Deletes);
        Assert.Equal(new string('y', 5000), RcloneTestEnvironment.GetFile(env.WebDavUrl, "wrong.bin"));
    }

    /// <summary>
    /// An edit that arrived wrong (cut off; changed by the server, longer or
    /// in as many bytes): what the server has stays there, the edit stays
    /// here, and it is sent again over that, which is no conflict. The looks
    /// at the server meanwhile take nothing from it, nor does a restart.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", "cut", false)]
    [InlineData("owncloud", "longer", false)]
    [InlineData("owncloud", "other bytes", false)]
    [InlineData("owncloud", "nothing", false)]
    [InlineData("owncloud", "cut", true)]
    [InlineData("other", "cut", false)]
    [InlineData("other", "nothing", false)]
    [InlineData("other", "cut", true)]
    public async Task AnEditThatArrivesWrong_IsSentAgain(string vendor, string how, bool restart)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = how == "other bytes" };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.KeepOfNextUpload(bytes => how switch
        {
            "cut" => bytes[..6],
            "longer" => [.. bytes, .. "and more"u8],
            "other bytes" => [.. bytes.Select(_ => (byte)'y')],
            _ => [],
        });
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        Assert.Contains("is not what was sent", await failed.WaitAsync(Timeout));
        var left = RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt");
        Assert.Equal(how switch { "cut" => "second", "longer" => "second version\r\nand more", "nothing" => "", _ => new string('y', 16) }, left);

        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Equal(left, RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(2, server.Uploads.Count);

        var again = drive.Next("Uploaded 'note.txt'");
        if (restart)
        {
            await drive.StopAsync();
            await drive.StartAsync();
        }
        else
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        await again.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Empty(server.Deletes);
        Assert.Equal(0, drive.Engine.Activity.Failing);

        // And that is the end of it.
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(3, server.Uploads.Count);
    }

    /// <summary>
    /// Another PC's version lands between the upload and the look at what
    /// arrived: it stays on the server under the name, and this PC's is kept
    /// and sent as a conflict copy, as for any conflict. rclone's own check
    /// deleted the other PC's. Found by the retry, or by a look at the folder
    /// before it.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", true, true)]
    [InlineData("owncloud", true, false)]
    [InlineData("owncloud", false, true)]
    [InlineData("other", true, true)]
    [InlineData("other", true, false)]
    [InlineData("other", false, true)]
    public async Task AnotherPcsVersionThatLandsRightAfter_IsKept(string vendor, bool edit, bool retry)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        if (edit)
        {
            var first = drive.Next("Uploaded 'note.txt'");
            File.WriteAllText(drive.PathOf("note.txt"), "first");
            await first.WaitAsync(Timeout);
        }

        server.ReplaceNextUpload("another PC's");
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await failed.WaitAsync(Timeout);
        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        await (retry ? drive.Engine.SyncNowAsync() : drive.Engine.ScheduledSyncAsync()).WaitAsync(Timeout);
        await copySent.WaitAsync(Timeout);

        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("this PC's edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy).Trim());
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(drive.PathOf("note.txt")));
        Assert.Empty(server.Deletes);

        // Nothing is left to send.
        var uploads = server.Uploads.Count;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(uploads, server.Uploads.Count);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// Known, and not ours to prevent: rclone's WebDAV deletes the file on the
    /// server after an upload that failed, the version that was there before
    /// it included (rclone/rclone#3274). The edit is still here, and is sent
    /// once the server takes it.
    /// When this fails because the file is still there, rclone does it no
    /// more: say so in docs/architecture.md, and let the test server pass on
    /// every delete.
    /// </summary>
    [SkippableFact]
    public async Task AfterARefusedUpload_RclonesWebDavDeletesTheOldVersion_AndTheEditIsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { PassesOnDeletes = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        await failed.WaitAsync(Timeout);
        Assert.Equal(["/note.txt"], server.Deletes);
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));

        server.RefuseUploads(0);
        sent = drive.Next("Uploaded 'note.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
    }

    /// <summary>
    /// Known: a delete that the server refuses is told and not tried again.
    /// The file is not lost: the server keeps it, and it comes back here.
    /// </summary>
    [SkippableFact]
    public async Task ADeleteTheServerRefuses_IsTold_AndTheFileComesBack()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.Refuses = "DELETE";
        var failed = drive.Next("Delete propagation failed for 'note.txt'");
        Run($"/c del \"{drive.PathOf("note.txt")}\"");
        await failed.WaitAsync(Timeout);
        server.Refuses = null;
        Assert.Single(drive.Problems);
        Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.True(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("first", File.ReadAllText(drive.PathOf("note.txt")));
    }

    /// <summary>
    /// Known: a rename that the server refuses is told and not tried again.
    /// Nothing is lost: the file goes up under its new name, and comes back
    /// under the old one, which the server kept.
    /// </summary>
    [SkippableFact]
    public async Task ARenameTheServerRefuses_IsTold_AndTheFileIsThereUnderBothNames()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.Refuses = "MOVE";
        sent = drive.Next("Uploaded 'other.txt'");
        var failed = drive.Next("Rename propagation failed for 'note.txt'");
        Run($"/c ren \"{drive.PathOf("note.txt")}\" other.txt");
        await failed.WaitAsync(Timeout);
        server.Refuses = null;
        Assert.Single(drive.Problems);
        Assert.Contains(
            drive.Engine.NotSynced(),
            item => item.Path == "other.txt" && item.Problem.StartsWith("Renaming it on the server failed. ", StringComparison.Ordinal));

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        foreach (var name in new[] { "note.txt", "other.txt" })
        {
            Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, name));
            Run($"/c type \"{drive.PathOf(name)}\" > nul"); // downloads it
            Assert.Equal("first", File.ReadAllText(drive.PathOf(name)));
        }

        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// Known: when the server cannot be asked right after an upload, there is
    /// nothing to compare, and the upload counts as fine. It is told, the file
    /// is not sent again for it, and is no conflict later.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatCannotBeAskedAfterAnUpload_IsTold_AndTheFileCountsAsSent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.RefuseLookupsAfterNextUpload();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);
        Assert.True(server.RefusedLookups > 0, "The server was not asked.");
        Assert.Contains("Could not read server metadata for 'note.txt'", Assert.Single(drive.Problems));
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);

        server.AnswerLookups();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        sent = drive.Next("Uploaded 'note.txt'");
        Edit(drive.PathOf("note.txt"), "second version");
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(2, server.Uploads.Count);
    }

    /// <summary>
    /// A server that changes every file it takes, and keeps no times: the
    /// conflict copy that the first edit becomes is only sent again, and does
    /// not become a conflict copy of its own.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatChangesEveryFile_MakesOneConflictCopy()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, "other");
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.KeepOfNextUpload(bytes => [.. "stamped "u8, .. bytes]);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("note.txt"), "new");
        await failed.WaitAsync(Timeout);

        server.KeepOfNextUpload(bytes => [.. "stamped "u8, .. bytes]);
        failed = drive.Next("Upload failed for");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Contains("(conflicted copy", await failed.WaitAsync(Timeout));

        var sent = drive.Next("Uploaded 'note (conflicted copy");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("new", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy));
        Assert.Equal("stamped new", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Empty(server.Deletes);
    }

    /// <summary>
    /// The service stops while a file is on its way: the upload ends with it,
    /// nothing of it is on the server, and the file goes up when the service
    /// is back.
    /// </summary>
    [SkippableFact]
    public async Task AServiceStoppedMidUpload_SendsTheFileWhenItIsBack()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.Hold();
        var content = new string('x', 2_000_000);
        File.WriteAllText(drive.PathOf("big.txt"), content);
        await server.Held.Task.WaitAsync(Timeout);
        await drive.StopAsync();
        server.Release();
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "big.txt"));

        var sent = drive.Next("Uploaded 'big.txt'");
        await drive.StartAsync();
        await sent.WaitAsync(Timeout);
        Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "big.txt"));
    }

    /// <summary>
    /// A new file whose upload failed is sent again, once its wait is over or
    /// on "sync now"; the user is told of it once.
    /// </summary>
    [SkippableFact]
    public async Task ANewFileThatFails_IsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.MisreportNextUpload();
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("new.txt"), "new");
        await failed.WaitAsync(Timeout);
        Assert.Single(drive.Problems);
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.Equal(TransferState.Failed, line.State);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);

        // Listed for the user: what went wrong, and when it is sent again.
        var notSynced = Assert.Single(drive.Engine.NotSynced());
        Assert.Equal(("new.txt", line.RetryAt), (notSynced.Path, notSynced.RetryAt));
        Assert.StartsWith("Upload failed. ", notSynced.Problem);

        // Not before its wait is over.
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Single(server.Uploads);

        // It fails the same way: not told again.
        server.MisreportNextUpload();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(2, server.Uploads.Count);
        Assert.Single(drive.Problems);

        var sent = drive.Next("Uploaded 'new.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("new", RcloneTestEnvironment.GetFile(env.WebDavUrl, "new.txt"));
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);

        // And that is the end of it.
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(3, server.Uploads.Count);

        // Failing again later, for the same reason (as many bytes as before),
        // is news, and waits as a first time.
        server.MisreportNextUpload();
        failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("new.txt"), "x");
        await failed.WaitAsync(Timeout);
        Assert.Equal(2, drive.Problems.Count);
        Assert.Single(drive.Problems.Distinct());
        line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);
    }

    /// <summary>
    /// An edit the server refuses, and whose old version it still has: nothing
    /// there says so later, so it was never sent again. A day for one too
    /// large, on "sync now", and at once when it is edited.
    /// </summary>
    [SkippableFact]
    public async Task AnEditTheServerRefuses_IsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        Assert.Contains("413", await failed.WaitAsync(Timeout));
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalHours, 23.9, 24);
        var notSynced = Assert.Single(drive.Engine.NotSynced());
        Assert.Equal(("note.txt", line.RetryAt), (notSynced.Path, notSynced.RetryAt));
        Assert.StartsWith("Upload failed. ", notSynced.Problem);
        Assert.Contains("413", notSynced.Problem);
        Assert.Equal(2, server.Uploads.Count); // what the server refuses is not sent again at once
        Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        server.RefuseUploads(0);
        var tries = server.Uploads.Count;
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Equal(tries, server.Uploads.Count);

        var sent = drive.Next("Uploaded 'note.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());

        // An edit goes at once, whatever it waits for.
        server.RefuseUploads(1000);
        failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "third version");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);
        sent = drive.Next("Uploaded 'note.txt'");
        Edit(drive.PathOf("note.txt"), "fourth version");
        await sent.WaitAsync(Timeout);
        Assert.Equal("fourth version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// A file that another program holds open waits for it: no problem is
    /// told, nothing is asked of the server meanwhile, and it is sent once it
    /// is closed, even if nothing is written to it then.
    /// </summary>
    [SkippableFact]
    public async Task AFileOpenElsewhere_IsSentOnceItIsClosed()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        var waits = drive.Next("'open.txt' is open in another program");
        using (var held = new FileStream(drive.PathOf("open.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
        {
            held.Write("held open"u8);
            held.Flush(flushToDisk: true);
            await waits.WaitAsync(Timeout);
            Assert.Equal(TransferState.Waiting, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);

            var lookups = server.Lookups("/open.txt");
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            Assert.Equal(lookups, server.Lookups("/open.txt"));
            Assert.Empty(server.Uploads);
        }

        var sent = drive.Next("Uploaded 'open.txt'");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("held open", RcloneTestEnvironment.GetFile(env.WebDavUrl, "open.txt"));
        Assert.Empty(drive.Problems);
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);
    }

    /// <summary>
    /// While a file is on its way, a program can neither write to it, save
    /// over it from another file (as Word does), nor delete it: each is
    /// refused, and the server gets the file as it was sent. What the program
    /// saves once it is sent goes next. (Nextcloud lets the program write
    /// instead, and sends the file again: "Local file changed during sync",
    /// propagateuploadng.cpp.)
    /// </summary>
    [SkippableFact]
    public async Task AFileOnItsWay_CannotBeChanged_AndTheNextSaveIsSent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        server.Hold();
        var second = drive.Next("Uploaded 'note.txt'");
        Edit(path, "second version");
        await server.Held.Task.WaitAsync(Timeout);
        var sending = File.ReadAllText(path);

        // Another program, outside the drive, writes the file it saves over it with.
        var saved = Path.Combine(Path.GetDirectoryName(drive.Root)!, "saved.tmp");
        File.WriteAllText(saved, "third version");
        Assert.NotEqual(0, TryRun($"/c echo third version> \"{path}\""));
        Assert.NotEqual(0, TryRun($"/c move /y \"{saved}\" \"{path}\""));
        TryRun($"/c del \"{path}\""); // its exit code says nothing either way
        Assert.Equal(sending, File.ReadAllText(path));

        server.Release();
        await second.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());

        // Saved again, now that it may be.
        var third = drive.Next("Uploaded 'note.txt'");
        Assert.Equal(0, TryRun($"/c move /y \"{saved}\" \"{path}\""));
        await third.WaitAsync(Timeout);
        Assert.Equal("third version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Equal(3, server.Uploads.Count);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// What the app lists: an upload on its way with how far it really is, a
    /// download, what ended (kept for the next run), and why one failed.
    /// </summary>
    [SkippableFact]
    public async Task TheTransfers_SayWhatIsOnItsWay_AndWhatWasLately()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["seeded.txt"] = new byte[5000] });
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        // Held half way: rclone has sent half of it, and not all.
        const int Size = 40_000_000;
        server.Hold();
        var sent = drive.Next("Uploaded 'big.bin'");
        File.WriteAllBytes(drive.PathOf("big.bin"), new byte[Size]);
        await server.Held.Task.WaitAsync(Timeout);
        var active = Assert.Single((await drive.Engine.GetTransfersAsync()).Active);
        Assert.Equal((TransferKind.Upload, "big.bin", (long)Size), (active.Kind, active.Path, active.Size));
        Assert.NotNull(active.Bytes);
        Assert.InRange(active.Bytes.Value, Size / 2, Size - 1);
        server.Release();
        await sent.WaitAsync(Timeout);

        Run($"/c type \"{drive.PathOf("seeded.txt")}\" > nul");
        server.MisreportNextUpload();
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("wrong.txt"), "wrong");
        await failed.WaitAsync(Timeout);

        var list = await drive.Engine.GetTransfersAsync();
        Assert.Empty(list.Active);
        Assert.Equal(
            [("wrong.txt", TransferKind.Upload, TransferState.Failed), ("seeded.txt", TransferKind.Download, TransferState.Done), ("big.bin", TransferKind.Upload, TransferState.Done)],
            list.Recent.Select(t => (t.Path, t.Kind, t.State)));
        Assert.Equal("What the server has is not what was sent: 1 bytes instead of 5.", list.Recent[0].Problem);
        Assert.Equal((5000L, 5000L), (list.Recent[1].Size, list.Recent[1].Bytes));

        await drive.StopAsync();
        await drive.StartAsync();
        Assert.Equal(["seeded.txt", "big.bin"], (await drive.Engine.GetTransfersAsync()).Recent.Select(t => t.Path).Where(p => p != "wrong.txt"));
    }

    /// <summary>
    /// A file the server adds is put in its folder by the background sync, and
    /// Explorer is told the folder changed: a window open on it shows the file
    /// without a refresh.
    /// </summary>
    [SkippableFact]
    public async Task AFileTheServerAdds_IsToldToExplorer()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "added.txt", "from the server"u8.ToArray());
        var added = drive.Next("Server added in '': added.txt");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await added.WaitAsync(Timeout);

        Assert.True(File.Exists(drive.PathOf("added.txt")), "The file the server added is not in the folder.");
        Assert.Equal([drive.Root], drive.Told);
    }

    /// <summary>The engine through the rclone the service starts for itself, as the installed app runs.</summary>
    [SkippableFact]
    public async Task TheEngine_UploadsThroughTheRcloneItRunsItself()
    {
        Skip.IfNot(Prerequisites.RcloneAvailable, "rclone is not on PATH.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        var folder = Path.Combine(Path.GetTempPath(), "opencfdrive-upload", Guid.NewGuid().ToString("N"));
        var data = Path.Combine(folder, "server");
        Directory.CreateDirectory(data);
        var config = Path.Combine(folder, "rclone.conf");
        File.WriteAllText(config, $"[files]\ntype = alias\nremote = {data}\n");
        await using (var daemon = await RcloneDaemon.StartAsync(
            new RcloneProgram(Prerequisites.RcloneExe, RcloneSource.Chosen), config, Path.Combine(folder, "rclone.log"), null, CancellationToken.None))
        await using (var drive = new Drive(output, daemon.Endpoint, "files:"))
        {
            await drive.StartAsync();
            var sent = drive.Next("Uploaded 'what？.txt'");
            File.WriteAllText(drive.PathOf("what？.txt"), "through its own rclone");
            await sent.WaitAsync(Timeout);
            var arrived = Assert.Single(Directory.GetFiles(data));
            Assert.Equal("through its own rclone", File.ReadAllText(arrived));
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// A file the server had when its folder was listed, and that is gone when
    /// an upload into that folder ends, goes here then too: not only once the
    /// run's other uploads have ended. rclone's temporary file of a big upload
    /// (moved onto the file at its end) is such a file; another upload of the
    /// run still on its way here.
    /// </summary>
    [SkippableFact]
    public async Task AFileGoneWhenAnUploadIntoItsFolderEnds_GoesHere_WhileOtherUploadsAreOnTheirWay()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        const string partial = "big.bin.abcd1234.partial";
        RcloneTestEnvironment.PutFile(env.WebDavUrl, partial, "part of big.bin"u8.ToArray());
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        Assert.True(File.Exists(drive.PathOf(partial)), "the drive did not show the server's file");

        // Made while the drive is stopped: both are sent by the same run.
        await drive.StopAsync();
        MakeFile(drive.Root, "big.bin", 300_000);
        MakeFile(drive.Root, "small.txt", 100);
        var big = server.HoldUploadsOf("/big.bin");
        var small = server.HoldUploadsOf("/small.txt");
        var gone = drive.Next($"Server deleted '{partial}'");
        var starting = drive.StartAsync();
        await Task.WhenAll(big.Reached, small.Reached).WaitAsync(Timeout);

        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, partial);
        small.Release();
        await gone.WaitAsync(Timeout);
        Assert.False(File.Exists(drive.PathOf(partial)));
        var lines = drive.Lines.ToList();
        Assert.True(
            lines.FindIndex(l => l.Contains("Uploaded 'small.txt'", StringComparison.Ordinal)) <
            lines.FindIndex(l => l.Contains($"Server deleted '{partial}'", StringComparison.Ordinal)),
            "the file went before the upload into its folder ended");
        Assert.False(lines.Any(l => l.Contains("Uploaded 'big.bin'", StringComparison.Ordinal)), "the other upload had ended");

        big.Release();
        await starting.WaitAsync(Timeout);
        Assert.Equal(300_000, RcloneTestEnvironment.GetFile(env.WebDavUrl, "big.bin").Length);
        Assert.Equal(100, RcloneTestEnvironment.GetFile(env.WebDavUrl, "small.txt").Length);
        Assert.Empty(drive.Problems);
    }

    /// <summary>Through another process: what a program does to a file of the drive.</summary>
    private static void Edit(string path, string content) => Run($"/c echo {content}> \"{path}\"");

    private static void Run(string arguments) => Assert.Equal(0, TryRun(arguments));

    /// <summary>Through another process, as <see cref="Run"/>, which may fail: its exit code.</summary>
    private static int TryRun(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", arguments) { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string MakeFile(string folder, string name, int size)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, new string('x', size));
        return path;
    }

    /// <summary>A WebDAV remote that takes streams and keeps times (ownCloud's kind), unlike the environment's own; or a plain one ("other").</summary>
    private static async Task AddRemoteAsync(string rcUrl, string name, string url, string vendor = "owncloud")
    {
        using var client = new HttpClient();
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            name,
            type = "webdav",
            parameters = new { url, vendor, user = "demo", pass = "demo" },
            opt = new { obscure = true },
        });
        using var response = await client.PostAsync($"{rcUrl}/config/create", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A drive of its own, run by the engine in this process.</summary>
    private sealed class Drive(ITestOutputHelper output, RcloneEndpoint endpoint, string remote) : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-upload", Guid.NewGuid().ToString("N"));
        private readonly ConcurrentDictionary<TaskCompletionSource<string>, string> _awaited = new();

        public string Root => Path.Combine(_folder, "drive");

        public CloudSyncEngine Engine { get; private set; } = null!;

        /// <summary>What the user would be told.</summary>
        public ConcurrentQueue<string> Problems { get; } = new();

        /// <summary>The folders Explorer was told changed.</summary>
        public ConcurrentQueue<string> Told { get; } = new();

        /// <summary>The engine's messages, in order.</summary>
        public ConcurrentQueue<string> Lines { get; } = new();

        public string PathOf(string name) => Path.Combine(Root, name);

        public async Task StartAsync()
        {
            Directory.CreateDirectory(_folder);
            Engine = new CloudSyncEngine(Root, remote, endpoint, Path.Combine(_folder, "state.db"), Log, folderChanged: Told.Enqueue);
            Engine.ProblemReported += message =>
            {
                Problems.Enqueue(message);
                Log(message);
            };
            var status = await Engine.InitializeAsync().WaitAsync(Timeout);
            Assert.True(status.Registered && status.Connected, "the drive was not registered and connected");
            Engine.StartWatcher();
            Engine.StartBackgroundSync();

            // Opened by another program, as Explorer does: from then on the
            // background sync looks at it.
            Run($"/c dir /b \"{Root}\"");
            await Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        public Task StopAsync() => Engine.DisposeAsync().AsTask();

        /// <summary>The engine's next message with this in it.</summary>
        public Task<string> Next(string text)
        {
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited[source] = text;
            return source.Task;
        }

        private void Log(string message)
        {
            Lines.Enqueue(message);
            foreach (var (source, text) in _awaited)
            {
                if (message.Contains(text, StringComparison.Ordinal) && _awaited.TryRemove(source, out _))
                {
                    source.TrySetResult(message);
                }
            }

            try
            {
                output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // After the test.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            new SyncRootRegistrar().Unregister(Root);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: LeftoverTestDrives clears it later.
            }
        }
    }
}
