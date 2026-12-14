using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

internal enum RecoveryState { Normal, Blocked, Review, Uncertain, Checking, Ready }
internal sealed record RecoveryStatus(RecoveryState State, GuardReceipt? Hold, Impact Impact,
    IReadOnlyList<GuardStep> Items, Guid? Ticket = null);

public sealed partial class CloudSyncEngine
{
    // This interface is for a stopped, exclusively owned engine, before
    // watchers and journal replay. No reusable grant is saved on disk.
    private sealed record Approval(Guid Ticket, long Start, string Evidence);
    internal bool AllowFixtureRecovery { get; init; }
    private Approval? _approval;
    private int _checking;

    internal RecoveryStatus InspectRecovery()
    {
        if (_store.PendingHold() is not { } hold) return new(RecoveryState.Normal, null, default, []);
        try
        {
            var plan = _store.ReadPlan(hold.Id);
            var state = hold.Decision == RiskDecision.Block || !RootCurrent() ? RecoveryState.Blocked :
                Volatile.Read(ref _checking) != 0 ? RecoveryState.Checking :
                hold.State == GuardState.Review ? RecoveryState.Review : RecoveryState.Uncertain;
            return new(state, hold, plan.Impact, plan.Steps);
        }
        catch (InvalidOperationException) { return new(RecoveryState.Blocked, hold, default, []); }
    }

    internal void CancelRecovery() => Interlocked.Exchange(ref _approval, null);

    private static bool Fresh(long start) =>
        System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromMinutes(2);

    private HeldPlan ReadRecoverable()
    {
        var hold = _store.PendingHold() ?? throw new SyncHeldException();
        if (!AllowFixtureRecovery || !_forceSimulation || !new Uri(_rclone.BaseUrl).IsLoopback || !RootCurrent() ||
            hold.Decision == RiskDecision.Block || hold.Direction != GuardDirection.Outgoing ||
            hold.State is not (GuardState.Executing or GuardState.Review or GuardState.Partial or GuardState.Uncertain))
            throw new SyncHeldException();
        var plan = _store.ReadPlan(hold.Id);
        if (plan.Policy != SqliteMetadataStore.Evidence(ReviewPolicy) ||
            plan.Binding != _store.GetBinding() || plan.Impact.Actions != plan.Steps.Count ||
            plan.Impact.Deletes != plan.Steps.Count || plan.Queue.Count != plan.Steps.Count || plan.Queue.Count == 0 ||
            plan.Source == GuardSource.MoveOut || plan.Steps.Any(s => s.Row.IsDirectory || !s.Row.InSync ||
                !ConfirmAbsent(s.Row.RemotePath) || !LocalChanges.Same(LocalPathOf(s.Row.RemotePath), s.Row.LocalPath) ||
                !plan.Queue.Any(q => q.Kind == PendingChangeKind.Delete && q.RemotePath == s.Row.RemotePath &&
                    LocalChanges.Same(q.LocalPath, s.Row.LocalPath)))) throw new SyncHeldException();
        if (_store.GetPendingChanges().Except(plan.Queue).Any(q => plan.Steps.Any(s =>
            LocalChanges.Same(q.LocalPath, s.Row.LocalPath) ||
            q.NewLocalPath != null && LocalChanges.Same(q.NewLocalPath, s.Row.LocalPath)))) throw new SyncHeldException();
        return plan;
    }

