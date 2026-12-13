using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cycles;
using JobsFinder.IntegrationTests.Applying;
using JobsFinder.IntegrationTests.Tenancy;
using JobsFinder.Worker;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.IntegrationTests.Cycles;

/// <summary>
/// F1.2 through the cycle worker: the worker's queue holds every tenant's cycles, and it runs each one for the tenant
/// that queued it, so the run uses that user's CV and is stored as theirs.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CycleTenancyTests(ApiFactory factory)
{
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly CycleWorkerSettings Worker = new() { PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task CycleWorker_RunsEachQueuedCycleForItsOwnTenant_F1_2_BR1()
    {
        await using var host = await ApplyHost.StartAsync(factory, cycles: Worker);
        using var a = await TenancySupport.RegisterAsync(host.CreateClient);
        using var b = await TenancySupport.RegisterAsync(host.CreateClient);
        var aCv = await TenancySupport.UploadCvAsync(a.Client);
        var bCv = await TenancySupport.UploadCvAsync(b.Client);
        host.Site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        var postingId = await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);

        var aCycle = await RunAsync(a.Client, postingId);
        var bCycle = await RunAsync(b.Client, postingId);
        var aDone = await CycleSupport.WaitUntilFinishedAsync(a.Client, aCycle, ThreeMinutes);
        var bDone = await CycleSupport.WaitUntilFinishedAsync(b.Client, bCycle, ThreeMinutes);

        foreach (var (user, cycle, cv) in new[] { (a, aDone, aCv), (b, bDone, bCv) })
        {
            // Without its tenant the worker would find no CV and fail the cycle as NoProfile.
            Assert.NotEqual(CycleReason.NoProfile, cycle.Reason);
            var runId = Assert.IsType<Guid>(cycle.ApplyRunId);
            Assert.Equal(user.TenantId, await TenancySupport.StoredTenantAsync<ApplyRun>(factory, runId));
            Assert.Equal(user.TenantId, await TenancySupport.StoredTenantAsync<ApplyScreenshot>(factory, await ScreenshotIdAsync(runId)));

            await using var db = TenancySupport.Db(factory, user.TenantId);
            Assert.Equal(cv.Profile.Id, await db.ApplyRuns.Where(r => r.Id == runId).Select(r => r.CandidateProfileId).SingleAsync());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await a.Client.GetAsync($"/api/cycles/{bCycle}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync($"/api/cycles/{aCycle}")).StatusCode);
    }

    private static async Task<Guid> RunAsync(HttpClient client, Guid postingId)
    {
        using var response = await CycleSupport.RunAsync(client, postingId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!.Id;
    }

    private async Task<Guid> ScreenshotIdAsync(Guid runId)
    {
        await using var db = TenancySupport.Db(factory, null);
        return await db.ApplyScreenshots.IgnoreQueryFilters().Where(s => s.ApplyRunId == runId).Select(s => s.Id).FirstAsync();
    }
}
