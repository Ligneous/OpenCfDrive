using System.Text.Json;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests;

public sealed class PreflightEvidenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("evidence-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Source(Func<int, InventoryListing> list) : IRemoteInventory
    {
        private int _calls;
        public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult(list(++_calls));
    }

    private static CloudItem FileEntry(string name, string hash = "900150983cd24fb0d6963f7d28e17f72") =>
        new() { Path = name, Name = name, Size = 3, Hash = "md5:" + hash };

    [Theory]
    [InlineData("stable", ContentEvidence.Match)]
    [InlineData("different", ContentEvidence.Mismatch)]
    [InlineData("drift", ContentEvidence.Unverified)]
    [InlineData("untrusted", ContentEvidence.Unverified)]
    [InlineData("collision", ContentEvidence.Unverified)]
    [InlineData("partial", ContentEvidence.Unverified)]
    public async Task FileEvidenceCannotPromoteAnIncompleteScope(string mode, ContentEvidence expected)
    {
        File.WriteAllText(Path.Combine(_root, "item"), "abc");
        File.WriteAllText(Path.Combine(_root, "local"), "xyz");
        var source = new Source(call =>
        {
            var changed = mode == "different" || (call == 2 && mode == "drift");
            var pair = changed ? FileEntry("item", "d16fb36f0911f878998c136191af705e") : FileEntry("item");
            return new([pair, FileEntry(mode == "collision" ? "ITEM" : "remote")], false,
                ObservationOnly: mode != "partial", TrustedObservations: mode != "untrusted");
        });
        var result = await MigrationPreflight.ScanAsync(_root, source);
        var row = Assert.Single(result.Rows, r => r.LocalPath == "item");
        Assert.Equal(expected, row.Content);
        Assert.Equal(0, result.ReusableBytes);
        Assert.Equal(6, result.UncertainLocalBytes);
        Assert.Equal(expected == ContentEvidence.Match ? 3 : 0, result.MatchedBytes);
        Assert.True(result.Partial);
        Assert.Equal(0, result.Counts[Finding.LocalOnly] + result.Counts[Finding.RemoteOnly]);
        Assert.DoesNotContain(result.Rows, r => r.Scope == ScopeEvidence.Complete);
    }

    [Fact]
    public async Task AllRowsCanBeSearchedAndExportedWithoutSharingState()
    {
        using var store = new ReportStore();
        using var other = new ReportStore();
        var remote = new Source(_ => new(Enumerable.Range(0, 2001).Select(i => FileEntry($"Ä-{i:D4}%")).ToArray(), true));
        var report = await MigrationPreflight.ScanAsync(_root, remote, store.Append, previewLimit: 0);
        Assert.Empty(report.Rows);
        Assert.Throws<InvalidOperationException>(() => other.Finish(report));
        store.Finish(report);
        Assert.Equal(2001, store.Read(null, "%", 0).Total);
        Assert.Equal("Ä-2000%", Assert.Single(store.Read(Finding.RemoteOnly, "ä-2000%", 0).Rows).RemotePath);
        Assert.Equal(40, store.Read(null, "", 999).Index);
        Assert.Empty(store.Read(Finding.Conflict, "", 0).Rows);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Read(null, "", 0, 501));
        using var stream = new MemoryStream();
        store.Export(stream);
        stream.Position = 0;
        using var doc = JsonDocument.Parse(stream);
        Assert.Equal(2001, doc.RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(6003, doc.RootElement.GetProperty("summary").GetProperty("RemoteBytes").GetInt64());
    }

    [Fact]
    public void FailedExportsNeverPublishOrReplaceAReport()
    {
        var path = Path.Combine(_root, "report.json");
        Assert.Throws<IOException>(() => ReportStore.Publish(path, stream =>
        {
            stream.Write("{"u8);
            throw new IOException();
        }));
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(_root, "*.partial"));
        Assert.Throws<IOException>(() => ReportStore.Publish(path, stream =>
        {
            stream.Write("{}"u8);
            File.WriteAllText(path, "concurrent");
        }));
        Assert.Throws<IOException>(() => ReportStore.Publish(path, _ => throw new InvalidOperationException()));
        Assert.Equal("concurrent", File.ReadAllText(path));
        var fresh = Path.Combine(_root, "fresh.json");
        ReportStore.Publish(fresh, stream => stream.Write("{}"u8));
        Assert.Equal("{}", File.ReadAllText(fresh));
    }

    [Fact]
    public async Task CancellationExportsOnlyObservedRowsAndMarksTheSummary()
    {
        using var store = new ReportStore();
        using var stop = new CancellationTokenSource();
        var report = await MigrationPreflight.ScanAsync(_root, new Source(_ => new([FileEntry("item")], true)),
            row => { store.Append(row); stop.Cancel(); }, cancellationToken: stop.Token);
        store.Finish(report);
        using var stream = new MemoryStream();
        store.Export(stream);
        stream.Position = 0;
        using var doc = JsonDocument.Parse(stream);
        Assert.True(doc.RootElement.GetProperty("summary").GetProperty("Cancelled").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("rows").GetArrayLength());
    }
}
