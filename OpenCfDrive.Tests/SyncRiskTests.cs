using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

public sealed class SyncRiskTests
{
    private static readonly SyncEvidence Healthy = new(1000, 999, true, true, true, true, true, true);
    private static readonly RiskLimits Limits = new(10, 1000, 1000);
    private static readonly Impact One = new(1, 0, 0, 0, 1);

    [Fact]
    public void NoDefaultOrUnknownEvidenceCanPass()
    {
        Assert.Equal(RiskDecision.Block, default(RiskAssessment).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(default, One, default, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(Healthy, default, default, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(Healthy, One, default, default).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(Healthy, One, default, Limits with { BasisPoints = 10001 }).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(Healthy, One with { Bytes = -1 }, default, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(Healthy, One, One with { Moves = -1 }, Limits).Decision);
    }

    [Fact]
    public void AnyUncertaintyBlocksEvenAnOtherwiseReviewablePlan()
    {
        (SyncEvidence Input, RiskReason Reason)[] cases =
        [
            (Healthy with { RootsVerified = false }, RiskReason.RootUnverified),
            (Healthy with { InventoriesComplete = false }, RiskReason.IncompleteInventory),
            (Healthy with { BackendHealthy = false }, RiskReason.BackendUnhealthy),
            (Healthy with { VersionsCurrent = false }, RiskReason.StalePlan),
            (Healthy with { ReplayReconciled = false }, RiskReason.ReplayUnresolved),
            (Healthy with { LocalChangesProtected = false }, RiskReason.UnprotectedChanges),
            (Healthy with { ObservedItems = 0 }, RiskReason.UnexpectedEmptySource),
            (Healthy with { BaselineItems = 0 }, RiskReason.InvalidInput),
            (Healthy with { ObservedItems = -1 }, RiskReason.InvalidInput)
        ];
        foreach (var (input, reason) in cases)
        {
            var result = SyncRisk.Evaluate(input, One with { Deletes = 20 }, default, Limits);
            Assert.Equal(RiskDecision.Block, result.Decision);
            Assert.True(result.Reasons.HasFlag(reason));
        }
    }

    [Fact]
    public void LimitsApplyAcrossBatchesAndOperationKinds()
    {
        Assert.Equal(RiskDecision.BelowThreshold, SyncRisk.Evaluate(Healthy, One, default, Limits).Decision);
        var recent = One with { Deletes = 9 };
        var plan = SyncRisk.Evaluate(Healthy, One, recent, Limits);
        Assert.Equal(RiskDecision.RequireReview, plan.Decision);
        Assert.True(plan.Reasons.HasFlag(RiskReason.BulkDeletion));
        Assert.Equal(10, plan.Window.Deletes);
        var mixed = SyncRisk.Evaluate(Healthy, new(0, 3, 2, 1, 2), new(4, 0, 0, 0, 1), Limits);
        Assert.Equal(RiskReason.BulkCombined, mixed.Reasons);
        Assert.True(SyncRisk.Evaluate(Healthy, new(0, 10, 0, 0, 0), default, Limits).Reasons.HasFlag(RiskReason.BulkOverwrite));
        Assert.True(SyncRisk.Evaluate(Healthy, new(0, 0, 6, 4, 0), default, Limits).Reasons.HasFlag(RiskReason.BulkMoveOrRelease));
        Assert.Equal(RiskReason.LargeVolume, SyncRisk.Evaluate(Healthy, One with { Bytes = 999 }, One, Limits).Reasons);
    }

    [Fact]
    public void ExactFractionAndOverflowNeverUnderstateRisk()
    {
        var small = Healthy with { BaselineItems = 10, ObservedItems = 9 };
        Assert.Equal(RiskReason.HighFraction, SyncRisk.Evaluate(small, One, default, Limits).Reasons);
        Assert.Equal(RiskReason.None, SyncRisk.Evaluate(small with { BaselineItems = 11 }, One, default, Limits).Reasons);
        var huge = Healthy with { BaselineItems = long.MaxValue };
        Assert.Equal(RiskDecision.RequireReview, SyncRisk.Evaluate(huge, One with { Deletes = long.MaxValue }, default, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(huge, One with { Deletes = long.MaxValue }, One, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(huge, One with { Bytes = long.MaxValue }, One, Limits).Decision);
        Assert.Equal(RiskDecision.Block, SyncRisk.Evaluate(huge, One with { Moves = long.MaxValue }, default, Limits).Decision);
    }

    [Fact]
    public async Task WorkersCannotReserveAgainstTheSameStaleTotal()
    {
        var window = new RiskWindow(Limits, Healthy.BaselineItems, One with { Deletes = 5 });
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => window.Reserve(Guid.NewGuid(), Healthy, One))));
        Assert.Equal(4, results.Count(x => x.Decision == RiskDecision.BelowThreshold));
        Assert.Equal(28, results.Count(x => x.Decision == RiskDecision.RequireReview));
        Assert.Equal(RiskDecision.Block,
            window.Reserve(Guid.NewGuid(), Healthy with { VersionsCurrent = false }, One).Decision);
        Assert.Equal(RiskDecision.Block, window.Reserve(Guid.NewGuid(), Healthy, One).Decision);
    }

    [Fact]
    public void CannotRecountAnOperationOrChangeTheBaseline()
    {
        var window = new RiskWindow(Limits, Healthy.BaselineItems, default);
        var id = Guid.NewGuid();
        Assert.Equal(RiskDecision.BelowThreshold, window.Reserve(id, Healthy, One).Decision);
        Assert.Equal(RiskDecision.Block, window.Reserve(id, Healthy, One).Decision);
        var other = new RiskWindow(Limits, Healthy.BaselineItems, default);
        Assert.Equal(RiskDecision.Block, other.Reserve(Guid.NewGuid(), Healthy with { BaselineItems = 2 }, One).Decision);
    }
}
