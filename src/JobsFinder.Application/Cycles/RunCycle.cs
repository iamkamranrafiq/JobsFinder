using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Cycles;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Cycles;

/// <summary>
/// Runs the stages of a started cycle in order: Load, Apply, Record (F0.4). Apply is stored as it begins, so the page can
/// show that the form is being filled; Record is stored together with the outcome. Every outcome of the applier ends the
/// cycle (BR2). A run cancelled before its outcome is known stores nothing more; whoever cancelled it records the
/// interruption. An outcome that is known is always stored, also when the stop comes after it (see
/// <see cref="OutcomeSaveTimeout"/>).
/// </summary>
public sealed partial class RunCycleHandler(
    ICycleRepository cycles,
    IJobPostingRepository postings,
    ICvRepository cvs,
    PrepareApplicationHandler prepare,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<RunCycleHandler> logger)
{
    /// <summary>
    /// How long storing a known outcome may take. It does not follow the caller's token: once the apply run is stored, a
    /// stop must not turn its cycle into Failed(Interrupted) and leave the run without its cycle.
    /// </summary>
    public static readonly TimeSpan OutcomeSaveTimeout = TimeSpan.FromSeconds(10);

    public async Task HandleAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        var cycle = await cycles.GetForUpdateAsync(cycleId, cancellationToken);
        if (cycle is not { Status: CycleStatus.Running, Stage: CycleStage.Load })
        {
            // Not started, already past its first stage, or finished: it is not this run's to do.
            return;
        }

        await RunStagesAsync(cycle, cancellationToken);

        using var outcomeSave = new CancellationTokenSource(OutcomeSaveTimeout);
        await unitOfWork.SaveChangesAsync(outcomeSave.Token);

        LogCycle(logger, cycle.Id, cycle.JobPostingId, cycle.Status, cycle.Reason);
    }

    private async Task RunStagesAsync(Cycle cycle, CancellationToken cancellationToken)
    {
        // Load: the posting or the CV may have gone since the cycle was queued.
        if (await postings.GetApplyTargetAsync(cycle.JobPostingId, cancellationToken) is null)
        {
            cycle.Fail(CycleReason.PostingNotFound, timeProvider.GetUtcNow());
            return;
        }

        if (await cvs.GetActiveAsync(cancellationToken) is null)
        {
            cycle.Fail(CycleReason.NoProfile, timeProvider.GetUtcNow());
            return;
        }

        cycle.EnterStage(CycleStage.Apply);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Apply: stores the run, its screenshots and (same unit of work) nothing else of the cycle's.
        var result = await prepare.HandleAsync(new PrepareApplicationCommand(cycle.JobPostingId), cancellationToken);
        if (result.Error is { } error)
        {
            cycle.Fail(error == ApplyErrors.NoProfile ? CycleReason.NoProfile : CycleReason.PostingNotFound, timeProvider.GetUtcNow());
            return;
        }

        // Record.
        var run = result.Value!;
        cycle.EnterStage(CycleStage.Record);
        cycle.Complete(run.Id, run.Status, run.Reason, timeProvider.GetUtcNow());
    }

    // Ids and outcome only: everything else about a cycle is personal data or page content.
    [LoggerMessage(Level = LogLevel.Information, Message = "Cycle {CycleId} for posting {PostingId} ended as {Status} ({Reason})")]
    private static partial void LogCycle(ILogger logger, Guid cycleId, Guid postingId, CycleStatus status, CycleReason? reason);
}
