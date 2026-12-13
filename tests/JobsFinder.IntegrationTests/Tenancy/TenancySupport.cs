using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Jobs;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cv;
using JobsFinder.IntegrationTests.Cycles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>A freshly registered, signed-in user with their own tenant (never the shared ApiFactory.TestUser).</summary>
internal sealed record TenantUser(AuthUserDto User, Guid SessionId, HttpClient Client) : IDisposable
{
    public Guid TenantId => User.TenantId;

    public void Dispose() => Client.Dispose();
}

/// <summary>Helpers for the F1.2 tenant isolation tests.</summary>
internal static class TenancySupport
{
    public const string GoodPassword = "correct horse battery staple";

    /// <summary>Registers a new account (F1.1), which creates its tenant, and returns a client signed in as it.</summary>
    public static Task<TenantUser> RegisterAsync(ApiFactory factory) => RegisterAsync(factory.CreateClient);

    /// <inheritdoc cref="RegisterAsync(ApiFactory)"/>
    public static async Task<TenantUser> RegisterAsync(Func<HttpClient> createClient)
    {
        ArgumentNullException.ThrowIfNull(createClient);
        var client = createClient();
        client.DefaultRequestHeaders.Authorization = null;
        var email = $"tenant-{Guid.NewGuid():N}@example.com";

        using var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
        var sessionId = Guid.Parse(new JsonWebToken(result.AccessToken).GetClaim(AuthClaims.SessionId).Value);
        return new TenantUser(result.User, sessionId, client);
    }

    /// <summary>A context fixed to one tenant (or none), outside any request, as a background job would have.</summary>
    public static AppDbContext Db(ApiFactory factory, Guid? tenantId)
    {
        var connection = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        return new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options,
            new FixedTenantContext(tenantId));
    }

    /// <summary>The row as stored, whoever owns it (the test looks past the tenant filter on purpose).</summary>
    public static async Task<Guid> StoredTenantAsync<T>(ApiFactory factory, Guid id)
        where T : class
    {
        await using var db = Db(factory, null);
        return await db.Set<T>()
            .IgnoreQueryFilters([AppDbContext.TenantFilter])
            .Where(e => EF.Property<Guid>(e, "Id") == id)
            .Select(e => EF.Property<Guid>(e, "TenantId"))
            .SingleAsync();
    }

    public static async Task<JobDto> CreateJobAsync(HttpClient client, object? extra = null)
    {
        using var response = await client.PostAsJsonAsync("/api/jobs", JobBody(NewJobUrl(), extra));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JobDto>(CycleSupport.Json))!;
    }

    public static string NewJobUrl() => $"https://example.com/tenancy/{Guid.NewGuid():N}";

    public static Dictionary<string, object?> JobBody(string url, object? extra = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = "Backend Engineer",
            ["company"] = "Acme",
            ["location"] = "Leeds",
            ["remotePolicy"] = "Remote",
            ["url"] = url,
            ["postedAt"] = DateTimeOffset.UtcNow.AddDays(-1),
        };
        if (extra is not null)
        {
            foreach (var property in JsonSerializer.SerializeToElement(extra).EnumerateObject())
            {
                body[property.Name] = property.Value;
            }
        }

        return body;
    }

    /// <summary>Uploads the made-up PDF CV. <paramref name="tenantIdField"/> adds a <c>tenantId</c> form field.</summary>
    public static async Task<CvDto> UploadCvAsync(HttpClient client, Guid? tenantIdField = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(CvFixtures.TextPdf());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", $"cv-{Guid.NewGuid():N}.pdf");
        if (tenantIdField is { } tenantId)
        {
            form.Add(new StringContent(tenantId.ToString()), "tenantId");
        }

        using var response = await client.PostAsync("/api/cv", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CvDto>(CycleSupport.Json))!;
    }

    /// <summary>
    /// A shared posting (F1.2-BR2). By default it points away from Greenhouse, so a worker fails its cycles at once.
    /// </summary>
    public static async Task<Guid> SeedPostingAsync(ApiFactory factory, string? applyUrl = null)
    {
        await using var db = Db(factory, null);
        var key = Guid.NewGuid().ToString("N");
        var posting = JobPosting.Create(
            "test", key, "Acme", $"Engineer {key}", null, false, $"Description {key}", applyUrl ?? $"https://example.com/jobs/{key}", null, DateTimeOffset.UtcNow);
        db.Add(posting);
        await db.SaveChangesAsync();
        return posting.Id;
    }

    /// <summary>
    /// A finished cycle of <paramref name="tenantId"/> with an apply run and one screenshot, stored as that tenant's
    /// worker would store it (no browser needed).
    /// </summary>
    public static async Task<Guid> SeedFinishedCycleAsync(ApiFactory factory, Guid tenantId)
    {
        var postingId = await SeedPostingAsync(factory);
        await using var db = Db(factory, tenantId);
        var now = DateTimeOffset.UtcNow;

        var document = CvDocument.Create("tenancy-cv.pdf", CvFormat.Pdf, CvFixtures.TextPdf(), now);
        var profile = CandidateProfile.CreateFromParse(document.Id, CandidateProfileDataDto.Empty.ToDomain(), now);
        var run = ApplyRun.Completed(new ApplyRunFacts(ApplyRun.NewId(), postingId, profile.Id, now, now, 1, true, []));
        var cycle = Cycle.Queue(postingId, now);
        cycle.Start(now);
        cycle.EnterStage(CycleStage.Apply);
        cycle.EnterStage(CycleStage.Record);
        cycle.Complete(run.Id, run.Status, run.Reason, now);

        db.AddRange(document, profile, run, ApplyScreenshot.Create(run.Id, 1, [0xFF, 0xD8, 0xFF, 0xD9]), cycle);
        await db.SaveChangesAsync();
        return cycle.Id;
    }

    /// <summary>
    /// The problem details of a 404 with the requested id blanked out, so the response for another tenant's id can be
    /// compared with the response for an id that does not exist at all.
    /// </summary>
    public static async Task<string> NotFoundShapeAsync(HttpResponseMessage response, Guid requestedId)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        var shape = problem.EnumerateObject()
            .Where(p => p.Name != "traceId")
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={p.Value.ToString().Replace(requestedId.ToString(), "{id}", StringComparison.OrdinalIgnoreCase)}");
        return string.Join("|", shape);
    }
}
