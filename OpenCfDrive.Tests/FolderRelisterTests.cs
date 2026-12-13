using System.Threading.Channels;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// The listing of a folder after an upload into it: at once, at most once a
/// gap per folder, always by a listing that starts after the upload ended,
/// and none once stopped.
/// </summary>
public sealed class FolderRelisterTests
{
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly ManualTime _time = new();
    private readonly Channel<(string Folder, DateTimeOffset At)> _listings = Channel.CreateUnbounded<(string, DateTimeOffset)>();

    /// <summary>What a listing does once it is counted.</summary>
    private Func<string, CancellationToken, Task> _during = (_, _) => Task.CompletedTask;

    [Fact]
    public async Task AFolder_IsListedAtOnce()
    {
        await using var relister = NewRelister();
        var start = _time.GetUtcNow();

        relister.Request("a");

        Assert.Equal(("a", start), await NextListing());
        await relister.Settled("a").WaitAsync(Limit);
        Assert.Null(_time.DueIn);
        Assert.False(_listings.Reader.TryRead(out _));
    }

    [Fact]
    public async Task UploadsEndingWithinAGap_ShareOneListing_AGapAfterTheLastOneBegan()
    {
        await using var relister = NewRelister();
        var start = _time.GetUtcNow();
        relister.Request("a");
        await NextListing();

        relister.Request("a");
        relister.Request("a");
        await _time.Scheduled(0).WaitAsync(Limit);
        Assert.Equal(Gap, _time.DueIn);
        Assert.False(_listings.Reader.TryRead(out _));

        _time.Pass(Gap);
        _time.Fire();
        Assert.Equal(("a", start + Gap), await NextListing());
        await relister.Settled("a").WaitAsync(Limit);
        Assert.False(_listings.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AnUploadEndingWhileItsFolderIsListed_GetsAListingAfterThatOne()
    {
        // The listing on its way may have been taken before the upload ended.
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _during = (_, _) => first.Task;
        await using var relister = NewRelister();
        var start = _time.GetUtcNow();
        relister.Request("a");
        await NextListing();

        relister.Request("a");
        relister.Request("a");
        first.SetResult();
        await _time.Scheduled(0).WaitAsync(Limit);
        _time.Pass(Gap);
        _time.Fire();

        Assert.Equal(("a", start + Gap), await NextListing());
        await relister.Settled("a").WaitAsync(Limit);
        Assert.False(_listings.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AFolderAskedForAgainAfterItsGap_IsListedAtOnce()
    {
        await using var relister = NewRelister();
        var start = _time.GetUtcNow();
        relister.Request("a");
        await NextListing();
        await relister.Settled("a").WaitAsync(Limit);

        _time.Pass(Gap);
        relister.Request("a");

        Assert.Equal(("a", start + Gap), await NextListing());
        Assert.Null(_time.DueIn);
    }

    [Fact]
    public async Task Folders_DoNotWaitForEachOther()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _during = (folder, _) => folder == "a" ? held.Task : Task.CompletedTask;
        await using var relister = NewRelister();

        relister.Request("a");
        Assert.Equal("a", (await NextListing()).Folder);
        relister.Request("b");

        Assert.Equal("b", (await NextListing()).Folder);
        held.SetResult();
    }

    [Fact]
    public async Task Stopped_NothingMoreIsListed_AndTheListingOnItsWayIsWaitedFor()
    {
        _during = (_, token) => Task.Delay(Timeout.Infinite, token);
        var relister = NewRelister();
        relister.Request("a");
        await NextListing();
        relister.Request("a");

        await relister.DisposeAsync().AsTask().WaitAsync(Limit);
        await relister.DisposeAsync().AsTask().WaitAsync(Limit);

        Assert.True(relister.Settled("a").IsCompleted);
        relister.Request("b");
        Assert.True(relister.Settled("b").IsCompleted);
        Assert.False(_listings.Reader.TryRead(out _));
        Assert.Null(_time.DueIn);
    }

    private FolderRelister NewRelister() => new(
        (folder, token) =>
        {
            _listings.Writer.TryWrite((folder, _time.GetUtcNow()));
            return _during(folder, token);
        },
        Gap,
        _time);

    private async Task<(string Folder, DateTimeOffset At)> NextListing() =>
        await _listings.Reader.ReadAsync().AsTask().WaitAsync(Limit);
}
