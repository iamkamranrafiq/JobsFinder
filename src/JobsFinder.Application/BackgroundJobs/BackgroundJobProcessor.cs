using System.Text;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.BackgroundJobs;

/// <summary>
/// The worker side of the durable queue (F1.3). It claims the oldest due job and runs it for the job's tenant through
/// <see cref="TenantJobRunner"/> (F1.2-BR3), one at a time. Every claim is an attempt, and a job gets
/// <see cref="BackgroundJob.MaxAttempts"/> (F1.3-BR2). What happens to a job depends on how its attempt ends:
/// <list type="bullet">
/// <item>It runs to its end: the job succeeds.</item>
/// <item>The worker is stopped: the job goes back to the queue and the attempt does not count. Its work stays at its last
/// stored stage and resumes there (F1.3-AC1).</item>
/// <item>The worker is killed: nothing is stored. The next worker start puts the job back, ahead of newer work, and the
/// cut-off attempt counts.</item>
/// <item>The database goes away (a transient failure): nothing is recorded. The worker backs off, puts the job back once
/// the database answers, and resumes it, so no job is lost (F1.3 edge case); the cut-off attempt counts.</item>
/// <item>Any other error with attempts left: the job waits <see cref="Backoff"/> (twice as long each attempt) and is run
/// again; its work resumes from its stored stage (F1.3-BR2).</item>
/// <item>Any other error on the last attempt, or a claim after the last attempt was cut off: the work records the failure
/// (a cycle ends as Failed(Unexpected)), then the job is dead-lettered with its error, for the operator (F1.3-AC2).</item>
/// <item>Running it again cannot help (no tenant to run it for, a payload that names no work, a type with no handler):
/// the job is dead-lettered at once (F1.2-AC3).</item>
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
    /// How long changing a claimed job or recording a failure on its work may take. It does not follow the worker's token:
    /// a job whose attempt has ended must not be resumed, or lose its attempt, only because the stop came right after it.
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
    /// <paramref name="maxBackoff"/>. A job whose attempt failed is run again after <paramref name="retryDelay"/>, twice
    /// as long after each further attempt, also up to <paramref name="maxBackoff"/> (F1.3-BR2).
    /// </summary>
    public async Task RunAsync(TimeSpan pollInterval, TimeSpan maxBackoff, TimeSpan retryDelay, CancellationToken stoppingToken)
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

                var outcome = await RunNextAsync(retryDelay, maxBackoff, stoppingToken);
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
    /// time, never more than <paramref name="max"/>. Used between tries of an unavailable database, and before the next
    /// attempt of a job whose attempt number <paramref name="failures"/> failed (F1.3-BR2).
    /// </summary>
    public static TimeSpan Backoff(int failures, TimeSpan first, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);

        // 2^30 times any sensible first delay still fits in a TimeSpan.
        var delay = first * Math.Pow(2, Math.Min(failures - 1, 30));
        return delay < max ? delay : max;
    }

    /// <summary>
    /// What a dead-lettered or retried job records as its error (F1.3-AC2): the type and message of the exception and of
    /// each inner one, never a stack trace (that goes to the log), as text PostgreSQL can store and cut to
    /// <see cref="BackgroundJob.MaxErrorLength"/>.
    /// </summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var text = new StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (text.Length > 0)
            {
                text.Append(" ---> ");
            }

            text.Append(current.GetType().FullName).Append(": ").Append(current.Message);
            if (text.Length > BackgroundJob.MaxErrorLength)
            {
                break;
            }
        }

        return Shorten(text.ToString());
    }

    private static string GaveUp(ClaimedJob job) => Shorten(
        $"Gave up before attempt {job.Attempt}: the worker crashed or lost the database before it stored how attempt "
        + $"{job.Attempt - 1} ended." + (job.LastError is { } last ? $" Last stored error: {last}" : string.Empty));

    /// <summary>
    /// Makes an error storable: PostgreSQL refuses a NUL character and half a surrogate pair, and an error it refuses would
    /// defer its job again and again. NULs are dropped, a half pair becomes U+FFFD, and the cut never splits a pair.
    /// </summary>
    private static string Shorten(string error)
    {
        var text = new StringBuilder(error.Length);
        foreach (var rune in error.EnumerateRunes())
        {
            if (rune.Value != 0)
            {
                text.Append(rune);
            }
        }

        if (text.Length <= BackgroundJob.MaxErrorLength)
        {
            return text.ToString();
        }

        var length = BackgroundJob.MaxErrorLength - 3;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text.ToString(0, length) + "...";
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

    private async Task<JobOutcome> RunNextAsync(TimeSpan retryDelay, TimeSpan maxBackoff, CancellationToken stoppingToken)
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

        Work work;
        try
        {
            work = WorkOf(job);
        }
        catch (Exception e) when (e is FormatException or NotSupportedException)
        {
            // Every attempt would read the same job: running it again cannot help.
            return await DeadLetterAsync(job, Describe(e), e);
        }

        if (job.Attempt > BackgroundJob.MaxAttempts)
        {
            // Its last attempt was cut off by a crash or a lost database before its end was stored: a job that crashes the
            // worker is not run again.
            return await GiveUpAsync(job, work, GaveUp(job));
        }

        try
        {
            await tenantJobs.RunAsync(job.TenantId, work.Run, stoppingToken);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Whatever the stop broke, it is no failure of the job: it goes back with its attempt, its work stays where it is.
            return await ReleaseAsync(job);
        }
        catch (MissingTenantContextException e)
        {
            // Nothing of the work can be touched without its tenant, and running it again would fail the same way.
            return await DeadLetterAsync(job, Describe(e), e);
        }
        catch (Exception e) when (transientFailures.IsTransient(e))
        {
            LogDeferred(logger, e, job.Id, job.Type, job.Attempt);
            return JobOutcome.Deferred;
        }
        catch (Exception e)
        {
            LogAttemptFailed(logger, e, job.Id, job.Type, job.Attempt, BackgroundJob.MaxAttempts);
            return job.Attempt < BackgroundJob.MaxAttempts
                ? await RetryAsync(job, Describe(e), retryDelay, maxBackoff)
                : await GiveUpAsync(job, work, Describe(e));
        }

        return await CloseAsync(job, BackgroundJobState.Succeeded, (jobs, ct) => jobs.SucceedAsync(job.Id, timeProvider.GetUtcNow(), ct));
    }

    /// <summary>
    /// The one place that knows what each job type runs (JF-28 review N3).
    /// </summary>
    /// <exception cref="FormatException">The payload does not name the job's work.</exception>
    /// <exception cref="NotSupportedException">This build does not know the job's type.</exception>
    private static Work WorkOf(ClaimedJob job) => job.Type switch
    {
        nameof(BackgroundJobType.Cycle) => CycleWork(CycleJob.ReadCycleId(job.Payload)),
        _ => throw new NotSupportedException($"Background job type '{job.Type}' has no handler in this worker."),
    };

    private static Work CycleWork(Guid cycleId) => new(
        (services, ct) => services.GetRequiredService<RunCycleHandler>().HandleAsync(cycleId, ct),
        (services, ct) => services.GetRequiredService<RunCycleHandler>().FailAsync(cycleId, ct));

    private async Task<JobOutcome> RetryAsync(ClaimedJob job, string error, TimeSpan retryDelay, TimeSpan maxBackoff)
    {
        var nextRunAt = timeProvider.GetUtcNow() + Backoff(job.Attempt, retryDelay, maxBackoff);
        var outcome = await CloseAsync(job, BackgroundJobState.Queued, (jobs, ct) => jobs.RetryAsync(job.Id, error, nextRunAt, ct));
        if (outcome == JobOutcome.Finished)
        {
            LogRetrying(logger, job.Id, job.Type, job.Attempt + 1, nextRunAt);
        }

        return outcome;
    }

    /// <summary>
    /// Ends a job the queue gives up on: its work records the failure first (a cycle ends as Failed(Unexpected)), then the
    /// job is dead-lettered, so a dead letter never leaves its work running (JF-28 review N1). If the failure cannot be
    /// recorded yet, the job stays Running and is given up again once the database answers; if it never can be, the job
    /// is dead-lettered anyway and its error says so.
    /// </summary>
    private async Task<JobOutcome> GiveUpAsync(ClaimedJob job, Work work, string error)
    {
        using (var timeout = new CancellationTokenSource(FinishTimeout))
        {
            try
            {
                await tenantJobs.RunAsync(job.TenantId, work.Fail, timeout.Token);
            }
            catch (Exception e) when (timeout.IsCancellationRequested || transientFailures.IsTransient(e))
            {
                LogFailureNotRecordedYet(logger, e, job.Id, job.Type);
                return JobOutcome.Deferred;
            }
            catch (Exception e)
            {
                LogFailureNotRecorded(logger, e, job.Id, job.Type);
                error = Shorten($"{error} | Its work could not record the failure: {Describe(e)}");
            }
        }

        // A last attempt that failed was logged with its exception already (LogAttemptFailed); a give-up at the claim has none.
        return await DeadLetterAsync(job, error, exception: null);
    }

    private async Task<JobOutcome> DeadLetterAsync(ClaimedJob job, string error, Exception? exception)
    {
        var outcome = await CloseAsync(job, BackgroundJobState.Failed, (jobs, ct) => jobs.FailAsync(job.Id, error, timeProvider.GetUtcNow(), ct));
        if (outcome == JobOutcome.Finished)
        {
            LogDeadLettered(logger, exception, job.Id, job.Type, job.Attempt, error);
        }

        return outcome;
    }

    private async Task<JobOutcome> ReleaseAsync(ClaimedJob job)
    {
        if (await CloseAsync(job, BackgroundJobState.Queued, (jobs, ct) => jobs.ReleaseAsync(job.Id, ct)) == JobOutcome.Finished)
        {
            LogReleased(logger, job.Id, job.Type);
        }

        return JobOutcome.Stopped;
    }

    /// <summary>
    /// Moves the claimed job on to <paramref name="state"/>. If that fails the job is still Running: it is put back and
    /// resumed, and then finds its work done, runs it again or is given up (F1.3-BR2).
    /// </summary>
    private async Task<JobOutcome> CloseAsync(
        ClaimedJob job, BackgroundJobState state, Func<IBackgroundJobRepository, CancellationToken, Task> change)
    {
        using var timeout = new CancellationTokenSource(FinishTimeout);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await change(scope.ServiceProvider.GetRequiredService<IBackgroundJobRepository>(), timeout.Token);
            return JobOutcome.Finished;
        }
        catch (Exception e)
        {
            LogCloseFailed(logger, e, job.Id, job.Type, state);
            return JobOutcome.Deferred;
        }
    }

    /// <summary>The work a job stands for: how to run it, and how it records that the queue gave up on it.</summary>
    private sealed record Work(
        Func<IServiceProvider, CancellationToken, Task> Run,
        Func<IServiceProvider, CancellationToken, Task> Fail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} background jobs were still running and are back in the queue to resume")]
    private static partial void LogRequeued(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Background job {JobId} ({Type}) stopped with the worker; it is back in the queue and the attempt does not count")]
    private static partial void LogReleased(ILogger logger, Guid jobId, string type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} ({Type}) lost the database on attempt {Attempt}; it resumes once the database answers")]
    private static partial void LogDeferred(ILogger logger, Exception exception, Guid jobId, string type, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} ({Type}) failed on attempt {Attempt} of {MaxAttempts}")]
    private static partial void LogAttemptFailed(ILogger logger, Exception exception, Guid jobId, string type, int attempt, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "Background job {JobId} ({Type}) runs attempt {Attempt} at {NextRunAt}")]
    private static partial void LogRetrying(ILogger logger, Guid jobId, string type, int attempt, DateTimeOffset nextRunAt);

    // The operator's signal (F1.3-AC2) until the F1.5 baseline ships logs; the row in background_jobs holds the same error.
    [LoggerMessage(Level = LogLevel.Error, Message = "Background job {JobId} ({Type}) is dead-lettered after {Attempts} attempts: {Error}")]
    private static partial void LogDeadLettered(ILogger logger, Exception? exception, Guid jobId, string type, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The failure of background job {JobId} ({Type}) could not be recorded on its work yet; it is given up again once the database answers")]
    private static partial void LogFailureNotRecordedYet(ILogger logger, Exception exception, Guid jobId, string type);

    [LoggerMessage(Level = LogLevel.Error, Message = "The failure of background job {JobId} ({Type}) cannot be recorded on its work; the job is dead-lettered anyway")]
    private static partial void LogFailureNotRecorded(ILogger logger, Exception exception, Guid jobId, string type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background job {JobId} ({Type}) could not be moved to {State}; it stays running and is put back once the database answers")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid jobId, string type, BackgroundJobState state);

    [LoggerMessage(Level = LogLevel.Error, Message = "The job queue could not be read; trying again in {Delay}")]
    private static partial void LogQueueUnavailable(ILogger logger, Exception exception, TimeSpan delay);
}
