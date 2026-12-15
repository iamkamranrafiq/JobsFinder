using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Sourcing;
using JobsFinder.BrowserAutomation;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.Infrastructure.Persistence.Repositories;
using JobsFinder.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// F1.4-AC3: the worker host's composition puts the Phase 0 DryRun together from its Phase 0 adapters, and the container
/// is valid. Nothing is started and no database is reached, so this needs no Docker.
/// </summary>
public sealed class WorkerCompositionTests
{
    private const string UnreachableDatabase = "Host=localhost;Port=1;Database=none;Username=none;Password=none";

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    [Trait("REQ", "F1.3-AC1")]
    public async Task AddDryRunWorker_ResolvesTheDryRunOnThePhaseZeroAdapters_F1_4_AC3()
    {
        var builder = WorkerHost.CreateBuilder(UnreachableDatabase);
        builder.Services.AddDryRunWorker(builder.Configuration);
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }));

        // Building validates every registration and its lifetime.
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;

        Assert.NotNull(services.GetRequiredService<RunCycleHandler>());
        Assert.NotNull(services.GetRequiredService<PrepareApplicationHandler>());
        Assert.IsType<PlaywrightAutomationService>(services.GetRequiredService<IBrowserAutomationService>());
        Assert.IsType<CycleRepository>(services.GetRequiredService<ICycleRepository>());
        Assert.IsType<CvRepository>(services.GetRequiredService<ICvRepository>());
        Assert.IsType<JobPostingRepository>(services.GetRequiredService<IJobPostingRepository>());
        Assert.IsType<ApplyRunRepository>(services.GetRequiredService<IApplyRunRepository>());
        Assert.IsType<AppDbContext>(services.GetRequiredService<IUnitOfWork>());

        // F1.3: the durable job queue, the processor that runs it, and how it tells a lost database from a failed job.
        Assert.IsType<BackgroundJobRepository>(services.GetRequiredService<IBackgroundJobRepository>());
        Assert.NotNull(services.GetRequiredService<BackgroundJobProcessor>());
        Assert.IsType<NpgsqlTransientFailureDetector>(services.GetRequiredService<ITransientFailureDetector>());

        // The worker that takes queued jobs from the database runs in this host.
        Assert.Contains(
            services.GetServices<IHostedService>(),
            hosted => hosted.GetType().FullName == "JobsFinder.Worker.CycleWorker");
    }
}
