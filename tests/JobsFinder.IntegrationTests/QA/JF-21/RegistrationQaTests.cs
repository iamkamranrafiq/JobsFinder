using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace JobsFinder.IntegrationTests.QA.JF21;

/// <summary>Independent QA of JF-21: register, sign in and protected endpoints (F1.1-AC1, AC2, AC7).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class RegistrationQaTests(ApiFactory factory)
{
    private static readonly string[] OperatorRoles = ["operator"];

    private const string GoodPassword = "qa-correct-horse-battery";

    private static string NewEmail() => $"qa21-{Guid.NewGuid():N}@example.com";

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<(HttpResponseMessage Response, string Email)> RegisterAsync(string? email = null, string password = GoodPassword)
    {
        email ??= NewEmail();
        var response = await Anonymous().PostAsJsonAsync("/api/auth/register", new { email, password });
        return (response, email);
    }

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await Json(response);
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC01_Register_ValidDetails_Returns201WithTokenAndUser()
    {
        var (response, email) = await RegisterAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = await Json(response);
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("accessToken").GetString()));
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        var user = body.GetProperty("user");
        Assert.Equal(email, user.GetProperty("email").GetString());
        Assert.NotEqual(Guid.Empty, user.GetProperty("id").GetGuid());
        Assert.NotEqual(Guid.Empty, user.GetProperty("tenantId").GetGuid());
        Assert.False(body.ToString().Contains(GoodPassword, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC02_Register_CreatesTenantAndAccountInDatabase()
    {
        var (response, email) = await RegisterAsync();
        var user = (await Json(response)).GetProperty("user");
        var tenantId = user.GetProperty("tenantId").GetGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Tenants.CountAsync(t => t.Id == tenantId));
        var stored = await db.Set<AppUser>().SingleAsync(u => u.Email == email);
        Assert.Equal(tenantId, stored.TenantId);
        Assert.Equal(user.GetProperty("id").GetGuid(), stored.Id);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC03_Register_ReturnedToken_AuthorisesProtectedEndpoint()
    {
        var (response, _) = await RegisterAsync();
        var token = (await Json(response)).GetProperty("accessToken").GetString()!;

        var client = Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var jobs = await client.GetAsync("/api/jobs");

        Assert.Equal(HttpStatusCode.OK, jobs.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR1")]
    public async Task TC04_Register_PasswordIsHashedWithIdentityPbkdf2()
    {
        var (_, email) = await RegisterAsync();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hash = (await db.Set<AppUser>().SingleAsync(u => u.Email == email)).PasswordHash;
        Assert.NotNull(hash);
        Assert.DoesNotContain(GoodPassword, hash, StringComparison.Ordinal);
        // ASP.NET Core Identity v3 format marker (PBKDF2).
        Assert.StartsWith("AQAAAA", hash, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC05_Login_RightCredentials_ReturnsTokenForSameTenant_EmailCaseInsensitive()
    {
        var (reg, email) = await RegisterAsync();
        var tenantId = (await Json(reg)).GetProperty("user").GetProperty("tenantId").GetGuid();

        var login = await Anonymous().PostAsJsonAsync("/api/auth/login", new { email = email.ToUpperInvariant(), password = GoodPassword });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await Json(login);
        Assert.Equal(tenantId, body.GetProperty("user").GetProperty("tenantId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("accessToken").GetString()));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC2")]
    public async Task TC06_Register_NineCharPassword_Returns400WithReason_AndCreatesNothing()
    {
        var (response, email) = await RegisterAsync(password: "123456789");

        await AssertProblem(response, HttpStatusCode.BadRequest);
        var errors = (await Json(response)).GetProperty("errors");
        var reasons = errors.EnumerateObject().First(p => p.Name.Equals("password", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.Contains("10", reasons[0].GetString());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Set<AppUser>().AnyAsync(u => u.Email == email));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC2")]
    public async Task TC07_Register_ExactlyTenChars_Succeeds()
    {
        var (response, _) = await RegisterAsync(password: "x7Qp-2mZ9k");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("password123")]
    [InlineData("PASSWORD123")]
    [InlineData("Password123")]
    [Trait("REQ", "F1.1-AC2")]
    public async Task TC08_Register_BreachedPassword_Returns400WithBreachReason(string password)
    {
        var (response, email) = await RegisterAsync(password: password);

        await AssertProblem(response, HttpStatusCode.BadRequest);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("breach", text, StringComparison.OrdinalIgnoreCase);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Set<AppUser>().AnyAsync(u => u.Email == email));
    }

    [Theory]
    [InlineData(129)]
    [InlineData(0)]
    [Trait("REQ", "F1.1-AC2")]
    public async Task TC09_Register_PasswordLengthOutOfBounds_Returns400(int length)
    {
        var (response, _) = await RegisterAsync(password: new string('a', length));
        await AssertProblem(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC2")]
    public async Task TC09b_Register_Password128Chars_Succeeds()
    {
        var (response, _) = await RegisterAsync(password: string.Concat(Enumerable.Repeat("aZ3-", 32)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC10_Register_InvalidEmail_Returns400(string email)
    {
        var (response, _) = await RegisterAsync(email);
        await AssertProblem(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC10b_Register_EmailTooLong_Returns400()
    {
        var (response, _) = await RegisterAsync(new string('a', 250) + "@example.com");
        await AssertProblem(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC10c_Register_EmptyBody_Returns400Problem()
    {
        var response = await Anonymous().PostAsync("/api/auth/register", new StringContent("{}", Encoding.UTF8, "application/json"));
        await AssertProblem(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC11_Register_DuplicateEmail_Returns409_EvenWithDifferentCase()
    {
        var (_, email) = await RegisterAsync();

        var (same, _) = await RegisterAsync(email);
        var (upper, _) = await RegisterAsync(email.ToUpperInvariant());

        await AssertProblem(same, HttpStatusCode.Conflict);
        Assert.Equal("auth_email_taken", (await Json(same)).GetProperty("code").GetString());
        await AssertProblem(upper, HttpStatusCode.Conflict);

        var normalized = email.ToUpperInvariant();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Set<AppUser>().CountAsync(u => u.NormalizedEmail == normalized));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC12_Register_ConcurrentSameEmail_ExactlyOneSucceeds_NoServerErrors()
    {
        var email = NewEmail();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RegisterAsync(email)));

        var codes = results.Select(r => r.Response.StatusCode).ToList();
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.Created));
        Assert.All(codes.Where(c => c != HttpStatusCode.Created), c => Assert.Equal(HttpStatusCode.Conflict, c));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Set<AppUser>().CountAsync(u => u.Email == email));
        // No orphan tenant: every tenant row belongs to a user is not checkable globally, so check the winner only.
        var winner = results.Single(r => r.Response.StatusCode == HttpStatusCode.Created);
        var tenantId = (await Json(winner.Response)).GetProperty("user").GetProperty("tenantId").GetGuid();
        Assert.Equal(tenantId, (await db.Set<AppUser>().SingleAsync(u => u.Email == email)).TenantId);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC13_Register_IgnoresRoleAndTenantIdInBody()
    {
        var supplied = Guid.NewGuid();
        var email = NewEmail();
        var response = await Anonymous().PostAsJsonAsync("/api/auth/register",
            new { email, password = GoodPassword, role = "operator", roles = OperatorRoles, tenantId = supplied });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var user = (await Json(response)).GetProperty("user");
        Assert.NotEqual(supplied, user.GetProperty("tenantId").GetGuid());

        var token = new JsonWebTokenHandler().ReadJsonWebToken((await Json(response)).GetProperty("accessToken").GetString());
        Assert.DoesNotContain(token.Claims, c => c.Type is "role" or "roles" && c.Value.Contains("operator", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC14_Login_WrongPasswordAndUnknownEmail_AreIndistinguishable401()
    {
        var (_, email) = await RegisterAsync();

        var wrong = await Anonymous().PostAsJsonAsync("/api/auth/login", new { email, password = "totally-wrong-password" });
        var unknown = await Anonymous().PostAsJsonAsync("/api/auth/login", new { email = NewEmail(), password = GoodPassword });

        await AssertProblem(wrong, HttpStatusCode.Unauthorized);
        await AssertProblem(unknown, HttpStatusCode.Unauthorized);
        var a = await Json(wrong);
        var b = await Json(unknown);
        Assert.Equal(a.GetProperty("title").GetString(), b.GetProperty("title").GetString());
        Assert.Equal(a.GetProperty("code").GetString(), b.GetProperty("code").GetString());
        Assert.DoesNotContain(email, await wrong.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"email\":\"a@example.com\",\"password\":\"\"}")]
    [InlineData("{\"email\":\"\",\"password\":\"abcdefghijkl\"}")]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC15_Login_MissingFields_Returns400(string json)
    {
        var response = await Anonymous().PostAsync("/api/auth/login", new StringContent(json, Encoding.UTF8, "application/json"));
        await AssertProblem(response, HttpStatusCode.BadRequest);
    }

    public static TheoryData<string, string> ProtectedRoutes => new()
    {
        { "GET", "/api/jobs" },
        { "GET", "/api/jobs/0193a000-0000-7000-8000-0000000000aa" },
        { "POST", "/api/jobs" },
        { "GET", "/api/cv/active" },
        { "POST", "/api/cv" },
        { "GET", "/api/cv/0193a000-0000-7000-8000-0000000000aa" },
        { "GET", "/api/cv/0193a000-0000-7000-8000-0000000000aa/file" },
        { "POST", "/api/cv/0193a000-0000-7000-8000-0000000000aa/profile/versions" },
        { "POST", "/api/cycles/run" },
        { "GET", "/api/cycles/0193a000-0000-7000-8000-0000000000aa" },
        { "GET", "/api/cycles/0193a000-0000-7000-8000-0000000000aa/screenshots/1" },
        { "POST", "/api/sourcing/fetches" },
        { "GET", "/api/sourcing/postings" },
        { "GET", "/api/sourcing/status" },
        { "POST", "/api/auth/logout" },
    };

    [Theory]
    [MemberData(nameof(ProtectedRoutes))]
    [Trait("REQ", "F1.1-AC7")]
    public async Task TC16_ProtectedEndpoint_WithoutToken_Returns401ProblemDetails(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        var response = await Anonymous().SendAsync(request);

        await AssertProblem(response, HttpStatusCode.Unauthorized);
        Assert.Equal("unauthenticated", (await Json(response)).GetProperty("code").GetString());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC7")]
    public async Task TC17_BadTokens_AreRejectedWith401ProblemDetails()
    {
        var good = ApiFactory.IssueToken();
        var parts = good.Split('.');
        var tamperedSignature = $"{parts[0]}.{parts[1]}.{new string('A', parts[2].Length)}";
        var other = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a-completely-different-signing-key-0123456789"));
        var wrongKey = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "JobsFinder",
            Audience = "JobsFinder",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(other, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString() },
        });
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiFactory.TestSigningKey));
        var wrongAudience = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "JobsFinder",
            Audience = "someone-else",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString() },
        });
        var expired = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "JobsFinder",
            Audience = "JobsFinder",
            NotBefore = DateTime.UtcNow.AddMinutes(-30),
            Expires = DateTime.UtcNow.AddMinutes(-15),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString() },
        });
        var unsigned = Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + parts[1] + ".";

        foreach (var token in new[] { "garbage", tamperedSignature, wrongKey, wrongAudience, expired, unsigned })
        {
            var client = Anonymous();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.GetAsync("/api/jobs");
            await AssertProblem(response, HttpStatusCode.Unauthorized);
        }
    }

    private static string Base64Url(string s) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(s));

    [Fact]
    [Trait("REQ", "F1.1-BR5")]
    public async Task TC18_AnonymousEndpoints_AreReachableWithoutToken()
    {
        var client = Anonymous();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/register", new { email = "", password = "" })).StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new { email = "", password = "" })).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC7")]
    public async Task TC19_UnknownRoute_WithoutToken_IsNot200()
    {
        var response = await Anonymous().GetAsync($"/api/{Guid.NewGuid():N}");
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, response.StatusCode.ToString());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC1")]
    public async Task TC20_Logout_WithToken_Returns204()
    {
        var (reg, _) = await RegisterAsync();
        var token = (await Json(reg)).GetProperty("accessToken").GetString()!;
        var client = Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsync("/api/auth/logout", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR6")]
    public async Task TC21_TwoUsers_GetDistinctTenants_MatchingTokenClaims()
    {
        var (a, _) = await RegisterAsync();
        var (b, _) = await RegisterAsync();
        var ja = await Json(a);
        var jb = await Json(b);

        Assert.NotEqual(ja.GetProperty("user").GetProperty("tenantId").GetGuid(), jb.GetProperty("user").GetProperty("tenantId").GetGuid());
        var claim = new JsonWebTokenHandler().ReadJsonWebToken(ja.GetProperty("accessToken").GetString()).Claims
            .Single(c => c.Type == AuthClaims.TenantId).Value;
        Assert.Equal(ja.GetProperty("user").GetProperty("tenantId").GetGuid().ToString(), claim);
    }
}
