using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Common;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.UnitTests.Domain;

[Trait("REQ", "F0.4-BR2")]
public sealed class CycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PostingId = Guid.CreateVersion7();
    private static readonly Guid RunId = Guid.CreateVersion7();

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public void Queue_NewCycle_IsQueuedDryRun_F0_4_BR1()
    {
        var cycle = Cycle.Queue(PostingId, Now);

        Assert.Equal((CycleMode.DryRun, CycleStatus.Queued, CycleStage.Queued), (cycle.Mode, cycle.Status, cycle.Stage));
        Assert.Equal((PostingId, Now, (DateTimeOffset?)null), (cycle.JobPostingId, cycle.CreatedAt, cycle.StartedAt));
        Assert.Null(cycle.Reason);
        Assert.NotEqual(Guid.Empty, cycle.Id);
    }

    [Fact]
    public void Queue_NoPosting_Throws_F0_4_BR1() =>
        Assert.Throws<DomainException>(() => Cycle.Queue(Guid.Empty, Now));

    [Fact]
    [Trait("REQ", "F0.4-NFR")]
    public void Start_Queued_IsRunningAtLoad_F0_4_NFR()
    {
        var cycle = Cycle.Queue(PostingId, Now);

        cycle.Start(Now.AddSeconds(1));

        Assert.Equal((CycleStatus.Running, CycleStage.Load), (cycle.Status, cycle.Stage));
        Assert.Equal(Now.AddSeconds(1), cycle.StartedAt);
        Assert.Throws<DomainException>(() => cycle.Start(Now));
    }

    [Fact]
    [Trait("REQ", "F0.4-NFR")]
    public void EnterStage_InOrder_MovesOn_F0_4_NFR()
    {
        var cycle = Running();

        cycle.EnterStage(CycleStage.Apply);
        cycle.EnterStage(CycleStage.Record);

        Assert.Equal(CycleStage.Record, cycle.Stage);
    }

    [Theory]
    [InlineData(CycleStage.Record)]
    [InlineData(CycleStage.Load)]
    [InlineData(CycleStage.Queued)]
    [Trait("REQ", "F0.4-NFR")]
    public void EnterStage_OutOfOrder_Throws_F0_4_NFR(CycleStage stage) =>
        Assert.Throws<DomainException>(() => Running().EnterStage(stage));

    [Fact]
    [Trait("REQ", "F0.4-NFR")]
    public void EnterStage_NotRunning_Throws_F0_4_NFR() =>
        Assert.Throws<DomainException>(() => Cycle.Queue(PostingId, Now).EnterStage(CycleStage.Load));

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public void Complete_PreparedRun_IsPreparedWithoutReason_F0_4_AC1()
    {
        var cycle = AtRecord();

        cycle.Complete(RunId, ApplyRunStatus.Prepared, null, Now.AddMinutes(1));

        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, (Guid?)RunId), (cycle.Status, cycle.Reason, cycle.ApplyRunId));
        Assert.Equal(Now.AddMinutes(1), cycle.CompletedAt);
        Assert.True(cycle.IsFinished);
    }

    [Theory]
    [InlineData(ApplyReason.Captcha, CycleReason.Captcha)]
    [InlineData(ApplyReason.LoginWall, CycleReason.LoginWall)]
    [InlineData(ApplyReason.UnknownField, CycleReason.UnknownField)]
    [InlineData(ApplyReason.CvNotAttached, CycleReason.CvNotAttached)]
    [Trait("REQ", "F0.4-AC2")]
    public void Complete_HandOffRun_IsNeedsYouWithReason_F0_4_AC2(ApplyReason reason, CycleReason expected)
    {
        var cycle = AtRecord();

        cycle.Complete(RunId, ApplyRunStatus.NeedsYou, reason, Now);

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)expected), (cycle.Status, cycle.Reason));
    }

    [Fact]
    public void Complete_FailedRun_IsFailedWithReason_F0_4_BR2()
    {
        var cycle = AtRecord();

        cycle.Complete(RunId, ApplyRunStatus.Failed, ApplyReason.PageLoad, Now);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.PageLoad), (cycle.Status, cycle.Reason));
    }

    [Theory]
    [InlineData(ApplyRunStatus.Prepared, ApplyReason.Captcha)]
    [InlineData(ApplyRunStatus.NeedsYou, null)]
    [InlineData(ApplyRunStatus.Failed, null)]
    public void Complete_ReasonDoesNotFitOutcome_Throws_F0_4_BR2(ApplyRunStatus status, ApplyReason? reason) =>
        Assert.Throws<DomainException>(() => AtRecord().Complete(RunId, status, reason, Now));

    [Fact]
    [Trait("REQ", "F0.4-NFR")]
    public void Complete_BeforeRecordStage_Throws_F0_4_NFR() =>
        Assert.Throws<DomainException>(() => Running().Complete(RunId, ApplyRunStatus.Prepared, null, Now));

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    public void Fail_Running_IsFailedWithReason_F0_4_EDGE()
    {
        var cycle = Running();

        cycle.Fail(CycleReason.Interrupted, Now.AddSeconds(5));

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Interrupted), (cycle.Status, cycle.Reason));
        Assert.Equal(Now.AddSeconds(5), cycle.CompletedAt);
    }

    [Theory]
    [InlineData(CycleReason.Captcha)]
    [InlineData(CycleReason.LoginWall)]
    [InlineData(CycleReason.UnknownField)]
    [InlineData(CycleReason.CvNotAttached)]
    public void Fail_WithAHandOffReason_Throws_F0_4_BR2(CycleReason reason) =>
        Assert.Throws<DomainException>(() => Running().Fail(reason, Now));

    [Fact]
    public void Finished_Cycle_CannotChange_F0_4_BR2()
    {
        var cycle = AtRecord();
        cycle.Complete(RunId, ApplyRunStatus.Prepared, null, Now);

        Assert.Throws<DomainException>(() => cycle.Fail(CycleReason.Interrupted, Now));
        Assert.Throws<DomainException>(() => cycle.Complete(RunId, ApplyRunStatus.Prepared, null, Now));
        Assert.Throws<DomainException>(() => cycle.EnterStage(CycleStage.Record));
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
    }

    [Fact]
    public void CycleStatus_HasNoSubmitted_F0_4_BR2()
    {
        Assert.Equal(
            ["Queued", "Running", "Prepared", "NeedsYou", "Failed"],
            Enum.GetNames<CycleStatus>());
        Assert.DoesNotContain(Enum.GetNames<ApplyRunStatus>(), n => n.Contains("Submit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CycleReasons_EveryApplyReason_HasACounterpartOfTheSameName_F0_4_BR2()
    {
        foreach (var reason in Enum.GetValues<ApplyReason>())
        {
            Assert.Equal(reason.ToString(), CycleReasons.From(reason).ToString());
        }
    }

    [Fact]
    public void CycleReasons_UnknownApplyReason_Throws_F0_4_BR2() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CycleReasons.From((ApplyReason)99));

    private static Cycle Running()
    {
        var cycle = Cycle.Queue(PostingId, Now);
        cycle.Start(Now);
        return cycle;
    }

    private static Cycle AtRecord()
    {
        var cycle = Running();
        cycle.EnterStage(CycleStage.Apply);
        cycle.EnterStage(CycleStage.Record);
        return cycle;
    }
}