    // An unknown response with the object still present is ambiguous: a
    // delayed write may yet arrive. Never issue a second removal for it.
    private async Task<string> RecheckAsync(HeldPlan plan, CancellationToken token)
    {
        _rc ??= new RcloneRcClient(_rclone);
        var observations = new List<string>();
        foreach (var step in plan.Steps)
        {
            var row = step.Row;
            var server = await _rc.LookupAsync(_remote, row.RemotePath, Listing(), true, token).ConfigureAwait(false);
            if (step.Phase == StepPhase.Prepared)
            {
                if (!Original(row, server)) throw new SyncHeldException();
                observations.Add(SqliteMetadataStore.Evidence(server));
                continue;
            }
            if (step.Phase is not (StepPhase.Dispatching or StepPhase.Applied or StepPhase.VerifiedAbsent) ||
                server != null || !await NoDirectoryAtAsync(row.RemotePath, token).ConfigureAwait(false))
                throw new SyncHeldException();
            var slash = row.RemotePath.LastIndexOf('/');
            var parent = slash < 0 ? "" : row.RemotePath[..slash];
            var listing = await _rc.ListDirectoryAsync(_remote, parent, Listing(), token).ConfigureAwait(false);
            if (listing.Any(item => string.Equals(item.Path.Normalize(), row.RemotePath.Normalize(),
                    StringComparison.OrdinalIgnoreCase)) ||
                !listing.Any(item => _store.GetByRemotePath(item.Path) is { IsDirectory: false } anchor && Original(anchor, item)))
                throw new SyncHeldException();
            observations.Add(SqliteMetadataStore.Evidence(listing.OrderBy(x => x.Path, StringComparer.Ordinal)));
        }
        if (SqliteMetadataStore.Evidence(plan) != SqliteMetadataStore.Evidence(ReadRecoverable()))
            throw new SyncHeldException();
        return SqliteMetadataStore.Evidence(new { plan, observations });
    }

    private static bool Original(FileRecord row, CloudItem? item) =>
        item is { IsDirectory: false } && item.Path == row.RemotePath && item.Size == row.Size &&
        DateTimeOffset.TryParse(row.ModifiedUtc, out var time) && time == item.ModifiedTime &&
        (row.Hash == null || FileVersions.SameHash(row.Hash, item.Hash) == true);

    internal async Task<RecoveryStatus> PrepareRecoveryAsync(CancellationToken token)
    {
        using var lease = ExclusivePlan();
        CancelRecovery();
        Interlocked.Exchange(ref _checking, 1);
        try
        {
            var plan = ReadRecoverable();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var evidence = await RecheckAsync(plan, token).ConfigureAwait(false);
            if (!Fresh(start)) throw new SyncHeldException();
            var ticket = Guid.NewGuid();
            Interlocked.Exchange(ref _approval, new(ticket, start, evidence));
            return new(RecoveryState.Ready, _store.PendingHold(), plan.Impact, plan.Steps, ticket);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    internal async Task ConfirmRecoveryAsync(Guid ticket, CancellationToken token)
    {
        using var lease = ExclusivePlan();
        var approval = Interlocked.Exchange(ref _approval, null);
        if (approval == null || approval.Ticket != ticket || !Fresh(approval.Start)) throw new SyncHeldException();
        var plan = ReadRecoverable();
        var hold = _store.PendingHold()!;
        if (await RecheckAsync(plan, token).ConfigureAwait(false) != approval.Evidence || !Fresh(approval.Start))
            throw new SyncHeldException();
        token.ThrowIfCancellationRequested();
        _store.Claim(plan, hold.State);
        foreach (var step in plan.Steps)
        {
            var row = step.Row;
            if (step.Phase == StepPhase.Prepared)
            {
                var server = await _rc!.LookupAsync(_remote, row.RemotePath, Listing(), true, token).ConfigureAwait(false);
                if (!Original(row, server) || !Fresh(approval.Start) || !ConfirmAbsent(row.RemotePath) ||
                    !SameRow(row, _store.GetByRemotePath(row.RemotePath))) throw new SyncHeldException();
                var (fs, file) = ResolveRemoteFile(row.RemotePath);
                _store.Advance(plan.Id, row, StepPhase.Prepared, StepPhase.Dispatching);
                await _rc.RequestRemovalAsync(fs, file, false).ConfigureAwait(false);
                _store.Advance(plan.Id, row, StepPhase.Dispatching, StepPhase.Applied);
            }
            else if (step.Phase == StepPhase.Dispatching)
                _store.Advance(plan.Id, row, step.Phase, StepPhase.VerifiedAbsent);
        }
        var settled = ReadRecoverable();
        _store.FinishDeletion(plan.Id, settled.Steps.Select(s => s.Row).ToList());
    }
}
