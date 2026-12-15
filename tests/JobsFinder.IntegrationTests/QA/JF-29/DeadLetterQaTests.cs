using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.IntegrationTests.QA.JF28;
using JobsFinder.IntegrationTests.Tenancy;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace JobsFinder.IntegrationTests.QA.JF29;

/// <summary>Independent QA of JF-29 (F1.3-AC2 / F1.3-BR2): 3 attempts with exponential back-off, then dead-letter.</summary>
[Trait("Category", "QA")]
[Collection(ApiTestGroup.Name)]
public sealed class DeadLetterQaTests(ApiFactory factory)
{
    private sealed record JobRow(
        string State, int Attempts, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
        DateTimeOffset? NextRunAt, string? LastError, Guid TenantId, string Type);

    private sealed record CycleRow(string Status, string? Reason, string Stage, DateTimeOffset? StartedAt);

    /// <summary>Plain SQL on one database, for what a test must see exactly as stored.</summary>
    private sealed class Sql(string connection)
    {
        public async Task ExecAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<JobRow> JobAsync(Guid id)
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT \"State\",\"Attempts\",\"StartedAt\",\"CompletedAt\",\"NextRunAt\",\"LastError\",\"TenantId\",\"Type\" FROM background_jobs WHERE \"Id\"=@id", conn);
            cmd.Parameters.AddWithValue("id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync(), $"job {id} not found");
            return new JobRow(
                r.GetString(0), r.GetInt32(1),
                r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2),
                r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3),
                r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetGuid(6), r.GetString(7));
        }

        public async Task<CycleRow> CycleAsync(Guid id)
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT \"Status\",\"Reason\",\"Stage\",\"StartedAt\" FROM cycles WHERE \"Id\"=@id", conn);
            cmd.Parameters.AddWithValue("id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync(), $"cycle {id} not found");
            return new CycleRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3));
        }
    }

    // ---------- helpers ----------

    private static CycleWorkerSettings Settings(double retrySeconds, double maxBackoffSeconds = 5) => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(50),
        MaxBackoff = TimeSpan.FromSeconds(maxBackoffSeconds),
        RetryDelay = TimeSpan.FromSeconds(retrySeconds),
    };

    private static async Task<IHost> StartWorkerAsync(string connection, CycleWorkerSettings settings)
    {
        var builder = WorkerHost.CreateBuilder(connection);
        builder.Services.AddDryRunWorker(builder.Configuration, settings);
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    /// <summary>Reads the job until <paramref name="done"/>, keeping every distinct state it passed through.</summary>
    private static async Task<List<JobRow>> ObserveAsync(Sql db, Guid jobId, Func<JobRow, bool> done, TimeSpan limit, string what)
    {
        var seen = new List<JobRow>();
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var row = await db.JobAsync(jobId);
            if (seen.Count == 0 || seen[^1] != row)
            {
                seen.Add(row);
            }

            if (done(row))
            {
                return seen;
            }

            Assert.True(watch.Elapsed < limit, $"Timed out after {limit} waiting for: {what}. Last: {row}");
            await Task.Delay(15);
        }
    }

    private static async Task<Guid> NewTenantAsync(ScratchDatabase scratch)
    {
        var tenant = Tenant.Create(DateTimeOffset.UtcNow);
        await using var db = scratch.Db(null);
        db.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private static async Task<Guid> NewPostingAsync(ScratchDatabase scratch, Guid tenant)
    {
        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", key, "Acme", $"QA29 {key}", null, false, $"Desc {key}", "https://example.test/x", null, DateTimeOffset.UtcNow);
        await using var db = scratch.Db(tenant);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    /// <summary>A queued cycle and its queued job. With no CV, a run that gets to work ends the cycle as Failed(NoProfile).</summary>
    private static async Task<(Guid Cycle, Guid Job)> QueueCycleAsync(
        ScratchDatabase scratch, Guid tenant, Guid posting, DateTimeOffset created, CycleStage stage = CycleStage.Load, bool running = false)
    {
        var cycle = Cycle.Queue(posting, created);
        if (running || stage != CycleStage.Load)
        {
            cycle.Start(created.AddSeconds(1));
            if (stage == CycleStage.Apply)
            {
                cycle.EnterStage(CycleStage.Apply);
            }
        }

        var job = CycleJob.For(cycle.Id, created);
        await using var db = scratch.Db(tenant);
        db.AddRange(cycle, job);
        await db.SaveChangesAsync();
        return (cycle.Id, job.Id);
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", System.Globalization.CultureInfo.InvariantCulture) + "+00";

    /// <summary>Makes one cycle's status change fail (or take long) inside the database, as a fault in the work would.</summary>
    private static string Trigger(string name, Guid cycle, string from, string to, string body) =>
        $"CREATE OR REPLACE FUNCTION {name}_fn() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {body} END $$;"
        + $"CREATE TRIGGER {name} BEFORE UPDATE ON cycles FOR EACH ROW WHEN (OLD.\"Id\" = '{cycle}' AND OLD.\"Status\" = '{from}' AND NEW.\"Status\" = '{to}') "
        + $"EXECUTE FUNCTION {name}_fn();";

    private static string Boom(string expr = "'qa29 injected failure'") => $"RAISE EXCEPTION '%', {expr};";

    private static string Untrigger(string name) => $"DROP TRIGGER IF EXISTS {name} ON cycles; DROP FUNCTION IF EXISTS {name}_fn();";

    private static string NewName() => "qa29_" + Guid.NewGuid().ToString("N")[..12];

    private static string RunbookQuery(int block)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "runbooks", "dead-lettered-jobs.md")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "runbooks", "dead-lettered-jobs.md"));
        var blocks = Regex.Matches(text, "```sql\\r?\\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
        return blocks[block];
    }

    // ---------- pure rules ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void JF29_TC01_Backoff_IsExponential_CappedAndDefaultsMatchTheRunbook()
    {
        var first = TimeSpan.FromSeconds(10);
        var max = TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(10), BackgroundJobProcessor.Backoff(1, first, max));
        Assert.Equal(TimeSpan.FromSeconds(20), BackgroundJobProcessor.Backoff(2, first, max));
        Assert.Equal(TimeSpan.FromSeconds(30), BackgroundJobProcessor.Backoff(3, first, max));
        Assert.Equal(TimeSpan.FromSeconds(30), BackgroundJobProcessor.Backoff(40, first, max));
        Assert.Equal(3, BackgroundJob.MaxAttempts);
        Assert.Equal(2000, BackgroundJob.MaxErrorLength);

        // The runbook says 10 s before the second attempt, 20 s before the third.
        var defaults = new CycleWorkerSettings();
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.RetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(20), BackgroundJobProcessor.Backoff(2, defaults.RetryDelay, defaults.MaxBackoff));
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public void JF29_TC02_Describe_NoStackTrace_AtMost2000Chars_NoNul()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("outer\0text", new ArgumentException(new string('y', 5000)));
        }
        catch (Exception e)
        {
            thrown = e;
        }

        Assert.Contains("   at ", thrown.StackTrace);
        var text = BackgroundJobProcessor.Describe(thrown);
        Assert.True(text.Length <= BackgroundJob.MaxErrorLength, $"{text.Length} chars");
        Assert.DoesNotContain("   at ", text);
        Assert.DoesNotContain('\0', text);
        Assert.StartsWith("System.InvalidOperationException: outertext", text);
    }

    // ---------- AC2: three failures, dead letter, operator sees it ----------

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC03_JobFailingEveryAttempt_ThreeAttempts_DeadLettered_RunbookQueryShowsIt_Backoff_Grows()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        await sql.ExecAsync(Trigger(NewName(), cycleId, "Queued", "Running", Boom()));

        using (var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1, maxBackoffSeconds: 10)))
        {
            var seen = await ObserveAsync(sql, jobId, r => r.State == "Failed", TimeSpan.FromSeconds(40), "job dead-lettered");

            // Exactly three attempts: rows that stay for a while show attempts 1 and 2 waiting, the dead letter shows 3,
            // and nothing goes beyond 3 afterwards. (The short Running states are not relied on.)
            await Task.Delay(1500);
            var final = await sql.JobAsync(jobId);
            Assert.Equal("Failed", final.State);
            Assert.Equal(3, final.Attempts);
            Assert.Equal(3, seen.Max(r => r.Attempts));
            Assert.NotNull(final.CompletedAt);
            Assert.False(string.IsNullOrWhiteSpace(final.LastError));
            Assert.Contains("qa29 injected failure", final.LastError);
            Assert.Equal(tenant, final.TenantId);

            // Back-off: after attempt 1 the job waits at least 1 s (retry delay), after attempt 2 at least 2 s, and it is
            // never started before it is due. Start times come from rows that stay long enough to be seen (the waiting
            // rows and the dead letter), not from the short Running states. A constant delay would fail the 2 s bound.
            var after1 = seen.First(s => s.State == "Queued" && s.Attempts == 1);
            var after2 = seen.First(s => s.State == "Queued" && s.Attempts == 2);
            Assert.NotNull(after1.NextRunAt);
            Assert.NotNull(after2.NextRunAt);
            var start1 = after1.StartedAt!.Value;
            var start2 = after2.StartedAt!.Value;
            var start3 = final.StartedAt!.Value;
            Assert.True(after1.NextRunAt.Value - start1 >= TimeSpan.FromSeconds(0.9), $"wait after attempt 1: {after1.NextRunAt - start1}");
            Assert.True(after2.NextRunAt.Value - start2 >= TimeSpan.FromSeconds(1.9), $"wait after attempt 2: {after2.NextRunAt - start2}");
            Assert.True(start2 >= after1.NextRunAt.Value - TimeSpan.FromMilliseconds(5), $"attempt 2 started {start2} before due {after1.NextRunAt}");
            Assert.True(start3 >= after2.NextRunAt.Value - TimeSpan.FromMilliseconds(5), $"attempt 3 started {start3} before due {after2.NextRunAt}");
            Assert.True(start2 - start1 >= TimeSpan.FromSeconds(0.9), $"attempts 1 to 2: {start2 - start1}");
            Assert.True(start3 - start2 >= TimeSpan.FromSeconds(1.9), $"attempts 2 to 3: {start3 - start2}");
        }

        var cycle = await sql.CycleAsync(cycleId);
        Assert.Equal("Failed", cycle.Status);
        Assert.Equal("Unexpected", cycle.Reason);

        // Operator visibility: the runbook's own query, exactly as written.
        await using var conn = new NpgsqlConnection(scratch.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(RunbookQuery(0), conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(Guid Id, string Type, Guid Tenant, int Attempts, string? Error, string Payload, DateTimeOffset? Completed)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8)));
        }

        var mine = Assert.Single(rows, r => r.Id == jobId);
        Assert.Equal("Cycle", mine.Type);
        Assert.Equal(tenant, mine.Tenant);
        Assert.Equal(3, mine.Attempts);
        Assert.Contains("qa29 injected failure", mine.Error);
        Assert.Contains(cycleId.ToString(), mine.Payload);
        Assert.NotNull(mine.Completed);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC04_OverTheApi_JobFailing3Times_CycleEndsFailedUnexpected_OtherTenantSees404_NewCycleAccepted()
    {
        var posting = await SeedPostingWithCvAsync(FixtureSite.Host + ApplyHost.JobPath);
        var client = factory.CreateClient();
        using var response = await CycleSupport.RunAsync(client, posting);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        var job = await CycleSupport.JobOfAsync(factory, dto.Id);

        var shared = new Sql(factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        var name = NewName();
        await shared.ExecAsync(Trigger(name, dto.Id, "Queued", "Running", Boom()));
        try
        {
            await using var host = await WorkerHost.StartAsync(
                factory, Settings(retrySeconds: 0.3), site => site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard());
            var cycle = await CycleSupport.WaitUntilFinishedAsync(client, dto.Id, TimeSpan.FromSeconds(60));
            Assert.Equal(CycleStatus.Failed, cycle.Status);
            Assert.Equal(CycleReason.Unexpected, cycle.Reason);

            var rows = await ObserveAsync(shared, job.Id, r => r.State == "Failed", TimeSpan.FromSeconds(30), "job dead-lettered");
            var dead = rows[^1];
            Assert.Equal(3, dead.Attempts);
            Assert.NotNull(dead.CompletedAt);
            Assert.Contains("qa29 injected failure", dead.LastError);

            using var other = await TenancySupport.RegisterAsync(factory);
            using var hidden = await other.Client.GetAsync($"/api/cycles/{dto.Id}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

            // Runbook step 3: a new cycle for the same posting is accepted while the old job is dead-lettered.
            using var again = await CycleSupport.RunAsync(client, posting);
            Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
            var second = (await again.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
            Assert.NotEqual(dto.Id, second.Id);
            await CycleSupport.CloseJobAsync(factory, second.Id);
        }
        finally
        {
            await shared.ExecAsync(Untrigger(name));
        }
    }

    // ---------- BR2: fail once, then succeed ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC05_JobFailsOnce_IsRetried_CycleCompletesPrepared_NeverShowsFailed()
    {
        var posting = await SeedPostingWithCvAsync(FixtureSite.Host + ApplyHost.JobPath);
        var client = factory.CreateClient();
        using var response = await CycleSupport.RunAsync(client, posting);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        var job = await CycleSupport.JobOfAsync(factory, dto.Id);

        var shared = new Sql(factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        var name = NewName();
        await shared.ExecAsync(Trigger(name, dto.Id, "Queued", "Running", Boom()));
        var dropped = false;
        try
        {
            await using var host = await WorkerHost.StartAsync(
                factory, Settings(retrySeconds: 2), site => site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard());
            var statuses = new HashSet<CycleStatus>();
            var watch = Stopwatch.StartNew();
            CycleDto cycle;
            while (true)
            {
                cycle = await CycleSupport.GetAsync(client, dto.Id);
                statuses.Add(cycle.Status);
                var row = await shared.JobAsync(job.Id);
                if (!dropped && row.State == "Queued" && row.Attempts == 1)
                {
                    Assert.Contains("qa29 injected failure", row.LastError);
                    Assert.NotNull(row.NextRunAt);
                    await shared.ExecAsync(Untrigger(name));
                    dropped = true;
                }

                if (cycle.Status is CycleStatus.Prepared or CycleStatus.NeedsYou or CycleStatus.Failed)
                {
                    break;
                }

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(90), $"still {cycle.Status}");
                await Task.Delay(40);
            }

            Assert.True(dropped, "the first attempt never failed");
            Assert.Equal(CycleStatus.Prepared, cycle.Status);
            Assert.DoesNotContain(CycleStatus.Failed, statuses);

            var done = (await ObserveAsync(shared, job.Id, r => r.State == "Succeeded", TimeSpan.FromSeconds(30), "job Succeeded"))[^1];
            Assert.Equal(2, done.Attempts);
            Assert.NotNull(done.LastError); // runbook: a flaky job keeps the error of its earlier attempt

            // Runbook's second query finds it.
            await using var conn = new NpgsqlConnection(factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder"));
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(RunbookQuery(1), conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            var ids = new List<Guid>();
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetGuid(0));
            }

            Assert.Contains(job.Id, ids);
        }
        finally
        {
            if (!dropped)
            {
                await shared.ExecAsync(Untrigger(name));
            }
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC06_RetryResumesAtStoredStage_DoesNotRestartCycle()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1), CycleStage.Apply);
        var before = await sql.CycleAsync(cycleId);
        Assert.Equal("Apply", before.Stage);

        // The outcome of the Apply stage (no CV: Failed(NoProfile)) cannot be stored on the first attempt.
        var name = NewName();
        await sql.ExecAsync(Trigger(name, cycleId, "Running", "Failed", Boom()));
        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1.5));
        var seen = await ObserveAsync(sql, jobId, r => r.State == "Queued" && r.Attempts == 1, TimeSpan.FromSeconds(20), "first attempt failed");
        Assert.NotNull(seen[^1].LastError);
        var between = await sql.CycleAsync(cycleId);
        Assert.Equal("Running", between.Status);
        Assert.Equal("Apply", between.Stage);
        await sql.ExecAsync(Untrigger(name));

        var rows = await ObserveAsync(sql, jobId, r => r.State is "Succeeded" or "Failed", TimeSpan.FromSeconds(30), "job finished");
        Assert.Equal("Succeeded", rows[^1].State);
        Assert.Equal(2, rows[^1].Attempts);
        var cycle = await sql.CycleAsync(cycleId);
        Assert.Equal("Failed", cycle.Status);
        Assert.Equal("NoProfile", cycle.Reason); // finished by the resumed run, not failed as Unexpected
        Assert.Equal(before.StartedAt, cycle.StartedAt); // resumed, not started again
    }

    // ---------- queue: due jobs only, others keep running ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC07_JobNotClaimedBeforeNextRunAt_AndOtherDueJobsRunWhileItWaits()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (waitCycle, waitJob) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-10));
        var (otherCycle, otherJob) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        var due = DateTimeOffset.UtcNow.AddSeconds(15);
        await sql.ExecAsync($"UPDATE background_jobs SET \"Attempts\"=1, \"NextRunAt\"='{Iso(due)}', \"LastError\"='earlier' WHERE \"Id\"='{waitJob}'");

        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1));
        var other = await ObserveAsync(sql, otherJob, r => r.State == "Succeeded", TimeSpan.FromSeconds(12), "newer due job ran");
        Assert.Equal(1, other[^1].Attempts);
        Assert.True(DateTimeOffset.UtcNow < due, "test too slow to prove the point");
        var waiting = await sql.JobAsync(waitJob);
        Assert.Equal("Queued", waiting.State);
        Assert.Equal(1, waiting.Attempts);
        Assert.Null(waiting.StartedAt);

        var ran = await ObserveAsync(sql, waitJob, r => r.State == "Succeeded", TimeSpan.FromSeconds(40), "waiting job ran once due");
        Assert.True(ran[^1].StartedAt >= due - TimeSpan.FromMilliseconds(5), $"started {ran[^1].StartedAt}, due {due}");
        Assert.Equal(2, ran[^1].Attempts);
        _ = (waitCycle, otherCycle);
    }

    // ---------- what cannot succeed on a retry ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC08_MissingTenant_BadPayload_UnknownType_DeadLetteredAtOnce_NextJobStillRuns()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);

        // Bad rows first (oldest), a good job last.
        await sql.ExecAsync("ALTER TABLE background_jobs DROP CONSTRAINT \"FK_background_jobs_tenants_TenantId\"");
        var noTenant = Guid.NewGuid();
        var badPayload = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var unknownCycleEntity = Cycle.Queue(posting, DateTimeOffset.UtcNow.AddMinutes(-9));
        await using (var seed = scratch.Db(tenant))
        {
            seed.Add(unknownCycleEntity);
            await seed.SaveChangesAsync();
        }

        var unknownCycle = unknownCycleEntity.Id;
        await sql.ExecAsync(
            $"INSERT INTO background_jobs (\"Id\",\"TenantId\",\"Type\",\"Payload\",\"State\",\"CreatedAt\") VALUES ('{noTenant}','{Guid.Empty}','Cycle','{{\"cycleId\":\"{Guid.NewGuid()}\"}}','Queued', now() - interval '10 minutes');"
            + $"INSERT INTO background_jobs (\"Id\",\"TenantId\",\"Type\",\"Payload\",\"State\",\"CreatedAt\") VALUES ('{badPayload}','{tenant}','Cycle','{{}}','Queued', now() - interval '8 minutes');"
            + $"INSERT INTO background_jobs (\"Id\",\"TenantId\",\"Type\",\"Payload\",\"State\",\"CreatedAt\") VALUES ('{unknown}','{tenant}','Bogus','{{\"cycleId\":\"{unknownCycle}\"}}','Queued', now() - interval '7 minutes');");
        var (goodCycle, goodJob) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));

        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 5));
        await ObserveAsync(sql, goodJob, r => r.State == "Succeeded", TimeSpan.FromSeconds(30), "next job ran");

        foreach (var id in (Guid[])[noTenant, badPayload, unknown])
        {
            var row = await sql.JobAsync(id);
            Assert.Equal("Failed", row.State);
            Assert.Equal(1, row.Attempts);
            Assert.False(string.IsNullOrWhiteSpace(row.LastError));
            Assert.NotNull(row.CompletedAt);
            Assert.True(row.LastError!.Length <= 2000);
        }

        Assert.Contains("Bogus", (await sql.JobAsync(unknown)).LastError);

        // Runbook: dead-lettered at once leaves the cycle untouched.
        Assert.Equal("Queued", (await sql.CycleAsync(unknownCycle)).Status);
        Assert.Equal("NoProfile", (await sql.CycleAsync(goodCycle)).Reason);
    }

    // ---------- crash after the last attempt ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC09_JobLeftRunningAfterLastAttempt_DeadLetteredWithoutRunningAgain()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-5), CycleStage.Load, running: true);
        await sql.ExecAsync(
            $"UPDATE background_jobs SET \"State\"='Running', \"Attempts\"=3, \"StartedAt\"=now() - interval '1 minute', \"LastError\"='earlier boom' WHERE \"Id\"='{jobId}'");

        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1));
        var rows = await ObserveAsync(sql, jobId, r => r.State == "Failed", TimeSpan.FromSeconds(20), "job dead-lettered");
        await Task.Delay(1000);
        var job = await sql.JobAsync(jobId);

        Assert.Equal("Failed", job.State);
        Assert.Equal(4, job.Attempts); // runbook: 4 = claimed once more only to give up
        Assert.StartsWith("Gave up before attempt 4", job.LastError);
        Assert.Contains("Last stored error: earlier boom", job.LastError);
        Assert.NotNull(job.CompletedAt);
        var cycle = await sql.CycleAsync(cycleId);
        Assert.Equal("Failed", cycle.Status);
        Assert.Equal("Unexpected", cycle.Reason); // NoProfile would mean the work ran again
        _ = rows;
    }

    // ---------- graceful stop ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC10_GracefulStopMidJob_GivesTheAttemptBack_AndNextWorkerFinishesIt()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        var name = NewName();
        await sql.ExecAsync(Trigger(name, cycleId, "Queued", "Running", "PERFORM pg_sleep(60); RETURN NEW;"));

        var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1));
        await ObserveAsync(sql, jobId, r => r.State == "Running", TimeSpan.FromSeconds(20), "job running");
        await Task.Delay(300);
        await host.StopAsync();
        host.Dispose();

        var stopped = await sql.JobAsync(jobId);
        Assert.Equal("Queued", stopped.State);
        Assert.Equal(0, stopped.Attempts);
        Assert.Null(stopped.LastError);
        Assert.Equal("Queued", (await sql.CycleAsync(cycleId)).Status);

        await sql.ExecAsync(Untrigger(name));
        using var next = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 1));
        var done = await ObserveAsync(sql, jobId, r => r.State == "Succeeded", TimeSpan.FromSeconds(20), "job finished by next worker");
        Assert.Equal(1, done[^1].Attempts);
    }

    // ---------- LastError content ----------

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC11_LongError_StoredWithoutStackTrace_AtMost2000Chars()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        await sql.ExecAsync(Trigger(NewName(), cycleId, "Queued", "Running", Boom("repeat('x', 5000)")));

        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.2));
        var seen = await ObserveAsync(sql, jobId, r => r.State == "Failed", TimeSpan.FromSeconds(30), "dead-lettered");
        foreach (var row in seen.Where(r => r.LastError is not null))
        {
            Assert.True(row.LastError!.Length <= 2000, $"{row.LastError.Length} chars in state {row.State}");
            Assert.DoesNotContain("   at ", row.LastError);
        }

        var final = seen[^1];
        Assert.True(final.LastError!.Length > 1500, "the error should be kept, only cut at the limit");
        Assert.EndsWith("...", final.LastError);
    }

    // ---------- tenant isolation ----------

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC12_OneTenantsDeadLetter_DoesNotAffectAnotherTenantsJob()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var a = await NewTenantAsync(scratch);
        var b = await NewTenantAsync(scratch);
        var pa = await NewPostingAsync(scratch, a);
        var pb = await NewPostingAsync(scratch, b);
        var (ca, ja) = await QueueCycleAsync(scratch, a, pa, DateTimeOffset.UtcNow.AddMinutes(-3));
        var (cb, jb) = await QueueCycleAsync(scratch, b, pb, DateTimeOffset.UtcNow.AddMinutes(-2));
        await sql.ExecAsync(Trigger(NewName(), ca, "Queued", "Running", Boom()));

        using var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.3));
        await ObserveAsync(sql, ja, r => r.State == "Failed", TimeSpan.FromSeconds(30), "A dead-lettered");
        await ObserveAsync(sql, jb, r => r.State == "Succeeded", TimeSpan.FromSeconds(30), "B finished");

        var jobB = await sql.JobAsync(jb);
        Assert.Equal(1, jobB.Attempts);
        Assert.Null(jobB.LastError);
        Assert.Equal(b, jobB.TenantId);
        Assert.Equal("NoProfile", (await sql.CycleAsync(cb)).Reason);
        Assert.Equal("Unexpected", (await sql.CycleAsync(ca)).Reason);

        // Through the tenant filter, B cannot see A's dead letter and A sees it with its error.
        await using (var viewB = scratch.Db(b))
        {
            var seen = await viewB.BackgroundJobs.AsNoTracking().Select(j => j.Id).ToListAsync();
            Assert.DoesNotContain(ja, seen);
            Assert.Contains(jb, seen);
        }

        await using (var viewA = scratch.Db(a))
        {
            var mine = await viewA.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == ja);
            Assert.Equal(BackgroundJobState.Failed, mine.State);
            Assert.Equal(3, mine.Attempts);
            Assert.False(string.IsNullOrWhiteSpace(mine.LastError));
        }
    }

    // ---------- runbook handling steps ----------

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC13_Runbook_DeadLetterSetBackToQueuedWithAttempts3_GivesUpAgainWithoutRunningTheWork()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        var name = NewName();
        await sql.ExecAsync(Trigger(name, cycleId, "Queued", "Running", Boom()));
        using (var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.2)))
        {
            await ObserveAsync(sql, jobId, r => r.State == "Failed", TimeSpan.FromSeconds(30), "dead-lettered");
        }

        var first = await sql.JobAsync(jobId);
        Assert.Equal(3, first.Attempts);
        var cycleBefore = await sql.CycleAsync(cycleId);
        Assert.Equal("Unexpected", cycleBefore.Reason);
        await sql.ExecAsync(Untrigger(name));

        // Runbook step 3: with Attempts at 3 the worker gives up again without running the work; Attempts goes up by one and
        // LastError starts with "Gave up before attempt".
        await sql.ExecAsync($"UPDATE background_jobs SET \"State\"='Queued' WHERE \"Id\"='{jobId}'");
        using (var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.2)))
        {
            // Only the second dead letter has Attempts 4.
            await ObserveAsync(sql, jobId, r => r.State == "Failed" && r.Attempts == 4, TimeSpan.FromSeconds(20), "dead-lettered a second time");
        }

        var second = await sql.JobAsync(jobId);
        Assert.Equal("Failed", second.State);
        Assert.Equal(4, second.Attempts);
        Assert.StartsWith("Gave up before attempt 4", second.LastError);
        Assert.Contains("Last stored error: " + first.LastError![..40], second.LastError);
        Assert.Contains("qa29 injected failure", second.LastError);
        Assert.Equal(cycleBefore, await sql.CycleAsync(cycleId)); // the work did not run: Failed(Unexpected), otherwise unchanged
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task JF29_TC13b_Runbook_RequeuedDeadLetterWithAttemptsReset_ClosesAsSucceeded_CycleUntouched()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var sql = new Sql(scratch.ConnectionString);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (cycleId, jobId) = await QueueCycleAsync(scratch, tenant, posting, DateTimeOffset.UtcNow.AddMinutes(-1));
        var name = NewName();
        await sql.ExecAsync(Trigger(name, cycleId, "Queued", "Running", Boom()));
        using (var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.2)))
        {
            await ObserveAsync(sql, jobId, r => r.State == "Failed", TimeSpan.FromSeconds(30), "dead-lettered");
        }

        await sql.ExecAsync(Untrigger(name));
        await sql.ExecAsync($"UPDATE background_jobs SET \"State\"='Queued', \"Attempts\"=0 WHERE \"Id\"='{jobId}'");
        using (var host = await StartWorkerAsync(scratch.ConnectionString, Settings(retrySeconds: 0.2)))
        {
            var rows = await ObserveAsync(sql, jobId, r => r.State is "Succeeded" or "Failed", TimeSpan.FromSeconds(20), "job closed");
            Assert.Equal("Succeeded", rows[^1].State);
        }

        Assert.Equal("Unexpected", (await sql.CycleAsync(cycleId)).Reason);
    }

    // ---------- migration ----------

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task JF29_TC14_Migration_AddsColumns_BackfillsExistingRows_AndDownRemovesThem()
    {
        const string previous = "20261214190926_AddBackgroundJobs";
        await using var scratch = await ScratchDatabase.CreateAsync(factory, migrate: false);
        await using (var db = scratch.Db(null))
        {
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        var sql = new Sql(scratch.ConnectionString);
        var tenant = Guid.NewGuid();
        var ids = new Dictionary<string, Guid>
        {
            ["queuedNeverStarted"] = Guid.NewGuid(),
            ["running"] = Guid.NewGuid(),
            ["succeeded"] = Guid.NewGuid(),
            ["failed"] = Guid.NewGuid(),
            ["failedNeverStarted"] = Guid.NewGuid(),
            ["queuedRestarted"] = Guid.NewGuid(),
        };
        string Row(string key, string state, bool started, bool completed) =>
            $"INSERT INTO background_jobs (\"Id\",\"TenantId\",\"Type\",\"Payload\",\"State\",\"CreatedAt\",\"StartedAt\",\"CompletedAt\") "
            + $"VALUES ('{ids[key]}','{tenant}','Cycle','{{\"cycleId\":\"{Guid.NewGuid()}\"}}','{state}', now() - interval '1 hour', {(started ? "now() - interval '50 minutes'" : "NULL")}, {(completed ? "now() - interval '40 minutes'" : "NULL")});";
        await sql.ExecAsync(
            "SET session_replication_role = replica;"
            + $"INSERT INTO tenants (\"Id\",\"CreatedAt\") VALUES ('{tenant}', now());"
            + Row("queuedNeverStarted", "Queued", false, false)
            + Row("running", "Running", true, false)
            + Row("succeeded", "Succeeded", true, true)
            + Row("failed", "Failed", true, true)
            + Row("failedNeverStarted", "Failed", false, true)
            + Row("queuedRestarted", "Queued", true, false));

        await using (var db = scratch.Db(null))
        {
            await db.Database.MigrateAsync();
        }

        // Columns.
        async Task<List<(string Column, string Type, string Nullable, string? Default, int? Max)>> ColumnsAsync()
        {
            var list = new List<(string, string, string, string?, int?)>();
            await using var conn = new NpgsqlConnection(scratch.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT column_name, data_type, is_nullable, column_default, character_maximum_length FROM information_schema.columns "
                + "WHERE table_name='background_jobs' AND column_name IN ('Attempts','LastError','NextRunAt')", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4)));
            }

            return list;
        }

        var cols = await ColumnsAsync();
        Assert.Equal(3, cols.Count);
        var attempts = Assert.Single(cols, c => c.Column == "Attempts");
        Assert.Equal(("integer", "NO", "0"), (attempts.Type, attempts.Nullable, attempts.Default));
        var lastError = Assert.Single(cols, c => c.Column == "LastError");
        Assert.Equal(("character varying", "YES", 2000), (lastError.Type, lastError.Nullable, lastError.Max));
        var next = Assert.Single(cols, c => c.Column == "NextRunAt");
        Assert.Equal(("timestamp with time zone", "YES"), (next.Type, next.Nullable));

        // Backfill.
        var rows = new Dictionary<string, JobRow>();
        foreach (var (key, id) in ids)
        {
            rows[key] = await sql.JobAsync(id);
        }

        Assert.Equal(0, rows["queuedNeverStarted"].Attempts);
        Assert.Equal(1, rows["running"].Attempts);
        Assert.Equal(1, rows["succeeded"].Attempts);
        Assert.Equal(1, rows["failed"].Attempts);
        Assert.Equal(0, rows["failedNeverStarted"].Attempts);
        Assert.Equal(1, rows["queuedRestarted"].Attempts);
        foreach (var key in ids.Keys)
        {
            Assert.Null(rows[key].NextRunAt);
        }

        const string legacy = "Failed before F1.3 stored job errors; see the worker log around CompletedAt.";
        Assert.Equal(legacy, rows["failed"].LastError);
        Assert.Equal(legacy, rows["failedNeverStarted"].LastError);
        foreach (var key in new[] { "queuedNeverStarted", "running", "succeeded", "queuedRestarted" })
        {
            Assert.Null(rows[key].LastError);
        }

        Assert.Equal(6L, await scratch.ScalarAsync<long>("SELECT count(*) FROM background_jobs"));

        // Down.
        await using (var db = scratch.Db(null))
        {
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        Assert.Empty(await ColumnsAsync());
        Assert.Equal(6L, await scratch.ScalarAsync<long>("SELECT count(*) FROM background_jobs"));
        Assert.Equal("Failed", await scratch.ScalarAsync<string>($"SELECT \"State\" FROM background_jobs WHERE \"Id\"='{ids["failed"]}'"));

        // And up again.
        await using (var db = scratch.Db(null))
        {
            await db.Database.MigrateAsync();
        }

        Assert.Equal(3, (await ColumnsAsync()).Count);
    }

    // ---------- shared DB seeding ----------

    private async Task<Guid> SeedPostingWithCvAsync(string applyUrl)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = TimeProvider.System.GetUtcNow();
        var document = CvDocument.Create(@"C:\fakepath\qa-cv.pdf", CvFormat.Pdf, ApplyHost.CvBytes, now);
        db.Add(document);
        db.Add(CandidateProfile.CreateFromParse(document.Id, ApplyHost.Profile.ToDomain(), now));
        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", key, "Acme", $"QA29 {key}", null, false, $"Description {key}", applyUrl, null, now);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }
}
