using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed class KoofrInventoryTests
{
    private const string Hash = "900150983cd24fb0d6963f7d28e17f72";
    private static readonly KoofrScope Expected = new("owner", "mount", "/lab/catalog", "koofr");
    private static readonly KoofrIdentity Identity = new(Expected, "owner", "device", "hosted", true, false, true, true);
    private static readonly NativeMember Item = new(Expected.Root, "a", false, 3, Hash, 1700000000123);

    private sealed class Source : IKoofrMetadata
    {
        internal NativeMember[] Members = [Item];
        internal NativeMember[]? Mapping;
        internal KoofrIdentity Seen = Identity;
        internal KoofrObject Info = new(Identity, ObjectSource.IndependentInfo, Item);
        internal bool Finished = true;
        internal string Binding = Expected.Binding;
        internal string MappedPath = "a";
        internal Action? During;
        internal int Lookups;

        public Task<NativeListing> NativeAsync(string directory, CancellationToken token) =>
            Task.FromResult(new NativeListing(Seen, Expected.Root, Members, Finished));

        public Task<MappedListing> MappingAsync(string directory, CancellationToken token) =>
            Task.FromResult(new MappedListing(Binding, directory, (Mapping ?? Members).Select(m => new CloudItem
            {
                Name = m.Name, Path = m.Name == "a" ? MappedPath : m.Name, Size = m.Size ?? -1,
                ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(1700000000123), Hash = "md5:" + Hash
            }).ToArray()));

        public Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token)
        {
            Lookups++;
            Assert.Equal("/api/v2/mounts/mount/files/info?path=%2Flab%2Fcatalog%2Fa", query.RequestTarget);
            During?.Invoke();
            return Task.FromResult(Info);
        }
    }

    [Fact]
    public async Task AgreementDoesNotAuthorizeAbsenceOrPlanning()
    {
        var temp = Directory.CreateTempSubdirectory();
        var root = temp.CreateSubdirectory("sample").FullName;
        var db = Path.Combine(temp.FullName, "plan.db");
        try
        {
            File.WriteAllText(Path.Combine(root, "a"), "abc");
            File.WriteAllText(Path.Combine(root, "unseen"), "keep");
            var source = new Source();
            var adapter = new KoofrInventory(Expected, source);
            var result = await adapter.ProbeAsync("", ["a"], default);
            Assert.Equal("a", Assert.Single(result.CheckedPaths));
            Assert.False(result.Observed.Complete);
            Assert.True(result.Observed.TrustedObservations && result.Observed.ObservationOnly);
            Assert.Equal(1, source.Lookups);
            using var report = new ReportStore();
            var preflight = await MigrationPreflight.ScanAsync(root, adapter, report.Append);
            report.Finish(preflight);
            Assert.True(preflight.Partial);
            Assert.Equal(3, preflight.MatchedBytes);
            Assert.Equal(1, report.Read(Finding.Unknown, "match", 0).Total);
            Assert.Equal(0, preflight.ReusableBytes);
            Assert.Equal(0, preflight.Counts[Finding.LocalOnly]);
            var store = new SqliteMetadataStore(db);
            store.Initialize();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.PreviewAdoptionAsync(root, adapter.Binding, adapter, default));
            Assert.Equal(0, store.Count());
            Assert.Equal("keep", File.ReadAllText(Path.Combine(root, "unseen")));
        }
        finally
        {
            SqliteMetadataStore.Delete(db);
            temp.Delete(true);
        }
    }

    [Fact]
    public void MappingRequiresTimeAndRetainsRootRelativeNames()
    {
        var row = """{"list":[{"Path":"folder/a","Name":"a","IsDir":false,"Size":3,"Hashes":{"md5":"900150983cd24fb0d6963f7d28e17f72"},"ModTime":"2023-11-14T22:13:20.123Z"}]}""";
        static MappedListing Decode(string text) => MappedListing.Decode(Expected.Binding, "folder",
            System.Text.Encoding.UTF8.GetBytes(text));
        var item = Assert.Single(Decode(row).Items);
        Assert.Equal("folder/a", item.Path);
        Assert.Equal("md5:" + Hash, item.Hash);
        Assert.Equal(Item.ModifiedMs, item.ModifiedTime?.ToUnixTimeMilliseconds());
        Assert.Throws<InvalidDataException>(() => Decode(row.Replace("folder/a", "outside/a")));
        Assert.Throws<InvalidDataException>(() => Decode(row.Replace("ModTime", "other")));
        Assert.Throws<System.Text.Json.JsonException>(() => Decode(row.Replace("3,", "3,\"Size\":4,")));
    }

    [Fact]
    public async Task OnlyTheRequestedSubsetHasIndependentEvidence()
    {
        var source = new Source { Members = [Item, Item with { Name = "other" }] };
        var adapter = new KoofrInventory(Expected, source);
        var result = await adapter.ProbeAsync("", ["a"], default);
        Assert.Equal(2, result.Observed.Items.Count);
        Assert.Equal("a", Assert.Single(result.CheckedPaths));
        Assert.False(result.Observed.Complete);
        source.Mapping = [Item];
        await Assert.ThrowsAsync<IOException>(() => adapter.ListAsync("", default));
        source.Mapping = [Item, Item with { Name = "OTHER" }];
        await Assert.ThrowsAsync<IOException>(() => adapter.ListAsync("", default));
        source.Members = [];
        source.Mapping = [];
        Assert.False((await adapter.ListAsync("", default)).Complete);
        await Assert.ThrowsAsync<IOException>(() => adapter.ProbeAsync("", ["a"], default));
        Assert.Equal(1, source.Lookups);
    }

    [Fact]
    public void InfoRequiresExactNamesAndTypedFields()
    {
        var json = """{"path":"/lab/catalog/a","name":"a","size":3,"hash":"900150983cd24fb0d6963f7d28e17f72","type":"file","modified":1700000000123}""";
        static NativeMember Parse(string text) => KoofrInventory.ParseInfo(System.Text.Encoding.UTF8.GetBytes(text));
        Assert.Equal(Item, Parse(json));
        Assert.Throws<IOException>(() => Parse(json.Replace("/a\"", "/b\"")));
        Assert.Throws<IOException>(() => Parse(json.Replace("size", "other")));
        Assert.Throws<IOException>(() => Parse(json.Replace("{", "{\"Name\":\"b\",")));
        Assert.Throws<IOException>(() => Parse(json.Replace(":3,", ":\"3\",")));
    }

    [Fact]
    public async Task RefuseIdentityNamespaceAndEvidenceChanges()
    {
        foreach (var bad in new[]
        {
            Identity with { Owner = "foreign" }, Identity with { Type = "other" },
            Identity with { Origin = "external" }, Identity with { Shared = true },
            Identity with { Primary = false }, Identity with { Read = false }, Identity with { Online = false },
            Identity with { Scope = Expected with { Account = "second" } },
            Identity with { Scope = Expected with { Mount = "second" } },
            Identity with { Scope = Expected with { Root = "/lab/Catalog" } },
            Identity with { Scope = Expected with { Backend = "alias" } }
        })
            await Refuses(new Source { Seen = bad });
        foreach (var bad in new[]
        {
            Item with { Name = "b" }, Item with { Parent = "/lab" }, Item with { Size = null },
            Item with { Name = "../a" }, Item with { Name = "CON" }, Item with { Md5 = null },
            Item with { Md5 = new string('0', 32) }, Item with { ModifiedMs = Item.ModifiedMs + 1 },
            Item with { Directory = true }, Item with { Size = 4 }
        })
        {
            await Refuses(new Source { Info = new(Identity, ObjectSource.IndependentInfo, bad) });
            await Refuses(new Source { Members = [bad] });
        }
        await Refuses(new Source { Info = new(Identity, ObjectSource.Projection, Item) });
        await Refuses(new Source { Info = new(Identity with { Read = false }, ObjectSource.IndependentInfo, Item) });
        await Refuses(new Source { MappedPath = "../a" });
        await Refuses(new Source { Binding = "unrelated" });
        await Refuses(new Source { Members = [] });
        await Refuses(new Source { Finished = false });
        await Refuses(new Source { Members = [Item, Item] });
        await Refuses(new Source { Members = [Item, Item with { Name = "A" }] });
        await Refuses(new Source { Members = [Item, Item with { Name = "é" }, Item with { Name = "e\u0301" }] });
        var source = new Source();
        source.During = () => source.Members = [Item, Item with { Name = "later" }];
        await Refuses(source);
        source.Members = [Item];
        source.During = () => source.Members = [];
        await Refuses(source);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new KoofrInventory(Expected, source).ProbeAsync("", ["a"], stop.Token));

        static Task Refuses(Source source) => Assert.ThrowsAsync<IOException>(() =>
            new KoofrInventory(Expected, source).ProbeAsync("", ["a"], default));
    }
}
