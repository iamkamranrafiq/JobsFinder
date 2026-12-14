using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Common;
using JobsFinder.Domain.Cycles;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.Infrastructure.Persistence.Repositories;

internal sealed class CycleRepository(AppDbContext db) : ICycleRepository
{
    public void Add(Cycle cycle) => db.Cycles.Add(cycle);

    public Task<Cycle?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken) =>
        db.Cycles.SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<CycleDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var cycle = await db.Cycles
            .AsNoTracking()
            .Where(c => c.Id == id)
            .Select(CycleMappings.Projection)
            .SingleOrDefaultAsync(cancellationToken);
        if (cycle?.ApplyRunId is not { } runId)
        {
            return cycle;
        }

        var fields = await db.ApplyRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => r.Fields)
            .SingleOrDefaultAsync(cancellationToken);
        var steps = await db.ApplyScreenshots
            .AsNoTracking()
            .Where(s => s.ApplyRunId == runId)
            .OrderBy(s => s.Step)
            .ThenBy(s => s.Id)
            .Select(s => s.Step)
            .ToListAsync(cancellationToken);

        return cycle with { ScreenshotSteps = steps, Fields = fields ?? [] };
    }

    public Task<CycleScreenshotDto?> GetScreenshotAsync(Guid id, int step, CancellationToken cancellationToken) =>
        db.Cycles
            .AsNoTracking()
            .Where(c => c.Id == id && c.ApplyRunId != null)
            .Join(db.ApplyScreenshots, c => c.ApplyRunId, s => s.ApplyRunId, (c, s) => s)
            .Where(s => s.Step == step)
            .OrderBy(s => s.Id)
            .Select(s => new CycleScreenshotDto(s.Content, s.ContentType))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<StartedCycle?> TryStartNextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The queue is shared by all tenants, so these two statements deliberately look past the tenant filter (F1.2).
        var next = await db.Cycles
            .IgnoreQueryFilters([AppDbContext.TenantFilter])
            .AsNoTracking()
            .Where(c => c.Status == CycleStatus.Queued)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .Select(c => new StartedCycle(c.Id, c.TenantId))
            .FirstOrDefaultAsync(cancellationToken);
        if (next is null)
        {
            return null;
        }

        var id = next.Id;

        // The same change as Cycle.Start, made only if nobody else has started the cycle in the meantime.
        var startedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        var started = await db.Cycles
            .IgnoreQueryFilters([AppDbContext.TenantFilter])
            .Where(c => c.Id == id && c.Status == CycleStatus.Queued)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(c => c.Status, CycleStatus.Running)
                    .SetProperty(c => c.Stage, CycleStage.Load)
                    .SetProperty(c => c.StartedAt, startedAt),
                cancellationToken);
        return started == 1 ? next : null;
    }

    public Task<int> FailRunningAsync(CycleReason reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var completedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        return db.Cycles
            .IgnoreQueryFilters([AppDbContext.TenantFilter])
            .Where(c => c.Status == CycleStatus.Running)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(c => c.Status, CycleStatus.Failed)
                    .SetProperty(c => c.Reason, reason)
                    .SetProperty(c => c.CompletedAt, completedAt),
                cancellationToken);
    }
}
