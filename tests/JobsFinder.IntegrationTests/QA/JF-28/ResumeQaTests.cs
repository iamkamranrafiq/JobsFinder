using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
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
using JobsFinder.IntegrationTests.Tenancy;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace JobsFinder.IntegrationTests.QA.JF28;

/// <summary>Independent QA of JF-28 (F1.3-AC1 / BR3): a cycle left running resumes from its stored stage.</summary>
[Trait("Category", "QA")]
[Collection(ApiTestGroup.Name)]
public sealed class ResumeQaTests(ApiFactory factory)
{
    private static readonly CycleWorkerSettings Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(100),
        MaxBackoff = TimeSpan.FromSeconds(1),
    };

    // ---------- helpers ----------

    private static async Task<IHost> StartWorkerAsync(string connection, CycleWorkerSettings? settings = null)
    {
        var builder = WorkerHost.CreateBuilder(connection);
        builder.Services.AddDryRunWorker(builder.Configuration, settings ?? Fast);
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private static async Task<T> WaitAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan limit, string what)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var value = await read();
            if (done(value))
            {
                return value;
            }

            Assert.True(watch.Elapsed < limit, $"Timed out after {limit} waiting for: {what}");
            await Task.Delay(100);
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
        var posting = JobPosting.Create("test", key, "Acme", $"QA28 {key}", null, false, $"Desc {key}", "https://example.test/x", null, DateTimeOffset.UtcNow);
        await using var db = scratch.Db(tenant);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    /// <summary>What a killed worker leaves: a running cycle at <paramref name="stage"/> and its Running job.</summary>
    private static async Task<(Guid Cycle, Guid Job)> SeedKilledAsync(
        ScratchDatabase scratch, Guid tenant, Guid posting, CycleStage stage, DateTimeOffset? createdAt = null)
    {
        var created = createdAt ?? DateTimeOffset.UtcNow.AddMinutes(-5);
        var cycle = Cycle.Queue(posting, created);
        cycle.Start(created.AddSeconds(5));
        if (stage >= CycleStage.Apply)
        {
            cycle.EnterStage(CycleStage.Apply);
        }

        if (stage >= CycleStage.Record)
        {
            cycle.EnterStage(CycleStage.Record);
        }

        var job = CycleJob.For(cycle.Id, created);
        job.Start(created.AddSeconds(5));
        await using var db = scratch.Db(tenant);
        db.AddRange(cycle, job);
        await db.SaveChangesAsync();
        return (cycle.Id, job.Id);
    }

    private static async Task<(Cycle Cycle, BackgroundJob Job)> ReadAsync(ScratchDatabase scratch, Guid cycleId, Guid jobId)
    {
        await using var db = scratch.Db(null);
        var cycle = await db.Cycles.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking().SingleAsync(c => c.Id == cycleId);
        var job = await db.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AsNoTracking().SingleAsync(j => j.Id == jobId);
        return (cycle, job);
    }

    private static Task<(Cycle Cycle, BackgroundJob Job)> WaitJobFinishedAsync(ScratchDatabase s, Guid c, Guid j) =>
        WaitAsync(() => ReadAsync(s, c, j), x => x.Job.IsFinished, TimeSpan.FromSeconds(60), $"job {j} finished");

    // ---------- shared-DB (real browser) resume: AC1 ----------

    private async Task<Guid> SeedPostingWithCvAsync(string applyUrl)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = TimeProvider.System.GetUtcNow();
        var document = CvDocument.Create(@"C:\fakepath\qa-cv.pdf", CvFormat.Pdf, ApplyHost.CvBytes, now);
        db.Add(document);
        db.Add(CandidateProfile.CreateFromParse(document.Id, ApplyHost.Profile.ToDomain(), now));
        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", key, "Acme", $"QA28 {key}", null, false, $"Description {key}", applyUrl, null, now);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    [Theory]
    [Trait("REQ", "F1.3-AC1")]
    [InlineData(CycleStage.Load)]
    [InlineData(CycleStage.Apply)]
    public async Task JF28_TC01_TC02_CycleKilledMidStage_ResumesAndCompletes(CycleStage stage)
    {
        var posting = await SeedPostingWithCvAsync(FixtureSite.Host + ApplyHost.JobPath);
        var (cycleId, jobId, startedAt) = await CycleSupport.SeedKilledMidStageAsync(factory, posting, stage);

        await using var host = await WorkerHost.StartAsync(
            factory, Fast, site => site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard());
        var client = factory.CreateClient();
        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, cycleId, TimeSpan.FromMinutes(3));

        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Null(cycle.Reason);
        var job = await CycleSupport.JobOfAsync(factory, cycleId);
        await WaitAsync(async () => await CycleSupport.JobOfAsync(factory, cycleId), j => j.State == BackgroundJobState.Succeeded,
            TimeSpan.FromSeconds(30), "job Succeeded");
        Assert.Equal(jobId, job.Id);

        // Resumed, not restarted: the original start time is kept.
        await using var scope = factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.AsNoTracking().SingleAsync(c => c.Id == cycleId);
        Assert.Equal(startedAt, stored.StartedAt);
        Assert.Equal(CycleStage.Record, stored.Stage);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task JF28_TC04_QueuedCycle_StartedByApi_IsRunByWorker_AndJobHasTenantAndPayload()
    {
        var posting = await SeedPostingWithCvAsync(FixtureSite.Host + ApplyHost.JobPath);
        var client = factory.CreateClient();
        using var response = await CycleSupport.RunAsync(client, posting);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;

        // TC06: before any worker runs, the job is stored queued, for this tenant, naming the cycle.
        var job = await CycleSupport.JobOfAsync(factory, dto.Id);
        Assert.Equal(BackgroundJobType.Cycle, job.Type);
        Assert.Equal(BackgroundJobState.Queued, job.State);
        Assert.Equal(ApiFactory.TestUser.TenantId, job.TenantId);
        Assert.Equal(dto.Id, CycleJob.ReadCycleId(job.Payload));
        Assert.Null(job.StartedAt);

        // Another tenant cannot see the cycle.
        using (var other = await TenancySupport.RegisterAsync(factory))
        {
            using var r = await other.Client.GetAsync($"/api/cycles/{dto.Id}");
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        await using var host = await WorkerHost.StartAsync(
            factory, Fast, site => site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard());
        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, dto.Id, TimeSpan.FromMinutes(3));
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        await WaitAsync(async () => await CycleSupport.JobOfAsync(factory, dto.Id), j => j.State == BackgroundJobState.Succeeded,
            TimeSpan.FromSeconds(30), "job Succeeded");
    }

    // ---------- scratch DB: no browser needed ----------

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task JF28_TC01b_ResumeAtLoad_ChecksLoadAgain_NoCv_FailsNoProfile_JobSucceeds()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (c, j) = await SeedKilledAsync(scratch, tenant, posting, CycleStage.Load);

        using var host = await StartWorkerAsync(scratch.ConnectionString);
        var (cycle, job) = await WaitJobFinishedAsync(scratch, c, j);

        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.NotNull(job.CompletedAt);
        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.Equal(CycleReason.NoProfile, cycle.Reason);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task JF28_TC03_TC12_CycleStoredRunningAtRecord_CannotResume_FailsUnexpected_JobFailed()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var (c, j) = await SeedKilledAsync(scratch, tenant, posting, CycleStage.Record);

        using var host = await StartWorkerAsync(scratch.ConnectionString);
        var (cycle, job) = await WaitJobFinishedAsync(scratch, c, j);

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.Equal(CycleReason.Unexpected, cycle.Reason);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task JF28_TC05_FinishedCycleWithRunningJob_LeftUnchanged_JobSucceeds()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var created = DateTimeOffset.UtcNow.AddMinutes(-5);
        var cycle = Cycle.Queue(posting, created);
        cycle.Start(created.AddSeconds(1));
        cycle.Fail(CycleReason.Unexpected, created.AddSeconds(2));
        var job = CycleJob.For(cycle.Id, created);
        job.Start(created.AddSeconds(1));
        await using (var db = scratch.Db(tenant))
        {
            db.AddRange(cycle, job);
            await db.SaveChangesAsync();
        }

        using var host = await StartWorkerAsync(scratch.ConnectionString);
        var (after, jobAfter) = await WaitJobFinishedAsync(scratch, cycle.Id, job.Id);

        Assert.Equal(BackgroundJobState.Succeeded, jobAfter.State);
        Assert.Equal(CycleStatus.Failed, after.Status);
        Assert.Equal(CycleReason.Unexpected, after.Reason);
        Assert.Equal(cycle.CompletedAt, after.CompletedAt);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task JF28_TC07_TC15_Requeue_KeepsCreatedAt_AndCoversAllTenants()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var a = await NewTenantAsync(scratch);
        var b = await NewTenantAsync(scratch);
        var pa = await NewPostingAsync(scratch, a);
        var pb = await NewPostingAsync(scratch, b);
        var oldCreated = DateTimeOffset.UtcNow.AddHours(-1);
        var (ca, ja) = await SeedKilledAsync(scratch, a, pa, CycleStage.Apply, oldCreated);
        var (cb, jb) = await SeedKilledAsync(scratch, b, pb, CycleStage.Load, oldCreated.AddMinutes(1));

        await using var scope = new ServiceCollection().BuildServiceProvider().CreateAsyncScope();
        await using var db = scratch.Db(null);
        var repoType = typeof(JobsFinder.Infrastructure.DependencyInjection).Assembly.GetType(
            "JobsFinder.Infrastructure.Persistence.Repositories.BackgroundJobRepository")!;
        var repo = (JobsFinder.Application.BackgroundJobs.IBackgroundJobRepository)Activator.CreateInstance(repoType, db)!;
        var requeued = await repo.RequeueRunningAsync(CancellationToken.None);

        Assert.Equal(2, requeued);
        var (_, jobA) = await ReadAsync(scratch, ca, ja);
        var (_, jobB) = await ReadAsync(scratch, cb, jb);
        Assert.Equal(BackgroundJobState.Queued, jobA.State);
        Assert.Equal(BackgroundJobState.Queued, jobB.State);
        Assert.Equal(oldCreated, jobA.CreatedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(oldCreated, jobA.CreatedAt - TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        Assert.True(jobA.CreatedAt < jobB.CreatedAt);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task JF28_TC11_JobWithoutTenant_FailsPermanently_NeverResumed()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        // FK on TenantId would stop a tenant-less row existing at all; remove it in the scratch DB only.
        await scratch.ExecuteAsync("ALTER TABLE background_jobs DROP CONSTRAINT \"FK_background_jobs_tenants_TenantId\"");
        var jobId = Guid.NewGuid();
        await scratch.ExecuteAsync(
            $"INSERT INTO background_jobs (\"Id\",\"TenantId\",\"Type\",\"Payload\",\"State\",\"CreatedAt\") VALUES ('{jobId}','{Guid.Empty}','Cycle','{{\"cycleId\":\"{Guid.NewGuid()}\"}}','Queued', now())");

        using (var host = await StartWorkerAsync(scratch.ConnectionString))
        {
            await WaitAsync(
                () => scratch.ScalarAsync<string>($"SELECT \"State\" FROM background_jobs WHERE \"Id\"='{jobId}'"),
                s => s == "Failed", TimeSpan.FromSeconds(30), "job Failed");
        }

        // A new worker start must not resume it.
        using (var host = await StartWorkerAsync(scratch.ConnectionString))
        {
            await Task.Delay(1500);
            Assert.Equal("Failed", await scratch.ScalarAsync<string>($"SELECT \"State\" FROM background_jobs WHERE \"Id\"='{jobId}'"));
        }
    }

    [Fact]
    [Trait("REQ", "F1.3")]
    public async Task JF28_TC16_MalformedPayload_FailsJob_WorkerKeepsGoing()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var bad = BackgroundJob.Enqueue(BackgroundJobType.Cycle, "{}", DateTimeOffset.UtcNow.AddMinutes(-2));
        await using (var db = scratch.Db(tenant))
        {
            db.Add(bad);
            await db.SaveChangesAsync();
        }

        var (c, j) = await SeedKilledAsync(scratch, tenant, posting, CycleStage.Load, DateTimeOffset.UtcNow.AddMinutes(-1));
        using var host = await StartWorkerAsync(scratch.ConnectionString);
        var (cycle, job) = await WaitJobFinishedAsync(scratch, c, j);

        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Equal("Failed", await scratch.ScalarAsync<string>($"SELECT \"State\" FROM background_jobs WHERE \"Id\"='{bad.Id}'"));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task JF28_TC13_TwoTenants_EachJobRunsInOwnTenant_AndFilteredViewSeesOnlyOwnJobs()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var a = await NewTenantAsync(scratch);
        var b = await NewTenantAsync(scratch);
        var pa = await NewPostingAsync(scratch, a);
        var pb = await NewPostingAsync(scratch, b);
        var (ca, ja) = await SeedKilledAsync(scratch, a, pa, CycleStage.Load, DateTimeOffset.UtcNow.AddMinutes(-3));
        var (cb, jb) = await SeedKilledAsync(scratch, b, pb, CycleStage.Load, DateTimeOffset.UtcNow.AddMinutes(-2));

        await using (var viewA = scratch.Db(a))
        {
            var seen = await viewA.BackgroundJobs.Select(j => j.Id).ToListAsync();
            Assert.Contains(ja, seen);
            Assert.DoesNotContain(jb, seen);
        }

        using var host = await StartWorkerAsync(scratch.ConnectionString);
        var (cycleA, jobA) = await WaitJobFinishedAsync(scratch, ca, ja);
        var (cycleB, jobB) = await WaitJobFinishedAsync(scratch, cb, jb);

        // Ran under its own tenant: the cycle was found (a wrong tenant would leave it Running and the job Succeeded).
        Assert.Equal(CycleReason.NoProfile, cycleA.Reason);
        Assert.Equal(CycleReason.NoProfile, cycleB.Reason);
        Assert.Equal(a, cycleA.TenantId);
        Assert.Equal(b, cycleB.TenantId);
        Assert.Equal(BackgroundJobState.Succeeded, jobA.State);
        Assert.Equal(BackgroundJobState.Succeeded, jobB.State);
    }

    [Fact]
    [Trait("REQ", "F1.3 NFR")]
    public async Task JF28_TC14_EnqueueToStart_P95_Under5Seconds_WhenIdle()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        using var host = await StartWorkerAsync(scratch.ConnectionString, new CycleWorkerSettings()); // production defaults
        await Task.Delay(1500);

        var latencies = new List<TimeSpan>();
        var rnd = new Random(28);
        for (var i = 0; i < 20; i++)
        {
            var cycle = Cycle.Queue(posting, DateTimeOffset.UtcNow);
            var job = CycleJob.For(cycle.Id, DateTimeOffset.UtcNow);
            await using (var db = scratch.Db(tenant))
            {
                db.AddRange(cycle, job);
                await db.SaveChangesAsync();
            }

            var started = await WaitAsync(
                async () => (await ReadAsync(scratch, cycle.Id, job.Id)).Job,
                x => x.StartedAt is not null, TimeSpan.FromSeconds(20), "job claimed");
            latencies.Add(started.StartedAt!.Value - started.CreatedAt);
            await Task.Delay(rnd.Next(100, 600));
        }

        latencies.Sort();
        var p95 = latencies[(int)Math.Ceiling(0.95 * latencies.Count) - 1];
        Assert.True(p95 < TimeSpan.FromSeconds(5), $"p95 enqueue-to-start was {p95}; all: {string.Join(", ", latencies.Select(l => l.TotalMilliseconds))}");
    }

    [Fact]
    [Trait("REQ", "F1.3 edge")]
    public async Task JF28_TC10_DatabaseOutage_DefersJob_NothingLost_ResumesWhenBack()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var tenant = await NewTenantAsync(scratch);
        var posting = await NewPostingAsync(scratch, tenant);
        var seedStart = DateTimeOffset.UtcNow.AddMinutes(-5);
        var (c, j) = await SeedKilledAsync(scratch, tenant, posting, CycleStage.Load, seedStart);

        var real = new NpgsqlConnectionStringBuilder(scratch.ConnectionString);
        await using var proxy = new OutageProxy(real.Host!, real.Port, TimeSpan.FromMilliseconds(200));
        proxy.Start();
        var viaProxy = new NpgsqlConnectionStringBuilder(scratch.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = proxy.ProxyPort,
        }.ConnectionString;

        using var host = await StartWorkerAsync(viaProxy);

        // Wait until the worker has claimed the job again (StartedAt moves on), then pull the plug mid-job.
        var claimed = await WaitAsync(
            async () => (await ReadAsync(scratch, c, j)).Job,
            x => x.State == BackgroundJobState.Running && x.StartedAt > seedStart.AddMinutes(1),
            TimeSpan.FromSeconds(30), "job re-claimed by worker");
        Assert.Equal(BackgroundJobState.Running, claimed.State);
        proxy.Sever();

        await Task.Delay(2500); // worker is backing off
        var during = await ReadAsync(scratch, c, j);
        Assert.NotEqual(BackgroundJobState.Failed, during.Job.State);
        Assert.NotEqual(CycleReason.Unexpected, during.Cycle.Reason);

        proxy.Start();
        var (cycle, job) = await WaitJobFinishedAsync(scratch, c, j);

        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.Equal(CycleReason.NoProfile, cycle.Reason); // finished by the resumed run, not failed by the outage
    }

    // ---------- migration ----------

    [Fact]
    [Trait("REQ", "F1.3")]
    public async Task JF28_TC08_BackgroundJobsTable_HasColumnsIndexAndTenantForeignKey()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory);
        var cols = new HashSet<string>();
        await using (var conn = new NpgsqlConnection(scratch.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT column_name FROM information_schema.columns WHERE table_name='background_jobs'", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                cols.Add(r.GetString(0));
            }
        }

        Assert.Superset(new HashSet<string> { "Id", "TenantId", "Type", "Payload", "State", "CreatedAt", "StartedAt", "CompletedAt" }, cols);
        Assert.Equal(1L, await scratch.ScalarAsync<long>("SELECT count(*) FROM pg_indexes WHERE tablename='background_jobs' AND indexdef ILIKE '%(\"State\", \"CreatedAt\")%'"));
        Assert.Equal(1L, await scratch.ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conname='FK_background_jobs_tenants_TenantId'"));
        Assert.Equal("jsonb", await scratch.ScalarAsync<string>("SELECT data_type FROM information_schema.columns WHERE table_name='background_jobs' AND column_name='Payload'"));
    }

    [Fact]
    [Trait("REQ", "F1.3")]
    public async Task JF28_TC09_MigrationBackfill_QueuedAndRunningCyclesGetOneQueuedJob_FinishedNone()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(factory, migrate: false);
        await using (var db = scratch.Db(null))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261213200831_AddTenantIdToTenantData");
        }

        var tenant = Guid.NewGuid();
        var posting = Guid.NewGuid();
        var ids = new Dictionary<string, Guid>();
        foreach (var status in new[] { "Queued", "Running", "Prepared", "NeedsYou", "Failed" })
        {
            ids[status] = Guid.NewGuid();
        }

        var sb = new List<string>();
        sb.Add("SET session_replication_role = replica;");
        sb.Add($"INSERT INTO tenants (\"Id\",\"CreatedAt\") VALUES ('{tenant}', now());");
        foreach (var (status, id) in ids)
        {
            var stage = status switch { "Queued" => "Queued", "Running" => "Apply", _ => "Record" };
            var done = status is "Queued" or "Running" ? "NULL" : "now()";
            sb.Add($"INSERT INTO cycles (\"Id\",\"TenantId\",\"JobPostingId\",\"Mode\",\"Status\",\"Stage\",\"CreatedAt\",\"CompletedAt\") VALUES ('{id}','{tenant}','{posting}','DryRun','{status}','{stage}', now() - interval '1 hour', {done});");
        }

        await scratch.ExecuteAsync(string.Concat(sb));

        await using (var db = scratch.Db(null))
        {
            await db.Database.MigrateAsync();
        }

        foreach (var (status, id) in ids)
        {
            var count = await scratch.ScalarAsync<long>($"SELECT count(*) FROM background_jobs WHERE \"Payload\"->>'cycleId' = '{id}'");
            if (status is "Queued" or "Running")
            {
                Assert.Equal(1L, count);
                Assert.Equal("Queued", await scratch.ScalarAsync<string>($"SELECT \"State\" FROM background_jobs WHERE \"Payload\"->>'cycleId' = '{id}'"));
                Assert.Equal(tenant, await scratch.ScalarAsync<Guid>($"SELECT \"TenantId\" FROM background_jobs WHERE \"Payload\"->>'cycleId' = '{id}'"));
                Assert.Equal("Cycle", await scratch.ScalarAsync<string>($"SELECT \"Type\" FROM background_jobs WHERE \"Payload\"->>'cycleId' = '{id}'"));
            }
            else
            {
                Assert.Equal(0L, count);
            }
        }

        Assert.Equal(2L, await scratch.ScalarAsync<long>("SELECT count(*) FROM background_jobs"));
    }
}
