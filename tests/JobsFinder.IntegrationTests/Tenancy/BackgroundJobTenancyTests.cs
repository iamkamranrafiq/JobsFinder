using JobsFinder.Application.Cycles;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Jobs;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// F1.2-AC3 / BR3 in the worker host as production composes it (<see cref="DependencyInjection.AddDryRunWorker"/>: the
/// real explicit tenant context and database context, no test fallback), on the API's test database. The host is built
/// but not started, so its workers never pick up other tests' data.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class BackgroundJobTenancyTests(ApiFactory factory)
{
    public static TheoryData<Guid?> MissingTenants => new() { null, Guid.Empty };

    [Theory]
    [MemberData(nameof(MissingTenants))]
    [Trait("REQ", "F1.2-AC3")]
    public async Task BackgroundJob_WithoutTenant_FailsAndTouchesNoData_F1_2_AC3(Guid? tenantId)
    {
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        var job = NewJob();
        var posting = NewPosting();
        var ran = false;

        // The job would store a tenant-owned row and a shared one; neither may happen.
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync(
            tenantId,
            async (services, ct) =>
            {
                ran = true;
                var db = services.GetRequiredService<AppDbContext>();
                db.AddRange(job, posting);
                await db.SaveChangesAsync(ct);
            },
            CancellationToken.None));

        Assert.False(ran);
        await using var all = TenancySupport.Db(factory, null);
        Assert.False(await all.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AnyAsync(j => j.Id == job.Id));
        Assert.False(await all.JobPostings.AnyAsync(p => p.Id == posting.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task BackgroundScope_WithoutTenant_TenantReadsAndSavesFail_F1_2_AC3()
    {
        // A worker that skips the runner: reaching tenant data is an error, never an empty answer that looks like a
        // tenant without data (the cycle handler would quietly return) and never a save.
        using var host = BuildWorkerHost();
        using var a = await TenancySupport.RegisterAsync(factory);
        var existing = await TenancySupport.CreateJobAsync(a.Client);
        var cycleId = await TenancySupport.SeedFinishedCycleAsync(factory, a.TenantId);
        var job = NewJob();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();

            await Assert.ThrowsAsync<MissingTenantContextException>(() => db.Jobs.AnyAsync(j => j.Id == existing.Id));
            await Assert.ThrowsAsync<MissingTenantContextException>(
                () => services.GetRequiredService<ICycleRepository>().GetForUpdateAsync(cycleId, CancellationToken.None));

            db.Add(job);
            await Assert.ThrowsAsync<MissingTenantContextException>(() => db.SaveChangesAsync());
        }

        await using var all = TenancySupport.Db(factory, null);
        Assert.False(await all.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AnyAsync(j => j.Id == job.Id));
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Job>(factory, existing.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task BackgroundScope_WithoutTenant_SharedAndQueueWorkStillRuns_F1_2_BR3()
    {
        // Work that needs no tenant: shared postings (the fetch), and the cycle queue, which switches the tenant filter
        // off by name and so never asks for a tenant.
        using var host = BuildWorkerHost();
        using var a = await TenancySupport.RegisterAsync(factory);
        var cycleId = await TenancySupport.SeedFinishedCycleAsync(factory, a.TenantId);
        var seeded = await TenancySupport.SeedPostingAsync(factory);
        var posting = NewPosting();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            Assert.True(await db.JobPostings.AnyAsync(p => p.Id == seeded));
            Assert.Equal(
                a.TenantId,
                await db.Cycles.IgnoreQueryFilters([AppDbContext.TenantFilter])
                    .Where(c => c.Id == cycleId)
                    .Select(c => c.TenantId)
                    .SingleAsync());

            db.Add(posting);
            await db.SaveChangesAsync();
        }

        await using var all = TenancySupport.Db(factory, null);
        Assert.True(await all.JobPostings.AnyAsync(p => p.Id == posting.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task BackgroundJob_WithTenant_SeesAndStoresOnlyThatTenantsData_F1_2_BR3()
    {
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var aJob = await TenancySupport.CreateJobAsync(a.Client);
        var stored = NewJob();

        var aSees = await runner.RunAsync(
            a.TenantId,
            async (services, ct) =>
            {
                var db = services.GetRequiredService<AppDbContext>();
                var sees = await db.Jobs.AnyAsync(j => j.Id == aJob.Id, ct);
                db.Add(stored);
                await db.SaveChangesAsync(ct);
                return sees;
            },
            CancellationToken.None);
        var bSees = await runner.RunAsync(
            b.TenantId,
            (services, ct) => services.GetRequiredService<AppDbContext>().Jobs
                .AnyAsync(j => j.Id == aJob.Id || j.Id == stored.Id, ct),
            CancellationToken.None);

        Assert.True(aSees);
        Assert.False(bSees);
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Job>(factory, stored.Id));
    }

    /// <summary>The worker's own composition on the test database; not started.</summary>
    private IHost BuildWorkerHost()
    {
        var builder = WorkerHost.CreateBuilder(
            factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        builder.Services.AddDryRunWorker(builder.Configuration);
        return builder.Build();
    }

    private static Job NewJob() => Job.Create(
        "Backend Engineer", "Acme", null, RemotePolicy.Remote, new Uri(TenancySupport.NewJobUrl()),
        DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

    private static JobPosting NewPosting()
    {
        var key = Guid.NewGuid().ToString("N");
        return JobPosting.Create(
            "test", key, "Acme", $"Engineer {key}", null, false, $"Description {key}", $"https://example.com/jobs/{key}", null, DateTimeOffset.UtcNow);
    }
}
