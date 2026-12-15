using System.Diagnostics;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cycles;
using JobsFinder.IntegrationTests.Tenancy;
using JobsFinder.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// F1.3-AC2 / BR2 in the worker host as production composes it (<see cref="WorkerHost"/>), on the shared test database:
/// a job whose work fails on every attempt is run 3 times with a growing wait, then dead-lettered with its error, its
/// cycle ends as Failed(Unexpected), and the operator's query from <c>docs/runbooks/dead-lettered-jobs.md</c> lists it.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DeadLetterTests(ApiFactory factory)
{
    /// <summary>The list query of the runbook, word for word.</summary>
    private const string OperatorQuery = """
        SELECT "Id", "Type", "TenantId", "Attempts", "LastError", "Payload", "CreatedAt", "StartedAt", "CompletedAt"
        FROM background_jobs
        WHERE "State" = 'Failed'
        ORDER BY "CompletedAt" DESC
        LIMIT 50;
        """;

    private static readonly DateTimeOffset LongAgo = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Short waits for the test: 200 ms before attempt 2, 400 ms before attempt 3.
    private static readonly CycleWorkerSettings Worker = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(100),
        RetryDelay = TimeSpan.FromMilliseconds(200),
        MaxBackoff = TimeSpan.FromSeconds(1),
    };

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    [Trait("REQ", "F1.3-BR2")]
    public async Task WorkerHost_JobFailingThreeTimes_IsDeadLetteredAndListedByTheOperatorQuery_F1_3_AC2()
    {
        // A cycle stored running at Record cannot be resumed (Record is only ever stored with the outcome): every attempt
        // of its job fails with the same error. The job is the oldest in the queue, so the worker takes it first.
        var postingId = await TenancySupport.SeedPostingAsync(factory);
        var cycle = Cycle.Queue(postingId, LongAgo);
        cycle.Start(LongAgo);
        cycle.EnterStage(CycleStage.Apply);
        cycle.EnterStage(CycleStage.Record);
        var queued = CycleJob.For(cycle.Id, LongAgo);
        await using (var db = TenancySupport.Db(factory, ApiFactory.TestUser.TenantId))
        {
            db.AddRange(cycle, queued);
            await db.SaveChangesAsync();
        }

        try
        {
            var watch = Stopwatch.StartNew();
            BackgroundJob job;
            await using (await WorkerHost.StartAsync(factory, Worker))
            {
                while (!(job = await CycleSupport.JobOfAsync(factory, cycle.Id)).IsFinished)
                {
                    Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"The job is still {job.State} after {job.Attempts} attempts.");
                    await Task.Delay(100);
                }
            }

            // Dead-lettered after its 3 attempts, with the error, never run a 4th time.
            Assert.Equal((queued.Id, BackgroundJobState.Failed, BackgroundJob.MaxAttempts), (job.Id, job.State, job.Attempts));
            Assert.Equal(
                $"System.InvalidOperationException: Cycle {cycle.Id} is stored running at Record, which cannot be resumed.",
                job.LastError);

            // It waited before its last attempt: 400 ms after attempt 2 (the second retry), no earlier.
            Assert.NotNull(job.NextRunAt);
            Assert.True(job.StartedAt >= job.NextRunAt, $"Attempt 3 started at {job.StartedAt}, before {job.NextRunAt}.");

            // Its cycle ended as Failed(Unexpected) before the job was closed, as the user sees it.
            var shown = await CycleSupport.GetAsync(factory.CreateClient(), cycle.Id);
            Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (shown.Status, shown.Reason));

            // The operator finds it with the runbook's query, error and all.
            var listed = await OperatorListAsync();
            var row = Assert.Single(listed, r => r.Id == queued.Id);
            Assert.Equal(("Cycle", ApiFactory.TestUser.TenantId, 3, job.LastError), (row.Type, row.TenantId, row.Attempts, row.LastError));
        }
        finally
        {
            // Leaves nothing for a later test's worker if this one failed before the job was dead-lettered.
            if (!(await CycleSupport.JobOfAsync(factory, cycle.Id)).IsFinished)
            {
                await CycleSupport.CloseJobAsync(factory, cycle.Id);
            }
        }
    }

    private async Task<List<(Guid Id, string Type, Guid TenantId, int Attempts, string? LastError)>> OperatorListAsync()
    {
        var connection = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(OperatorQuery, db);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(Guid, string, Guid, int, string?)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }
}
