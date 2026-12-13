using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>
/// F1.1-AC7 / F1.1-BR5: every endpoint except an explicit allow-list requires sign-in. The endpoints are read
/// from the running app, so an endpoint added later is covered without changing this test.
/// </summary>
[Collection(ApiTestGroup.Name)]
public partial class ProtectedEndpointsTests(ApiFactory factory)
{
    /// <summary>The only anonymous endpoints (the OpenAPI document is mapped in Development only).</summary>
    private static readonly string[] AnonymousAllowList =
    [
        "GET /health",
        "POST /api/auth/register",
        "POST /api/auth/login",
        "POST /api/auth/refresh", // JF-22: the refresh cookie, not a bearer token, authenticates it.
        "POST /api/auth/logout", // JF-22: also works by refresh cookie once the access token has expired; 401 with neither.
        "POST /api/auth/mfa/verify", // JF-24: the code step of an MFA sign-in; the signed challenge authenticates it.
        "GET /openapi/{documentName}.json",
    ];

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private IReadOnlyList<(string Method, string Pattern, bool Anonymous)> Endpoints()
    {
        _ = factory.Server; // build the app so the endpoints exist
        return [.. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(m => (m, "/" + e.RoutePattern.RawText!.TrimStart('/'), e.Metadata.GetMetadata<IAllowAnonymous>() is not null)))];
    }

    private static string ConcreteUrl(string pattern) =>
        RouteParameter().Replace(pattern, m => m.Groups["constraint"].Value switch
        {
            "int" => "1",
            _ => Guid.NewGuid().ToString(),
        });

    private static async Task AssertUnauthenticatedProblemAsync(HttpResponseMessage response, string what)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{what} answered {(int)response.StatusCode}, expected 401.");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(401, problem.GetProperty("status").GetInt32());
        Assert.Equal("unauthenticated", problem.GetProperty("code").GetString());
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    [Fact]
    public void Endpoints_OnlyTheAllowListIsAnonymous_F1_1_BR5()
    {
        var anonymous = Endpoints().Where(e => e.Anonymous).Select(e => $"{e.Method} {e.Pattern}").Order().ToArray();

        Assert.Equal(AnonymousAllowList.Order(), anonymous);
    }

    [Fact]
    public async Task ProtectedEndpoints_NoToken_Return401ProblemDetails_F1_1_AC7()
    {
        using var client = Anonymous();
        var protectedEndpoints = Endpoints().Where(e => !e.Anonymous).ToList();
        // 14 since JF-22 made /api/auth/logout anonymous-capable (it still answers 401 without credentials).
        Assert.True(protectedEndpoints.Count >= 14, $"Only {protectedEndpoints.Count} protected endpoints found.");

        foreach (var (method, pattern, _) in protectedEndpoints)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), ConcreteUrl(pattern));
            if (method is "POST" or "PUT" or "PATCH")
            {
                request.Content = JsonContent.Create(new { });
            }

            await AssertUnauthenticatedProblemAsync(await client.SendAsync(request), $"{method} {pattern}");
        }
    }

    [Fact]
    public async Task UnknownApiRoute_NoToken_Returns401_F1_1_AC7()
    {
        using var client = Anonymous();

        await AssertUnauthenticatedProblemAsync(await client.GetAsync("/api/not-a-route"), "GET /api/not-a-route");
    }

    [Fact]
    public async Task ProtectedEndpoint_ExpiredToken_Returns401ProblemDetails_F1_1_AC7()
    {
        using var client = Anonymous();
        var issuedLongAgo = new ShiftedTime(TimeSpan.FromHours(-1));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.IssueToken(time: issuedLongAgo));

        await AssertUnauthenticatedProblemAsync(await client.GetAsync("/api/jobs"), "expired token");
    }

    [Fact]
    public async Task ProtectedEndpoint_TokenSignedWithAnotherKey_Returns401ProblemDetails_F1_1_AC7()
    {
        using var client = Anonymous();
        var otherKey = JwtSettings.From(new JwtOptions { SigningKey = "some-other-key-that-the-api-does-not-trust" }, isDevelopment: false);
        var forged = new JwtAccessTokenIssuer(otherKey, TimeProvider.System).Issue(ApiFactory.TestUser, ApiFactory.TestSessionId).Value;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", forged);

        await AssertUnauthenticatedProblemAsync(await client.GetAsync("/api/jobs"), "forged token");
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0.")]
    public async Task ProtectedEndpoint_MalformedOrUnsignedToken_Returns401ProblemDetails_F1_1_AC7(string token)
    {
        using var client = Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await AssertUnauthenticatedProblemAsync(await client.GetAsync("/api/jobs"), "malformed token");
    }

    [Fact]
    public async Task ProtectedEndpoint_ValidToken_IsServed_F1_1_AC7()
    {
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Health_NoToken_IsServed_F1_1_BR5()
    {
        using var client = Anonymous();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [GeneratedRegex(@"\{(?<name>[^}:?]+)(:(?<constraint>[^}?]+))?\??\}")]
    private static partial Regex RouteParameter();

    private sealed class ShiftedTime(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }
}
