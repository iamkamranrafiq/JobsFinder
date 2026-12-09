using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace JobsFinder.IntegrationTests.Auth;

[Collection(ApiTestGroup.Name)]
public class AuthEndpointsTests(ApiFactory factory)
{
    private const string GoodPassword = "correct horse battery staple";

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static async Task<AuthResultDto> RegisterAsync(HttpClient client, string email, string password = GoodPassword)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
    }

    private static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    private static string[] PasswordErrors(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateObject()
            .Where(p => p.Name.Equals("password", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Value.EnumerateArray().Select(e => e.GetString()!))];

    [Fact]
    public async Task Register_ValidDetails_CreatesAccountAndTenantAndSignsIn_F1_1_AC1()
    {
        using var client = Anonymous();
        var email = NewEmail();

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        Assert.Equal(email, result.User.Email);
        Assert.InRange(result.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));

        // An account and a tenant exist, linked 1:1 (F1.1-BR6).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == result.User.Id);
            Assert.Equal(result.User.TenantId, user.TenantId);
            Assert.True(await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == result.User.TenantId));
        }

        // The token carries the tenant, and signs the user in on a protected endpoint.
        var token = new JsonWebToken(result.AccessToken);
        Assert.Equal(result.User.TenantId.ToString(), token.GetClaim(AuthClaims.TenantId).Value);
        Assert.Equal(result.User.Id.ToString(), token.Subject);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Register_TwoUsers_GetTheirOwnTenants_F1_1_BR6()
    {
        using var client = Anonymous();

        var a = await RegisterAsync(client, NewEmail());
        var b = await RegisterAsync(client, NewEmail());

        Assert.NotEqual(a.User.TenantId, b.User.TenantId);
    }

    [Fact]
    public async Task Register_RoleOrTenantInBody_IsIgnored_F1_1_AC1()
    {
        using var client = Anonymous();
        var smuggledTenant = Guid.NewGuid();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            email = NewEmail(),
            password = GoodPassword,
            role = "Operator",
            tenantId = smuggledTenant,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        Assert.NotEqual(smuggledTenant, result.User.TenantId);
        Assert.Null(new JsonWebToken(result.AccessToken).Claims.FirstOrDefault(c => c.Type is "role" or "roles"));
    }

    [Fact]
    public async Task Register_DuplicateEmailInAnyCase_Returns409_F1_1_AC1()
    {
        using var client = Anonymous();
        var email = NewEmail();
        await RegisterAsync(client, email);

        var again = await client.PostAsJsonAsync("/api/auth/register", new { email = email.ToUpperInvariant(), password = GoodPassword });

        var problem = await AssertProblemAsync(again, HttpStatusCode.Conflict, "auth_email_taken");
        Assert.Equal("An account with this email already exists.", problem.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("123456789")]
    public async Task Register_PasswordUnder10Characters_Returns400WithReason_F1_1_AC2(string password)
    {
        using var client = Anonymous();
        var email = NewEmail();

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password });

        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
        Assert.Contains(AuthErrors.PasswordTooShortMessage, PasswordErrors(problem));
        await AssertNoAccountAsync(email);
    }

    [Theory]
    [InlineData("password123")]
    [InlineData("Password123")]
    [InlineData("1234567890")]
    [InlineData("qwertyuiop")]
    public async Task Register_BreachedPassword_Returns400WithReason_F1_1_AC2(string password)
    {
        using var client = Anonymous();
        var email = NewEmail();

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password });

        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
        Assert.Contains(AuthErrors.PasswordBreachedMessage, PasswordErrors(problem));
        await AssertNoAccountAsync(email);
    }

    [Fact]
    public async Task Register_StoresIdentityPbkdf2HashNotThePassword_F1_1_BR1()
    {
        using var client = Anonymous();
        var result = await RegisterAsync(client, NewEmail());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hash = await db.Users.AsNoTracking().Where(u => u.Id == result.User.Id).Select(u => u.PasswordHash).SingleAsync();

        Assert.NotNull(hash);
        Assert.DoesNotContain(GoodPassword, hash, StringComparison.Ordinal);
        // Identity's v3 format: marker byte 0x01, PBKDF2 with HMAC-SHA512.
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(0x01, bytes[0]);
        Assert.Equal(2, (bytes[1] << 24) | (bytes[2] << 16) | (bytes[3] << 8) | bytes[4]);
    }

    [Fact]
    public async Task Login_ValidCredentials_ReturnsTokenThatSignsIn_F1_1_AC1()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var registered = await RegisterAsync(client, email);

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = email.ToUpperInvariant(), password = GoodPassword });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        Assert.Equal(registered.User, result.User);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Login_WrongPasswordOrUnknownEmail_Return401WithTheSameProblem_F1_1_AC1()
    {
        using var client = Anonymous();
        var email = NewEmail();
        await RegisterAsync(client, email);

        var wrongPassword = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "not the right password" });
        var unknownEmail = await client.PostAsJsonAsync("/api/auth/login", new { email = NewEmail(), password = GoodPassword });

        var a = await AssertProblemAsync(wrongPassword, HttpStatusCode.Unauthorized, "auth_invalid_credentials");
        var b = await AssertProblemAsync(unknownEmail, HttpStatusCode.Unauthorized, "auth_invalid_credentials");
        Assert.Equal(a.GetProperty("title").GetString(), b.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Logout_SignedIn_Returns204_F1_1_AC1()
    {
        using var client = Anonymous();
        var result = await RegisterAsync(client, NewEmail());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);

        var response = await client.PostAsync("/api/auth/logout", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Logout_NotSignedIn_Returns401ProblemDetails_F1_1_AC7()
    {
        using var client = Anonymous();

        await AssertProblemAsync(await client.PostAsync("/api/auth/logout", null), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    private async Task AssertNoAccountAsync(string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var normalized = email.ToUpperInvariant();
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.NormalizedEmail == normalized));
    }
}
