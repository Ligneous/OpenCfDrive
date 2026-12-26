using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

public sealed class NativeEpochTests
{
    private sealed class Delayed : IRangeSource
    {
        public readonly TaskCompletionSource<Stream> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Stop;
        public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken token = default)
        {
            Stop = token;
            return Source.Task;
        }
    }

    [Fact]
    public async Task LateResponseCannotReachReplacedPlaceholder()
    {
        var old = new Delayed();
        using var epoch = new NativeEpoch(old);
        var binding = epoch.Capture();
        var pending = epoch.OpenRangeAsync("original", 0, 1);
        var drain = epoch.DrainAsync(default);
        Assert.True(old.Stop.IsCancellationRequested);
        Assert.False(drain.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => epoch.Replace(new Delayed()));
        var body = new MemoryStream([1]);
        old.Source.SetResult(body);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await drain;
        Assert.False(body.CanRead);
        var next = new Delayed();
        epoch.Replace(next);
        var called = false;
        Assert.Throws<IOException>(() => binding.Deliver(() => called = true));
        Assert.False(called);
        await Assert.ThrowsAsync<IOException>(() => binding.OpenRangeAsync("original", 0, 1));
        next.Source.SetResult(new MemoryStream([2]));
        using var read = await epoch.OpenRangeAsync("original", 0, 1);
        Assert.Equal(2, read.ReadByte());
    }

    [Fact]
    public async Task IdleIncludesReceiptAndResetsForTheNextLease()
    {
        using var epoch = new NativeEpoch(new Delayed());
        var binding = epoch.Capture();
        for (var i = 0; i < 2; ++i)
        {
            using var callback = binding.Enter();
            var receipt = false;
            var idle = binding.WaitForIdle(default);
            using (binding.Enter()) Assert.False(idle.IsCompleted);
            Assert.False(idle.IsCompleted);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => binding.WaitForIdle(cancelled.Token));
            binding.Deliver(() => receipt = true);
            callback.Dispose();
            await idle;
            Assert.True(receipt);
        }
        await epoch.DrainAsync(default);
        Assert.Throws<IOException>(() => { _ = binding.WaitForIdle(default); });
    }

    [Fact]
    public async Task DrainingWaitsForEveryCallbackAndRetiredGenerationsStayClosed()
    {
        using var epoch = new NativeEpoch(new Delayed());
        var past = new List<NativeEpoch.Generation>();
        for (int i = 0; i < 50; i++)
        {
            var generation = epoch.Capture();
            past.Add(generation);
            var leases = Enumerable.Range(0, 16).Select(_ => generation.Enter()).ToArray();
            var drain = epoch.DrainAsync(default);
            await Task.WhenAll(leases.Skip(1).Select(l => Task.Run(l.Dispose)));
            Assert.False(drain.IsCompleted);
            leases[0].Dispose();
            await drain;
            epoch.Replace(new Delayed());
        }
        foreach (var old in past) Assert.Throws<IOException>(() => old.Enter());
    }
}
