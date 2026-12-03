using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.IntegrationTests.Cv;
using JobsFinder.Worker;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// JF-13 rehearsal of the Phase 0 exit (F0.4-AC3): the same steps the owner takes in the runbook, all over HTTP.
/// Upload a CV, correct the parsed profile, fetch postings, run a DryRun cycle on the Greenhouse one, see Prepared and the
/// screenshot. A made-up person and a local <see cref="FixtureSite"/> only: no real CV, no real site, no model, no Apify.
/// ApplyHost checks on dispose that nothing was submitted or sent. The real demonstration is manual
/// (docs/runbooks/phase-0-exit-demo.md).
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class PhaseZeroRehearsalTests(ApiFactory factory)
{
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly CycleWorkerSettings Worker = new() { PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    [Trait("REQ", "F0.4-AC3")]
    [Trait("REQ", "F0.4-BR2")]
    public async Task FullLoop_UploadReviewFetchRun_ReachesPreparedWithScreenshotWithin3Min_F0_4_AC3()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        var client = host.CreateClient();

        // 1. Upload: the parse lost the phone number (as a PDF with run-together lines can make it).
        var parsed = ApplyHost.Profile with { Contact = ApplyHost.Profile.Contact with { Phone = null } };
        factory.AI.Reset();
        factory.AI.Enqueue(JsonSerializer.Serialize(parsed, CandidateProfileSchema.SerializerOptions));
        var cv = await UploadAsync(client);
        Assert.Null(cv.Profile.Data.Contact.Phone);

        // 2. Review: the owner corrects the profile; the cycle must use this version.
        using (var saved = await client.PostAsJsonAsync(
            $"/api/cv/{cv.Document.Id}/profile/versions",
            new SaveProfileVersionRequest(cv.Profile.Version, ApplyHost.Profile),
            CycleSupport.Json))
        {
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        }

        // 3. Fetch: the source returns one posting on a Greenhouse board host, served by the fixture site.
        var unique = Guid.NewGuid().ToString("N");
        var jobPath = $"/acme/jobs/{unique}";
        host.Site.Pages[jobPath] = FixturePages.NewBoard();
        factory.JobSource.Returns(
        [
            new SourcedPosting(unique, "Acme", $"Engineer {unique}", "Leeds, UK", false, $"Description {unique}", FixtureSite.Host + jobPath, null),
        ]);
        var posting = await FetchAsync(client, $"Engineer {unique}");
        Assert.Equal(ApplyPath.AtsUrl, posting.ApplyPath);

        // 4. Run, and poll as the page does.
        var stopwatch = Stopwatch.StartNew();
        Guid id;
        using (var run = await CycleSupport.RunAsync(client, posting.Id))
        {
            Assert.Equal(HttpStatusCode.Accepted, run.StatusCode);
            id = (await run.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
        }

        var cycle = await CycleSupport.WaitUntilFinishedAsync(client, id, ThreeMinutes);

        // 5. The outcome (F0.4-BR2: Prepared, never Submitted) and the filled-form screenshot.
        Assert.True(stopwatch.Elapsed < ThreeMinutes, $"Took {stopwatch.Elapsed}.");
        Assert.Equal((CycleMode.DryRun, posting.Id), (cycle.Mode, cycle.JobPostingId));
        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, CycleStage.Record), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.Contains(cycle.Fields, f => f is { Label: "First Name*", Outcome: ApplyFieldOutcome.Filled, Evidence: "identity.fullName" });
        Assert.Contains(cycle.Fields, f => f is { Label: "Last Name*", Outcome: ApplyFieldOutcome.Filled, Evidence: "identity.fullName" });
        Assert.Contains(cycle.Fields, f => f is { Label: "Email*", Outcome: ApplyFieldOutcome.Filled, Evidence: "contact.email" });

        // Only the reviewed version has the phone number.
        Assert.Contains(cycle.Fields, f => f is { Label: "Phone", Outcome: ApplyFieldOutcome.Filled, Evidence: "contact.phone" });

        var step = Assert.Single(cycle.ScreenshotSteps);
        using var screenshot = await client.GetAsync($"/api/cycles/{id}/screenshots/{step}");
        Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
        Assert.Equal("image/jpeg", screenshot.Content.Headers.ContentType!.MediaType);
        var jpeg = await screenshot.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xFF, 0xD8], jpeg[..2]);

        var stored = await host.StoredAsync(cycle.ApplyRunId!.Value);
        Assert.Equal((ApplyRunStatus.Prepared, posting.Id), (stored!.Status, stored.JobPostingId));
    }

    private static async Task<CvDto> UploadAsync(HttpClient client)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(CvFixtures.TextPdf());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", $"cv-{Guid.NewGuid():N}.pdf");

        using var response = await client.PostAsync("/api/cv", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CvDto>(CycleSupport.Json))!;
    }

    /// <summary>Starts a fetch, waits until it has finished, and finds the posting in the list the page shows.</summary>
    private static async Task<JobPostingDto> FetchAsync(HttpClient client, string title)
    {
        Guid fetchId;
        using (var started = await client.PostAsJsonAsync("/api/sourcing/fetches", new { }))
        {
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            fetchId = (await started.Content.ReadFromJsonAsync<SourceStatusDto>(CycleSupport.Json))!.CurrentFetchId!.Value;
        }

        var watch = Stopwatch.StartNew();
        SourceStatusDto status;
        do
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), "The fetch did not finish within 60 s.");
            await Task.Delay(100);
            status = (await client.GetFromJsonAsync<SourceStatusDto>("/api/sourcing/status", CycleSupport.Json))!;
        }
        while (status.CurrentFetchId is not null);

        Assert.Equal(fetchId, status.LastRun!.Id);
        Assert.Equal(FetchRunStatus.Succeeded, status.LastRun.Status);

        var page = await client.GetFromJsonAsync<PagedResult<JobPostingDto>>(
            $"/api/sourcing/postings?page=1&pageSize={SearchPostingsValidator.MaxPageSize}", CycleSupport.Json);
        return Assert.Single(page!.Items, p => p.Title == title);
    }
}
