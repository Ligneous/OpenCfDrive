using Microsoft.Data.Sqlite;
using OpenCfDrive.App;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed class ActivityHistoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
    private readonly SqliteMetadataStore _store;
    public ActivityHistoryTests()
    {
        _store = new SqliteMetadataStore(_path);
        _store.Initialize();
        Assert.True(_store.BindScope("sample"));
    }

    public void Dispose() => SqliteMetadataStore.Delete(_path);

    [Fact]
    public void RetentionReviewPreservesUnknownEventsAndReadsUtcTicks()
    {
        Assert.Null(_store.OldestActivity());
        _store.RecordActivity("pending", "sample", "lab", ActivityKind.Upload, ActivityState.Unknown, "note.txt");
        var pending = Assert.Single(_store.Activities());
        _store.SetConfig("history-review", "1/2");
        _store.RecordActivity("retry", "sample", "lab", ActivityKind.Upload, ActivityState.Succeeded, "note.txt",
            related: "pending");
        var reopened = new SqliteMetadataStore(_path);
        Assert.Equal(pending.Time, reopened.OldestActivity());
        Assert.Equal("1/2", reopened.GetConfig("history-review"));
        Assert.Equal(2, reopened.Activities().Count);
        Assert.Equal(pending, Assert.Single(reopened.Activities(reviewOnly: true)));
    }

    [Fact]
    public void ReviewTracksLatestEvidenceByScopeAndRetainsTheFullTimeline()
    {
        foreach (var state in new[] { ActivityState.Unknown, ActivityState.Succeeded })
            _store.RecordActivity("shared", "synthetic", "first", ActivityKind.Upload, state, "photo.jpg");
        _store.RecordActivity("shared", "synthetic", "second", ActivityKind.Upload, ActivityState.Unknown, "photo.jpg");
        _store.RecordActivity("shared", "other", "second", ActivityKind.Conflict, ActivityState.Blocked, "photo.jpg");
        var page = Assert.Single(_store.Activities(1, reviewOnly: true, latestOnly: true));
        Assert.Equal(ActivityState.Blocked, page.State);
        var next = Assert.Single(_store.Activities(after: page, reviewOnly: true, latestOnly: true));
        Assert.Equal("second", next.Scope);
        Assert.Equal(ActivityState.Unknown, next.State);
        Assert.Equal(3, _store.Activities(reviewOnly: true).Count);
        Assert.Equal(4, _store.Activities().Count);
    }

    [Fact]
    public void LocationUsesTheConfirmedMoveTargetAndRejectsUnsafeOrUnresolvedEvents()
    {
        _store.RecordActivity("move", "NativeContinuous", "sample", ActivityKind.Move, ActivityState.Succeeded,
            "before.txt", "new/after.txt");
        var entry = Assert.Single(_store.Activities());
        Assert.Equal("new/after.txt", ActivityHistoryForm.LocationTarget(entry, lab: true));
        Assert.Null(ActivityHistoryForm.LocationTarget(entry, lab: false));
        foreach (var path in new[] { null, "../sibling", "/absolute", "folder//a", "folder./a", "file:stream", @"..\a" })
            Assert.Null(ActivityHistoryForm.LocationTarget(entry with { Target = path }, lab: true));
        foreach (var state in Enum.GetValues<ActivityState>().Except([ActivityState.Succeeded]))
            Assert.Null(ActivityHistoryForm.LocationTarget(entry with { State = state }, lab: true));
        foreach (var kind in new[] { ActivityKind.RemoteDelete, ActivityKind.LocalDelete, ActivityKind.Review })
            Assert.Null(ActivityHistoryForm.LocationTarget(entry with { Kind = kind }, lab: true));
    }

    [Fact]
    public void SearchFindsLiteralPathsAndMoveTargetsWithoutRevivingQueuedVersions()
    {
        const string source = "\u6848\u4f8b/5%_01.txt";
        const string target = "\u8d44\u6599/R\u00e9sum\u00e9.txt";
        foreach (var state in new[] { ActivityState.Queued, ActivityState.Succeeded })
            _store.RecordActivity("move", "sample", "root", ActivityKind.Move, state, source, target);
        _store.RecordActivity("next", "sample", "root", ActivityKind.Upload, ActivityState.Queued,
            "\u6848\u4f8b/52201.txt");
        foreach (var term in new[] { "\u6848\u4f8b/5%_", "5%_01", "\u8d44\u6599", "\u8d44\u6599/R\u00c9SUM\u00c9" })
        {
            Assert.Equal(2, _store.Activities(search: term).Count);
            Assert.Equal(ActivityState.Succeeded, Assert.Single(_store.Activities(search: term, latestOnly: true)).State);
            Assert.Empty(_store.Activities(search: term, latestOnly: true, state: ActivityState.Queued));
        }
    }

    [Fact]
    public void AcknowledgementsAreNotSuccessfulDeletes()
    {
        _store.RecordActivity("op", "sample", "root", ActivityKind.RemoteDelete,
            ActivityState.Acknowledged, "test");
        var acknowledged = Assert.Single(_store.Activities());
        var t = new Transfer(1, TransferKind.Activity, "test", 0, TransferState.Waiting, DateTimeOffset.UtcNow)
            { Activity = acknowledged };
        Assert.Contains("acknowledged", TransferListBox.Describe(t, t.Time));
        Assert.DoesNotContain("deleted", TransferListBox.Describe(t, t.Time));
        Assert.Null(TransferListBox.NoteOf(new(t, null), t.Time));
    }

    [Fact]
    public void TransportCompletionDoesNotClaimVerificationEvenAfterRestart()
    {
        var log = new TransferLog(ended: t => _store.AddTransfer(t, TransferLog.Capacity));
        var id = log.Begin(TransferKind.Upload, "sample", 5);
        log.SentUnverified(id);
        var reopened = new SqliteMetadataStore(_path);
        foreach (var row in new[] { Assert.Single(log.Now().Recent), Assert.Single(reopened.GetTransfers()) })
        {
            Assert.Equal(TransferState.Done, row.State);
            Assert.True(row.VerificationPending);
            Assert.Equal("Verification pending", TransferListBox.Describe(row, row.Time));
        }
        Assert.Equal(ActivityState.Unknown, Assert.Single(reopened.Activities()).State);
    }

    [Fact]
    public void RepeatedUploadsAndDeletedNamesSurviveTheRecentWindow()
    {
        for (var i = 0; i < 72; ++i)
            _store.AddTransfer(new(i, TransferKind.Upload, "same", i, TransferState.Done,
                DateTimeOffset.UtcNow), TransferLog.Capacity);
        Assert.Single(_store.GetTransfers());
        var reopened = new SqliteMetadataStore(_path);
        reopened.Initialize();
        var history = reopened.Activities(100);
        Assert.Equal(72, history.Count);
        Assert.Equal(72, history.Select(i => i.OperationId).Distinct().Count());
        Assert.All(history, e => Assert.Equal("sample", e.Scope));
    }

    [Fact]
    public void PinReleaseAndRemovalKeepTheirDistinctEvidence()
    {
        _store.UpsertFile("item", "item", "item", 7, true, false, 16384, null);
        _store.ObservePin("item", 7, true);
        _store.ObservePin("item", 7, true);
        _store.ObservePin("item", 7, false);
        _store.CommitDehydration("item", 7, null);
        _store.CommitDehydration("item", 7, 4096);
        Assert.True(_store.DeleteByRemotePath("item", confirmedLocalRemoval: true));
        Assert.False(_store.DeleteByRemotePath("item", confirmedLocalRemoval: true));
        var history = _store.Activities(oldest: true);
        Assert.Equal(new[] { ActivityKind.Pin, ActivityKind.Unpin, ActivityKind.Release, ActivityKind.Release,
            ActivityKind.LocalDelete }, history.Select(e => e.Kind));
        Assert.Equal(ActivityState.Unknown, history[2].State);
        Assert.Null(history[2].Released);
        Assert.Equal(4096, history[3].Released);
        Assert.Equal(ActivitySource.Remote, history[4].Source);
    }

    [Fact]
    public void FailureToAppendRollsBackTheLocalRemovalReceipt()
    {
        _store.UpsertFile("item", "item", "item", 7, true, false, 1, null);
        using (var db = new SqliteConnection($"Data Source={_path}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail BEFORE INSERT ON ActivityEvent BEGIN SELECT RAISE(ABORT,'synthetic fault'); END";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => _store.DeleteByRemotePath("item", confirmedLocalRemoval: true));
        Assert.NotNull(_store.GetByRemotePath("item"));
        Assert.Empty(_store.Activities());
    }

    [Fact]
    public void TerminalEvidenceIsIdempotentAcrossRestart()
    {
        void Note(SqliteMetadataStore store, ActivityState state) => store.RecordActivity(
            "rename", "native", "root", ActivityKind.Rename, state, "old", "new");
        Note(_store, ActivityState.Queued);
        Note(_store, ActivityState.Unknown);
        var reopened = new SqliteMetadataStore(_path);
        Assert.Equal(ActivityState.Unknown, reopened.Activities().First().State);
        Note(reopened, ActivityState.Succeeded);
        Note(reopened, ActivityState.Succeeded);
        Assert.Throws<SqliteException>(() => Note(reopened, ActivityState.Cancelled));
        Assert.Equal(3, reopened.Activities().Count);
        Assert.All(_store.Activities(), e => Assert.Equal("rename", e.OperationId));
        Assert.Single(_store.Activities(search: "new", kind: ActivityKind.Rename, state: ActivityState.Succeeded));
        Assert.Empty(_store.Activities(until: DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void LatestStateIsSelectedWithinTheBackendAndScopeBeforeApplyingFilters()
    {
        void Record(string backend, string scope, ActivityState state) =>
            _store.RecordActivity("same", backend, scope, ActivityKind.Upload, state, "same-file");

        Record("a", "root", ActivityState.Queued);
        Record("b", "root", ActivityState.Queued);
        Record("a", "other", ActivityState.Queued);
        Record("a", "root", ActivityState.Running);
        Record("a", "root", ActivityState.Unknown);
        Assert.Equal(5, _store.Activities().Count);
        Assert.Equal(3, _store.Activities(latestOnly: true).Count);
        Assert.Equal(2, _store.Activities(state: ActivityState.Queued, latestOnly: true).Count);
        var uncertain = Assert.Single(_store.Activities(state: ActivityState.Unknown, latestOnly: true));
        Assert.Equal([ActivityState.Queued, ActivityState.Running, ActivityState.Unknown],
            _store.Activities(operation: uncertain, oldest: true).Select(e => e.State));
        Record("a", "root", ActivityState.Succeeded);
        Assert.Empty(_store.Activities(state: ActivityState.Unknown, latestOnly: true));
        Assert.Single(_store.Activities(state: ActivityState.Unknown));
        Assert.Equal(4, _store.Activities(operation: uncertain).Count);
    }

    [Fact]
    public void LargeHistoryPagesRemainBoundedAndStableUnderInsertion()
    {
        using (var db = new SqliteConnection($"Data Source={_path}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE ids(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM ids WHERE n<100000)
                INSERT INTO ActivityEvent(OperationId,Backend,Scope,Kind,State,Path,Target,Stamp,Source)
                SELECT n,'synthetic','test','Move','Succeeded','ABC/%_'||n,'moved/'||n,1,'Engine' FROM ids;
                """;
            cmd.ExecuteNonQuery();
        }
        var first = _store.Activities(75);
        _store.RecordActivity("extra", "native", "root", ActivityKind.Upload, ActivityState.Running, "abc");
        var second = _store.Activities(75, after: first.Last());
        Assert.Equal(100000, first.First().EventId);
        Assert.Equal(99925, second.First().EventId);
        Assert.Equal(99999, Assert.Single(_store.Activities(search: "abc/%_99999")).EventId);
        Assert.Equal(75, _store.Activities(75, kind: ActivityKind.Move, oldest: true).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.Activities(5000));
        Assert.Throws<OperationCanceledException>(() => _store.Activities(cancellationToken: new(true)));
    }
}
