using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace JobsFinder.IntegrationTests.BackgroundJobs;

/// <summary>
/// The <c>AddBackgroundJobs</c> migration (F1.3) on a database of its own: cycles that were waiting, or cut off by the
/// Phase 0 worker, get a queued job, so the new worker runs or resumes them; finished cycles get none. Down removes only
/// the queue.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class BackgroundJobMigrationTests(ApiFactory factory)
{
    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task AddBackgroundJobs_QueuesAJobForEveryUnfinishedCycle_AndDownDropsOnlyTheQueue_F1_3_AC1()
    {
        var shared = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        var connection = new NpgsqlConnectionStringBuilder(shared) { Database = $"jobs_{Guid.NewGuid():N}", Pooling = false }.ConnectionString;
        var tenantId = Guid.CreateVersion7();
        await using var db = Db(connection, null);
        try
        {
            var all = db.Database.GetMigrations().ToList();
            var index = all.FindIndex(m => m.EndsWith("_AddBackgroundJobs", StringComparison.Ordinal));
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(all[index - 1]);

            var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
            await db.Database.ExecuteSqlAsync($"""INSERT INTO tenants ("Id", "CreatedAt") VALUES ({tenantId}, {now})""");
            var posting = JobPosting.Create("test", "1", "Acme", "Engineer", null, false, "Description", "https://example.com/jobs/1", null, now);
            var queued = Cycle.Queue(posting.Id, now.AddMinutes(-4));
            var atLoad = Cycle.Queue(posting.Id, now.AddMinutes(-3));
            atLoad.Start(now.AddMinutes(-3));
            var atApply = Cycle.Queue(posting.Id, now.AddMinutes(-2));
            atApply.Start(now.AddMinutes(-2));
            atApply.EnterStage(CycleStage.Apply);
            var finished = Cycle.Queue(posting.Id, now.AddMinutes(-1));
            finished.Fail(CycleReason.PostingNotFound, now);
            await using (var seed = Db(connection, tenantId))
            {
                seed.Add(posting);
                seed.AddRange(queued, atLoad, atApply, finished);
                await seed.SaveChangesAsync();
            }

            await migrator.MigrateAsync(all[index]);

            // Only the columns this migration made: later ones (AddBackgroundJobRetries, F1.3-BR2) are not there yet.
            var jobs = await db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking()
                .Select(j => new { j.Payload, j.CreatedAt, j.Type, j.State, j.TenantId, j.StartedAt })
                .ToListAsync();
            Assert.Equal(
                new[] { queued, atLoad, atApply }.Select(c => (c.Id, c.CreatedAt)).OrderBy(x => x.Id),
                jobs.Select(j => (CycleJob.ReadCycleId(j.Payload), j.CreatedAt)).OrderBy(x => x.Item1));
            Assert.All(jobs, j => Assert.Equal(
                (BackgroundJobType.Cycle, BackgroundJobState.Queued, tenantId, (DateTimeOffset?)null),
                (j.Type, j.State, j.TenantId, j.StartedAt)));

            // Down: the queue goes, every cycle stays as it was.
            await migrator.MigrateAsync(all[index - 1]);
            var queueExists = await db.Database
                .SqlQuery<bool>($"""SELECT to_regclass('background_jobs') IS NOT NULL AS "Value" """)
                .SingleAsync();
            Assert.False(queueExists);
            var statuses = await db.Cycles.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking()
                .OrderBy(c => c.CreatedAt).Select(c => c.Status).ToListAsync();
            Assert.Equal([CycleStatus.Queued, CycleStatus.Running, CycleStatus.Running, CycleStatus.Failed], statuses);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static AppDbContext Db(string connection, Guid? tenantId) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options,
        new FixedTenantContext(tenantId));
}
