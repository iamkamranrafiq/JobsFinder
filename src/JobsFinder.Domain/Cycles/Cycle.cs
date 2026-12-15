using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Common;
using JobsFinder.Domain.Tenants;

namespace JobsFinder.Domain.Cycles;

/// <summary>
/// One run of the Phase 0 loop on one posting (F0.4): queued by the API, run by the worker in the background (BR1), and
/// ended as Prepared, NeedsYou(reason) or Failed(reason) (BR2). A finished cycle never changes.
/// <see cref="Stage"/> is stored at every stage boundary, so while the cycle runs it is the first stage that has not
/// completed and every stage before it has (F1.3-BR3); a stopped or crashed cycle resumes there.
/// </summary>
public sealed class Cycle : ITenantOwned
{
    // Required by EF Core; real instances go through Queue.
    private Cycle()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The owning tenant, set by the server on first save (F1.2-BR1).</summary>
    public Guid TenantId { get; private set; }

    public Guid JobPostingId { get; private set; }
    public CycleMode Mode { get; private set; }
    public CycleStatus Status { get; private set; }
    public CycleStage Stage { get; private set; }

    /// <summary>Set exactly when the status is NeedsYou or Failed.</summary>
    public CycleReason? Reason { get; private set; }

    /// <summary>The apply run of the Apply stage, once it is stored. Cleared when the run is deleted with its CV.</summary>
    public Guid? ApplyRunId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is CycleStatus.Prepared or CycleStatus.NeedsYou or CycleStatus.Failed;

    /// <summary>A DryRun cycle that waits for the worker.</summary>
    public static Cycle Queue(Guid jobPostingId, DateTimeOffset now)
    {
        if (jobPostingId == Guid.Empty)
        {
            throw new DomainException("A cycle needs a posting.");
        }

        return new Cycle
        {
            Id = Guid.CreateVersion7(),
            JobPostingId = jobPostingId,
            Mode = CycleMode.DryRun,
            Status = CycleStatus.Queued,
            Stage = CycleStage.Queued,
            CreatedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime()),
        };
    }

    /// <summary>The worker has taken the cycle's job for the first time; it starts with <see cref="CycleStage.Load"/>.</summary>
    public void Start(DateTimeOffset now)
    {
        if (Status != CycleStatus.Queued)
        {
            throw new DomainException("Only a queued cycle can start.");
        }

        Status = CycleStatus.Running;
        Stage = CycleStage.Load;
        StartedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }

    /// <summary>Moves on to the next stage. Stages run in order, one after the other.</summary>
    public void EnterStage(CycleStage stage)
    {
        if (Status != CycleStatus.Running)
        {
            throw new DomainException("Only a running cycle moves through its stages.");
        }

        if (stage != Stage + 1)
        {
            throw new DomainException($"A cycle at stage {Stage} cannot go on to {stage}.");
        }

        Stage = stage;
    }

    /// <summary>Takes the outcome of the stored apply run (F0.4-AC1, AC2).</summary>
    public void Complete(Guid applyRunId, ApplyRunStatus status, ApplyReason? reason, DateTimeOffset now)
    {
        if (Status != CycleStatus.Running || Stage != CycleStage.Record)
        {
            throw new DomainException("A cycle records its outcome in its last stage.");
        }

        if (applyRunId == Guid.Empty)
        {
            throw new DomainException("A completed cycle has an apply run.");
        }

        if ((status == ApplyRunStatus.Prepared) != (reason is null))
        {
            throw new DomainException("A prepared cycle has no reason, and every other outcome has one.");
        }

        Status = status switch
        {
            ApplyRunStatus.Prepared => CycleStatus.Prepared,
            ApplyRunStatus.NeedsYou => CycleStatus.NeedsYou,
            ApplyRunStatus.Failed => CycleStatus.Failed,
            _ => throw new DomainException($"Unknown apply run status {status}."),
        };
        Reason = reason is { } r ? CycleReasons.From(r) : null;
        ApplyRunId = applyRunId;
        CompletedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }

    /// <summary>Ends a cycle that is queued or running without an outcome of the applier.</summary>
    public void Fail(CycleReason reason, DateTimeOffset now)
    {
        if (IsFinished)
        {
            throw new DomainException("A finished cycle cannot change.");
        }

        if (reason is CycleReason.UnknownField or CycleReason.CvNotAttached or CycleReason.Captcha or CycleReason.LoginWall)
        {
            throw new DomainException($"{reason} is not a failure.");
        }

        Status = CycleStatus.Failed;
        Reason = reason;
        CompletedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }
}
