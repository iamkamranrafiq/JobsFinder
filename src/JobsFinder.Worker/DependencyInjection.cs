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
    /// The worker that runs queued cycles. Needs <c>AddApplyPreparation()</c> and a browser (<c>AddBrowserAutomation()</c>).
    /// </summary>
    public static IServiceCollection AddCycleWorker(this IServiceCollection services, CycleWorkerSettings? settings = null)
    {
        services.AddSingleton(settings ?? new CycleWorkerSettings());
        services.AddHostedService<CycleWorker>();

        return services;
    }
}

/// <summary>Not bound from configuration. Tests shorten the poll interval.</summary>
public sealed class CycleWorkerSettings
{
    /// <summary>How long the worker waits before it looks for a queued cycle again.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}
