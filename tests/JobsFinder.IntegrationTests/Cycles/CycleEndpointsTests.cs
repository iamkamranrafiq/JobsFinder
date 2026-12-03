using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cv;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// The cycle endpoints through HTTP (F0.4 NFR). This API host has no worker and no browser, as in production, so a
/// cycle stays queued here. Postings point away from Greenhouse: a worker in a later test fails them at once.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("REQ", "F0.4-BR1")]
public sealed class CycleEndpointsTests(ApiFactory factory)
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task PostRun_ThenGet_Returns202WithIdAndQueuedCycle_F0_4_BR1()
    {
        var postingId = await SeedAsync();

        using var response = await CycleSupport.RunAsync(_client, postingId);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var accepted = JsonSerializer.Deserialize<CycleDto>(body, CycleSupport.Json)!;
        Assert.Equal($"/api/cycles/{accepted.Id}", response.Headers.Location!.OriginalString);
        Assert.Equal((CycleStatus.Queued, CycleStage.Queued, CycleMode.DryRun, postingId), (accepted.Status, accepted.Stage, accepted.Mode, accepted.JobPostingId));
        Assert.Contains("\"status\":\"Queued\"", body, StringComparison.Ordinal);
        Assert.Contains("\"mode\":\"DryRun\"", body, StringComparison.Ordinal);

        var cycle = await CycleSupport.GetAsync(_client, accepted.Id);
        Assert.Equal((accepted.Id, CycleStatus.Queued, (CycleReason?)null), (cycle.Id, cycle.Status, cycle.Reason));
        Assert.Empty(cycle.ScreenshotSteps);
        Assert.Empty(cycle.Fields);

        await using var scope = factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cycles.AsNoTracking().SingleAsync(c => c.Id == accepted.Id);
        Assert.Equal((CycleStatus.Queued, (DateTimeOffset?)null), (stored.Status, stored.StartedAt));
    }

    [Fact]
    public async Task PostRun_EmptyPostingId_IsAValidationProblem_F0_4_BR1()
    {
        using var response = await CycleSupport.RunAsync(_client, Guid.Empty);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task PostRun_UnknownPosting_IsNotFound_F0_4_BR1()
    {
        using var response = await CycleSupport.RunAsync(_client, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("posting_not_found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task PostRun_FormBody_IsRefused_F0_4_BR1()
    {
        // A plain form post needs no CORS preflight; it must not start anything.
        using var content = new StringContent($"jobPostingId={await SeedAsync()}", Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await _client.PostAsync("/api/cycles/run", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task GetCycle_Unknown_IsNotFound_F0_4_AC1()
    {
        using var response = await _client.GetAsync($"/api/cycles/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("cycle_not_found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task GetScreenshot_CycleWithoutRun_IsNotFound_F0_4_AC1()
    {
        using var accepted = await CycleSupport.RunAsync(_client, await SeedAsync());
        var id = (await accepted.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;

        using var response = await _client.GetAsync($"/api/cycles/{id}/screenshots/1");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("screenshot_not_found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    /// <summary>A posting, and a CV so that one is active (shared database: other tests' CVs may be active too).</summary>
    private async Task<Guid> SeedAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = TimeProvider.System.GetUtcNow();
        var document = CvDocument.Create("cycle-cv.pdf", CvFormat.Pdf, CvFixtures.TextPdf(), now);
        db.Add(document);
        db.Add(CandidateProfile.CreateFromParse(document.Id, CandidateProfileDataDto.Empty.ToDomain(), now));

        var id = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create("test", id, "Acme", $"Engineer {id}", null, false, $"Description {id}", $"https://example.com/jobs/{id}", null, now);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }
}
