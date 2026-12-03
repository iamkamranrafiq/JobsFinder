using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.Worker;

public static class DependencyInjection
{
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
