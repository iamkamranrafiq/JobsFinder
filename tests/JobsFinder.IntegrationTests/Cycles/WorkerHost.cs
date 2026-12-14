using JobsFinder.Application.Applying;
using JobsFinder.BrowserAutomation;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// The worker as its own host, next to the API, as production runs them (F1.4-AC3): composed by
/// <see cref="DependencyInjection.AddDryRunWorker"/>, the same call the worker's Program makes, on the API's test database.
/// Only the browser is replaced, as <see cref="ApplyHost"/> does: every connection is dialled to a local
/// <see cref="FixtureSite"/>, so no real site can be reached. Disposing checks that nothing was submitted or sent.
/// </summary>
internal sealed class WorkerHost : IAsyncDisposable
{
    private readonly IHost _host;

    private WorkerHost(IHost host, FixtureSite site, BrowserSpy spy)
    {
        _host = host;
        Site = site;
        Spy = spy;
    }

    public FixtureSite Site { get; }

    public BrowserSpy Spy { get; }

    /// <param name="prepareSite">
    /// Sets up the fixture site before the worker starts, so a job the worker resumes at once already sees its pages.
    /// </param>
    public static async Task<WorkerHost> StartAsync(ApiFactory api, CycleWorkerSettings cycles, Action<FixtureSite>? prepareSite = null)
    {
        var site = await FixtureSite.StartAsync();
        prepareSite?.Invoke(site);
        var spy = new BrowserSpy(site);
        var builder = CreateBuilder(api.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        builder.Services.AddDryRunWorker(builder.Configuration, cycles);

        var services = builder.Services;
        services.RemoveAll<BrowserSettings>();
        services.AddSingleton(site.Settings());
        services.RemoveAll<IBrowserAutomationService>();
        services.AddSingleton<PlaywrightAutomationService>();
        services.AddSingleton(spy);
        services.AddSingleton<IBrowserAutomationService>(sp => spy.Wrap(sp.GetRequiredService<PlaywrightAutomationService>()));
        services.RemoveAll<ApplySettings>();
        services.AddSingleton(new ApplySettings
        {
            RetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
            QuietTime = TimeSpan.FromMilliseconds(600),
            MaxSettleTime = TimeSpan.FromSeconds(4),
        });

        var host = builder.Build();
        await host.StartAsync();
        return new WorkerHost(host, site, spy);
    }

    /// <summary>
    /// The worker's host builder with its defaults (Development, so the container is validated on build), pointed at the
    /// test database. The model and Apify are forced off: a developer's keys are never picked up, and the worker calls
    /// neither.
    /// </summary>
    public static HostApplicationBuilder CreateBuilder(string connectionString)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobsFinder"] = connectionString,
            ["AI:Provider"] = "Stub",
            ["Apify:Token"] = string.Empty,
        });
        return builder;
    }

    public async ValueTask DisposeAsync()
    {
        // Stopping cancels a cycle that is still running. Nothing more is stored: the next worker resumes it (F1.3-AC1).
        await _host.StopAsync();
        _host.Dispose();
        await NoSubmitChecks.AssertAndDisposeAsync(Spy, Site);
    }
}
