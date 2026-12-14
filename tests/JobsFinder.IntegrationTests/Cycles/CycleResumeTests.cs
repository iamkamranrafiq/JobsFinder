using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cycles;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// F1.3: a cycle survives a worker that is killed, and an idle worker starts new work quickly. The real API, database,
/// worker and Chromium, against local fixture pages only. A kill writes nothing, so the state it leaves is stored directly
/// (<see cref="CycleSupport.SeedKilledMidStageAsync"/>) before the next worker starts.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CycleResumeTests(ApiFactory factory)
{
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly CycleWorkerSettings Worker = new() { PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    [Trait("REQ", "F1.3-BR3")]
    public async Task WorkerStarts_AfterAKillDuringApply_ResumesFromApplyAndCompletes_F1_3_AC1()
    {
        Guid postingId;
        await using (var seeding = await ApplyHost.StartAsync(factory))
        {
            postingId = await seeding.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
        }

        var (cycleId, jobId, startedAt) = await CycleSupport.SeedKilledMidStageAsync(factory, postingId, CycleStage.Apply);

        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        host.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        var cycle = await CycleSupport.WaitUntilFinishedAsync(host.CreateClient(), cycleId, ThreeMinutes);

        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.Equal(startedAt, cycle.StartedAt);
        Assert.NotNull(cycle.CompletedAt);

        // Apply ran once more, from its start: the form was opened and exactly one run is stored for the posting.
        Assert.Contains(host.Site.Hits, h => h.Path == ApplyHost.JobPath);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var runs = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApplyRuns
                .AsNoTracking().Where(r => r.JobPostingId == postingId).Select(r => r.Id).ToListAsync();
            Assert.Equal([cycle.ApplyRunId!.Value], runs);
        }

        var job = await CycleSupport.JobOfAsync(factory, cycleId);
        Assert.Equal((jobId, BackgroundJobState.Succeeded), (job.Id, job.State));
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    [Trait("REQ", "F1.3-NFR")]
    public async Task Idle_EnqueueToStart_P95Under5Seconds_F1_3_NFR()
    {
        // The production poll interval. A posting outside Greenhouse ends each cycle as UrlNotAllowed without a browser,
        // so the worker is idle again by the time the next cycle is queued.
        await using var host = await ApplyHost.StartAsync(factory, cycles: new CycleWorkerSettings());
        var postingId = await host.SeedAsync($"https://example.com/jobs/{Guid.NewGuid():N}");
        var client = host.CreateClient();

        // Work other tests left queued in the shared database runs first; measure only once this worker is idle.
        await CycleSupport.WaitUntilFinishedAsync(client, await QueueAsync(client, postingId), ThreeMinutes);

        var waits = new List<TimeSpan>();
        for (var i = 0; i < 20; i++)
        {
            var cycle = await CycleSupport.WaitUntilFinishedAsync(client, await QueueAsync(client, postingId), TimeSpan.FromSeconds(30));
            Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.UrlNotAllowed), (cycle.Status, cycle.Reason));
            waits.Add(cycle.StartedAt!.Value - cycle.CreatedAt);
        }

        // Nearest rank: the 19th of 20 sorted values.
        var p95 = waits.Order().ElementAt(18);
        Assert.True(p95 < TimeSpan.FromSeconds(5), $"Enqueue-to-start p95 was {p95} ({string.Join(", ", waits)}).");
    }

    private static async Task<Guid> QueueAsync(HttpClient client, Guid postingId)
    {
        using var response = await CycleSupport.RunAsync(client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
    }
}
