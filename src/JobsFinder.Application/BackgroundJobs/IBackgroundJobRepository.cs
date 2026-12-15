using JobsFinder.Domain.BackgroundJobs;

namespace JobsFinder.Application.BackgroundJobs;

/// <summary>
/// The durable job queue (F1.3), implemented in Infrastructure. Adding a job is tenant work, saved with the caller's unit
/// of work. Everything else is the worker's cross-tenant bookkeeping: it needs no tenant and never reads one (F1.2-BR3).
/// </summary>
public interface IBackgroundJobRepository
{
    /// <summary>Stored by the caller's next save, together with the work it stands for.</summary>
    void Add(BackgroundJob job);

    /// <summary>
    /// Claims the oldest queued job of any tenant (<see cref="BackgroundJob.Start"/>) in a statement that only succeeds
    /// while it is still queued, or returns null when nothing is queued or another worker was first.
    /// </summary>
    Task<ClaimedJob?> TryClaimNextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Puts every running job back in the queue (<see cref="BackgroundJob.Requeue"/>) and returns how many. For the one
    /// worker there is, when it starts or after it lost the database: no other worker can be running them.
    /// </summary>
    Task<int> RequeueRunningAsync(CancellationToken cancellationToken);

    /// <summary>Ends a running job as Succeeded or Failed. Does nothing to a job that is not running.</summary>
    Task FinishAsync(Guid id, BackgroundJobState outcome, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A job a worker has just claimed, with the tenant it must run for (F1.2-BR3).</summary>
public sealed record ClaimedJob(Guid Id, BackgroundJobType Type, Guid TenantId, string Payload);
