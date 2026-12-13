using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.IntegrationTests.Tenancy;

namespace JobsFinder.IntegrationTests.QA.JF25;

/// <summary>Independent QA of JF-25 (F1.2): two real registered users A and B never see or change each other's data.</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class TenantIsolationQaTests(ApiFactory factory)
{
    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static Guid IdOf(JsonElement e) => e.GetProperty("id").GetGuid();

    private static async Task<JsonElement> CreateJob(HttpClient c, Dictionary<string, object?> body)
    {
        using var r = await c.PostAsJsonAsync("/api/jobs", body);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return await Body(r);
    }

    private static async Task<Guid> CvId(HttpClient c) => (await TenancySupport.UploadCvAsync(c)).Document.Id;

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC01_Owner_CanReadOwnJob()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);
        using var r = await a.Client.GetAsync($"/api/jobs/{job.Id}");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC02_OtherUser_GetJob_Returns404_WithoutLeak()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var body = TenancySupport.JobBody(TenancySupport.NewJobUrl());
        body["title"] = "SecretTitle-" + Guid.NewGuid().ToString("N");
        body["company"] = "SecretCo-" + Guid.NewGuid().ToString("N");
        var job = await CreateJob(a.Client, body);

        using var r = await b.Client.GetAsync($"/api/jobs/{IdOf(job)}");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain((string)body["title"]!, text);
        Assert.DoesNotContain((string)body["company"]!, text);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC03_OtherUser_CvAndFile_Return404()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var id = await CvId(a.Client);

        using var meta = await b.Client.GetAsync($"/api/cv/{id}");
        using var file = await b.Client.GetAsync($"/api/cv/{id}/file");
        Assert.Equal(HttpStatusCode.NotFound, meta.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
        Assert.NotEqual("application/pdf", file.Content.Headers.ContentType?.MediaType);
        using var own = await a.Client.GetAsync($"/api/cv/{id}/file");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC04_OtherUser_CannotSaveProfileVersion()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var cv = await TenancySupport.UploadCvAsync(a.Client);
        var before = await Body(await a.Client.GetAsync("/api/cv/active"));

        using var r = await b.Client.PostAsJsonAsync(
            $"/api/cv/{cv.Document.Id}/profile/versions",
            new { baseVersion = 1, data = cv.Profile.Data });
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        var after = await Body(await a.Client.GetAsync("/api/cv/active"));
        Assert.Equal(before.ToString(), after.ToString());
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC05_OtherUser_CycleAndScreenshot_Return404()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var cycleId = await TenancySupport.SeedFinishedCycleAsync(factory, a.TenantId);

        using var own = await a.Client.GetAsync($"/api/cycles/{cycleId}/screenshots/1");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        using var c = await b.Client.GetAsync($"/api/cycles/{cycleId}");
        using var s = await b.Client.GetAsync($"/api/cycles/{cycleId}/screenshots/1");
        Assert.Equal(HttpStatusCode.NotFound, c.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, s.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC06_Lists_OnlyContainOwnRows_AndActiveCvIsNotBorrowed()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var marker = "Mk" + Guid.NewGuid().ToString("N");
        var body = TenancySupport.JobBody(TenancySupport.NewJobUrl());
        body["title"] = marker;
        var job = await CreateJob(a.Client, body);
        await CvId(a.Client);

        var bList = await Body(await b.Client.GetAsync($"/api/jobs?text={marker}&pageSize=100"));
        Assert.Equal(0, bList.GetProperty("items").GetArrayLength());
        var aList = await Body(await a.Client.GetAsync($"/api/jobs?text={marker}&pageSize=100"));
        Assert.Equal(IdOf(job), IdOf(aList.GetProperty("items")[0]));

        using var bCv = await b.Client.GetAsync("/api/cv/active");
        Assert.Equal(HttpStatusCode.NotFound, bCv.StatusCode);
        using var aCv = await a.Client.GetAsync("/api/cv/active");
        Assert.Equal(HttpStatusCode.OK, aCv.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC07_RunCycle_UsesCallersCvOnly_AndCycleBelongsToCaller()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        await CvId(a.Client);
        var posting = await TenancySupport.SeedPostingAsync(factory);

        using var bRun = await b.Client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = posting });
        // B has no CV of their own: "profile_missing" is a 409 by design; A's CV must not be borrowed.
        Assert.Equal(HttpStatusCode.Conflict, bRun.StatusCode);

        using var aRun = await a.Client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = posting });
        Assert.Equal(HttpStatusCode.Accepted, aRun.StatusCode);
        var cycleId = IdOf(await Body(aRun));
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Cycles.Cycle>(factory, cycleId));
        using var bGet = await b.Client.GetAsync($"/api/cycles/{cycleId}");
        Assert.Equal(HttpStatusCode.NotFound, bGet.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC08_OtherTenantsId_And_UnknownId_AreIndistinguishable()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);
        var cv = await CvId(a.Client);
        var cycle = await TenancySupport.SeedFinishedCycleAsync(factory, a.TenantId);

        foreach (var (real, path) in new[]
                 {
                     (job.Id, "/api/jobs/{0}"), (cv, "/api/cv/{0}"), (cv, "/api/cv/{0}/file"),
                     (cycle, "/api/cycles/{0}"), (cycle, "/api/cycles/{0}/screenshots/1"),
                 })
        {
            var ghost = Guid.NewGuid();
            using var other = await b.Client.GetAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, path, real));
            using var none = await b.Client.GetAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, path, ghost));
            Assert.Equal(none.StatusCode, other.StatusCode);
            Assert.Equal(await TenancySupport.NotFoundShapeAsync(none, ghost), await TenancySupport.NotFoundShapeAsync(other, real));
        }
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public async Task TC09_SharedPostings_AreVisibleToEveryUser()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        await TenancySupport.SeedPostingAsync(factory);
        var pa = await Body(await a.Client.GetAsync("/api/sourcing/postings?pageSize=1"));
        var pb = await Body(await b.Client.GetAsync("/api/sourcing/postings?pageSize=1"));
        Assert.True(pa.GetProperty("totalCount").GetInt32() > 0);
        Assert.Equal(pa.GetProperty("totalCount").GetInt32(), pb.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task TC10_CreateJob_WithForeignTenantId_IsIgnored()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var body = TenancySupport.JobBody(TenancySupport.NewJobUrl());
        body["tenantId"] = b.TenantId;
        var job = await CreateJob(a.Client, body);
        var id = IdOf(job);

        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Jobs.Job>(factory, id));
        using var own = await a.Client.GetAsync($"/api/jobs/{id}");
        using var other = await b.Client.GetAsync($"/api/jobs/{id}");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.DoesNotContain(b.TenantId.ToString(), await (await a.Client.GetAsync($"/api/jobs/{id}")).Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [Trait("REQ", "F1.2-AC2")]
    [InlineData("tenantId", "random")]
    [InlineData("TenantId", "random")]
    [InlineData("tenant_id", "random")]
    [InlineData("tenantId", "null")]
    [InlineData("tenantId", "empty")]
    [InlineData("tenantId", "garbage")]
    public async Task TC11_CreateJob_TenantIdVariants_AreIgnoredWithout5xx(string name, string kind)
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var body = TenancySupport.JobBody(TenancySupport.NewJobUrl());
        body[name] = kind switch
        {
            "random" => Guid.NewGuid(),
            "null" => null,
            "empty" => Guid.Empty,
            _ => "not-a-guid",
        };
        using var r = await a.Client.PostAsJsonAsync("/api/jobs", body);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var id = IdOf(await Body(r));
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Jobs.Job>(factory, id));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC2")]
    public async Task TC12_CvUpload_And_CycleRun_IgnoreTenantIdInput()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var cv = await TenancySupport.UploadCvAsync(a.Client, b.TenantId);
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Cv.CvDocument>(factory, cv.Document.Id));
        using var bCv = await b.Client.GetAsync($"/api/cv/{cv.Document.Id}");
        Assert.Equal(HttpStatusCode.NotFound, bCv.StatusCode);

        var posting = await TenancySupport.SeedPostingAsync(factory);
        using var run = await a.Client.PostAsJsonAsync("/api/cycles/run", new { jobPostingId = posting, tenantId = b.TenantId });
        Assert.Equal(HttpStatusCode.Accepted, run.StatusCode);
        var id = IdOf(await Body(run));
        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Cycles.Cycle>(factory, id));
    }

    [Theory]
    [Trait("REQ", "F1.2-BR1")]
    [InlineData("X-Tenant-Id")]
    [InlineData("X-TenantId")]
    [InlineData("Tenant-Id")]
    public async Task TC13_TenantHeaderOrQuery_DoesNotSwitchTenant(string header)
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);

        using var viaHeader = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{job.Id}");
        viaHeader.Headers.Authorization = b.Client.DefaultRequestHeaders.Authorization;
        viaHeader.Headers.TryAddWithoutValidation(header, a.TenantId.ToString());
        using var r1 = await b.Client.SendAsync(viaHeader);
        Assert.Equal(HttpStatusCode.NotFound, r1.StatusCode);

        using var r2 = await b.Client.GetAsync($"/api/jobs/{job.Id}?tenantId={a.TenantId}");
        Assert.Equal(HttpStatusCode.NotFound, r2.StatusCode);
    }

    [Theory]
    [Trait("REQ", "F1.2-BR1")]
    [InlineData("/api/jobs")]
    [InlineData("/api/cv/active")]
    [InlineData("/api/cycles/00000000-0000-0000-0000-000000000001")]
    [InlineData("/api/sourcing/postings")]
    public async Task TC14_Anonymous_Returns401(string path)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = null;
        using var r = await c.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task TC15_GarbageToken_Returns401()
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.jwt");
        using var r = await c.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task TC16_ConcurrentCreates_StayInOwnTenants()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            var client = i % 2 == 0 ? a : b;
            var job = await TenancySupport.CreateJobAsync(client.Client);
            return (job.Id, client.TenantId);
        }));
        foreach (var (id, tenant) in results)
        {
            Assert.Equal(tenant, await TenancySupport.StoredTenantAsync<JobsFinder.Domain.Jobs.Job>(factory, id));
        }
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task TC17_SameUrl_ForTwoUsers_DoesNotConflictOrLeak()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var url = TenancySupport.NewJobUrl();
        using var ra = await a.Client.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url));
        using var rb = await b.Client.PostAsJsonAsync("/api/jobs", TenancySupport.JobBody(url));
        Assert.Equal(HttpStatusCode.Created, ra.StatusCode);
        Assert.Equal(HttpStatusCode.Created, rb.StatusCode);
        Assert.NotEqual(IdOf(await Body(ra)), IdOf(await Body(rb)));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC1")]
    public async Task TC18_LoggedOutUser_TokenIsRejected()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);
        using var out1 = await a.Client.PostAsync("/api/auth/logout", null);
        Assert.True(out1.IsSuccessStatusCode);
        using var r = await a.Client.GetAsync($"/api/jobs/{job.Id}");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}
