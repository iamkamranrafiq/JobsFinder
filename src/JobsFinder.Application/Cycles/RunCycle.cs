using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Cycles;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Cycles;

/// <summary>
/// Runs a cycle's stages in order: Load, Apply, Record (F0.4). Each completed stage is stored before the next one begins
/// (F1.3-BR3): starting stores Load, Load's end stores Apply, and Record is stored together with the outcome. Every
/// outcome of the applier ends the cycle (BR2). A run that is stopped or cut off before its outcome is known stores
/// nothing more, so the cycle stays at the stage it was in; running the cycle again resumes it there and skips the stages
/// it has completed (F1.3-AC1). An outcome that is known is always stored, also when the stop comes after it (see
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
    /// stop must not leave the run without its cycle, which would make a resumed cycle fill the form a second time.
    /// </summary>
    public static readonly TimeSpan OutcomeSaveTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Starts a queued cycle, or resumes a running one from its stored stage. A finished cycle is left as it is.</summary>
    public async Task HandleAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        var cycle = await cycles.GetForUpdateAsync(cycleId, cancellationToken);
        if (cycle is null || cycle.IsFinished)
        {
            // Gone, or its outcome is stored already (the worker stopped before it closed the job): nothing is left to do.
            return;
        }

        if (cycle.Status == CycleStatus.Queued)
        {
            // The first stored stage: running, at Load, with nothing completed yet.
            cycle.Start(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        else
        {
            LogResumed(logger, cycle.Id, cycle.Stage);
        }

        await RunStagesAsync(cycle, cancellationToken);

        using var outcomeSave = new CancellationTokenSource(OutcomeSaveTimeout);
        await unitOfWork.SaveChangesAsync(outcomeSave.Token);

        LogCycle(logger, cycle.Id, cycle.JobPostingId, cycle.Status, cycle.Reason);
    }

    /// <summary>
    /// Ends a cycle whose job the queue gives up on, because its attempts are used up (F1.3-BR2), as Failed(Unexpected),
    /// just before the job is dead-lettered (F1.3-AC2). A finished or missing cycle is left as it is.
    /// </summary>
    public async Task FailAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        var cycle = await cycles.GetForUpdateAsync(cycleId, cancellationToken);
        if (cycle is null || cycle.IsFinished)
        {
            return;
        }

        cycle.Fail(CycleReason.Unexpected, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The stages from the cycle's stored stage on; the ones before it have completed (F1.3-BR3).</summary>
    private async Task RunStagesAsync(Cycle cycle, CancellationToken cancellationToken)
    {
        if (cycle.Stage == CycleStage.Load)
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

            // Load has completed.
            cycle.EnterStage(CycleStage.Apply);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        if (cycle.Stage != CycleStage.Apply)
        {
            // Record is only ever stored with the outcome, so a running cycle is stored at Load or Apply.
            throw new InvalidOperationException($"Cycle {cycle.Id} is stored running at {cycle.Stage}, which cannot be resumed.");
        }

        // Apply: stores the run, its screenshots and (same unit of work) nothing else of the cycle's. Run again in full
        // when resumed: DryRun never submits, so filling the form again is safe.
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Cycle {CycleId} resumes at stage {Stage}")]
    private static partial void LogResumed(ILogger logger, Guid cycleId, CycleStage stage);

    // Ids and outcome only: everything else about a cycle is personal data or page content.
    [LoggerMessage(Level = LogLevel.Information, Message = "Cycle {CycleId} for posting {PostingId} ended as {Status} ({Reason})")]
    private static partial void LogCycle(ILogger logger, Guid cycleId, Guid postingId, CycleStatus status, CycleReason? reason);
}
