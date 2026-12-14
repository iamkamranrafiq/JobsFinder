using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Jobs;
using JobsFinder.Application.Sourcing;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Jobs;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cycles;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// F1.2 Phase 1 exit: two real signed-in users, A and B. Whatever A asks for by id that belongs to B is a 404 that looks
/// exactly like an id that does not exist, on every tenant-scoped endpoint, and a create request cannot pick its tenant.
/// Every test registers its own users; the shared ApiFactory.TestUser is never touched.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class TenantIsolationTests(ApiFactory factory)
{
    // ---------- F1.2-AC1: Jobs ----------

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task GetJob_OtherTenantsJob_Returns404LikeMissing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bJob = await TenancySupport.CreateJobAsync(b.Client);
        var missing = Guid.NewGuid();

        using var other = await a.Client.GetAsync($"/api/jobs/{bJob.Id}");
        using var none = await a.Client.GetAsync($"/api/jobs/{missing}");

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bJob.Id));
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync($"/api/jobs/{bJob.Id}")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task SearchJobs_DoesNotListOtherTenantsJobs_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var aJob = await TenancySupport.CreateJobAsync(a.Client);
        var bJob = await TenancySupport.CreateJobAsync(b.Client);

        var page = (await a.Client.GetFromJsonAsync<PagedResult<JobDto>>("/api/jobs?page=1&pageSize=100", CycleSupport.Json))!;

        Assert.Equal([aJob.Id], page.Items.Select(j => j.Id));
        Assert.Equal(1, page.TotalCount);
        Assert.DoesNotContain(page.Items, j => j.Id == bJob.Id);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task CreateJob_UrlSavedByOtherTenant_Succeeds_F1_2_AC1()
    {
        // A 409 here would tell A that B saved this job (and stop A from saving it).
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var url = TenancySupport.NewJobUrl();
        Assert.Equal(HttpStatusCode.Created, (await b.Client.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url))).StatusCode);

        using var response = await a.Client.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        // Still a conflict within one tenant.
        Assert.Equal(HttpStatusCode.Conflict, (await a.Client.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url))).StatusCode);
    }

    // ---------- F1.2-AC1: CVs ----------

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task GetCv_OtherTenantsCv_Returns404LikeMissing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bCv = await TenancySupport.UploadCvAsync(b.Client);
        var missing = Guid.NewGuid();

        using var other = await a.Client.GetAsync($"/api/cv/{bCv.Document.Id}");
        using var none = await a.Client.GetAsync($"/api/cv/{missing}");

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bCv.Document.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task DownloadCvFile_OtherTenantsCv_Returns404LikeMissing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bCv = await TenancySupport.UploadCvAsync(b.Client);
        var missing = Guid.NewGuid();

        using var other = await a.Client.GetAsync($"/api/cv/{bCv.Document.Id}/file");
        using var none = await a.Client.GetAsync($"/api/cv/{missing}/file");

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bCv.Document.Id));
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync($"/api/cv/{bCv.Document.Id}/file")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task SaveProfileVersion_OtherTenantsCv_Returns404AndStoresNothing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bCv = await TenancySupport.UploadCvAsync(b.Client);
        var missing = Guid.NewGuid();
        var request = new SaveProfileVersionRequest(1, CandidateProfileDataDto.Empty);

        using var other = await a.Client.PostAsJsonAsync($"/api/cv/{bCv.Document.Id}/profile/versions", request, CycleSupport.Json);
        using var none = await a.Client.PostAsJsonAsync($"/api/cv/{missing}/profile/versions", request, CycleSupport.Json);

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bCv.Document.Id));
        await using var db = TenancySupport.Db(factory, b.TenantId);
        Assert.Equal([1], await db.CandidateProfiles.Where(p => p.CvDocumentId == bCv.Document.Id).Select(p => p.Version).ToListAsync());
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task GetActiveCv_OnlyEverReturnsOwnCv_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        using var c = await TenancySupport.RegisterAsync(factory);
        var aCv = await TenancySupport.UploadCvAsync(a.Client);
        var bCv = await TenancySupport.UploadCvAsync(b.Client); // newer than A's

        var active = (await a.Client.GetFromJsonAsync<CvDto>("/api/cv/active", CycleSupport.Json))!;
        using var none = await c.Client.GetAsync("/api/cv/active");

        Assert.Equal(aCv.Document.Id, active.Document.Id);
        Assert.NotEqual(bCv.Document.Id, active.Document.Id);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.Equal("profile_not_found", (await none.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    // ---------- F1.2-AC1: Cycles ----------

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task GetCycle_OtherTenantsCycle_Returns404LikeMissing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bCycle = await TenancySupport.SeedFinishedCycleAsync(factory, b.TenantId);
        var missing = Guid.NewGuid();

        using var other = await a.Client.GetAsync($"/api/cycles/{bCycle}");
        using var none = await a.Client.GetAsync($"/api/cycles/{missing}");

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bCycle));
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync($"/api/cycles/{bCycle}")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task GetCycleScreenshot_OtherTenantsScreenshot_Returns404LikeMissing_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var bCycle = await TenancySupport.SeedFinishedCycleAsync(factory, b.TenantId);
        var missing = Guid.NewGuid();

        using var other = await a.Client.GetAsync($"/api/cycles/{bCycle}/screenshots/1");
        using var none = await a.Client.GetAsync($"/api/cycles/{missing}/screenshots/1");

        Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, missing), await TenancySupport.NotFoundShapeAsync(other, bCycle));
        using var own = await b.Client.GetAsync($"/api/cycles/{bCycle}/screenshots/1");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task RunCycle_WithoutOwnCv_Returns409EvenIfOtherTenantHasOne_F1_2_AC1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        await TenancySupport.UploadCvAsync(b.Client);
        var postingId = await TenancySupport.SeedPostingAsync(factory);

        using var response = await CycleSupport.RunAsync(a.Client, postingId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("profile_missing", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    // ---------- F1.2-AC2: a tenantId in a create request is ignored ----------

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task CreateJob_TenantIdInBody_IsIgnored_F1_2_AC2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);

        var job = await TenancySupport.CreateJobAsync(
            a.Client, new Dictionary<string, object> { ["tenantId"] = b.TenantId, ["TenantId"] = b.TenantId });

        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Job>(factory, job.Id));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync($"/api/jobs/{job.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync($"/api/jobs/{job.Id}")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task UploadCv_TenantIdFormField_IsIgnored_F1_2_AC2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);

        var cv = await TenancySupport.UploadCvAsync(a.Client, tenantIdField: b.TenantId);

        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<CvDocument>(factory, cv.Document.Id));
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<CandidateProfile>(factory, cv.Profile.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync($"/api/cv/{cv.Document.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync("/api/cv/active")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task SaveProfileVersion_TenantIdInBody_IsIgnored_F1_2_AC2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var cv = await TenancySupport.UploadCvAsync(a.Client);

        using var response = await a.Client.PostAsJsonAsync(
            $"/api/cv/{cv.Document.Id}/profile/versions",
            new { baseVersion = 1, data = CandidateProfileDataDto.Empty, tenantId = b.TenantId },
            CycleSupport.Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<CvDto>(CycleSupport.Json))!;
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<CandidateProfile>(factory, saved.Profile.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync("/api/cv/active")).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task RunCycle_TenantIdInBody_IsIgnored_F1_2_AC2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        await TenancySupport.UploadCvAsync(a.Client);
        var postingId = await TenancySupport.SeedPostingAsync(factory);

        using var response = await a.Client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = postingId, tenantId = b.TenantId });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var cycle = (await response.Content.ReadFromJsonAsync<CycleDto>(CycleSupport.Json))!;
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Cycle>(factory, cycle.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync($"/api/cycles/{cycle.Id}")).StatusCode);
    }

    // ---------- F1.2-BR1: the tenant comes only from the server ----------

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task Token_WithoutTenantClaim_SeesAndStoresNoTenantData_F1_2_BR1()
    {
        // The same user and session, but a token whose tenant claim is unusable: fail closed, never "all tenants".
        using var a = await TenancySupport.RegisterAsync(factory);
        var cv = await TenancySupport.UploadCvAsync(a.Client);
        using var noTenant = factory.CreateClient();
        noTenant.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.IssueToken(a.User with { TenantId = Guid.Empty }, sessionId: a.SessionId));
        var url = TenancySupport.NewJobUrl();

        using var read = await noTenant.GetAsync($"/api/cv/{cv.Document.Id}");
        using var active = await noTenant.GetAsync("/api/cv/active");
        using var create = await noTenant.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url));

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, active.StatusCode);
        Assert.NotEqual(HttpStatusCode.Created, create.StatusCode);
        await using var db = TenancySupport.Db(factory, null);
        Assert.False(await db.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AnyAsync(j => j.Url == new Uri(url)));
    }

    // ---------- F1.2-BR2: postings are shared ----------

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public async Task JobPostings_AreVisibleToEveryTenant_F1_2_BR2()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var postingId = await TenancySupport.SeedPostingAsync(factory);

        async Task<bool> SeesAsync(HttpClient client)
        {
            for (var page = 1; ; page++)
            {
                var result = (await client.GetFromJsonAsync<PagedResult<JobPostingDto>>(
                    $"/api/sourcing/postings?page={page}&pageSize={SearchPostingsValidator.MaxPageSize}", CycleSupport.Json))!;
                if (result.Items.Any(p => p.Id == postingId))
                {
                    return true;
                }

                if (page * result.PageSize >= result.TotalCount)
                {
                    return false;
                }
            }
        }

        Assert.True(await SeesAsync(a.Client));
        Assert.True(await SeesAsync(b.Client));

        // Both may run a cycle on it, each with their own CV.
        await TenancySupport.UploadCvAsync(a.Client);
        await TenancySupport.UploadCvAsync(b.Client);
        Assert.Equal(HttpStatusCode.Accepted, (await CycleSupport.RunAsync(a.Client, postingId)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await CycleSupport.RunAsync(b.Client, postingId)).StatusCode);
    }
}
