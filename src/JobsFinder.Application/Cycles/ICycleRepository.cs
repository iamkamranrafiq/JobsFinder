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
    /// queued. Looks across all tenants (it is the worker's queue) and returns the cycle with its tenant, so the worker
    /// can run it for that tenant (F1.2), or null when nothing is queued.
    /// </summary>
    Task<StartedCycle?> TryStartNextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Fails every running cycle, of every tenant, with this reason, and returns how many. For a worker that starts after
    /// a crash.
    /// </summary>
    Task<int> FailRunningAsync(CycleReason reason, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A cycle the worker has just started, and the tenant it must run for (F1.2-BR1).</summary>
public sealed record StartedCycle(Guid Id, Guid TenantId);
