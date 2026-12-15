using JobsFinder.Application;
using JobsFinder.BrowserAutomation;
using JobsFinder.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.Worker;

public static class DependencyInjection
{
    /// <summary>
    /// Everything the worker host runs the Phase 0 DryRun with: the use cases, the database and adapters, the applier, the
    /// browser and the cycle worker. The host's only composition, so the F1.4-AC3 regression test runs the DryRun on
    /// exactly what production runs.
    /// </summary>
    public static IServiceCollection AddDryRunWorker(
        this IServiceCollection services, IConfiguration configuration, CycleWorkerSettings? cycles = null)
    {
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddApplyPreparation();
        services.AddBrowserAutomation();
        services.AddCycleWorker(cycles);

        return services;
    }

    /// <summary>
    /// The worker that runs the job queue, so far cycle jobs (F1.3). Needs <c>AddApplyPreparation()</c>, a browser
    /// (<c>AddBrowserAutomation()</c>) and Infrastructure's queue.
    /// </summary>
    public static IServiceCollection AddCycleWorker(this IServiceCollection services, CycleWorkerSettings? settings = null)
    {
        services.AddBackgroundJobProcessing();
        services.AddSingleton(settings ?? new CycleWorkerSettings());
        services.AddHostedService<CycleWorker>();

        return services;
    }
}

/// <summary>Not bound from configuration. Tests shorten the poll interval.</summary>
public sealed class CycleWorkerSettings
{
    /// <summary>
    /// How long an idle worker waits before it looks for a queued job again; keeps enqueue-to-start well under the 5 s of
    /// the F1.3 NFR. Also the first wait after the database fails.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest back-off: between two tries while the database is unavailable (F1.3 edge case), and before the next
    /// attempt of a failed job (F1.3-BR2).
    /// </summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The wait before a failed job's second attempt; the third waits twice as long, never more than
    /// <see cref="MaxBackoff"/> (F1.3-BR2). With the defaults: 10 s, then 20 s.
    /// </summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(10);
}
