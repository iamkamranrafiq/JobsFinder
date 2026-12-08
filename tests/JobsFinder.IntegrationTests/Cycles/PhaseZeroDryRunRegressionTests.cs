using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Sourcing;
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
/// F1.4-AC3: the Phase 0 DryRun still works now that it sits in the F1.4 layers. It reuses the F0.4 end-to-end path, all
/// over HTTP (upload, review, fetch, run, poll, screenshot), with the API and the worker as two hosts, each composed as
/// production composes it (<see cref="WorkerHost"/>). The API test host runs no cycle worker of its own, so the cycle can
/// only end if the worker host took it from the database. A made-up person and a local <see cref="FixtureSite"/> only.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class PhaseZeroDryRunRegressionTests(ApiFactory factory)
{
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly CycleWorkerSettings Cycles = new() { PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task DryRun_ApiAndWorkerHostsComposedAsInProduction_ReachesPreparedWithScreenshot_F1_4_AC3()
    {
        await using var worker = await WorkerHost.StartAsync(factory, Cycles);
        var client = factory.CreateClient();

        // Upload: the parse lost the phone number; the reviewed version has it.
        var parsed = ApplyHost.Profile with { Contact = ApplyHost.Profile.Contact with { Phone = null } };
        var cv = await UploadAsync(client, parsed);
        using (var saved = await client.PostAsJsonAsync(
            $"/api/cv/{cv.Document.Id}/profile/versions",
            new SaveProfileVersionRequest(cv.Profile.Version, ApplyHost.Profile),
            CycleSupport.Json))
        {
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        }

        var posting = await FetchGreenhousePostingAsync(client, worker.Site, FixturePages.NewBoard());
        var stopwatch = Stopwatch.StartNew();

        var cycle = await RunAndWaitAsync(client, posting.Id);

        // Prepared, never Submitted (F0.4-AC1, BR2), with the filled form and its screenshot.
        Assert.True(stopwatch.Elapsed < ThreeMinutes, $"Took {stopwatch.Elapsed}.");
        Assert.Equal((CycleMode.DryRun, posting.Id), (cycle.Mode, cycle.JobPostingId));
        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.Contains(cycle.Fields, f => f is { Label: "First Name*", Outcome: ApplyFieldOutcome.Filled, Evidence: "identity.fullName" });
        Assert.Contains(cycle.Fields, f => f is { Label: "Email*", Outcome: ApplyFieldOutcome.Filled, Evidence: "contact.email" });
        Assert.Contains(cycle.Fields, f => f is { Label: "Phone", Outcome: ApplyFieldOutcome.Filled, Evidence: "contact.phone" });

        var step = Assert.Single(cycle.ScreenshotSteps);
        using var screenshot = await client.GetAsync($"/api/cycles/{cycle.Id}/screenshots/{step}");
        Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
        Assert.Equal("image/jpeg", screenshot.Content.Headers.ContentType!.MediaType);
        Assert.Equal([0xFF, 0xD8], (await screenshot.Content.ReadAsByteArrayAsync())[..2]);

        var run = await StoredRunAsync(cycle.ApplyRunId!.Value);
        Assert.Equal((ApplyRunStatus.Prepared, posting.Id), (run!.Status, run.JobPostingId));

        // The worker host's browser filled it: the API host has none.
        Assert.Contains("zelda.quillfeather@example.com", worker.Spy.Values.Values);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC3")]
    public async Task DryRun_CaptchaOnThePage_EndsNeedsYouCaptcha_F1_4_AC3()
    {
        await using var worker = await WorkerHost.StartAsync(factory, Cycles);
        var client = factory.CreateClient();
        await UploadAsync(client, ApplyHost.Profile);
        var posting = await FetchGreenhousePostingAsync(client, worker.Site, FixturePages.NewBoard(
            """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>"""));

        var cycle = await RunAndWaitAsync(client, posting.Id);

        // F0.4-AC2: the hand-off reaches the page with its reason and the page as it was found.
        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReason.Captcha), (cycle.Status, cycle.Reason));
        Assert.Single(cycle.ScreenshotSteps);
        Assert.Equal(ApplyRunStatus.NeedsYou, (await StoredRunAsync(cycle.ApplyRunId!.Value))!.Status);
    }

    private async Task<CvDto> UploadAsync(HttpClient client, CandidateProfileDataDto parsed)
    {
        factory.AI.Reset();
        factory.AI.Enqueue(JsonSerializer.Serialize(parsed, CandidateProfileSchema.SerializerOptions));
        return await CycleSupport.UploadAsync(client);
    }

    /// <summary>The source returns one posting on a Greenhouse board host; the worker's fixture site serves its page.</summary>
    private async Task<JobPostingDto> FetchGreenhousePostingAsync(HttpClient client, FixtureSite site, string page)
    {
        var unique = Guid.NewGuid().ToString("N");
        var jobPath = $"/acme/jobs/{unique}";
        site.Pages[jobPath] = page;
        factory.JobSource.Returns(
        [
            new SourcedPosting(unique, "Acme", $"Engineer {unique}", "Leeds, UK", false, $"Description {unique}", FixtureSite.Host + jobPath, null),
        ]);

        var posting = await CycleSupport.FetchAsync(client, $"Engineer {unique}");
        Assert.Equal(ApplyPath.AtsUrl, posting.ApplyPath);
        return posting;
    }

    private static async Task<CycleDto> RunAndWaitAsync(HttpClient client, Guid postingId)
    {
        Guid id;
        using (var run = await CycleSupport.RunAsync(client, postingId))
        {
            Assert.Equal(HttpStatusCode.Accepted, run.StatusCode);
            id = (await run.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
        }

        return await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);
    }

    private async Task<ApplyRun?> StoredRunAsync(Guid runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApplyRuns
            .AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId);
    }
}
