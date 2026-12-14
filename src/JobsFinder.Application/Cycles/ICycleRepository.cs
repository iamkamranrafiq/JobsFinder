using JobsFinder.Domain.Cycles;

namespace JobsFinder.Application.Cycles;

/// <summary>
/// Implemented in Infrastructure. Cycles are no longer the worker's queue: since F1.3 each cycle is run by a job in the
/// durable queue (<see cref="BackgroundJobs.IBackgroundJobRepository"/>).
/// </summary>
public interface ICycleRepository
{
    void Add(Cycle cycle);

    /// <summary>The tracked cycle, to change it.</summary>
    Task<Cycle?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The cycle with its apply run's screenshot steps and fields, or null.</summary>
    Task<CycleDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<CycleScreenshotDto?> GetScreenshotAsync(Guid id, int step, CancellationToken cancellationToken);
}
