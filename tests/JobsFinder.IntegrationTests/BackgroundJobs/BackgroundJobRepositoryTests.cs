using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.Infrastructure.Persistence.Repositories;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.IntegrationTests.BackgroundJobs;

/// <summary>
/// The durable job queue on PostgreSQL (F1.3), used as the worker uses it: from a context with no tenant. The test
/// database is shared, so these jobs are created far in the past (the oldest in the queue) and closed again at the end.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class BackgroundJobRepositoryTests(ApiFactory factory)
{
    private static readonly DateTimeOffset LongAgo = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task TryClaimNext_TakesTheOldestQueuedJobOfAnyTenant_F1_3_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var older = await EnqueueAsync(b.TenantId, LongAgo);
        var newer = await EnqueueAsync(a.TenantId, LongAgo.AddMinutes(1));
        var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);

            var first = await jobs.TryClaimNextAsync(now, CancellationToken.None);
            var second = await jobs.TryClaimNextAsync(now, CancellationToken.None);

            Assert.Equal((older.Id, b.TenantId, BackgroundJobType.Cycle), (first!.Id, first.TenantId, first.Type));
            Assert.Equal(CycleJob.ReadCycleId(older.Payload), CycleJob.ReadCycleId(first.Payload));
            Assert.Equal((newer.Id, a.TenantId), (second!.Id, second.TenantId));

            var stored = await StoredAsync(older.Id);
            Assert.Equal((BackgroundJobState.Running, (DateTimeOffset?)now), (stored.State, stored.StartedAt));
        }
        finally
        {
            await CloseAsync(older.Id, newer.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task RequeueRunning_PutsTheJobBackInItsOldPlace_F1_3_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);
            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None))!.Id);

            Assert.True(await jobs.RequeueRunningAsync(CancellationToken.None) >= 1);

            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Queued, job.CreatedAt), (stored.State, stored.CreatedAt));
            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None))!.Id);
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task Finish_OnlyChangesARunningJob_F1_3_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);

            await jobs.FinishAsync(job.Id, BackgroundJobState.Succeeded, now, CancellationToken.None);
            Assert.Equal(BackgroundJobState.Queued, (await StoredAsync(job.Id)).State);

            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(now, CancellationToken.None))!.Id);
            await jobs.FinishAsync(job.Id, BackgroundJobState.Failed, now, CancellationToken.None);
            await jobs.FinishAsync(job.Id, BackgroundJobState.Succeeded, now, CancellationToken.None);

            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Failed, (DateTimeOffset?)now), (stored.State, stored.CompletedAt));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => jobs.FinishAsync(job.Id, BackgroundJobState.Queued, now, CancellationToken.None));
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    [Trait("REQ", "F1.2-BR1")]
    public async Task StartCycle_QueuesItsJobAsTheCallersTenantData_F1_3_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        await TenancySupport.UploadCvAsync(a.Client);
        var postingId = await TenancySupport.SeedPostingAsync(factory);

        using var response = await CycleSupport.RunAsync(a.Client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var cycle = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        try
        {
            var job = await CycleSupport.JobOfAsync(factory, cycle.Id);
            Assert.Equal((BackgroundJobType.Cycle, BackgroundJobState.Queued), (job.Type, job.State));
            Assert.Equal((a.TenantId, cycle.CreatedAt), (job.TenantId, job.CreatedAt));

            // Tenant data like the cycle: only the worker's queue looks past the filter.
            await using var asA = TenancySupport.Db(factory, a.TenantId);
            await using var asB = TenancySupport.Db(factory, b.TenantId);
            Assert.True(await asA.BackgroundJobs.AnyAsync(j => j.Id == job.Id));
            Assert.False(await asB.BackgroundJobs.AnyAsync(j => j.Id == job.Id));
        }
        finally
        {
            await CycleSupport.CloseJobAsync(factory, cycle.Id);
        }
    }

    /// <summary>A job for <paramref name="tenantId"/> whose cycle does not exist; run by mistake, it would find nothing to do.</summary>
    private async Task<BackgroundJob> EnqueueAsync(Guid tenantId, DateTimeOffset createdAt)
    {
        await using var db = TenancySupport.Db(factory, tenantId);
        var job = CycleJob.For(Guid.CreateVersion7(), createdAt);
        db.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task<BackgroundJob> StoredAsync(Guid id)
    {
        await using var db = TenancySupport.Db(factory, null);
        return await db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking().SingleAsync(j => j.Id == id);
    }

    /// <summary>Leaves nothing of these jobs for a later test's worker.</summary>
    private async Task CloseAsync(params Guid[] ids)
    {
        await using var db = TenancySupport.Db(factory, null);
        await db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter])
            .Where(j => ids.Contains(j.Id))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, BackgroundJobState.Succeeded)
                .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow));
    }
}
