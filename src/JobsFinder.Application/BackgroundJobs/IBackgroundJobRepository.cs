using JobsFinder.Domain.BackgroundJobs;

namespace JobsFinder.Application.BackgroundJobs;

/// <summary>
/// The durable job queue (F1.3), implemented in Infrastructure. Adding a job is tenant work, saved with the caller's unit
/// of work. Everything else is the worker's cross-tenant bookkeeping: it needs no tenant and never reads one (F1.2-BR3).
/// Each statement makes the change of the <see cref="BackgroundJob"/> method it is named after, and only from the state
/// that method allows; otherwise it does nothing.
/// </summary>
public interface IBackgroundJobRepository
{
    /// <summary>Stored by the caller's next save, together with the work it stands for.</summary>
    void Add(BackgroundJob job);

    /// <summary>
    /// Claims the oldest queued job of any tenant that is due at <paramref name="now"/> (<see cref="BackgroundJob.Start"/>,
    /// which counts the attempt) in a statement that only succeeds while it is still queued, or returns null when nothing
    /// is due or another worker was first.
    /// </summary>
    Task<ClaimedJob?> TryClaimNextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Puts every running job back in the queue (<see cref="BackgroundJob.Requeue"/>) and returns how many. For the one
    /// worker there is, when it starts or after it lost the database: no other worker can be running them.
    /// </summary>
    Task<int> RequeueRunningAsync(CancellationToken cancellationToken);

    /// <summary>Gives back a running job whose worker was stopped, with its attempt (<see cref="BackgroundJob.Release"/>).</summary>
    Task ReleaseAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Queues a running job whose attempt failed again, to start no earlier than <paramref name="nextRunAt"/>
    /// (<see cref="BackgroundJob.Retry"/>). Does nothing to a job that has had its attempts.
    /// </summary>
    Task RetryAsync(Guid id, string error, DateTimeOffset nextRunAt, CancellationToken cancellationToken);

    /// <summary>Ends a running job as Succeeded (<see cref="BackgroundJob.Succeed"/>).</summary>
    Task SucceedAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Dead-letters a running job with its error (<see cref="BackgroundJob.Fail"/>, F1.3-AC2).</summary>
    Task FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// A job a worker has just claimed, with the tenant it must run for (F1.2-BR3), the number of the attempt this claim
/// began and the error of the last attempt that failed, if any (F1.3-BR2). <paramref name="Type"/> is the type's name as
/// stored, not a <see cref="BackgroundJobType"/>: a newer release may have queued a type this build does not know, and
/// such a job must still be claimed, to be dead-lettered, or it would block the queue (F1.3-AC2).
/// </summary>
public sealed record ClaimedJob(Guid Id, string Type, Guid TenantId, string Payload, int Attempt, string? LastError = null);
