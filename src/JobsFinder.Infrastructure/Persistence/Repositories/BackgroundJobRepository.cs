using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.Infrastructure.Persistence.Repositories;

/// <summary>
/// The durable job queue on <c>background_jobs</c> (F1.3). The queue is shared by all tenants, so every statement but
/// <see cref="Add"/> deliberately looks past the tenant filter, by name (F1.2), and never needs a tenant. Each statement
/// makes the change of the <see cref="BackgroundJob"/> method it is named after, and only from the state that method
/// allows.
/// </summary>
internal sealed class BackgroundJobRepository(AppDbContext db) : IBackgroundJobRepository
{
    public void Add(BackgroundJob job) => db.BackgroundJobs.Add(job);

    public async Task<ClaimedJob?> TryClaimNextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The type is read as the text it is stored as: reading it as the enum throws for a name this build does not know,
        // and the row would then block the queue (see ClaimedJob).
        var due = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        var next = await Jobs()
            .AsNoTracking()
            .Where(j => j.State == BackgroundJobState.Queued && (j.NextRunAt == null || j.NextRunAt <= due))
            .OrderBy(j => j.CreatedAt)
            .ThenBy(j => j.Id)
            .Select(j => new ClaimedJob(j.Id, (string)(object)j.Type, j.TenantId, j.Payload, j.Attempts + 1, j.LastError))
            .FirstOrDefaultAsync(cancellationToken);
        if (next is null)
        {
            return null;
        }

        // BackgroundJob.Start, made only if no other worker has claimed the job in the meantime. It counts the attempt.
        var id = next.Id;
        var claimed = await Jobs()
            .Where(j => j.Id == id && j.State == BackgroundJobState.Queued)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.State, BackgroundJobState.Running)
                    .SetProperty(j => j.StartedAt, due)
                    .SetProperty(j => j.Attempts, j => j.Attempts + 1),
                cancellationToken);
        return claimed == 1 ? next : null;
    }

    // BackgroundJob.Requeue for every running job; CreatedAt is kept, so they are claimed before newer work.
    public Task<int> RequeueRunningAsync(CancellationToken cancellationToken) =>
        Jobs()
            .Where(j => j.State == BackgroundJobState.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, BackgroundJobState.Queued), cancellationToken);

    // BackgroundJob.Release: back in its old place, and the attempt the stop cut off does not count.
    public Task ReleaseAsync(Guid id, CancellationToken cancellationToken) =>
        Running(id).ExecuteUpdateAsync(
            s => s
                .SetProperty(j => j.State, BackgroundJobState.Queued)
                .SetProperty(j => j.Attempts, j => j.Attempts > 0 ? j.Attempts - 1 : 0),
            cancellationToken);

    // BackgroundJob.Retry, only while the job has attempts left.
    public Task RetryAsync(Guid id, string error, DateTimeOffset nextRunAt, CancellationToken cancellationToken)
    {
        CheckError(error);
        var at = StoragePrecision.ToMicroseconds(nextRunAt.ToUniversalTime());
        return Running(id)
            .Where(j => j.Attempts < BackgroundJob.MaxAttempts)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.State, BackgroundJobState.Queued)
                    .SetProperty(j => j.LastError, error)
                    .SetProperty(j => j.NextRunAt, at),
                cancellationToken);
    }

    // BackgroundJob.Succeed.
    public Task SucceedAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var completedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        return Running(id).ExecuteUpdateAsync(
            s => s
                .SetProperty(j => j.State, BackgroundJobState.Succeeded)
                .SetProperty(j => j.CompletedAt, completedAt),
            cancellationToken);
    }

    // BackgroundJob.Fail: the dead letter, with its error (F1.3-AC2).
    public Task FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        CheckError(error);
        var completedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        return Running(id).ExecuteUpdateAsync(
            s => s
                .SetProperty(j => j.State, BackgroundJobState.Failed)
                .SetProperty(j => j.LastError, error)
                .SetProperty(j => j.CompletedAt, completedAt),
            cancellationToken);
    }

    private static void CheckError(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(error.Length, BackgroundJob.MaxErrorLength, nameof(error));
    }

    private IQueryable<BackgroundJob> Running(Guid id) =>
        Jobs().Where(j => j.Id == id && j.State == BackgroundJobState.Running);

    private IQueryable<BackgroundJob> Jobs() => db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]);
}
