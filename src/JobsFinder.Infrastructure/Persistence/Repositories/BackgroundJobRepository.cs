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
        var next = await Jobs()
            .AsNoTracking()
            .Where(j => j.State == BackgroundJobState.Queued)
            .OrderBy(j => j.CreatedAt)
            .ThenBy(j => j.Id)
            .Select(j => new ClaimedJob(j.Id, j.Type, j.TenantId, j.Payload))
            .FirstOrDefaultAsync(cancellationToken);
        if (next is null)
        {
            return null;
        }

        // BackgroundJob.Start, made only if no other worker has claimed the job in the meantime.
        var id = next.Id;
        var startedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        var claimed = await Jobs()
            .Where(j => j.Id == id && j.State == BackgroundJobState.Queued)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.State, BackgroundJobState.Running)
                    .SetProperty(j => j.StartedAt, startedAt),
                cancellationToken);
        return claimed == 1 ? next : null;
    }

    // BackgroundJob.Requeue for every running job; CreatedAt is kept, so they are claimed before newer work.
    public Task<int> RequeueRunningAsync(CancellationToken cancellationToken) =>
        Jobs()
            .Where(j => j.State == BackgroundJobState.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, BackgroundJobState.Queued), cancellationToken);

    public async Task FinishAsync(Guid id, BackgroundJobState outcome, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (outcome is not (BackgroundJobState.Succeeded or BackgroundJobState.Failed))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A job finishes as Succeeded or Failed.");
        }

        // BackgroundJob.Succeed / Fail.
        var completedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        await Jobs()
            .Where(j => j.Id == id && j.State == BackgroundJobState.Running)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.State, outcome)
                    .SetProperty(j => j.CompletedAt, completedAt),
                cancellationToken);
    }

    private IQueryable<BackgroundJob> Jobs() => db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]);
}
