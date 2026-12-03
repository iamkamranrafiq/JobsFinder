using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.BrowserAutomation;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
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
        await using var host = await HangingHostAsync(site);
        var client = host.CreateClient();
        var postingId = await host.SeedAsync(FixtureSite.Host + "/hang");
        var stopwatch = Stopwatch.StartNew();

        var id = await RunAsync(client, postingId);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"POST took {stopwatch.Elapsed}.");
        var cycle = await WaitForAsync(client, id, c => c is { Status: CycleStatus.Running, Stage: CycleStage.Apply });
        Assert.NotNull(cycle.StartedAt);
        Assert.Null(cycle.CompletedAt);
    }

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    public async Task WorkerStops_DuringARun_CycleIsFailedInterrupted_F0_4_EDGE()
    {
        Guid id;
        await using var site = await FixtureSite.StartAsync();
        await using (var host = await HangingHostAsync(site))
        {
            var client = host.CreateClient();
            id = await RunAsync(client, await host.SeedAsync(FixtureSite.Host + "/hang"));
            await WaitForAsync(client, id, c => c is { Status: CycleStatus.Running, Stage: CycleStage.Apply });
        }

        var stored = await StoredAsync(id);
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Interrupted), (stored.Status, stored.Reason));
        Assert.NotNull(stored.CompletedAt);
    }

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    public async Task WorkerStarts_WithACycleStillRunning_MarksItFailedInterrupted_F0_4_EDGE()
    {
        // As a crash leaves it: running, with nobody running it.
        var now = TimeProvider.System.GetUtcNow();
        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", key, "Acme", $"Engineer {key}", null, false, $"Description {key}", $"https://example.com/jobs/{key}", null, now);
        var crashed = Cycle.Queue(posting.Id, now);
        crashed.Start(now);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(posting);
            db.Add(crashed);
            await db.SaveChangesAsync();
        }

        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var cycle = await WaitForAsync(host.CreateClient(), crashed.Id, c => c.Status != CycleStatus.Running);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Interrupted), (cycle.Status, cycle.Reason));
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
