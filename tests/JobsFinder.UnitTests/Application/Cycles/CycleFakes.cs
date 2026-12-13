using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.UnitTests.Application.Cycles;

internal sealed class FakeCycleRepository : ICycleRepository
{
    public List<Cycle> Cycles { get; } = [];

    public void Add(Cycle cycle) => Cycles.Add(cycle);

    public Task<Cycle?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Cycles.SingleOrDefault(c => c.Id == id));

    public Task<CycleDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Cycles.SingleOrDefault(c => c.Id == id)?.ToDto());

    public Task<CycleScreenshotDto?> GetScreenshotAsync(Guid id, int step, CancellationToken cancellationToken) =>
        Task.FromResult<CycleScreenshotDto?>(null);

    public Task<StartedCycle?> TryStartNextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var next = Cycles.Where(c => c.Status == CycleStatus.Queued).OrderBy(c => c.CreatedAt).FirstOrDefault();
        next?.Start(now);
        return Task.FromResult(next is null ? null : new StartedCycle(next.Id, next.TenantId));
    }

    public Task<int> FailRunningAsync(CycleReason reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var running = Cycles.Where(c => c.Status == CycleStatus.Running).ToList();
        running.ForEach(c => c.Fail(reason, now));
        return Task.FromResult(running.Count);
    }
}

/// <summary>Notes the status and stage of every cycle at each save, so tests see what the page could have seen.</summary>
internal sealed class StageRecordingUnitOfWork(FakeCycleRepository cycles) : IUnitOfWork
{
    public List<(CycleStatus Status, CycleStage Stage)> Saves { get; } = [];

    /// <summary>Runs after each save, with how many saves there have been; e.g. stops the worker between two saves.</summary>
    public Action<int>? AfterSave { get; set; }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        // As EF does: a save with a cancelled token stores nothing.
        cancellationToken.ThrowIfCancellationRequested();
        Saves.AddRange(cycles.Cycles.Select(c => (c.Status, c.Stage)));
        AfterSave?.Invoke(Saves.Count);
        return Task.FromResult(1);
    }
}
