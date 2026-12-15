using JobsFinder.Domain.Common;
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
/// The <c>AddBackgroundJobRetries</c> migration (F1.3-BR2, JF-29) on a database of its own: every job that was ever
/// started has used one attempt, every job failed before it gets an error to show the operator, and nothing waits for a
/// retry. Down drops the three columns and leaves the jobs as they were.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class BackgroundJobRetryMigrationTests(ApiFactory factory)
{
    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    [Trait("REQ", "F1.3-AC2")]
    public async Task AddBackgroundJobRetries_CountsStartedJobs_ExplainsOldFailures_AndDownDropsTheColumns_F1_3_BR2()
    {
        var shared = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        var connection = new NpgsqlConnectionStringBuilder(shared) { Database = $"jobs_{Guid.NewGuid():N}", Pooling = false }.ConnectionString;
        var tenantId = Guid.CreateVersion7();
        await using var db = Db(connection);
        try
        {
            var all = db.Database.GetMigrations().ToList();
            var index = all.FindIndex(m => m.EndsWith("_AddBackgroundJobRetries", StringComparison.Ordinal));
            Assert.True(index > 0, "AddBackgroundJobRetries not found after an earlier migration.");
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(all[index - 1]);

            // The jobs as the JF-28 queue left them, written as SQL: the model already has the columns this migration adds.
            var now = StoragePrecision.ToMicroseconds(DateTimeOffset.UtcNow);
            await db.Database.ExecuteSqlAsync($"""INSERT INTO tenants ("Id", "CreatedAt") VALUES ({tenantId}, {now})""");
            var jobs = new Dictionary<string, Guid>
            {
                ["Queued"] = Guid.CreateVersion7(),
                ["Running"] = Guid.CreateVersion7(),
                ["Succeeded"] = Guid.CreateVersion7(),
                ["Failed"] = Guid.CreateVersion7(),
            };
            foreach (var (state, id) in jobs)
            {
                DateTimeOffset? startedAt = state == "Queued" ? null : now;
                DateTimeOffset? completedAt = state is "Succeeded" or "Failed" ? now : null;
                var payload = $$"""{"cycleId":"{{Guid.CreateVersion7()}}"}""";
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO background_jobs ("Id", "TenantId", "Type", "Payload", "State", "CreatedAt", "StartedAt", "CompletedAt")
                    VALUES ({id}, {tenantId}, 'Cycle', {payload}::jsonb, {state}, {now}, {startedAt}, {completedAt})
                    """);
            }

            await migrator.MigrateAsync(all[index]);

            var after = await db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking()
                .Select(j => new { j.Id, j.State, j.Attempts, j.NextRunAt, j.LastError })
                .ToDictionaryAsync(j => j.Id);
            Assert.Equal(0, after[jobs["Queued"]].Attempts);
            Assert.Equal(1, after[jobs["Running"]].Attempts);
            Assert.Equal(1, after[jobs["Succeeded"]].Attempts);
            Assert.Equal(1, after[jobs["Failed"]].Attempts);
            Assert.All(after.Values, j => Assert.Null(j.NextRunAt));
            Assert.Equal(
                "Failed before F1.3 stored job errors; see the worker log around CompletedAt.",
                after[jobs["Failed"]].LastError);
            Assert.All(after.Values.Where(j => j.Id != jobs["Failed"]), j => Assert.Null(j.LastError));

            // Down: the columns go, every job stays as it was.
            await migrator.MigrateAsync(all[index - 1]);
            var columns = await db.Database
                .SqlQuery<string>($"""SELECT column_name::text AS "Value" FROM information_schema.columns WHERE table_name = 'background_jobs'""")
                .ToListAsync();
            Assert.DoesNotContain("Attempts", columns);
            Assert.DoesNotContain("NextRunAt", columns);
            Assert.DoesNotContain("LastError", columns);
            var states = await db.Database
                .SqlQuery<string>($"""SELECT "Id"::text || ':' || "State" AS "Value" FROM background_jobs""")
                .ToListAsync();
            Assert.Equal(jobs.Select(j => $"{j.Value}:{j.Key}").Order(StringComparer.Ordinal), states.Order(StringComparer.Ordinal));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static AppDbContext Db(string connection) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options,
        new FixedTenantContext(null));
}
