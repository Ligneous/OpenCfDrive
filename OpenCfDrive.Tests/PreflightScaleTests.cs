using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using System.Diagnostics;
using System.Security.Cryptography;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

[CollectionDefinition("Preflight measurements", DisableParallelization = true)]
public sealed class PreflightMeasurementCollection { }

[Collection("Preflight measurements")]
public sealed class PreflightScaleTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("inventory-load-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Data(Func<string, InventoryListing> get) : IRemoteInventory
    {
        public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult(get(directory));
    }

    private sealed class Progress(Action<ScanProgress> record) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => record(value);
    }

    [Theory]
    [InlineData(10, 1000)]
    [InlineData(10, 10000)]
    [InlineData(100, 10000)]
    [InlineData(1, 100000)]
    public async Task GeneratedMetadataIsCountedWithoutRetainingTheTree(int folders, int perFolder)
    {
        var clock = Stopwatch.StartNew();
        var source = new Data(path => path == ""
            ? new(Enumerable.Range(0, folders).Select(i => new CloudItem
                { Name = $"d{i}", Path = $"d{i}", IsDirectory = true }).ToArray(), true)
            : new(Enumerable.Range(0, perFolder).Select(i => new CloudItem
                { Name = $"i{i}", Path = $"{path}/i{i}", Size = 11 }).ToArray(), true));
        using var store = new ReportStore();
        var report = await MigrationPreflight.ScanAsync(_root, source, store.Append, previewLimit: 16);
        store.Finish(report);
        var scanMs = clock.ElapsedMilliseconds;
        var firstPage = store.Read(null, "", 0);
        var last = store.Read(Finding.RemoteOnly, "", long.MaxValue);
        Assert.Equal(50, firstPage.Rows.Count);
        Assert.Equal((report.Entries - 1) / 50, last.Index);
        output.WriteLine($"Scan+SQLite ms={scanMs}, first+last pages ms={clock.ElapsedMilliseconds - scanMs}");
        Assert.Equal(report.Entries, last.Total);
        var needle = $"d0/i{perFolder - 1}";
        Assert.Equal(needle, Assert.Single(store.Read(null, needle, 0).Rows).RemotePath);
        var files = (long)folders * perFolder;
        Assert.Equal(files, report.RemoteFiles);
        Assert.Equal(folders, report.RemoteDirectories);
        Assert.Equal(files * 11, report.RemoteBytes);
        Assert.Equal(0, report.ReusableBytes);
        Assert.Equal(files + folders, report.Counts[Finding.RemoteOnly]);
        Assert.False(report.Partial);
        Assert.Equal(16, report.Rows.Count);
        Assert.True(report.PreviewTruncated);
        using var process = Process.GetCurrentProcess();
        output.WriteLine($"Metadata files={files}, width={perFolder}, ms={clock.ElapsedMilliseconds}, host peak MiB={process.PeakWorkingSet64 >> 20}");
    }

    [Fact]
    public async Task MeasuresContentThroughputAndCancellationSeparately()
    {
        const int mib = 64;
        var block = new byte[1024 * 1024];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var file = File.Create(Path.Combine(_root, "data")))
        {
            for (var i = 0; i < mib; i++)
            {
                block[0] = (byte)i;
                file.Write(block);
                sha.AppendData(block);
            }
        }
        var entry = new CloudItem { Name = "data", Path = "data", Size = mib * block.Length,
            Hash = "sha256:" + Convert.ToHexString(sha.GetHashAndReset()) };
        var source = new Data(_ => new([entry], true));
        var clock = Stopwatch.StartNew();
        var report = await MigrationPreflight.ScanAsync(_root, source);
        clock.Stop();
        Assert.Equal(entry.Size, report.LocalBytes);
        Assert.Equal(entry.Size, report.RemoteBytes);
        Assert.Equal(entry.Size, report.BytesHashed);
        Assert.Equal(entry.Size, report.ReusableBytes);
        using var stop = new CancellationTokenSource();
        var delay = new Stopwatch();
        var cancelled = await MigrationPreflight.ScanAsync(_root, source, progress: new Progress(p =>
        {
            if (p.BytesHashed >= block.Length && !stop.IsCancellationRequested)
            {
                delay.Start();
                stop.Cancel();
            }
        }), cancellationToken: stop.Token);
        delay.Stop();
        Assert.True(cancelled.Cancelled && cancelled.Partial);
        Assert.Equal(0, cancelled.ReusableBytes);
        Assert.InRange(cancelled.BytesHashed, block.Length, block.Length + 256 * 1024);
        using var process = Process.GetCurrentProcess();
        output.WriteLine($"Hash MiB/s={mib / clock.Elapsed.TotalSeconds:F1}, cancellation ms={delay.Elapsed.TotalMilliseconds:F2}, host peak MiB={process.PeakWorkingSet64 >> 20}");
    }
}
