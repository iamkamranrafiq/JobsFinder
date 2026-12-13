using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>
/// F1.1-BR4: auth endpoints accept 10 requests per minute per client IP. Each test builds its own host with the real
/// limit (the shared factory raises it), so its in-memory limiter sees no other test's traffic.
/// </summary>
[Collection(ApiTestGroup.Name)]
public class AuthRateLimitTests(ApiFactory factory)
{
    private const int Limit = 10;

    /// <summary>TestServer has no client IP; this test-only header sets one, before the API's own middleware runs.</summary>
    private const string TestIpHeader = "X-Test-Remote-Ip";

    private WebApplicationFactory<Program> LimitedHost(string permitLimit = "10") =>
        factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("RateLimiting:Auth:PermitLimit", permitLimit);
            b.ConfigureTestServices(s => s.AddTransient<IStartupFilter, TestRemoteIpStartupFilter>());
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, string ip)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = null;
        client.DefaultRequestHeaders.Add(TestIpHeader, ip);
        return client;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string path = "/api/auth/login") =>
        client.PostAsJsonAsync(path, new { email = $"nobody-{Guid.NewGuid():N}@example.com", password = "wrong password!" });

    private static Task<HttpResponseMessage> CallAsync(HttpClient client, string route) => route switch
    {
        "register" => client.PostAsJsonAsync("/api/auth/register", new { email = "not-an-email", password = "x" }),
        "login" => LoginAsync(client),
        _ => client.PostAsync($"/api/auth/{route}", content: null),
    };

    private static async Task UseUpAsync(HttpClient client, string route = "login")
    {
        for (var i = 0; i < Limit; i++)
        {
            var response = await CallAsync(client, route);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    [Fact]
    public async Task AuthEndpoint_EleventhRequestInAMinute_Returns429ProblemDetails_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.10");
        await UseUpAsync(client);

        var response = await LoginAsync(client);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("auth_rate_limited", problem.GetProperty("code").GetString());
        Assert.Equal(429, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("title").GetString()));
        var retryAfter = Assert.Single(response.Headers.GetValues("Retry-After"));
        Assert.InRange(int.Parse(retryAfter, System.Globalization.CultureInfo.InvariantCulture), 1, 60);
    }

    [Fact]
    public async Task AuthRateLimit_IsPerClientIp_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var first = Client(host, "203.0.113.20");
        using var second = Client(host, "203.0.113.21");
        await UseUpAsync(first);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(first)).StatusCode);

        var other = await LoginAsync(second);

        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
    }

    [Theory]
    [InlineData("register")]
    [InlineData("login")]
    [InlineData("refresh")]
    [InlineData("logout")]
    public async Task AuthRateLimit_CoversEveryAuthEndpoint_F1_1_BR4(string route)
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.30");
        await UseUpAsync(client, route);

        var response = await CallAsync(client, route);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task AuthRateLimit_IsPerEndpoint_SoFailedSignInsDoNotBlockRefresh_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.40");
        await UseUpAsync(client, "login");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(client)).StatusCode);

        var refresh = await CallAsync(client, "refresh");

        Assert.NotEqual(HttpStatusCode.TooManyRequests, refresh.StatusCode);
    }

    [Fact]
    public async Task AuthRateLimit_DifferentlyCasedPath_SharesTheBucket_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.50");
        await UseUpAsync(client, "login");

        var response = await LoginAsync(client, "/api/auth/LOGIN");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task AuthRateLimit_DoesNotLimitOtherEndpoints_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.60");
        await UseUpAsync(client, "login");

        for (var i = 0; i < Limit + 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        }
    }

    [Fact]
    public async Task AuthRateLimit_BehindTrustedProxy_UsesTheForwardedClientIp_F1_1_BR4()
    {
        // The request comes from loopback (a trusted proxy by default), as from the compose web container.
        await using var host = LimitedHost();
        using var first = Client(host, "127.0.0.1");
        first.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.1");
        using var second = Client(host, "127.0.0.1");
        second.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.2");
        await UseUpAsync(first);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(first)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(second)).StatusCode);
    }

    [Fact]
    public async Task AuthRateLimit_UntrustedCaller_CannotPickItsBucketWithXForwardedFor_F1_1_BR4()
    {
        await using var host = LimitedHost();
        using var client = Client(host, "203.0.113.70");
        await UseUpAsync(client);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.3");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(client)).StatusCode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void AuthRateLimit_InvalidLimit_StopsStartup_F1_1_BR4(string permitLimit)
    {
        using var host = LimitedHost(permitLimit);

        Assert.ThrowsAny<Exception>(() => host.CreateClient());
    }

    private sealed class TestRemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                if (IPAddress.TryParse(http.Request.Headers[TestIpHeader].ToString(), out var ip))
                {
                    http.Connection.RemoteIpAddress = ip;
                }

                return nextMiddleware(http);
            });
            next(app);
        };
    }
}
