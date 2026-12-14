using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Fixture = OpenCfDrive.Tests.RemoteListingSafetyTests.Fixture;

namespace OpenCfDrive.Tests;

public sealed class SyncRecoveryTests
{
    private const string Version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"2025-01-01T00:00:00Z"}}""";
    private const string Sibling = """{"list":[{"Path":"d/y","Name":"y","Size":4,"IsDir":false,"ModTime":"2025-01-01T00:00:00Z"}]}""";
    private const string Missing = """{"item":null}""";
    private static readonly DateTimeOffset Stamp = DateTimeOffset.Parse("2025-01-01T00:00:00Z");

    private static void Track(Fixture f, string path)
    {
        f.Store.UpsertFile(path, Path.Combine(f.Root, path.Replace('/', Path.DirectorySeparatorChar)), path,
            0, true, false, 4, Stamp, true);
    }

    private static void Queue(Fixture f, bool tree = false)
    {
        Track(f, "d/x");
        Track(f, "d/y");
        Track(f, "safe");
        File.WriteAllText(Path.Combine(f.Root, "safe"), "keep");
        if (tree) Directory.Delete(f.Folder);
        f.Store.AddPendingChange(PendingChangeKind.Delete, tree ? "d/" : "d/x", tree ? f.Folder : f.Sentinel);
    }

    // The parent owns the synthetic backend. Withhold the reply at an
    // actual RC boundary, terminate only our child, then reopen the journal.
    private static async Task Interrupt(Fixture f, Guid id, string barrier, HashSet<string> remote)
    {
        var assembly = typeof(SyncRecoveryTests).Assembly.Location;
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, "runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(assembly, "deps.json"), typeof(SyncCrashProbe.Probe).Assembly.Location }
        };
        using var child = Process.Start(info)!;
        try
        {
            child.StandardInput.WriteLine(id.ToString("N"));
            child.StandardInput.WriteLine(f.Port);
            child.StandardInput.WriteLine(barrier);
            child.StandardInput.Close();
            var exited = child.WaitForExitAsync();
            async Task<HttpListenerContext> Request()
            {
                var request = f.NextRequest();
                if (await Task.WhenAny(request, exited) == exited)
                    throw new InvalidOperationException($"Probe exited before barrier ({child.ExitCode}).");
                return await request;
            }

            if (barrier is "after" or "partial")
            {
                await f.Reply("stat", Version);
                if (barrier == "partial")
                {
                    Assert.True(remote.Remove("x"));
                    await f.Reply("deletefile", "{}");
                }
            }
            if (barrier == "move") await f.Reply("list", """{"list":[]}""");
            if (barrier == "overwrite")
            {
                await f.Reply("stat", Version);
                await f.Reply("stat", Missing);
            }
            var pending = await Request();
            var expected = barrier switch
            {
                "after" => "deletefile",
                "move" => "movefile",
                "overwrite" => "uploadfile",
                _ => "stat"
            };
            Assert.Equal("/operations/" + expected, pending.Request.Url!.AbsolutePath);
            if (barrier is "move" or "overwrite")
            {
                using var body = new StreamReader(pending.Request.InputStream);
                var sent = await body.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains(barrier == "move" ? "d/y" : "synthetic edit", sent);
            }
            if (barrier == "after") Assert.True(remote.Remove("x"));
            child.Kill();
            await exited.WaitAsync(TimeSpan.FromSeconds(20));
            pending.Response.Abort();
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Theory]
    [InlineData("move")]
    [InlineData("overwrite")]
    public async Task InterruptedWriteIsHeldAfterProcessExit(string operation)
    {
        var id = Guid.NewGuid();
        await using var f = new Fixture(probe: id);
        Track(f, "d/x");
        var target = operation == "move" ? Path.Combine(f.Folder, "y") : f.Sentinel;
        File.WriteAllText(target, "synthetic edit");
        if (operation == "move")
            f.Store.AddPendingChange(PendingChangeKind.Rename, "d/x", f.Sentinel, target);
        var remote = new HashSet<string> { "x" };
        await Interrupt(f, id, operation, remote);
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        var hold = reopened.PendingHold()!;
        var plan = reopened.ReadPlan(hold.Id);
        Assert.Equal(StepPhase.Dispatching, Assert.Single(plan.Steps).Phase);
        Assert.Equal(operation == "move" ? 1 : 0, plan.Impact.Moves);
        Assert.Equal(operation == "overwrite" ? 1 : 0, plan.Impact.Overwrites);
        Assert.Equal(RecoveryState.Uncertain, f.Engine.InspectRecovery().State);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.PrepareRecoveryAsync(default));
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(hold, reopened.PendingHold());
        Assert.Equal("synthetic edit", File.ReadAllText(target));
        Assert.NotNull(reopened.GetByRemotePath("d/x"));
        if (operation == "move") Assert.Equal(target, Assert.Single(reopened.GetPendingChanges()).NewLocalPath);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("partial")]
    public async Task RealExitDoesNotRepeatDispatchedDeletes(string barrier)
    {
        var id = Guid.NewGuid();
        await using var f = new Fixture(probe: id);
        Queue(f, barrier == "partial");
        var remote = new HashSet<string> { "x", "y" };
        await Interrupt(f, id, barrier, remote);
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        reopened.Initialize();
        var hold = reopened.PendingHold()!;
        var steps = reopened.ReadPlan(hold.Id).Steps;
        Assert.Single(reopened.GetPendingChanges());
        Assert.Equal(RecoveryState.Uncertain, f.Engine.InspectRecovery().State);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(f.Root, "safe")));
        if (barrier == "partial")
        {
            Assert.Contains(steps, s => s.Row.RemotePath == "d/x" && s.Phase == StepPhase.Applied);
            Assert.Contains(steps, s => s.Row.RemotePath == "d/y" && s.Phase == StepPhase.Prepared);
            await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.PrepareRecoveryAsync(default));
            Assert.Equal(3, reopened.GetTree("d").Count);
            return;
        }
        var applied = barrier == "after";
        Assert.Equal(applied ? StepPhase.Dispatching : StepPhase.Prepared, Assert.Single(steps).Phase);
        await Interrupt(f, id, "rechecking", remote);
        Assert.Equal(hold, reopened.PendingHold());
        var preparing = f.Engine.PrepareRecoveryAsync(default);
        if (applied) await f.MissingFile();
        else await f.Reply("stat", Version);
        if (applied) await f.Reply("list", Sibling);
        var ticket = (await preparing).Ticket!.Value;
        var confirming = f.Engine.ConfirmRecoveryAsync(ticket, default);
        if (applied) await f.MissingFile();
        else await f.Reply("stat", Version);
        if (applied) await f.Reply("list", Sibling);
        else
        {
            await f.Reply("stat", Version);
            Assert.True(remote.Remove("x"));
            await f.Reply("deletefile", "{}");
        }
        await confirming.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.ConfirmRecoveryAsync(ticket, default));
        Assert.Null(reopened.PendingHold());
        Assert.Null(reopened.GetByRemotePath("d/x"));
        Assert.NotNull(reopened.GetByRemotePath("d/y"));
        Assert.Empty(reopened.GetPendingChanges());
        Assert.Equal("y", Assert.Single(remote));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(f.Root, "safe")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReviewCannotAuthorizeAChangedFileOrReuseCancelledEvidence(bool cancel)
    {
        await using var f = new Fixture(new RiskLimits(1, 1024, 10000));
        Queue(f);
        f.Engine.LoadPendingOperations();
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(RecoveryState.Review, f.Engine.InspectRecovery().State);
        var preparing = f.Engine.PrepareRecoveryAsync(default);
        await f.Reply("stat", Version);
        var ticket = (await preparing).Ticket!.Value;
        if (cancel) f.Engine.CancelRecovery();
        var confirming = f.Engine.ConfirmRecoveryAsync(ticket, default);
        if (!cancel) await f.Reply("stat", Version.Replace("2025-", "2026-"));
        await Assert.ThrowsAnyAsync<IOException>(() => confirming);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.ConfirmRecoveryAsync(ticket, default));
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
    }

    [Fact]
    public void CandidateLimitsDistinguishSmallLibrariesAndSplitBatches()
    {
        var deletes = RiskLimits.RemovalCandidate;
        var writes = RiskLimits.ReplacementCandidate;
        static RiskDecision Decide(long baseline, Impact next, Impact recent, RiskLimits limits) =>
            SyncRisk.CheckExecution(baseline, RiskReason.None, next, recent, limits).Decision;
        Assert.Equal(RiskDecision.BelowThreshold, Decide(3, new(1, 0, 0, 0, 123), default, deletes));
        Assert.Equal(RiskDecision.RequireReview, Decide(40, new(1, 0, 0, 0, 0), new(7, 0, 0, 0, 0), deletes));
        Assert.Equal(RiskDecision.RequireReview, Decide(5000, new(32, 0, 0, 0, 0), new(32, 0, 0, 0, 0), deletes));
        Assert.Equal(RiskDecision.BelowThreshold, Decide(3, new(0, 1, 0, 0, 20L << 30), default, writes));
        Assert.Equal(RiskDecision.RequireReview, Decide(5000, new(0, 4, 0, 0, 16L << 30), default, writes));
        Assert.Equal(RiskDecision.Block, Decide(5000, new(0, 4, 0, 0, 0), default, writes with { VolumeFloor = 0 }));
    }

    [Fact]
    public async Task ManagedConfigurationChangeStopsBeforeReplayEvenWithSameAlias()
    {
        await using var f = new Fixture();
        var path = Path.Combine(Path.GetDirectoryName(f.Store.DbPath)!, "synthetic.conf");
        var db = new SqliteMetadataStore(Path.ChangeExtension(path, "db"));
        db.Initialize();
        try
        {
            File.WriteAllText(path, "synthetic-one");
            await using var engine = new CloudSyncEngine(f.Root, "test:", $"http://{IPAddress.Loopback}:{f.Port}/",
                db.DbPath, forceSimulation: true) { ManagedConfigPath = path };
            engine.BindExecutionRoot();
            db.AddPendingChange(PendingChangeKind.Delete, "d/x", f.Sentinel);
            engine.LoadPendingOperations();
            File.WriteAllText(path, "synthetic-two");
            await Assert.ThrowsAnyAsync<IOException>(() => engine.SendLocalChangesAsync(default));
            Assert.ThrowsAny<IOException>(engine.BindExecutionRoot);
            await Assert.ThrowsAnyAsync<IOException>(() => engine.SendLocalChangesAsync(default));
            Assert.Single(db.GetPendingChanges());
        }
        finally { SqliteMetadataStore.Delete(db.DbPath); }
    }

    [Fact]
    public async Task SettingsCannotDiscardPendingWorkAndSummaryExcludesPaths()
    {
        await using var f = new Fixture();
        Assert.Null(f.Store.PauseSummary());
        Assert.True(SqliteMetadataStore.CanDiscardState(f.Store.DbPath));
        Queue(f);
        Assert.False(SqliteMetadataStore.CanDiscardState(f.Store.DbPath));
        f.Store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(1, 0, 0, 0, 4), 3,
            RiskReason.IncompleteInventory, null, Stamp);
        f.Store.RemovePendingChange(Assert.Single(f.Store.GetPendingChanges()).Id);
        Assert.False(SqliteMetadataStore.CanDiscardState(f.Store.DbPath));
        var summary = f.Store.PauseSummary();
        Assert.Contains("IncompleteInventory", summary);
        Assert.Contains("4 bytes", summary);
        Assert.DoesNotContain(f.Root, summary);
        Assert.DoesNotContain("d/x", summary);
        var missing = Path.Combine(f.Folder, "missing");
        Assert.False(SqliteMetadataStore.CanDiscardState(missing));
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task UncertainObjectStillPresentNeverGetsASecondRequest()
    {
        await using var f = new Fixture();
        Queue(f);
        f.Engine.LoadPendingOperations();
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version);
        await f.Reply("deletefile", "{}", 503);
        await Assert.ThrowsAnyAsync<IOException>(() => sending);
        var prepare = f.Engine.PrepareRecoveryAsync(default);
        await f.Reply("stat", Version);
        await Assert.ThrowsAnyAsync<IOException>(() => prepare.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(StepPhase.Dispatching, Assert.Single(f.Engine.InspectRecovery().Items).Phase);
        Assert.Single(f.Store.GetPendingChanges());
    }

    [Fact]
    public async Task BlockHasNoTicketAndPreservesTheJournal()
    {
        await using var f = new Fixture();
        Track(f, "d/x");
        Track(f, "d/y");
        Directory.Delete(f.Folder);
        f.Store.AddPendingChange(PendingChangeKind.Delete, "d/", f.Folder);
        f.Engine.LoadPendingOperations();
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        Assert.Equal(RecoveryState.Blocked, f.Engine.InspectRecovery().State);
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.PrepareRecoveryAsync(default));
        Assert.Single(f.Store.GetPendingChanges());
        Assert.Equal(3, f.Store.GetTree("d").Count);
    }

    [Fact]
    public async Task ChangedInventoryInvalidatesAllEarlierProbes()
    {
        await using var f = new Fixture();
        for (int i = 0; i < 9; i++) Track(f, $"d/{i}");
        foreach (var count in new[] { 0, 8, 0 })
        {
            var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
            await f.Reply("list", """{"list":[]}""");
            for (int i = 0; i < count; i++) await f.MissingFile();
            await Assert.ThrowsAsync<InvalidDataException>(() => scan.WaitAsync(TimeSpan.FromSeconds(5)));
            if (count == 8) Track(f, "d/new");
            await f.Engine.ApplyServerChangesAsync("d");
            Assert.NotNull(f.Store.GetByRemotePath("d/0"));
        }
    }

    [Fact]
    public async Task FailedAcknowledgementRollsBackBothMetadataAndQueue()
    {
        await using var f = new Fixture();
        Queue(f);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f.Store.DbPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail BEFORE DELETE ON Files BEGIN SELECT RAISE(ABORT,'synthetic'); END;";
        command.ExecuteNonQuery();
        f.Engine.LoadPendingOperations();
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("stat", Version);
        await f.Reply("deletefile", "{}");
        await Assert.ThrowsAnyAsync<IOException>(() => sending);
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        Assert.Equal(StepPhase.Applied, Assert.Single(f.Engine.InspectRecovery().Items).Phase);
    }

    [Fact]
    public async Task FilesOnlyCannotAuthorizeDeletionOfAReplacedPath()
    {
        await using var f = new Fixture();
        f.Seed();
        var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("stat", Missing);
        await f.Reply("list", """{"list":[]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => scan);
        await f.AssertRetained();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SustainedProbesRequireAFinalUnchangedScope(bool stable)
    {
        await using var f = new Fixture();
        const string empty = """{"list":[]}""";
        for (int i = 0; i < 33; i++) Track(f, $"d/{i}");
        var first = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", empty);
        await Assert.ThrowsAsync<InvalidDataException>(() => first);

        var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
        await f.Reply("list", empty);
        for (int i = 0; i < 33; i++) await f.MissingFile();
        Assert.Equal(33, f.Store.GetChildren("d").Count);
        await f.Reply("list", stable ? empty : Sibling);
        if (stable) await scan;
        else await Assert.ThrowsAsync<InvalidDataException>(() => scan);
        await f.Engine.ApplyServerChangesAsync("d");
        Assert.Equal(stable ? 0 : 33, f.Store.GetChildren("d").Count);
    }

    [Fact]
    public async Task ExpiredSweepWaitsForFreshEvidenceWithoutAcknowledgingAnything()
    {
        await using var f = new Fixture();
        for (int i = 0; i < 9; i++) Track(f, $"d/{i}");
        async Task<InvalidDataException> Observe()
        {
            var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
            await f.Reply("list", """{"list":[]}""");
            return await Assert.ThrowsAsync<InvalidDataException>(() => scan.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        await Observe();
        var cursor = f.Store.TakeCheck("d")!.Value;
        f.Store.SaveCheck("d", cursor.Hash, 8, cursor.Stamp - 31 * 60_000);
        Assert.Contains("expired", (await Observe()).Message);
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Equal(-1, reopened.TakeCheck("d")!.Value.Count);
        Assert.Contains("expired", (await Observe()).Message);
        await f.Engine.ApplyServerChangesAsync("d");
        Assert.Equal(9, reopened.GetChildren("d").Count);
        var hold = f.Store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync,
            new Impact(1, 0, 0, 0, 4), 10, RiskReason.RootUnverified, null, DateTimeOffset.UtcNow);
        await f.Engine.SyncNowAsync();
        Assert.Equal(hold, reopened.PendingHold());
        Assert.Null(reopened.TakeCheck("d"));
        await Observe();
        Assert.Equal(0, reopened.TakeCheck("d")!.Value.Count);
        Assert.Equal(9, reopened.GetChildren("d").Count);
    }

    [Fact]
    public async Task LargeOmissionAdvancesWithoutPublishingPartialDiffs()
    {
        await using var f = new Fixture();
        for (int i = 0; i < 17; i++) Track(f, $"d/{i}");
        foreach (var count in new[] { 0, 8, 8, 1 })
        {
            var listing = f.Engine.ListNewRemoteEntriesAsync("d", default);
            await f.Reply("list", """{"list":[]}""");
            for (int i = 0; i < count; i++)
                await f.MissingFile();
            if (count == 1) await listing;
            else await Assert.ThrowsAsync<InvalidDataException>(() => listing);
            await f.Engine.ApplyServerChangesAsync("d");
            Assert.Equal(count == 1 ? 0 : 17, f.Store.GetChildren("d").Count);
        }
    }

    [Fact]
    public async Task EmptyFolderNeedsAnAnchorAndACorroboratedMissingChild()
    {
        await using var f = new Fixture();
        Track(f, "d/y");
        var local = Directory.CreateDirectory(Path.Combine(f.Folder, "empty")).FullName;
        f.Store.UpsertFile("d/empty/", local, "d/empty/", 0, false, true, 0, null);
        foreach (var valid in new[] { false, true })
        {
            var scan = f.Engine.ListNewRemoteEntriesAsync("d", default);
            await f.Reply("list", Sibling);
            await f.Reply("stat", Missing);
            await f.Reply("list", valid ?
                """{"status":404,"error":"directory not found","input":{"fs":"test:","remote":"d/empty"},"path":"operations/list"}""" : "{}", 404);
            if (valid) await scan;
            else await Assert.ThrowsAsync<InvalidDataException>(() => scan);
            await f.Engine.ApplyServerChangesAsync("d");
            Assert.Equal(!valid, Directory.Exists(local));
        }
    }
}
