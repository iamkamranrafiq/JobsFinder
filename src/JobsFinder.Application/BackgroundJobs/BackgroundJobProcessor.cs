using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.BackgroundJobs;

/// <summary>
/// The worker side of the durable queue (F1.3). It claims the oldest queued job and runs it for the job's tenant through
/// <see cref="TenantJobRunner"/> (F1.2-BR3), one at a time. What happens to a job depends on how it ends:
/// <list type="bullet">
/// <item>It runs to its end: the job succeeds.</item>
/// <item>The worker stops, or is killed: nothing is stored. The job stays Running and its work at its last stored stage;
/// the next worker start puts the job back in the queue, ahead of newer work, and the work resumes there (F1.3-AC1).</item>
/// <item>The database goes away (a transient failure): nothing is recorded as failed. The worker backs off, puts the job
/// back once the database answers again, and resumes it, so no job is lost (F1.3 edge case).</item>
/// <item>There is no tenant to run it for (<see cref="MissingTenantContextException"/>): running it again cannot help, so
/// the job fails for good and is never resumed (F1.2-AC3).</item>
/// <item>Any other error: the work records it (a cycle ends as Failed(Unexpected)) and the job fails.</item>
/// </list>
/// Putting every running job back assumes one worker; several workers are F1.3-BR1 (JF-30).
/// </summary>
public sealed partial class BackgroundJobProcessor(
    IServiceScopeFactory scopes,
    TenantJobRunner tenantJobs,
    ITransientFailureDetector transientFailures,
    TimeProvider timeProvider,
    ILogger<BackgroundJobProcessor> logger)
{
    /// <summary>
    /// How long closing a job or recording a failure may take. It does not follow the worker's token: a job whose work
    /// has ended must not be resumed only because the stop came right after it.
    /// </summary>
    public static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(5);

    private enum JobOutcome
    {
        NoJob,
        Finished,
        Stopped,

        /// <summary>The job is still Running and has to be put back once the database answers.</summary>
        Deferred,
    }

    /// <summary>
    /// The worker's loop, until <paramref name="stoppingToken"/> is cancelled. When idle it looks for work every
    /// <paramref name="pollInterval"/> (F1.3 NFR); after a database failure it waits twice as long each time, up to
    /// <paramref name="maxBackoff"/>.
    /// </summary>
    public async Task RunAsync(TimeSpan pollInterval, TimeSpan maxBackoff, CancellationToken stoppingToken)
    {
        // Jobs left running by the last worker go back to the queue before anything is claimed.
        var recovered = false;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan? wait;
            try
            {
                if (!recovered)
                {
                    await RequeueRunningAsync(stoppingToken);
                    recovered = true;
                }

                var outcome = await RunNextAsync(stoppingToken);
                if (outcome == JobOutcome.Deferred)
                {
                    recovered = false;
                    failures++;
                    wait = Backoff(failures, pollInterval, maxBackoff);
                }
                else
                {
                    failures = 0;
                    wait = outcome == JobOutcome.NoJob ? pollInterval : null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // The queue could not be read or changed. A claim may have gone through without its answer, so the running
                // jobs are put back again before the next claim.
                recovered = false;
                failures++;
                wait = Backoff(failures, pollInterval, maxBackoff);
                LogQueueUnavailable(logger, e, wait.Value);
            }

            if (wait is { } delay)
            {
                try
                {
                    await Task.Delay(delay, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The wait after <paramref name="failures"/> failures in a row: <paramref name="first"/>, then twice as long each
    /// time, never more than <paramref name="max"/>.
    /// </summary>
    public static TimeSpan Backoff(int failures, TimeSpan first, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);

        // 2^30 times any sensible first delay still fits in a TimeSpan.
        var delay = first * Math.Pow(2, Math.Min(failures - 1, 30));
        return delay < max ? delay : max;
    }

    private async Task RequeueRunningAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var requeued = await scope.ServiceProvider.GetRequiredService<IBackgroundJobRepository>().RequeueRunningAsync(stoppingToken);
        if (requeued > 0)
        {
            LogRequeued(logger, requeued);
        }
    }

    private async Task<JobOutcome> RunNextAsync(CancellationToken stoppingToken)
    {
        ClaimedJob? job;
        await using (var scope = scopes.CreateAsyncScope())
        {
            job = await scope.ServiceProvider.GetRequiredService<IBackgroundJobRepository>()
                .TryClaimNextAsync(timeProvider.GetUtcNow(), stoppingToken);
        }

        if (job is null)
        {
            return JobOutcome.NoJob;
        }

        try
        {
            await tenantJobs.RunAsync(job.TenantId, (services, ct) => RunJobAsync(services, job, ct), stoppingToken);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Whatever the stop broke, nothing is recorded: the job and its work stay where they are and resume.
            LogStopped(logger, job.Id, job.Type);
            return JobOutcome.Stopped;
        }
        catch (MissingTenantContextException e)
        {
            // Nothing of the work can be touched without its tenant, and running it again would fail the same way.
            LogNoTenant(logger, e, job.Id, job.Type);
            return await FinishAsync(job, BackgroundJobState.Failed);
        }
        catch (Exception e) when (transientFailures.IsTransient(e))
        {
            LogDeferred(logger, e, job.Id, job.Type);
            return JobOutcome.Deferred;
        }
        catch (Exception e)
        {
            LogFailed(logger, e, job.Id, job.Type);
            await RecordFailureAsync(job);
            return await FinishAsync(job, BackgroundJobState.Failed);
        }

        return await FinishAsync(job, BackgroundJobState.Succeeded);
    }

    /// <summary>The work of one job, in its tenant's scope.</summary>
    private static Task RunJobAsync(IServiceProvider services, ClaimedJob job, CancellationToken cancellationToken) =>
        job.Type switch
        {
            BackgroundJobType.Cycle => services.GetRequiredService<RunCycleHandler>()
                .HandleAsync(CycleJob.ReadCycleId(job.Payload), cancellationToken),
            _ => throw new InvalidOperationException($"Background job type {job.Type} has no handler."),
        };

    /// <summary>Lets the work record its failure, in a new scope for its tenant (the failed one may hold unsaved changes).</summary>
    private async Task RecordFailureAsync(ClaimedJob job)
    {
        using var timeout = new CancellationTokenSource(FinishTimeout);
        try
        {
            await tenantJobs.RunAsync(
                job.TenantId,
                (services, ct) => job.Type switch
                {
                    BackgroundJobType.Cycle => services.GetRequiredService<RunCycleHandler>()
                        .FailAsync(CycleJob.ReadCycleId(job.Payload), ct),
                    _ => Task.CompletedTask,
                },
                timeout.Token);
        }
        catch (Exception e)
        {
            LogRecordFailed(logger, e, job.Id, job.Type);
        }
    }

    /// <summary>
    /// Closes the job. If that fails the job is still Running: it is put back and resumed, and then finds its work done or
    /// fails again.
    /// </summary>
    private async Task<JobOutcome> FinishAsync(ClaimedJob job, BackgroundJobState outcome)
    {
        using var timeout = new CancellationTokenSource(FinishTimeout);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IBackgroundJobRepository>()
                .FinishAsync(job.Id, outcome, timeProvider.GetUtcNow(), timeout.Token);
            return JobOutcome.Finished;
        }
        catch (Exception e)
        {
            LogFinishFailed(logger, e, job.Id, outcome);
            return JobOutcome.Deferred;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} background jobs were still running and are back in the queue to resume")]
    private static partial void LogRequeued(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} ({Type}) stopped with the worker; it resumes when a worker starts")]
    private static partial void LogStopped(ILogger logger, Guid jobId, BackgroundJobType type);

    [LoggerMessage(Level = LogLevel.Error, Message = "Background job {JobId} ({Type}) has no tenant context and is failed for good")]
    private static partial void LogNoTenant(ILogger logger, Exception exception, Guid jobId, BackgroundJobType type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} ({Type}) lost the database; it resumes once the database answers")]
    private static partial void LogDeferred(ILogger logger, Exception exception, Guid jobId, BackgroundJobType type);

    [LoggerMessage(Level = LogLevel.Error, Message = "Background job {JobId} ({Type}) failed unexpectedly")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid jobId, BackgroundJobType type);

    [LoggerMessage(Level = LogLevel.Error, Message = "The failure of background job {JobId} ({Type}) could not be recorded on its work")]
    private static partial void LogRecordFailed(ILogger logger, Exception exception, Guid jobId, BackgroundJobType type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} could not be closed as {Outcome}; it is put back and resumed")]
    private static partial void LogFinishFailed(ILogger logger, Exception exception, Guid jobId, BackgroundJobState outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "The job queue could not be read; trying again in {Delay}")]
    private static partial void LogQueueUnavailable(ILogger logger, Exception exception, TimeSpan delay);
}
