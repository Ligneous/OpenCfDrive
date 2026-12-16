using System.Security.Cryptography;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests;

public sealed class MigrationPreflightTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("inventory-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Source(Func<string, InventoryListing> list) : IRemoteInventory
    {
        public List<string> Requests { get; } = [];

        public Task<InventoryListing> ListAsync(string directory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(directory);
            return Task.FromResult(list(directory));
        }
    }

    private static CloudItem Entry(string path, string? hash = null, long size = 3, bool directory = false) =>
        new() { Name = Path.GetFileName(path), Path = path, Size = size, IsDirectory = directory, Hash = hash };

    private static Source Complete(params CloudItem[] items) => new(_ => new(items, true));

    private string Put(string name, string text = "abc")
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private const string Md5 = "md5:900150983cd24fb0d6963f7d28e17f72";

    [Fact]
    public async Task LongNestedNameKeepsItsIdentityThroughTheHashReopen()
    {
        var first = new string('a', 135);
        var parent = first + "/" + new string('b', 135);
        var file = parent + "/résumé.txt";
        var path = Put(file);
        Assert.True(path.Length >= 260);
        var source = new Source(dir => new(dir switch
        {
            "" => [Entry(first, directory: true)],
            var d when d == first => [Entry(parent, directory: true)],
            var d when d == parent => [Entry(file, Md5)],
            _ => throw new InvalidOperationException()
        }, true));
        var report = await MigrationPreflight.ScanAsync(_root, source);
        Assert.Equal(1, report.Counts[Finding.Identical]);
        Assert.Equal(3, report.BytesHashed);
        Assert.Equal(3, report.ReusableBytes);
        Assert.Equal("abc", File.ReadAllText(path));

        using var inventory = new LocalInventory(Path.GetDirectoryName(path)!, null);
        var original = Assert.Single(inventory.Children(parent, default));
        Assert.True(LocalInventory.Current(_root, original));
        foreach (var alias in new[] { "./", "missing/../", "/", "child./../" })
            Assert.False(LocalInventory.Current(_root, original with { Path = alias + file }));
        Assert.False(LocalInventory.Current(_root, original with { Path = file + "::$DATA" }));
        var time = File.GetLastWriteTimeUtc(path);
        File.Move(path, path + ".saved");
        File.WriteAllText(path, "xyz");
        File.SetLastWriteTimeUtc(path, time);
        Assert.False(LocalInventory.Current(_root, original));
        await Assert.ThrowsAsync<IOException>(() =>
            LocalInventory.HashAsync(_root, original, "md5", _ => Assert.Fail("Read a replacement."), default));
    }

    [Fact]
    public async Task ClassifiesWithoutChangingTheTreeAndReportsEvidence()
    {
        var match = Put("same");
        var changed = Put("different", "xyz");
        var timestamp = File.GetLastWriteTimeUtc(match);
        File.SetLastWriteTimeUtc(changed, timestamp);
        Put("local");
        Put("unknown");
        Put("type");
        var before = Directory.GetFiles(_root).Order().ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), File.ReadAllText(p)));
        var report = await MigrationPreflight.ScanAsync(_root, Complete(
            Entry("same", Md5.ToUpperInvariant()),
            new CloudItem { Path = "different", Name = "different", Size = 3, ModifiedTime = timestamp, Hash = Md5 },
            Entry("remote"), Entry("unknown"), Entry("type", directory: true)));

        foreach (var kind in Enum.GetValues<Finding>().Except([Finding.Directory]))
            Assert.Equal(1, report.Counts[kind]);
        Assert.Equal(5, report.LocalFiles);
        Assert.Equal(4, report.RemoteFiles);
        Assert.Equal(1, report.RemoteDirectories);
        Assert.Equal(15, report.LocalBytes);
        Assert.Equal(12, report.RemoteBytes);
        Assert.Equal(3, report.ReusableBytes);
        Assert.Equal(6, report.BytesHashed);
        Assert.Equal(Md5, report.Rows.Single(r => r.Finding == Finding.Identical).LocalHash);
        Assert.Equal("different", report.Rows.Single(r => r.Finding == Finding.Different).LocalPath);
        Assert.False(report.RemoteComplete); // A type conflict blocked a subtree.
        Assert.Equal(before, Directory.GetFiles(_root).Order().ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), File.ReadAllText(p))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("md5:xyz")]
    [InlineData("md5:")]
    [InlineData("quickxor:0123456789abcdef")]
    [InlineData("sha256:900150983cd24fb0d6963f7d28e17f72")]
    public async Task NeverFallsBackToSizeOrTimestamp(string? hash)
    {
        Put("item");
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry("item", hash)));
        Assert.Equal(Finding.Unknown, Assert.Single(result.Rows).Finding);
        Assert.Equal(0, result.BytesHashed);
        Assert.Equal(0, result.ReusableBytes);
    }

    [Fact]
    public async Task UsesTheListedAlgorithmAndRejectsContradictoryLengths()
    {
        Put("one");
        Put("two");
        var sha = "sha256:" + Convert.ToHexString(SHA256.HashData("abc"u8));
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry("one", sha), Entry("two", Md5, 5)));
        Assert.Equal(1, result.Counts[Finding.Identical]);
        Assert.Equal(1, result.Counts[Finding.Unknown]);
        Assert.Equal(3, result.ReusableBytes);
    }

    [Fact]
    public async Task WalksPairedAndOneSidedDirectoriesWithoutInventingRequests()
    {
        Put("paired/item");
        Put("offline/child");
        var source = new Source(path => path switch
        {
            "" => new([Entry("paired", directory: true), Entry("online", directory: true)], true),
            "paired" => new([Entry("paired/item", Md5)], true),
            "online" => new([Entry("online/child")], true),
            _ => throw new Exception("Unexpected remote traversal")
        });
        var result = await MigrationPreflight.ScanAsync(_root, source);
        Assert.Equal(6, source.Requests.Count);
        Assert.Equal(2, source.Requests.Count(p => p == ""));
        Assert.Equal(2, source.Requests.Count(p => p == "online"));
        Assert.Equal(2, source.Requests.Count(p => p == "paired"));
        Assert.True(result.LocalComplete && result.RemoteComplete);
        Assert.Equal(2, result.LocalDirectories);
        Assert.Equal(2, result.RemoteDirectories);
        Assert.Equal(1, result.Counts[Finding.Directory]);
        Assert.Equal(1, result.Counts[Finding.Identical]);
        Assert.Equal(2, result.Counts[Finding.LocalOnly]);
        Assert.Equal(2, result.Counts[Finding.RemoteOnly]);
    }

    [Theory]
    [InlineData("item", "ITEM")]
    [InlineData("café", "cafe\u0301")]
    [InlineData("item", "item.")]
    [InlineData("item", "item ")]
    public async Task PreservesAmbiguousSpellings(string left, string right)
    {
        Put(left);
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry(right, Md5)));
        var conflict = Assert.Single(result.Rows);
        Assert.Equal(Finding.Conflict, conflict.Finding);
        Assert.Equal(left, conflict.LocalPath);
        Assert.Equal(right, conflict.RemotePath);
        Assert.Equal(0, result.BytesHashed);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/outside")]
    [InlineData("..")]
    [InlineData("a\\b")]
    [InlineData("NUL.txt")]
    [InlineData("LPT1")]
    [InlineData("a:b")]
    [InlineData("trailing.")]
    public async Task UnsafeNamesNeverBecomeTraversalTargets(string name)
    {
        var remote = Complete(Entry(name, directory: true));
        var report = await MigrationPreflight.ScanAsync(_root, remote);
        Assert.Single(remote.Requests);
        Assert.Equal(1, report.Counts[Finding.Conflict]);
        Assert.Equal(0, report.Counts[Finding.RemoteOnly]);
    }

    [Fact]
    public async Task CollisionsAndRepeatedEntriesInvalidateAbsence()
    {
        Put("elsewhere");
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry("x"), Entry("X"), Entry("x")));
        Assert.False(result.RemoteComplete);
        Assert.Equal(3, result.Counts[Finding.Conflict]);
        Assert.Equal(0, result.Counts[Finding.LocalOnly]);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task IncompleteInventoryCannotAuthorizeAbsence(string failure)
    {
        Put("item");
        var report = await MigrationPreflight.ScanAsync(_root, new Source(_ => failure switch
        {
            "network" => throw new HttpRequestException("not public"),
            "timeout" => throw new TaskCanceledException(),
            _ => new([Entry("elsewhere")], false)
        }));
        Assert.False(report.RemoteComplete);
        Assert.False(report.Cancelled);
        Assert.Equal(0, report.Counts[Finding.LocalOnly] + report.Counts[Finding.RemoteOnly]);
        Assert.Contains(report.Rows, r => r.Reason == "incomplete-list");
        Assert.DoesNotContain("not public", System.Text.Json.JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task MissingLocalRootNeverMeansRemoteOnly()
    {
        var result = await MigrationPreflight.ScanAsync(Path.Combine(_root, "missing"), Complete(Entry("item")));
        Assert.False(result.LocalComplete);
        Assert.Equal(0, result.Counts[Finding.RemoteOnly]);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task RechecksTheLocalSnapshotAfterTheRemoteRequest()
    {
        var path = Put("item");
        var result = await MigrationPreflight.ScanAsync(_root, new Source(_ =>
        {
            File.WriteAllText(path, "replacement");
            return new([Entry("item", Md5)], true);
        }));
        Assert.Equal(0, result.BytesHashed);
        Assert.Contains(result.Rows, r => r.LocalPath == "item" && r.Finding == Finding.Unknown);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("partial")]
    [InlineData("collision")]
    [InlineData("replaced")]
    public async Task RevalidatesHashCandidatesBeforeCountingReusableBytes(string drift)
    {
        var file = Put("item");
        var calls = 0;
        var original = Entry("item", Md5);
        var source = new Source(_ =>
        {
            if (++calls == 1) return new([original], true);
            if (drift == "replaced") File.WriteAllText(file, "new value");
            return drift switch
            {
                "hash" => new([Entry("item", "md5:" + new string('a', 32))], true),
                "missing" => new([], true),
                "timeout" => throw new TaskCanceledException(),
                "collision" => new([original, Entry("ITEM")], true),
                _ => new([original], drift != "partial")
            };
        });
        var report = await MigrationPreflight.ScanAsync(_root, source);
        Assert.Equal(2, calls);
        Assert.Equal(Finding.Unknown, Assert.Single(report.Rows).Finding);
        Assert.Equal(0, report.ReusableBytes);
    }

    [Fact]
    public async Task IncompletePageCannotSupplyReuseEvidence()
    {
        Put("item");
        var report = await MigrationPreflight.ScanAsync(_root, new Source(_ => new([Entry("item", Md5)], false)));
        Assert.Equal(0, report.BytesHashed);
        Assert.Equal(0, report.ReusableBytes);
        Assert.False(report.RemoteComplete);
    }

    [Fact]
    public async Task LatePageFailureAlsoInvalidatesEarlierAbsenceCandidates()
    {
        Put("local");
        Put("match");
        var calls = 0;
        var source = new Source(_ => new([Entry("match", Md5), Entry("remote")], ++calls == 1));
        var result = await MigrationPreflight.ScanAsync(_root, source);
        Assert.False(result.RemoteComplete);
        Assert.Equal(0, result.ReusableBytes);
        Assert.Equal(3, result.Counts[Finding.Unknown]);
        Assert.Equal(0, result.Counts[Finding.LocalOnly] + result.Counts[Finding.RemoteOnly]);
    }

    [Fact]
    public async Task UntrustedTreeCanBeObservedButNeverProvesAbsenceOrReuse()
    {
        Directory.CreateDirectory(Path.Combine(_root, "folder"));
        Put("folder/item");
        Put("folder/local");
        var source = new Source(path => path == ""
            ? new([Entry("folder", directory: true)], false, ObservationOnly: true)
            : new([Entry("folder/item", Md5), Entry("folder/remote")], true));
        var report = await MigrationPreflight.ScanAsync(_root, source);
        Assert.Equal(new[] { "", "folder" }, source.Requests);
        Assert.True(report.Partial);
        Assert.Equal(2, report.LocalFiles);
        Assert.Equal(2, report.RemoteFiles);
        Assert.Equal(0, report.BytesHashed);
        Assert.Equal(0, report.ReusableBytes);
        Assert.All(report.Rows, row => Assert.Equal(Finding.Unknown, row.Finding));
    }

    [Fact]
    public async Task RechecksEvenWhenThereAreOnlyAbsenceCandidates()
    {
        Put("item");
        var calls = 0;
        var report = await MigrationPreflight.ScanAsync(_root, new Source(_ =>
            ++calls == 1 ? new([], true) : new([Entry("item")], true)));
        Assert.Equal(2, calls);
        Assert.True(report.Partial);
        Assert.Equal(Finding.Unknown, Assert.Single(report.Rows).Finding);
    }

    [Fact]
    public async Task SameNameLengthAndTimeDoNotHideReplacement()
    {
        var path = Put("item");
        var time = File.GetLastWriteTimeUtc(path);
        var calls = 0;
        var report = await MigrationPreflight.ScanAsync(_root, new Source(_ =>
        {
            if (++calls == 2)
            {
                File.Move(path, path + ".old");
                File.WriteAllText(path, "xyz");
                File.SetLastWriteTimeUtc(path, time);
            }
            return new([Entry("item", Md5)], true);
        }));
        Assert.Equal(3, report.BytesHashed);
        Assert.Equal(0, report.ReusableBytes);
        Assert.Equal(Finding.Unknown, Assert.Single(report.Rows).Finding);
    }

    [Fact]
    public async Task DirectoryLimitStopsBeforeDrawingConclusions()
    {
        Put("item");
        var entries = Enumerable.Repeat(Entry("item", Md5), MigrationPreflight.DirectoryLimit + 1).ToArray();
        var result = await MigrationPreflight.ScanAsync(_root, Complete(entries));
        Assert.False(result.RemoteComplete);
        Assert.True(result.Limited && result.Partial);
        Assert.Equal(1, result.UnscannedDirectories);
        Assert.Equal(MigrationPreflight.DirectoryLimit, result.RemoteFiles);
        Assert.Equal("directory-limit", Assert.Single(result.Rows).Reason);
        Assert.Equal(0, result.BytesHashed);
    }

    [Fact]
    public async Task LockedFileIsUnknown()
    {
        using var locked = File.Open(Put("item"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry("item", Md5)));
        Assert.Equal(Finding.Unknown, Assert.Single(result.Rows).Finding);
        Assert.Equal(0, result.BytesHashed);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Offline)]
    [InlineData((FileAttributes)0x00400000)]
    [InlineData((FileAttributes)0x00040000)]
    public void RejectsRecallAndReparseFlagsBeforeReading(FileAttributes flag)
    {
        Assert.False(LocalInventory.Safe(flag));
        Assert.False(LocalInventory.Safe(flag | FileAttributes.Directory));
    }

    [Fact]
    public async Task StreamsLargeInventoryWithBoundedPreviewAndPartialCancellation()
    {
        var items = Enumerable.Range(0, 20000).Select(i => Entry($"file-{i}")).ToArray();
        var seen = 0;
        var report = await MigrationPreflight.ScanAsync(_root, Complete(items), _ => seen++, previewLimit: 3);
        Assert.True(report.PreviewTruncated);
        Assert.Equal(3, report.Rows.Count);
        Assert.Equal(items.Length, seen);
        Assert.Equal(60000, report.RemoteBytes);

        using var stop = new CancellationTokenSource();
        var partial = await MigrationPreflight.ScanAsync(_root, Complete(items), _ => stop.Cancel(),
            cancellationToken: stop.Token);
        Assert.True(partial.Cancelled);
        Assert.False(partial.RemoteComplete);
        Assert.Single(partial.Rows);
    }

    private sealed class Callback(Action<ScanProgress> callback) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => callback(value);
    }

    [Fact]
    public async Task CanCancelDuringHashing()
    {
        Put("large", new string('a', 4 * 1024 * 1024));
        using var cancel = new CancellationTokenSource();
        var result = await MigrationPreflight.ScanAsync(_root, Complete(Entry("large", Md5, 4 * 1024 * 1024)),
            progress: new Callback(p => { if (p.BytesHashed > 0) cancel.Cancel(); }), cancellationToken: cancel.Token);
        Assert.True(result.Cancelled);
        Assert.InRange(result.BytesHashed, 1, 4 * 1024 * 1024 - 1);
        Assert.Equal(0, result.ReusableBytes);
    }
}
