using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.IntegrationTests.Cycles;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.QA.JF12;

/// <summary>
/// Independent QA of JF-12 (F0.4). The real Api, database, worker and Chromium, against local fixture pages only
/// (FixtureSite dials every connection to loopback). Judged from the ticket and F0.4 doc, not from the developer's tests.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class CycleQaTests(ApiFactory factory)
{
    private static readonly CycleWorkerSettings Worker = new() { PollInterval = TimeSpan.FromMilliseconds(100) };
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<Guid> QueueAsync(HttpClient client, Guid postingId)
    {
        using var response = await CycleSupport.RunAsync(client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
    }

    private static async Task<Guid> SeedFormAsync(ApplyHost host, string html)
    {
        host.Site.Pages[ApplyHost.JobPath] = html;
        return await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
    }

    private async Task DeleteCycleAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.Where(c => c.Id == id).ExecuteDeleteAsync();
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task JF12_TC01_NoWorker_PostReturns202QuicklyWithLocation_AndCycleStaysQueued()
    {
        await using var host = await ApplyHost.StartAsync(factory); // no worker
        var client = host.CreateClient();
        var postingId = await SeedFormAsync(host, FixturePages.NewBoard());

        var sw = Stopwatch.StartNew();
        using var response = await CycleSupport.RunAsync(client, postingId);
        sw.Stop();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"POST took {sw.Elapsed}");
        var dto = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        Assert.Equal($"/api/cycles/{dto.Id}", response.Headers.Location!.OriginalString);
        Assert.Equal(CycleStatus.Queued, dto.Status);
        Assert.Null(dto.Reason);
        Assert.Empty(dto.ScreenshotSteps);

        await Task.Delay(1500);
        Assert.Equal(CycleStatus.Queued, (await CycleSupport.GetAsync(client, dto.Id)).Status);
        Assert.Empty(host.Site.Hits); // nobody opened a browser: the Api cannot
        await DeleteCycleAsync(dto.Id);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task JF12_TC02_TC03_GreenhouseForm_PreparedWithJpegScreenshot_NothingSubmitted()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var postingId = await SeedFormAsync(host, FixturePages.NewBoard());

        var id = await QueueAsync(client, postingId);
        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Null(cycle.Reason);
        Assert.NotNull(cycle.ApplyRunId);
        Assert.NotEmpty(cycle.ScreenshotSteps);
        foreach (var step in cycle.ScreenshotSteps)
        {
            using var shot = await client.GetAsync($"/api/cycles/{id}/screenshots/{step}");
            Assert.Equal(HttpStatusCode.OK, shot.StatusCode);
            Assert.Equal("image/jpeg", shot.Content.Headers.ContentType!.MediaType);
            Assert.True(shot.Headers.CacheControl!.NoStore);
            var bytes = await shot.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length > 2000, $"Screenshot is only {bytes.Length} bytes");
            Assert.Equal([0xFF, 0xD8, 0xFF], bytes[..3]);
            Assert.Equal([0xFF, 0xD9], bytes[^2..]);
        }

        // The form was only read: the fixture saw no non-GET request (ApplyHost also asserts this on dispose).
        Assert.DoesNotContain(host.Site.Hits, h => h.Method != "GET" && h.Method != "HEAD" && h.Method != "WEBSOCKET");

        // BR2 on the wire.
        using var raw = await client.GetAsync($"/api/cycles/{id}");
        var text = await raw.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"Prepared\"", text);
        Assert.DoesNotContain("Submitted", text);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task JF12_TC17_FinishedCycle_GetIsStableAcrossPolls()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var id = await QueueAsync(client, await SeedFormAsync(host, FixturePages.NewBoard()));
        var first = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        await Task.Delay(1500);
        var later = await CycleSupport.GetAsync(client, id);

        Assert.Equal((first.Status, first.Stage, first.Reason, first.CompletedAt, first.ApplyRunId),
            (later.Status, later.Stage, later.Reason, later.CompletedAt, later.ApplyRunId));
    }

    [Fact]
    [Trait("REQ", "F0.4-AC2")]
    public async Task JF12_TC04_CaptchaOnPage_NeedsYouWithCaptchaReason()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var page = FixturePages.NewBoard(extraFields: """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>""");
        var id = await QueueAsync(client, await SeedFormAsync(host, page));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.NeedsYou, cycle.Status);
        Assert.Equal(CycleReason.Captcha, cycle.Reason);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC2")]
    public async Task JF12_TC05_UnknownRequiredField_NeedsYouUnknownField_NoPersonalValuesInPayload()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var page = FixturePages.NewBoard(extraFields: """<div><label for="llama">Juggling QA llamas?*</label><input id="llama" type="text" aria-required="true" required></div>""");
        var id = await QueueAsync(client, await SeedFormAsync(host, page));

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);
        using var raw = await client.GetAsync($"/api/cycles/{id}");
        var text = await raw.Content.ReadAsStringAsync();

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReason.UnknownField), (cycle.Status, cycle.Reason));
        Assert.Contains(cycle.Fields, f => f.Label.Contains("llamas", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("zelda.quillfeather@example.com", text);
        Assert.DoesNotContain("Quillfeather", text);
        Assert.DoesNotContain("Submitted", text);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task JF12_TC07_PageThatNeverLoads_ReachesFailedWithReason()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        // The fixture has no page at this path: it answers 404.
        var postingId = await host.SeedAsync(FixtureSite.Host + "/acme/jobs/does-not-exist");
        var id = await QueueAsync(client, postingId);

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.NotNull(cycle.Reason);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task JF12_TC07b_HostOutsideTheAllowList_FailsUrlNotAllowed_WithoutVisiting()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var postingId = await host.SeedAsync("https://not-a-board.example.net/acme/jobs/1");
        var id = await QueueAsync(client, postingId);

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.Equal(CycleReason.UrlNotAllowed, cycle.Reason);
        Assert.Empty(host.Site.Hits);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task JF12_TC08_NoActiveCv_PostIs409ProfileMissing()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var client = host.CreateClient();
        var postingId = await SeedFormAsync(host, FixturePages.NewBoard());
        await using (var scope = host.Services.CreateAsyncScope())
        {
            // Shared database, tests in this collection run one at a time: remove every CV so none is active.
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync("DELETE FROM cv_documents");
        }

        using var response = await CycleSupport.RunAsync(client, postingId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("profile_missing", (await JsonOf(response)).GetProperty("code").GetString());
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task JF12_TC09_UnknownPosting_PostIs404PostingNotFound()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var client = host.CreateClient();
        await SeedFormAsync(host, FixturePages.NewBoard()); // makes a CV active

        using var response = await CycleSupport.RunAsync(client, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("posting_not_found", (await JsonOf(response)).GetProperty("code").GetString());
    }

    [Theory]
    [Trait("REQ", "F0.4-BR1")]
    [InlineData("{\"jobPostingId\":\"00000000-0000-0000-0000-000000000000\"}", "application/json", 400)]
    [InlineData("{}", "application/json", 400)]
    [InlineData("{\"jobPostingId\":\"not-a-guid\"}", "application/json", 400)]
    [InlineData("{not json", "application/json", 400)]
    [InlineData("", "application/json", 400)]
    [InlineData("null", "application/json", 400)]
    [InlineData("{\"jobPostingId\":\"00000000-0000-0000-0000-000000000000\"}", "text/plain", 415)]
    [InlineData("jobPostingId=1", "application/x-www-form-urlencoded", 415)]
    public async Task JF12_TC10_TC19_BadBodies_AreClientErrorsNever500_AndQueueNothing(string body, string contentType, int expected)
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var client = host.CreateClient();
        int before = await CountCyclesAsync();

        using var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new(contentType);
        using var response = await client.PostAsync("/api/cycles/run", content);

        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(before, await CountCyclesAsync());
    }

    private async Task<int> CountCyclesAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.CountAsync();
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task JF12_TC11_GetUnknownOrMalformedId_Is404()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var client = host.CreateClient();

        using var unknown = await client.GetAsync($"/api/cycles/{Guid.NewGuid()}");
        using var nonGuid = await client.GetAsync("/api/cycles/not-a-guid");
        using var empty = await client.GetAsync($"/api/cycles/{Guid.Empty}");

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonGuid.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, empty.StatusCode);
        Assert.Equal("application/problem+json", unknown.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [Trait("REQ", "F0.4-AC1")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("2147483647")]
    [InlineData("99999999999")]
    [InlineData("abc")]
    public async Task JF12_TC12_ScreenshotWhereThereIsNone_Is404NotAnError(string step)
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var client = host.CreateClient();
        var id = await QueueAsync(client, await SeedFormAsync(host, FixturePages.NewBoard())); // queued: no run

        using var response = await client.GetAsync($"/api/cycles/{id}/screenshots/{step}");
        using var unknown = await client.GetAsync($"/api/cycles/{Guid.NewGuid()}/screenshots/1");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        await DeleteCycleAsync(id);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task JF12_TC12b_ScreenshotOfFinishedCycle_BadStepIs404_GoodStepIs200()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        var id = await QueueAsync(client, await SeedFormAsync(host, FixturePages.NewBoard()));
        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);
        var good = cycle.ScreenshotSteps[0];

        using var ok = await client.GetAsync($"/api/cycles/{id}/screenshots/{good}");
        using var bad = await client.GetAsync($"/api/cycles/{id}/screenshots/{good + 50}");
        using var neg = await client.GetAsync($"/api/cycles/{id}/screenshots/-1");

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, neg.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    [Trait("REQ", "F1.3-AC1")]
    public async Task JF12_TC13_TwoRunningCyclesLeftByACrash_BothResumedToAnOutcomeWhenWorkerStarts()
    {
        // F1.3 replaced the F0.4 edge case: a crash leaves each cycle and its job running, and the next worker resumes
        // them instead of failing them as Interrupted.
        var ids = new List<Guid>();
        var now = TimeProvider.System.GetUtcNow();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 2; i++)
            {
                var key = Guid.NewGuid().ToString("N");
                var posting = JobPosting.Create("test", key, "Acme", $"QA {key}", null, false, $"d {key}", $"https://example.com/jobs/{key}", null, now);
                var cycle = Cycle.Queue(posting.Id, now);
                cycle.Start(now);
                var job = CycleJob.For(cycle.Id, now);
                job.Start(now);
                db.Add(posting);
                db.Add(cycle);
                db.Add(job);
                ids.Add(cycle.Id);
            }

            await db.SaveChangesAsync();
        }

        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();
        foreach (var id in ids)
        {
            var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, TimeSpan.FromSeconds(30));
            Assert.NotEqual(CycleReason.Interrupted, cycle.Reason);
            Assert.NotNull(cycle.CompletedAt);
        }
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task JF12_TC15_TwoQueuedCycles_EachRunsOnce_OldestFirst()
    {
        // Seed the posting + CV through a host without a worker, queue two cycles, then start the worker host.
        Guid first, second;
        await using (var noWorker = await ApplyHost.StartAsync(factory))
        {
            var client = noWorker.CreateClient();
            noWorker.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
            var postingA = await noWorker.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
            var postingB = await noWorker.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
            first = await QueueAsync(client, postingA);
            await Task.Delay(50);
            second = await QueueAsync(client, postingB);
        }

        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        host.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        var c = host.CreateClient();
        var a = await CycleSupport.WaitUntilFinishedAsync(c, first, ThreeMinutes);
        var b = await CycleSupport.WaitUntilFinishedAsync(c, second, ThreeMinutes);

        Assert.Equal(CycleStatus.Prepared, a.Status);
        Assert.Equal(CycleStatus.Prepared, b.Status);
        Assert.True(a.StartedAt <= b.StartedAt, "older cycle should start first");
        Assert.True(a.CompletedAt <= b.StartedAt, "cycles run one at a time");
        Assert.NotEqual(a.ApplyRunId, b.ApplyRunId);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public async Task JF12_TC16_CvGoneBetweenPostAndRun_FailsNoProfile()
    {
        Guid id;
        await using (var noWorker = await ApplyHost.StartAsync(factory))
        {
            noWorker.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
            var postingId = await noWorker.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
            id = await QueueAsync(noWorker.CreateClient(), postingId);
            await using var scope = noWorker.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync("DELETE FROM cv_documents");
        }

        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var cycle = await CycleSupport.WaitUntilFinishedAsync(host.CreateClient(), id, TimeSpan.FromSeconds(60));

        Assert.Equal(CycleStatus.Failed, cycle.Status);
        Assert.Equal(CycleReason.NoProfile, cycle.Reason);
    }
}
