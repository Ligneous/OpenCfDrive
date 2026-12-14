using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;
using Fixture = OpenCfDrive.Tests.RemoteListingSafetyTests.Fixture;

namespace OpenCfDrive.Tests;

public sealed class RecoveryActionTests
{
    [Fact]
    public async Task DifferentVersionAfterLostReplyDoesNotProveFinality()
    {
        await using var f = new Fixture();
        File.WriteAllText(f.Sentinel, "replacement");
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UnixEpoch, true);
        var upload = f.Engine.UploadAsync(f.Sentinel);
        const string version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""";
        await f.Reply("stat", version);
        await f.Reply("stat", """{"item":null}""");
        await f.Reply("uploadfile", "{}", 503);
        await f.Reply("stat", version.Replace(":4,", ":9,"));
        await Assert.ThrowsAnyAsync<IOException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5)));
        var db = new SqliteMetadataStore(f.Store.DbPath);
        Assert.NotNull(db.PendingHold());
        Assert.Equal(4, db.GetByRemotePath("d/x")!.Size);
        Assert.Equal("replacement", File.ReadAllText(f.Sentinel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcknowledgedMoveCannotOutrunItsNotification(bool fail)
    {
        await using var f = new Fixture();
        var target = Path.Combine(f.Folder, "y");
        File.WriteAllText(target, "safe");
        var stamp = File.GetLastWriteTimeUtc(target);
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, stamp, true, 4, stamp);
        f.Store.AddPendingChange(PendingChangeKind.Rename, "d/x", f.Sentinel, target);
        if (fail) Execute(f, "CREATE TRIGGER fault BEFORE DELETE ON PendingChanges BEGIN SELECT RAISE(ABORT,'fault'); END;");
        f.Engine.LoadPendingOperations();
        var sending = f.Engine.SendLocalChangesAsync(default);
        await f.Reply("list", """{"list":[]}""");
        await f.Reply("movefile", "{}");
        var error = await Record.ExceptionAsync(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Equal("safe", File.ReadAllText(target));
        Assert.Equal(fail, reopened.GetByRemotePath("d/x") != null);
        Assert.Equal(!fail, reopened.GetByRemotePath("d/y") != null);
        Assert.Equal(fail ? 1 : 0, reopened.GetPendingChanges().Count);
        if (fail)
        {
            Assert.NotNull(error);
            var plan = reopened.ReadPlan(reopened.PendingHold()!.Id);
            Assert.Equal(StepPhase.Dispatching, Assert.Single(plan.Steps).Phase);
        }
        else
        {
            Assert.Null(error);
            Assert.Null(reopened.PendingHold());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TreeRekeyRejectsUnplannedDescendants(bool drift)
    {
        await using var f = new Fixture();
        var db = f.Store;
        var folder = Path.Combine(f.Root, "z");
        db.UpsertFile("d/x", f.Sentinel, "d/x", 1, true, false, 4, DateTimeOffset.UnixEpoch, true);
        var rows = db.GetTree("d");
        var key = db.AddPendingChange(PendingChangeKind.Rename, "d", f.Folder, folder);
        var plan = db.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(0, 0, rows.Count, 0, 0),
            2, RiskReason.None, null, DateTimeOffset.UtcNow, plan: new(rows, [key]),
            mutation: new("z", SqliteMetadataStore.Evidence(rows)));
        if (drift) db.UpsertFile("d/new", Path.Combine(f.Folder, "new"), "d/new", 2, true, false, 2, null);
        void Commit() => db.SettleMutation(plan.Id, MutationResult.Accepted, "ack",
            move: new("d", "z", folder, f.Folder));
        if (drift) Assert.Throws<InvalidOperationException>(Commit);
        else Commit();
        Assert.Equal(drift ? 3 : 0, db.GetTree("d").Count);
        Assert.Equal(drift ? 0 : 2, db.GetTree("z").Count);
        Assert.Equal(drift, db.PendingHold() != null);
        Assert.Equal(drift ? 1 : 0, db.GetPendingChanges().Count);
    }

    [Fact]
    public async Task CandidateWindowRequiresFreshOneUseReviewAndExplicitFixtureOptIn()
    {
        var policy = RiskLimits.RemovalCandidate;
        await using var f = new Fixture(policy);
        var db = Journal(f);
        const string version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""";
        db.UpsertFile("d/x", f.Sentinel, "d/x", 1, true, false, 4, DateTimeOffset.UnixEpoch, true);
        for (var i = 0; i < 38; i++)
            db.UpsertFile($"d/{i}", Path.Combine(f.Folder, i.ToString()), $"d/{i}", i + 2,
                true, false, 4, DateTimeOffset.UnixEpoch, true);
        var earlier = db.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(7, 0, 0, 0, 28),
            40, RiskReason.None, policy, DateTimeOffset.UtcNow);
        db.RecordProgress(earlier.Id, 7, GuardState.Completed);
        db.AddPendingChange(PendingChangeKind.Delete, "d/x", f.Sentinel);
        f.Engine.LoadPendingOperations();
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.SendLocalChangesAsync(default));
        var hold = db.PendingHold()!;
        Assert.Equal(GuardState.Review, hold.State);
        Assert.True(hold.Reasons.HasFlag(RiskReason.HighFraction));
        Assert.Null(new LocalPlanReview(db, f.Root, "test:", null, true).Check(0, null).Ticket);

        await using var untrusted = new CloudSyncEngine(f.Root, "test:", $"http://{System.Net.IPAddress.Loopback}:{f.Port}/",
            db.DbPath, forceSimulation: true) { ReviewPolicy = policy };
        untrusted.BindExecutionRoot();
        await Assert.ThrowsAnyAsync<IOException>(() => untrusted.PrepareRecoveryAsync(default));
        Assert.Single(db.GetPendingChanges());

        var checking = f.Engine.PrepareRecoveryAsync(default);
        await f.Reply("stat", version);
        var ticket = Assert.IsType<Guid>((await checking).Ticket);
        var confirming = f.Engine.ConfirmRecoveryAsync(ticket, default);
        await f.Reply("stat", version);
        await f.Reply("stat", version);
        await f.Reply("deletefile", "{}");
        await confirming.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<IOException>(() => f.Engine.ConfirmRecoveryAsync(ticket, default));
        Assert.Null(db.PendingHold());
        Assert.Empty(db.GetPendingChanges());
        Assert.Null(db.GetByRemotePath("d/x"));
        Assert.Equal(39, db.Count());
    }

    [Fact]
    public async Task ChangingConflictAfterLostReplyKeepsOriginalCopyAndHold()
    {
        await using var f = new Fixture();
        File.WriteAllText(f.Sentinel, "replacement");
        f.Store.UpsertFile("d/x", f.Sentinel, "d/x", 0, true, false, 4, DateTimeOffset.UnixEpoch,
            true, 4, DateTime.UnixEpoch);
        var upload = f.Engine.UploadAsync(f.Sentinel);
        const string version = """{"item":{"Path":"d/x","Name":"x","Size":4,"IsDir":false,"ModTime":"1970-01-01T00:00:00Z"}}""";
        await f.Reply("stat", version);
        await f.Reply("stat", """{"item":null}""");
        await f.Reply("uploadfile", "{}", 503);
        await f.Reply("stat", version.Replace(":4,", ":9,"));
        await f.Reply("stat", version.Replace(":4,", ":7,"));
        await Assert.ThrowsAnyAsync<IOException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(f.Store.PendingHold());
        Assert.Equal("replacement", File.ReadAllText(f.Sentinel));
        Assert.Equal("replacement", File.ReadAllText(Assert.Single(Directory.GetFiles(f.Folder, "*conflicted*"))));
        Assert.Equal(4, f.Store.GetByRemotePath("d/x")!.Size);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("content")]
    [InlineData("identity")]
    [InlineData("release")]
    public async Task FetchMayFinishWhileMovingButCannotHideDrift(string transition)
    {
        await using var f = new Fixture();
        var db = f.Store;
        db.UpsertFile("d/x", f.Sentinel, "d/x", 1, true, false, 4, DateTimeOffset.UnixEpoch, true);
        if (transition == "release") db.MarkHydrated("d/x");
        var target = Path.Combine(f.Root, "new");
        var rows = db.GetTree("d");
        var notification = db.AddPendingChange(PendingChangeKind.Rename, "d", f.Folder, target);
        var plan = db.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(0, 0, rows.Count, 0, 0),
            2, RiskReason.None, null, DateTimeOffset.UtcNow, plan: new(rows, [notification]),
            mutation: new("new", SqliteMetadataStore.Evidence(rows)));
        var callback = new SqliteMetadataStore(db.DbPath);
        callback.MarkHydrated("d/x");
        if (transition == "content") Execute(f, "UPDATE Files SET Size=5 WHERE RemotePath='d/x'");
        if (transition == "identity") Execute(f, "UPDATE Files SET FileId=2 WHERE RemotePath='d/x'");
        if (transition == "release") callback.MarkDehydrated("d/x");
        Assert.Throws<InvalidOperationException>(() => callback.ReadPlan(plan.Id));
        void Settle() => db.SettleMutation(plan.Id, MutationResult.Accepted, "ack",
            move: new("d", "new", target, f.Folder));
        if (transition == "read")
        {
            Settle();
            Assert.True(db.GetByRemotePath("new/x")!.IsHydrated);
            Assert.Empty(db.GetPendingChanges());
            Assert.Null(db.PendingHold());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(Settle);
            Assert.NotNull(db.GetByRemotePath("d/x"));
            Assert.Single(db.GetPendingChanges());
            Assert.NotNull(db.PendingHold());
        }
    }

    private static SqliteMetadataStore Journal(Fixture f) =>
        SqliteMetadataStore.OpenPrimary(f.Store.DbPath, f.Store.DbPath + ".alternate", () => false);

    private static void Seed(Fixture f, StepPhase phase, RiskReason reason = RiskReason.None)
    {
        var db = Journal(f);
        db.UpsertFile("d/x", f.Sentinel, "d/x", 1, true, false, 4, DateTimeOffset.UnixEpoch, true);
        var row = db.GetByRemotePath("d/x")!;
        var notification = db.AddPendingChange(PendingChangeKind.Delete, "d/x", f.Sentinel);
        var plan = db.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(1, 0, 0, 0, 4), 2,
            reason, null, DateTimeOffset.UtcNow, plan: new([row], [notification]));
        if (phase != StepPhase.Prepared) db.Advance(plan.Id, row, StepPhase.Prepared, StepPhase.Dispatching);
        if (phase == StepPhase.Applied) db.Advance(plan.Id, row, StepPhase.Dispatching, StepPhase.Applied);
    }

    private static void Execute(Fixture f, string command)
    {
        using var db = new SqliteConnection($"Data Source={f.Store.DbPath};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = command;
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneUseLocalReviewOverCurrentUserPipe(bool applied)
    {
        await using var f = new Fixture();
        Seed(f, applied ? StepPhase.Applied : StepPhase.Prepared);
        var session = new LocalPlanReview(Journal(f), f.Root, "test:", null, true);
        await using var server = new ServiceControlServer(ServiceControl.PipeName(f.Root),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            review: session.Check);
        server.Start();
        var preview = Assert.IsType<PlanReview>(await ServiceControl.ReviewAsync(f.Root));
        Assert.Contains("4 bytes", preview.Summary);
        Assert.Contains(applied ? "Acknowledged" : "Not dispatched", Assert.Single(preview.Items));
        var ticket = Assert.IsType<Guid>(preview.Ticket);
        Assert.NotNull(f.Store.PendingHold());
        var result = await ServiceControl.ReviewAsync(f.Root, confirm: ticket);
        Assert.Contains(applied ? "settled" : "retained", result!.Summary);
        Assert.Null(Journal(f).PendingHold());
        Assert.Equal(applied, f.Store.GetByRemotePath("d/x") == null);
        Assert.Equal(applied ? 0 : 1, f.Store.GetPendingChanges().Count);
        Assert.Contains("Cannot verify", session.Check(0, ticket).Summary);
    }

    [Theory]
    [InlineData("block")]
    [InlineData("sent")]
    [InlineData("active")]
    [InlineData("other")]
    [InlineData("wrong-scope")]
    public async Task NoTicketForUncertainBlockedOrChangedScope(string fault)
    {
        await using var f = new Fixture();
        Seed(f, fault == "sent" ? StepPhase.Dispatching : StepPhase.Prepared,
            fault == "block" ? RiskReason.IncompleteInventory : RiskReason.None);
        if (fault == "other") f.Store.AddPendingChange(PendingChangeKind.Delete, "d/y", Path.Combine(f.Folder, "y"));
        var view = new LocalPlanReview(Journal(f), f.Root, fault == "wrong-scope" ? "other:" : "test:",
            null, fault != "active").Check(0, null);
        Assert.Null(view.Ticket);
        if (fault == "sent") Assert.Contains("Outcome unknown", Assert.Single(view.Items));
        Assert.NotNull(Journal(f).PendingHold());
        Assert.NotEmpty(f.Store.GetPendingChanges());
    }

    [Theory]
    [InlineData("new-file")]
    [InlineData("queue")]
    [InlineData("marker")]
    [InlineData("trigger")]
    [InlineData("revision")]
    public async Task ConfirmationRechecksEvidenceAndRollsBack(string fault)
    {
        await using var f = new Fixture();
        Seed(f, StepPhase.Applied);
        var session = new LocalPlanReview(Journal(f), f.Root, "test:", null, true);
        var ticket = Assert.IsType<Guid>(session.Check(0, null).Ticket);
        switch (fault)
        {
            case "new-file": File.WriteAllText(f.Sentinel, "keep"); break;
            case "queue": Execute(f, "UPDATE PendingChanges SET RemotePath='d/y';"); break;
            case "marker": File.WriteAllText(f.Store.DbPath + ".generation", "partial"); break;
            case "trigger": Execute(f, "CREATE TRIGGER abort BEFORE DELETE ON Files BEGIN SELECT RAISE(ABORT,'fault'); END;"); break;
            case "revision": Execute(f, "UPDATE GuardContext SET Revision=Revision+1;"); break;
        }
        Assert.Null(session.Check(0, ticket).Ticket);
        Assert.NotNull(f.Store.PendingHold());
        Assert.Single(f.Store.GetPendingChanges());
        Assert.NotNull(f.Store.GetByRemotePath("d/x"));
        if (fault == "new-file") Assert.Equal("keep", File.ReadAllText(f.Sentinel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementAndReceiptCommitTogether(bool fail)
    {
        await using var f = new Fixture();
        f.Seed();
        var row = f.Store.GetByRemotePath("d/x")!;
        var id = f.Store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync, new(0, 1, 0, 0, 4), 2,
            RiskReason.None, null, DateTimeOffset.UtcNow, plan: new([row], []),
            mutation: new("d/x", SqliteMetadataStore.Evidence(row))).Id;
        if (fail) Execute(f, "CREATE TRIGGER fault BEFORE UPDATE ON SyncGuard BEGIN SELECT RAISE(ABORT,'fault'); END;");
        void Settle() => f.Store.SettleMutation(id, MutationResult.Accepted, "observed",
            new("d/x", f.Sentinel, "d/x", 1, true, false, 8, DateTimeOffset.UtcNow, true));
        if (fail) Assert.Throws<SqliteException>(Settle);
        else Settle();
        var reopened = new SqliteMetadataStore(f.Store.DbPath);
        Assert.Equal(fail ? 4 : 8, reopened.GetByRemotePath("d/x")!.Size);
        Assert.Equal(fail, reopened.PendingHold() != null);
        Assert.Single(reopened.GetPendingChanges());
        Assert.Equal("safe", File.ReadAllText(f.Sentinel));
    }
}
