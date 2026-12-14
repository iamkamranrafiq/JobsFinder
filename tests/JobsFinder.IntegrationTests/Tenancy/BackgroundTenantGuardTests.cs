using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Jobs;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// F1.2-AC3 / BR3 in the worker host's own composition, pointed at a database that cannot be reached: a scope that has
/// not named its tenant fails on tenant data before any SQL is built or sent, so it touches no data. Work that needs no
/// tenant (the cross-tenant cycle queue, shared postings) is unaffected. Needs no Docker.
/// </summary>
public sealed class BackgroundTenantGuardTests
{
    private const string UnreachableDatabase = "Host=localhost;Port=1;Database=none;Username=none;Password=none";

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task BackgroundScope_WithoutTenant_FailsOnTenantDataBeforeReachingTheDatabase_F1_2_AC3()
    {
        using var host = BuildWorkerHost();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Building the command needs the tenant; it fails before a connection is opened.
        Assert.Throws<MissingTenantContextException>(() => db.Jobs.Where(j => j.Company == "Acme").ToQueryString());
        Assert.Throws<MissingTenantContextException>(() => db.Cycles.Where(c => c.Status == CycleStatus.Queued).ToQueryString());

        // A connection attempt would fail with a database error instead; this one never gets that far.
        db.Add(Job.Create(
            "Backend Engineer", "Acme", null, RemotePolicy.Remote, new Uri(TenancySupport.NewJobUrl()),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<MissingTenantContextException>(() => db.SaveChangesAsync());
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public void BackgroundScope_WithoutTenant_QueueAndSharedQueriesNeedNoTenant_F1_2_BR3()
    {
        using var host = BuildWorkerHost();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // The worker's queue switches the tenant filter off by name, so it never asks for a tenant.
        var queue = db.Cycles.IgnoreQueryFilters([AppDbContext.TenantFilter])
            .Where(c => c.Status == CycleStatus.Queued)
            .ToQueryString();
        var postings = db.JobPostings.Where(p => p.Company == "Acme").ToQueryString();

        Assert.DoesNotContain("TenantId\" =", queue, StringComparison.Ordinal);
        Assert.Contains("job_postings", postings, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task TenantJobRunner_InTheWorkerHost_FiltersTheJobByItsTenant_F1_2_BR3()
    {
        using var host = BuildWorkerHost();
        var tenant = Guid.CreateVersion7();

        var sql = await host.Services.GetRequiredService<TenantJobRunner>().RunAsync(
            tenant,
            (services, _) => Task.FromResult(services.GetRequiredService<AppDbContext>().Jobs.ToQueryString()),
            CancellationToken.None);

        Assert.Contains(tenant.ToString(), sql, StringComparison.OrdinalIgnoreCase);
    }

    private static IHost BuildWorkerHost()
    {
        var builder = WorkerHost.CreateBuilder(UnreachableDatabase);
        builder.Services.AddDryRunWorker(builder.Configuration);
        return builder.Build();
    }
}
