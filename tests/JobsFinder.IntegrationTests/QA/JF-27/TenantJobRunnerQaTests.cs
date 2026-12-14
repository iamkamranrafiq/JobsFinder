using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Jobs;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.IntegrationTests.Tenancy;
using JobsFinder.Worker;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.QA.JF27;

/// <summary>Independent QA of F1.2-AC3 / BR3: background jobs run only inside an explicit tenant.</summary>
[Trait("Category", "QA")]
[Collection(ApiTestGroup.Name)]
public sealed class TenantJobRunnerQaTests(ApiFactory factory)
{
    private IHost BuildWorkerHost()
    {
        var builder = WorkerHost.CreateBuilder(
            factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        builder.Services.AddDryRunWorker(builder.Configuration);
        return builder.Build(); // built, not started
    }

    private static Job NewJob() => Job.Create(
        "QA Engineer", "Acme", null, RemotePolicy.Remote, new Uri(TenancySupport.NewJobUrl()),
        DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

    private static async Task<int> TotalJobsAsync(ApiFactory f)
    {
        await using var db = TenancySupport.Db(f, null);
        return await db.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).CountAsync();
    }

    private async Task<(TenantUser A, TenantUser B, Guid JobA, Guid JobB)> TwoTenantsAsync()
    {
        var a = await TenancySupport.RegisterAsync(factory);
        var b = await TenancySupport.RegisterAsync(factory);
        var ja = await TenancySupport.CreateJobAsync(a.Client);
        var jb = await TenancySupport.CreateJobAsync(b.Client);
        return (a, b, ja.Id, jb.Id);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC01_JobWithTenant_SeesOnlyThatTenantsRows()
    {
        var (a, b, ja, jb) = await TwoTenantsAsync();
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();

        var ids = await runner.RunAsync(
            a.TenantId, (s, ct) => s.GetRequiredService<AppDbContext>().Jobs.Select(j => j.Id).ToListAsync(ct),
            CancellationToken.None);

        Assert.Contains(ja, ids);
        Assert.DoesNotContain(jb, ids);
        a.Dispose();
        b.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC02_NullTenant_Throws_JobNotInvoked()
    {
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        var ran = false;
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync(
            null, (_, _) => { ran = true; return Task.CompletedTask; }, CancellationToken.None));
        Assert.False(ran);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC03_EmptyGuidTenant_Throws_JobNotInvoked()
    {
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        var ran = false;
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync(
            Guid.Empty, (_, _) => { ran = true; return Task.CompletedTask; }, CancellationToken.None));
        Assert.False(ran);
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync<int>(
            Guid.Empty, (_, _) => { ran = true; return Task.FromResult(1); }, CancellationToken.None));
        Assert.False(ran);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC04_UnnamedScope_ReadAndSave_ThrowAndTouchNothing()
    {
        var a = await TenancySupport.RegisterAsync(factory);
        await TenancySupport.CreateJobAsync(a.Client);
        var before = await TotalJobsAsync(factory);
        using var host = BuildWorkerHost();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await Assert.ThrowsAsync<MissingTenantContextException>(() => db.Jobs.ToListAsync());
        await Assert.ThrowsAsync<MissingTenantContextException>(() => db.Cycles.CountAsync());
        db.Add(NewJob());
        await Assert.ThrowsAsync<MissingTenantContextException>(() => db.SaveChangesAsync());

        Assert.Equal(before, await TotalJobsAsync(factory));
        a.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC05_FailedJobWritesNothing()
    {
        var before = await TotalJobsAsync(factory);
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync(
            null,
            async (s, ct) =>
            {
                var db = s.GetRequiredService<AppDbContext>();
                db.Add(NewJob());
                await db.SaveChangesAsync(ct);
            },
            CancellationToken.None));
        Assert.Equal(before, await TotalJobsAsync(factory));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC06_ConcurrentJobs_AreIsolated()
    {
        var (a, b, ja, jb) = await TwoTenantsAsync();
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        var gate = new TaskCompletionSource();

        Task<List<Guid>> Run(Guid tenant) => runner.RunAsync(
            tenant,
            async (s, ct) =>
            {
                await gate.Task;
                return await s.GetRequiredService<AppDbContext>().Jobs.Select(j => j.Id).ToListAsync(ct);
            },
            CancellationToken.None);

        var ta = Run(a.TenantId);
        var tb = Run(b.TenantId);
        gate.SetResult();
        var (ra, rb) = (await ta, await tb);

        Assert.Contains(ja, ra);
        Assert.DoesNotContain(jb, ra);
        Assert.Contains(jb, rb);
        Assert.DoesNotContain(ja, rb);
        a.Dispose();
        b.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC07_InsideJob_SwitchingTenant_IsRejected()
    {
        var a = await TenancySupport.RegisterAsync(factory);
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(
            a.TenantId,
            (s, _) =>
            {
                s.GetRequiredService<ITenantScope>().Use(Guid.NewGuid());
                return Task.CompletedTask;
            },
            CancellationToken.None));
        a.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC08_ResultReturned_AndJobExceptionPropagatesUnchanged()
    {
        var tenant = Guid.NewGuid();
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();

        Assert.Equal(42, await runner.RunAsync(tenant, (_, _) => Task.FromResult(42), CancellationToken.None));
        var ex = await Assert.ThrowsAsync<FormatException>(() => runner.RunAsync(
            tenant, (_, _) => throw new FormatException("boom"), CancellationToken.None));
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF27_TC09_NamedCrossTenantQuery_InUnnamedScope_DoesNotThrow()
    {
        var a = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);
        using var host = BuildWorkerHost();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var found = await db.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AnyAsync(j => j.Id == job.Id);
        Assert.True(found);
        a.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC10_ApiHost_RunnerOutsideRequest_FailsRatherThanRunUnfiltered()
    {
        var a = await TenancySupport.RegisterAsync(factory);
        // The shared test factory swaps in a test tenant context; put the API's real claims-based one back (as in production).
        var claimsContext = typeof(Program).Assembly.GetType("JobsFinder.Api.Auth.ClaimsTenantContext")!;
        await using var realApi = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITenantContext>();
            services.AddScoped(typeof(ITenantContext), claimsContext);
        }));
        var runner = realApi.Services.GetRequiredService<TenantJobRunner>();
        var ran = false;
        await Assert.ThrowsAsync<MissingTenantContextException>(() => runner.RunAsync(
            a.TenantId, (_, _) => { ran = true; return Task.CompletedTask; }, CancellationToken.None));
        Assert.False(ran);
        a.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC11_TenantAJob_CannotReadTenantBRowById()
    {
        var (a, b, _, jb) = await TwoTenantsAsync();
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        var found = await runner.RunAsync(
            a.TenantId, (s, ct) => s.GetRequiredService<AppDbContext>().Jobs.AnyAsync(j => j.Id == jb, ct),
            CancellationToken.None);
        Assert.False(found);
        a.Dispose();
        b.Dispose();
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF27_TC12_NullJobDelegate_ThrowsArgumentNull()
    {
        using var host = BuildWorkerHost();
        var runner = host.Services.GetRequiredService<TenantJobRunner>();
        await Assert.ThrowsAsync<ArgumentNullException>(() => runner.RunAsync(
            Guid.NewGuid(), (Func<IServiceProvider, CancellationToken, Task>)null!, CancellationToken.None));
    }
}
