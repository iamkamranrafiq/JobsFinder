using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.IntegrationTests.Cv;

namespace JobsFinder.IntegrationTests.Cycles;

internal static class CycleSupport
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<HttpResponseMessage> RunAsync(HttpClient client, Guid postingId) =>
        await client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = postingId });

    public static async Task<CycleDto> GetAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/api/cycles/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(Json))!;
    }

    /// <summary>Polls as the page does, until the cycle has its outcome or the time is up.</summary>
    public static async Task<CycleDto> WaitUntilFinishedAsync(HttpClient client, Guid id, TimeSpan limit)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var cycle = await GetAsync(client, id);
            if (cycle.Status is CycleStatus.Prepared or CycleStatus.NeedsYou or CycleStatus.Failed)
            {
                return cycle;
            }

            Assert.True(TimeProvider.System.GetElapsedTime(started) < limit, $"Cycle still {cycle.Status} at {cycle.Stage} after {limit}.");
            await Task.Delay(250);
        }
    }

    /// <summary>Uploads the made-up PDF CV, as the page does (step 1 of the F0.4 DryRun path).</summary>
    public static async Task<CvDto> UploadAsync(HttpClient client)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(CvFixtures.TextPdf());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", $"cv-{Guid.NewGuid():N}.pdf");

        using var response = await client.PostAsync("/api/cv", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CvDto>(Json))!;
    }

    /// <summary>Starts a fetch, waits until it has finished, and finds the posting in the list the page shows.</summary>
    public static async Task<JobPostingDto> FetchAsync(HttpClient client, string title)
    {
        Guid fetchId;
        using (var started = await client.PostAsJsonAsync("/api/sourcing/fetches", new { }))
        {
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            fetchId = (await started.Content.ReadFromJsonAsync<SourceStatusDto>(Json))!.CurrentFetchId!.Value;
        }

        var watch = Stopwatch.StartNew();
        SourceStatusDto status;
        do
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), "The fetch did not finish within 60 s.");
            await Task.Delay(100);
            status = (await client.GetFromJsonAsync<SourceStatusDto>("/api/sourcing/status", Json))!;
        }
        while (status.CurrentFetchId is not null);

        Assert.Equal(fetchId, status.LastRun!.Id);
        Assert.Equal(FetchRunStatus.Succeeded, status.LastRun.Status);

        var page = await client.GetFromJsonAsync<PagedResult<JobPostingDto>>(
            $"/api/sourcing/postings?page=1&pageSize={SearchPostingsValidator.MaxPageSize}", Json);
        return Assert.Single(page!.Items, p => p.Title == title);
    }
}
