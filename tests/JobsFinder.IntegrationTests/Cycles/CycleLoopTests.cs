using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.BrowserAutomation;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cycles;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// The whole loop (F0.4): POST, the worker as the worker host composes it, the real applier in Chromium, GET and the
/// screenshot. Local fixture pages only, served by <see cref="FixtureSite"/> under the Greenhouse host names; no real site
/// is visited. ApplyHost checks on dispose that nothing was submitted or sent.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CycleLoopTests(ApiFactory factory)
{
    private const string UnknownQuestion = "How many llamas can you juggle?*";

    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly CycleWorkerSettings Worker = new() { PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task PostRun_GreenhouseForm_GetShowsPreparedAndTheScreenshotWithin3Min_F0_4_AC1()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var postingId = await SeedAsync(host, FixturePages.NewBoard());
        var stopwatch = Stopwatch.StartNew();

        var id = await RunAsync(client, postingId);
        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.True(stopwatch.Elapsed < ThreeMinutes, $"Took {stopwatch.Elapsed}.");
        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.NotNull(cycle.ApplyRunId);
        Assert.NotNull(cycle.CompletedAt);
        Assert.Contains(cycle.Fields, f => f is { Label: "Email*", Outcome: ApplyFieldOutcome.Filled, Evidence: "contact.email" });

        var step = Assert.Single(cycle.ScreenshotSteps);
        using var screenshot = await client.GetAsync($"/api/cycles/{id}/screenshots/{step}");
        Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
        Assert.Equal("image/jpeg", screenshot.Content.Headers.ContentType!.MediaType);
        Assert.True(screenshot.Headers.CacheControl!.NoStore);
        Assert.Equal("nosniff", screenshot.Headers.GetValues("X-Content-Type-Options").Single());
        var jpeg = await screenshot.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xFF, 0xD8], jpeg[..2]);

        // The cycle and its run are the same outcome.
        var run = await host.StoredAsync(cycle.ApplyRunId.Value);
        Assert.Equal((ApplyRunStatus.Prepared, postingId), (run!.Status, run.JobPostingId));
    }

    [Fact]
    [Trait("REQ", "F0.4-AC2")]
    public async Task PostRun_CaptchaOnThePage_GetShowsNeedsYouCaptcha_F0_4_AC2()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var postingId = await SeedAsync(host, FixturePages.NewBoard(
            """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>"""));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, await RunAsync(client, postingId), ThreeMinutes);

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReason.Captcha), (cycle.Status, cycle.Reason));
        Assert.Single(cycle.ScreenshotSteps);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC2")]
    public async Task PostRun_RequiredQuestionWithoutAnswer_GetShowsNeedsYouUnknownField_F0_4_AC2()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var postingId = await SeedAsync(host, FixturePages.NewBoard(
            $"""<div><label for="q">{UnknownQuestion}</label><input id="q" required></div>"""));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, await RunAsync(client, postingId), ThreeMinutes);

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReason.UnknownField), (cycle.Status, cycle.Reason));
        Assert.Contains(cycle.Fields, f => f is { Label: UnknownQuestion, Outcome: ApplyFieldOutcome.NeedsHuman, Required: true });
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task PostRun_PageStillLoading_Returns202AtOnceWhileTheWorkerRuns_F0_4_BR1()
    {
        await using var site = await FixtureSite.StartAsync();
        Guid id = default;
        try
        {
            await using var host = await HangingHostAsync(site);
            var client = host.CreateClient();
            var postingId = await host.SeedAsync(FixtureSite.Host + "/hang");
            var stopwatch = Stopwatch.StartNew();

            id = await RunAsync(client, postingId);

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"POST took {stopwatch.Elapsed}.");
            var cycle = await WaitForAsync(client, id, c => c is { Status: CycleStatus.Running, Stage: CycleStage.Apply });
            Assert.NotNull(cycle.StartedAt);
            Assert.Null(cycle.CompletedAt);
        }
        finally
        {
            // The page never answers, so this cycle is left running on purpose; no later test's worker may resume it.
            if (id != default)
            {
                await CycleSupport.CloseJobAsync(factory, id);
            }
        }
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    [Trait("REQ", "F1.3-BR3")]
    [Trait("REQ", "F1.3-BR2")]
    public async Task WorkerStops_DuringApply_NextWorkerResumesApplyAndCompletes_F1_3_AC1()
    {
        await using var site = await FixtureSite.StartAsync();
        site.Hanging[ApplyHost.JobPath] = true;
        Guid id;
        await using (var host = await HangingHostAsync(site))
        {
            var client = host.CreateClient();
            id = await RunAsync(client, await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath));
            await WaitForAsync(client, id, c => c is { Status: CycleStatus.Running, Stage: CycleStage.Apply });
        }

        // The stop stored nothing more on the cycle (no Failed(Interrupted)): Load completed, Apply did not. The job is back
        // in the queue and the stop did not cost it its attempt (F1.3-BR2, JF-29: before it, the job stayed Running).
        var stopped = await StoredAsync(id);
        Assert.Equal((CycleStatus.Running, CycleStage.Apply, (CycleReason?)null), (stopped.Status, stopped.Stage, stopped.Reason));
        Assert.Null(stopped.CompletedAt);
        var released = await CycleSupport.JobOfAsync(factory, id);
        Assert.Equal((BackgroundJobState.Queued, 0), (released.State, released.Attempts));

        // The worker restarts, and this time the page answers.
        site.Hanging.TryRemove(ApplyHost.JobPath, out _);
        site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        await using (var host = await HangingHostAsync(site))
        {
            var cycle = await CycleSupport.WaitUntilFinishedAsync(host.CreateClient(), id, ThreeMinutes);

            Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
            Assert.Equal(stopped.StartedAt, cycle.StartedAt);
            Assert.NotNull(cycle.ApplyRunId);
            Assert.Single(cycle.ScreenshotSteps);
        }

        Assert.Equal(BackgroundJobState.Succeeded, (await CycleSupport.JobOfAsync(factory, id)).State);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    [Trait("REQ", "F1.3-BR3")]
    public async Task WorkerStarts_AfterAKillDuringLoad_ResumesFromLoadAndCompletes_F1_3_AC1()
    {
        Guid postingId;
        await using (var seeding = await ApplyHost.StartAsync(factory))
        {
            postingId = await seeding.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
        }

        var (cycleId, jobId, startedAt) = await CycleSupport.SeedKilledMidStageAsync(factory, postingId, CycleStage.Load);

        // A new worker, with the page in place before it starts and puts the job back.
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        host.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        var cycle = await CycleSupport.WaitUntilFinishedAsync(host.CreateClient(), cycleId, ThreeMinutes);

        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.Equal(startedAt, cycle.StartedAt);
        Assert.NotNull(cycle.ApplyRunId);
        var job = await CycleSupport.JobOfAsync(factory, cycleId);
        Assert.Equal((jobId, BackgroundJobState.Succeeded), (job.Id, job.State));
    }

    /// <summary>
    /// A host whose browser reaches a separate site, where "/hang" never answers, with a load timeout that outlasts the
    /// test. The site must outlive the host.
    /// </summary>
    private async Task<ApplyHost> HangingHostAsync(FixtureSite site) =>
        await ApplyHost.StartAsync(factory, browser: new BrowserSettings
        {
            AcceptAnyCertificate = true,
            LoadTimeout = TimeSpan.FromSeconds(60),
            Dial = site.DialAsync,
        }, cycles: Worker);

    private static async Task<Guid> SeedAsync(ApplyHost host, string html)
    {
        host.Site.Pages[ApplyHost.JobPath] = html;
        return await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
    }

    private static async Task<Guid> RunAsync(HttpClient client, Guid postingId)
    {
        using var response = await CycleSupport.RunAsync(client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
    }

    private static async Task<CycleDto> WaitForAsync(HttpClient client, Guid id, Func<CycleDto, bool> condition)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var cycle = await CycleSupport.GetAsync(client, id);
            if (condition(cycle))
            {
                return cycle;
            }

            Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30), $"Cycle is {cycle.Status} at {cycle.Stage}.");
            await Task.Delay(100);
        }
    }

    private async Task<Cycle> StoredAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.AsNoTracking().SingleAsync(c => c.Id == id);
    }
}
