using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace JobsFinder.IntegrationTests.QA.JF34;

/// <summary>
/// Independent QA of JF-34 (F1.4-AC3): the Phase 0 DryRun still works with the worker composed by
/// AddDryRunWorker, next to the real Api, database and Chromium, against local fixture pages only.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class DryRunRegressionQaTests(ApiFactory factory)
{
    private static readonly CycleWorkerSettings Poll = new() { PollInterval = TimeSpan.FromMilliseconds(100) };
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);

    private async Task<Guid> SeedPostingAsync(string applyUrl)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = TimeProvider.System.GetUtcNow();
        var document = CvDocument.Create(@"C:\fakepath\qa-cv.pdf", CvFormat.Pdf, ApplyHost.CvBytes, now);
        db.Add(document);
        db.Add(CandidateProfile.CreateFromParse(document.Id, ApplyHost.Profile.ToDomain(), now));

        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", key, "Acme", $"QA34 {key}", null, false, $"Description {key}", applyUrl, null, now);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    private async Task<Guid> SeedFormAsync(WorkerHost host, string html)
    {
        host.Site.Pages[ApplyHost.JobPath] = html;
        return await SeedPostingAsync(FixtureSite.Host + ApplyHost.JobPath);
    }

    private static async Task<Guid> QueueAsync(HttpClient client, Guid postingId)
    {
        using var response = await CycleSupport.RunAsync(client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        Assert.Equal($"/api/cycles/{dto.Id}", response.Headers.Location!.OriginalString);
        return dto.Id;
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC01_TC02_TC03_GreenhouseForm_Prepared_WithJpegScreenshot_NothingSubmitted()
    {
        await using var host = await WorkerHost.StartAsync(factory, Poll);
        var client = factory.CreateClient();
        var id = await QueueAsync(client, await SeedFormAsync(host, FixturePages.NewBoard()));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Null(cycle.Reason);
        Assert.NotEmpty(cycle.ScreenshotSteps);
        foreach (var step in cycle.ScreenshotSteps)
        {
            using var shot = await client.GetAsync($"/api/cycles/{id}/screenshots/{step}");
            Assert.Equal(HttpStatusCode.OK, shot.StatusCode);
            Assert.Equal("image/jpeg", shot.Content.Headers.ContentType!.MediaType);
            Assert.True(shot.Headers.CacheControl!.NoStore);
            var bytes = await shot.Content.ReadAsByteArrayAsync();
            Assert.Equal([0xFF, 0xD8, 0xFF], bytes[..3]);
        }

        Assert.DoesNotContain(host.Site.Hits, h => h.Method is not ("GET" or "HEAD" or "WEBSOCKET"));
        using var raw = await client.GetAsync($"/api/cycles/{id}");
        Assert.DoesNotContain("Submitted", await raw.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC04_CaptchaPage_NeedsYouWithReason()
    {
        await using var host = await WorkerHost.StartAsync(factory, Poll);
        var client = factory.CreateClient();
        var page = FixturePages.NewBoard(extraFields: """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>""");
        var id = await QueueAsync(client, await SeedFormAsync(host, page));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.NeedsYou, cycle.Status);
        Assert.Equal(CycleReason.Captcha, cycle.Reason);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC05_UnknownPosting_Returns404()
    {
        await using var host = await WorkerHost.StartAsync(factory, Poll);
        await SeedFormAsync(host, FixturePages.NewBoard()); // makes a CV active
        var client = factory.CreateClient();

        using var response = await CycleSupport.RunAsync(client, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [Trait("REQ", "F1.4-AC3")]
    [InlineData("{}", "application/json", 400)]
    [InlineData("{\"jobPostingId\":\"00000000-0000-0000-0000-000000000000\"}", "application/json", 400)]
    [InlineData("{\"jobPostingId\":\"00000000-0000-0000-0000-000000000000\"}", "text/plain", 415)]
    public async Task JF34_TC06_BadRequests_AreClientErrors(string body, string contentType, int expected)
    {
        var client = factory.CreateClient();
        using var content = new StringContent(body);
        content.Headers.ContentType = new(contentType);

        using var response = await client.PostAsync("/api/cycles/run", content);

        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC07_UnknownIds_Return404_NoLeak()
    {
        var client = factory.CreateClient();

        using var cycle = await client.GetAsync($"/api/cycles/{Guid.NewGuid()}");
        using var shot = await client.GetAsync($"/api/cycles/{Guid.NewGuid()}/screenshots/1");

        Assert.Equal(HttpStatusCode.NotFound, cycle.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, shot.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC08_NoWorker_CycleStaysQueued()
    {
        var client = factory.CreateClient();
        var postingId = await SeedPostingAsync(FixtureSite.Host + ApplyHost.JobPath);
        var id = await QueueAsync(client, postingId);

        await Task.Delay(1500);

        Assert.Equal(CycleStatus.Queued, (await CycleSupport.GetAsync(client, id)).Status);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.Where(c => c.Id == id).ExecuteDeleteAsync();
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC09_TwoQueuedCycles_BothPrepared_OneAtATime_OldestFirst()
    {
        var client = factory.CreateClient();
        var postingA = await SeedPostingAsync(FixtureSite.Host + ApplyHost.JobPath);
        var postingB = await SeedPostingAsync(FixtureSite.Host + ApplyHost.JobPath);
        var first = await QueueAsync(client, postingA);
        await Task.Delay(50);
        var second = await QueueAsync(client, postingB);

        await using var host = await WorkerHost.StartAsync(factory, Poll);
        host.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        var a = await CycleSupport.WaitUntilFinishedAsync(client, first, ThreeMinutes);
        var b = await CycleSupport.WaitUntilFinishedAsync(client, second, ThreeMinutes);

        Assert.Equal(CycleStatus.Prepared, a.Status);
        Assert.Equal(CycleStatus.Prepared, b.Status);
        Assert.True(a.StartedAt <= b.StartedAt);
        Assert.True(a.CompletedAt <= b.StartedAt);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    [Trait("REQ", "F1.3-AC1")]
    public async Task JF34_TC10_CycleLeftRunningByACrash_ResumedToAnOutcomeWhenWorkerStarts()
    {
        // F1.3 replaced the F0.4 edge case: a crash leaves the cycle and its job running, and the next worker resumes it
        // instead of failing it as Interrupted.
        var now = TimeProvider.System.GetUtcNow();
        Guid id;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var key = Guid.NewGuid().ToString("N");
            var posting = JobPosting.Create("test", key, "Acme", $"QA34 {key}", null, false, $"d {key}", $"https://example.com/jobs/{key}", null, now);
            var cycle = Cycle.Queue(posting.Id, now);
            cycle.Start(now);
            var job = CycleJob.For(cycle.Id, now);
            job.Start(now);
            db.Add(posting);
            db.Add(cycle);
            db.Add(job);
            id = cycle.Id;
            await db.SaveChangesAsync();
        }

        await using var host = await WorkerHost.StartAsync(factory, Poll);
        var done = await CycleSupport.WaitUntilFinishedAsync(factory.CreateClient(), id, TimeSpan.FromSeconds(30));

        Assert.NotEqual(CycleReason.Interrupted, done.Reason);
        Assert.NotNull(done.CompletedAt);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task JF34_TC11_WorkerComposition_RegistersCycleWorkerAndUseCases()
    {
        var builder = WorkerHost.CreateBuilder(factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!);
        builder.Services.AddDryRunWorker(builder.Configuration, Poll);
        using var host = builder.Build(); // Development: the container is validated on build

        Assert.Contains(host.Services.GetServices<IHostedService>(), s => s.GetType().Name == "CycleWorker");
        await using var scope = host.Services.CreateAsyncScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RunCycleHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ICycleRepository>());
    }
}
