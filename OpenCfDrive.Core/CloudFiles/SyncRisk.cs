namespace OpenCfDrive.Core.CloudFiles;

// Evaluate one direction and one verified scope at a time. This module performs
// no I/O and grants no permission to mutate an item.
internal enum RiskDecision { Block, RequireReview, BelowThreshold }

[Flags]
internal enum RiskReason
{
    None = 0,
    InvalidInput = 1,
    RootUnverified = 2,
    IncompleteInventory = 4,
    BackendUnhealthy = 8,
    StalePlan = 16,
    ReplayUnresolved = 32,
    UnexpectedEmptySource = 64,
    UnprotectedChanges = 128,
    BulkDeletion = 256,
    BulkOverwrite = 512,
    BulkMoveOrRelease = 1024,
    HighFraction = 2048,
    LargeVolume = 4096,
    BulkCombined = 8192
}

// Counts include all descendants. Count each affected item once per action.
// A move that replaces an existing target also contributes an overwrite.
internal readonly record struct Impact(long Deletes, long Overwrites, long Moves, long Releases, long Bytes)
{
    public long Actions => checked(Deletes + Overwrites + Moves + Releases);
    public bool Valid => Deletes >= 0 && Overwrites >= 0 && Moves >= 0 && Releases >= 0 && Bytes >= 0;

    public Impact Plus(Impact other) => new(checked(Deletes + other.Deletes), checked(Overwrites + other.Overwrites),
        checked(Moves + other.Moves), checked(Releases + other.Releases), checked(Bytes + other.Bytes));
}

internal readonly record struct RiskLimits(long Actions, long Bytes, int BasisPoints);

internal readonly record struct SyncEvidence(
    long BaselineItems, long ObservedItems, bool RootsVerified, bool InventoriesComplete,
    bool BackendHealthy, bool VersionsCurrent, bool ReplayReconciled, bool LocalChangesProtected);

internal readonly record struct RiskAssessment(RiskDecision Decision, RiskReason Reasons, Impact Window);

internal static class SyncRisk
{
    // Recent is the already executed or reserved impact in the same review window.
    // The caller must deduplicate operation IDs and reserve concurrent plans atomically.
    internal static RiskAssessment Evaluate(SyncEvidence scope, Impact proposed, Impact recent, RiskLimits limits)
    {
        var reasons = RiskReason.None;
        if (!scope.RootsVerified) reasons |= RiskReason.RootUnverified;
        if (!scope.InventoriesComplete) reasons |= RiskReason.IncompleteInventory;
        if (!scope.BackendHealthy) reasons |= RiskReason.BackendUnhealthy;
        if (!scope.VersionsCurrent) reasons |= RiskReason.StalePlan;
        if (!scope.ReplayReconciled) reasons |= RiskReason.ReplayUnresolved;
        if (!scope.LocalChangesProtected) reasons |= RiskReason.UnprotectedChanges;
        if (scope.ObservedItems == 0 && scope.BaselineItems > 0)
            reasons |= RiskReason.UnexpectedEmptySource;

        if (!proposed.Valid || !recent.Valid || scope.BaselineItems <= 0 || scope.ObservedItems < 0 ||
            limits.Actions <= 0 || limits.Bytes <= 0 || limits.BasisPoints is <= 0 or > 10000)
            return new(RiskDecision.Block, reasons | RiskReason.InvalidInput, default);

        try
        {
            if (proposed.Actions == 0 || (recent.Actions == 0 && recent.Bytes != 0))
                return new(RiskDecision.Block, reasons | RiskReason.InvalidInput, default);
            var total = proposed.Plus(recent);
            var actions = total.Actions;
            var blocked = reasons != RiskReason.None;
            if (total.Deletes >= limits.Actions) reasons |= RiskReason.BulkDeletion;
            if (total.Overwrites >= limits.Actions) reasons |= RiskReason.BulkOverwrite;
            if (total.Moves + total.Releases >= limits.Actions) reasons |= RiskReason.BulkMoveOrRelease;
            if (actions >= limits.Actions) reasons |= RiskReason.BulkCombined;
            if (total.Bytes >= limits.Bytes) reasons |= RiskReason.LargeVolume;
            // Compare without rounding or overflowing a 64-bit product.
            if (actions * 10000m >= scope.BaselineItems * (decimal)limits.BasisPoints)
                reasons |= RiskReason.HighFraction;
            return new(blocked ? RiskDecision.Block :
                reasons != RiskReason.None ? RiskDecision.RequireReview : RiskDecision.BelowThreshold, reasons, total);
        }
        catch (OverflowException)
        {
            return new(RiskDecision.Block, reasons | RiskReason.InvalidInput, default);
        }
    }
}
