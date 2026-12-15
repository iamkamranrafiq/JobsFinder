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
/// Each statement changes a job only from the state its <see cref="BackgroundJob"/> method allows.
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

            Assert.Equal((older.Id, b.TenantId, nameof(BackgroundJobType.Cycle), 1), (first!.Id, first.TenantId, first.Type, first.Attempt));
            Assert.Equal(CycleJob.ReadCycleId(older.Payload), CycleJob.ReadCycleId(first.Payload));
            Assert.Equal((newer.Id, a.TenantId), (second!.Id, second.TenantId));

            var stored = await StoredAsync(older.Id);
            Assert.Equal((BackgroundJobState.Running, (DateTimeOffset?)now, 1), (stored.State, stored.StartedAt, stored.Attempts));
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

            // The attempt a crash or a lost database cut off counts (F1.3-BR2).
            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Queued, job.CreatedAt, 1), (stored.State, stored.CreatedAt, stored.Attempts));
            var again = await jobs.TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal((job.Id, 2), (again!.Id, again.Attempt));
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    [Trait("REQ", "F1.3-AC2")]
    public async Task Fail_DeadLettersOnlyARunningJob_WithItsError_F1_3_AC2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
        const string Error = "System.InvalidOperationException: A bug.";
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);

            await jobs.SucceedAsync(job.Id, now, CancellationToken.None);
            await jobs.FailAsync(job.Id, Error, now, CancellationToken.None);
            var untouched = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Queued, (string?)null), (untouched.State, untouched.LastError));

            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(now, CancellationToken.None))!.Id);
            await jobs.FailAsync(job.Id, Error, now, CancellationToken.None);
            await jobs.SucceedAsync(job.Id, now, CancellationToken.None);

            // The dead letter, as the operator finds it.
            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Failed, (DateTimeOffset?)now, Error, 1), (stored.State, stored.CompletedAt, stored.LastError, stored.Attempts));
            await Assert.ThrowsAsync<ArgumentException>(() => jobs.FailAsync(job.Id, " ", now, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => jobs.FailAsync(job.Id, new string('x', BackgroundJob.MaxErrorLength + 1), now, CancellationToken.None));

            // The longest error fits the column.
            var other = await EnqueueAsync(a.TenantId, LongAgo);
            try
            {
                Assert.Equal(other.Id, (await jobs.TryClaimNextAsync(now, CancellationToken.None))!.Id);
                var longest = new string('x', BackgroundJob.MaxErrorLength);
                await jobs.FailAsync(other.Id, longest, now, CancellationToken.None);
                Assert.Equal(longest, (await StoredAsync(other.Id)).LastError);
            }
            finally
            {
                await CloseAsync(other.Id);
            }
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task TryClaimNext_SkipsAJobNotYetDue_AndCountsTheAttempt_F1_3_BR2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
        var due = now.AddHours(1);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);
            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(now, CancellationToken.None))!.Id);
            await jobs.RetryAsync(job.Id, "System.InvalidOperationException: A bug.", due, CancellationToken.None);

            // Not yet due: the oldest job in the queue is passed over. Another test's job may be claimed instead; it goes
            // back as it was.
            var early = await jobs.TryClaimNextAsync(due.AddTicks(-TimeSpan.TicksPerMicrosecond), CancellationToken.None);
            if (early is not null)
            {
                Assert.NotEqual(job.Id, early.Id);
                await jobs.ReleaseAsync(early.Id, CancellationToken.None);
            }

            var claimed = await jobs.TryClaimNextAsync(due, CancellationToken.None);
            Assert.Equal((job.Id, 2, "System.InvalidOperationException: A bug."), (claimed!.Id, claimed.Attempt, claimed.LastError));
            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Running, 2, (DateTimeOffset?)due), (stored.State, stored.Attempts, stored.StartedAt));
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task Retry_QueuesTheJobForLaterWithItsError_F1_3_BR2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);

            // Only a running job is retried.
            await jobs.RetryAsync(job.Id, "Too early.", now, CancellationToken.None);
            Assert.Null((await StoredAsync(job.Id)).LastError);

            for (var attempt = 1; attempt < BackgroundJob.MaxAttempts; attempt++)
            {
                var claimed = await jobs.TryClaimNextAsync(now, CancellationToken.None);
                Assert.Equal((job.Id, attempt), (claimed!.Id, claimed.Attempt));
                await jobs.RetryAsync(job.Id, $"Error {attempt}.", now.AddTicks(attempt * 10), CancellationToken.None);

                var stored = await StoredAsync(job.Id);
                Assert.Equal(
                    (BackgroundJobState.Queued, attempt, $"Error {attempt}.", (DateTimeOffset?)now.AddTicks(attempt * 10), job.CreatedAt),
                    (stored.State, stored.Attempts, stored.LastError, stored.NextRunAt, stored.CreatedAt));
                now = now.AddSeconds(1);
            }

            // The last attempt is never retried: the job stays Running, to be dead-lettered.
            Assert.Equal(BackgroundJob.MaxAttempts, (await jobs.TryClaimNextAsync(now, CancellationToken.None))!.Attempt);
            await jobs.RetryAsync(job.Id, "One too many.", now, CancellationToken.None);
            var last = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Running, BackgroundJob.MaxAttempts, (string?)"Error 2."), (last.State, last.Attempts, last.LastError));
        }
        finally
        {
            await CloseAsync(job.Id);
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task Release_GivesTheAttemptBack_F1_3_BR2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await EnqueueAsync(a.TenantId, LongAgo);
        try
        {
            await using var db = TenancySupport.Db(factory, null);
            var jobs = new BackgroundJobRepository(db);

            await jobs.ReleaseAsync(job.Id, CancellationToken.None);
            var untouched = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Queued, 0), (untouched.State, untouched.Attempts));

            Assert.Equal(job.Id, (await jobs.TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None))!.Id);
            await jobs.ReleaseAsync(job.Id, CancellationToken.None);

            var stored = await StoredAsync(job.Id);
            Assert.Equal((BackgroundJobState.Queued, 0, job.CreatedAt), (stored.State, stored.Attempts, stored.CreatedAt));
            var claimed = await jobs.TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal((job.Id, 1), (claimed!.Id, claimed.Attempt));
            Assert.Equal(1, (await StoredAsync(job.Id)).Attempts);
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
