using JobsFinder.Application.Cycles;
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
}
