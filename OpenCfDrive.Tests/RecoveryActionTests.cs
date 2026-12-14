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
