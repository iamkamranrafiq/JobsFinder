using JobsFinder.Domain.Cycles;

namespace JobsFinder.Application.Cycles;

/// <summary>Implemented in Infrastructure. The worker's queue in Phase 0; F1.3 replaces it with the durable queue.</summary>
public interface ICycleRepository
{
    void Add(Cycle cycle);

    /// <summary>The tracked cycle, to change it.</summary>
    Task<Cycle?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The cycle with its apply run's screenshot steps and fields, or null.</summary>
    Task<CycleDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<CycleScreenshotDto?> GetScreenshotAsync(Guid id, int step, CancellationToken cancellationToken);

    /// <summary>
    /// Starts the oldest queued cycle (<see cref="Cycle.Start"/>) in one statement that only succeeds while it is still
    /// queued. Returns its id, or null when nothing is queued.
    /// </summary>
    Task<Guid?> TryStartNextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Fails every running cycle with this reason, and returns how many. For a worker that starts after a crash.</summary>
    Task<int> FailRunningAsync(CycleReason reason, DateTimeOffset now, CancellationToken cancellationToken);
}
