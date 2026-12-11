using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.QA.JF23;

/// <summary>Independent QA of JF-23: account lockout (F1.1-AC3, BR3) and auth rate limiting (F1.1-BR4).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class LockoutRateLimitQaTests(ApiFactory factory)
{
    private const string Good = "qa-correct-horse-battery";
    private const string Bad = "qa-definitely-wrong-password";

    private static string NewEmail() => $"qa23-{Guid.NewGuid():N}@example.com";

    private static HttpClient Anonymous(WebApplicationFactory<Program> f)
    {
        var c = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Authorization = null;
        return c;
    }

    private HttpClient Anonymous() => Anonymous(factory);

    private WebApplicationFactory<Program> LimitedHost() =>
        factory.WithWebHostBuilder(b => b.UseSetting("RateLimiting:Auth:PermitLimit", "10"));

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await Json(r)).TryGetProperty("code", out var c) ? c.GetString() : null;

    private async Task<string> RegisterAsync()
    {
        var email = NewEmail();
        var r = await Anonymous().PostAsJsonAsync("/api/auth/register", new { email, password = Good });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return email;
    }

    private static Task<HttpResponseMessage> Login(HttpClient c, string email, string password) =>
        c.PostAsJsonAsync("/api/auth/login", new { email, password });

    private async Task<string> LockedUserAsync()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        for (var i = 0; i < 5; i++)
        {
            await Login(c, email, Bad);
        }

        return email;
    }

    private async Task<(DateTimeOffset? End, int Failed)> LockState(string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT "LockoutEnd", "AccessFailedCount" FROM users WHERE "NormalizedEmail" = @e""";
        var p = cmd.CreateParameter();
        p.ParameterName = "e";
        p.Value = email.ToUpperInvariant();
        cmd.Parameters.Add(p);
        await using var rd = await cmd.ExecuteReaderAsync();
        Assert.True(await rd.ReadAsync());
        return (rd.IsDBNull(0) ? null : rd.GetFieldValue<DateTimeOffset>(0), rd.GetInt32(1));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC01_FiveWrongPasswords_SixthWithRightPassword_IsRefusedLocked()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(c, email, Bad)).StatusCode);
        }

        var sixth = await Login(c, email, Good);
        Assert.Equal(HttpStatusCode.Unauthorized, sixth.StatusCode);
        Assert.Equal("auth_locked_out", await Code(sixth));
        Assert.False(sixth.Headers.Contains("Set-Cookie"));
        Assert.DoesNotContain("accessToken", await sixth.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC02_FourWrongPasswords_ThenRight_SignsIn()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(c, email, Bad)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await Login(c, email, Good)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC03_SuccessfulSignIn_ResetsTheFailureCount()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 4; i++)
            {
                await Login(c, email, Bad);
            }

            Assert.Equal(HttpStatusCode.OK, (await Login(c, email, Good)).StatusCode);
        }
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC04_Lock_LastsAboutFifteenMinutes()
    {
        var email = await LockedUserAsync();
        var (end, _) = await LockState(email);
        Assert.NotNull(end);
        var remaining = end!.Value - DateTimeOffset.UtcNow;
        Assert.InRange(remaining.TotalMinutes, 14, 15.1);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC05_AttemptsWhileLocked_DoNotExtendTheLock()
    {
        var email = await LockedUserAsync();
        var (before, _) = await LockState(email);
        var c = Anonymous();
        await Login(c, email, Bad);
        await Login(c, email, Good);
        await Login(c, email, Bad);
        var (after, _) = await LockState(email);
        Assert.Equal(before, after);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC06_AfterLockExpires_RightPasswordSignsIn()
    {
        var email = await LockedUserAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync(
                $"""UPDATE users SET "LockoutEnd" = {DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE "NormalizedEmail" = {email.ToUpperInvariant()}""");
        }

        Assert.Equal(HttpStatusCode.OK, (await Login(Anonymous(), email, Good)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC07_LockingOneUser_DoesNotAffectAnother()
    {
        var a = await LockedUserAsync();
        var b = await RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, (await Login(Anonymous(), b, Good)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(Anonymous(), a, Good)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC08_UnknownEmail_IsNeverReportedLocked()
    {
        var email = NewEmail();
        var c = Anonymous();
        for (var i = 0; i < 8; i++)
        {
            var r = await Login(c, email, Bad);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("auth_invalid_credentials", await Code(r));
        }
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC09_LockedResponse_IsProblemDetails_WithoutTimesOrCounts()
    {
        var email = await LockedUserAsync();
        var r = await Login(Anonymous(), email, Good);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("problem+json", r.Content.Headers.ContentType?.MediaType);
        var body = await r.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(401, json.GetProperty("status").GetInt32());
        Assert.DoesNotContain(email, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lockedUntil", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("remaining", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC10_EmailCasingAndWhitespace_CountTowardTheSameAccount()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        var variants = new[] { email.ToUpperInvariant(), email, $"  {email}  ", email.ToUpperInvariant(), email };
        foreach (var v in variants)
        {
            await Login(c, v, Bad);
        }

        var r = await Login(c, email, Good);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_locked_out", await Code(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC11_InvalidRequests_AreNotCountedAsWrongPasswords()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        for (var i = 0; i < 6; i++)
        {
            var bad = await Login(c, email, string.Empty);
            Assert.True((int)bad.StatusCode is >= 400 and < 500);
        }

        Assert.Equal(HttpStatusCode.OK, (await Login(c, email, Good)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC3")]
    public async Task TC12_ParallelWrongPasswords_StillLockTheAccount()
    {
        var email = await RegisterAsync();
        var c = Anonymous();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Login(c, email, Bad)));
        var r = await Login(c, email, Good);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC13_EleventhLoginInAMinute_Returns429ProblemDetails()
    {
        await using var host = LimitedHost();
        var c = Anonymous(host);
        var email = NewEmail();
        for (var i = 0; i < 10; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(c, email, Bad)).StatusCode);
        }

        var r = await Login(c, email, Bad);
        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
        Assert.Equal("auth_rate_limited", await Code(r));
        Assert.Contains("problem+json", r.Content.Headers.ContentType?.MediaType);
        Assert.True(r.Headers.TryGetValues("Retry-After", out var ra) && int.Parse(ra.First(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 60);
    }

    [Theory]
    [InlineData("/api/auth/register")]
    [InlineData("/api/auth/refresh")]
    [InlineData("/api/auth/logout")]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC14_EleventhRequestToEveryAuthEndpoint_Returns429(string path)
    {
        await using var host = LimitedHost();
        var c = Anonymous(host);
        HttpResponseMessage last = null!;
        for (var i = 0; i < 11; i++)
        {
            last = await c.PostAsJsonAsync(path, new { email = NewEmail(), password = Bad });
            if (i < 10)
            {
                Assert.NotEqual(HttpStatusCode.TooManyRequests, last.StatusCode);
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC15_NonAuthEndpoints_AreNotRateLimited()
    {
        await using var host = LimitedHost();
        var c = Anonymous(host);
        for (var i = 0; i < 15; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await c.GetAsync("/health")).StatusCode);
        }
    }

    private WebApplicationFactory<Program> HostFrom(string remoteIp) =>
        factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("RateLimiting:Auth:PermitLimit", "10");
            b.ConfigureServices(s => s.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter>(_ => new RemoteIpFilter(System.Net.IPAddress.Parse(remoteIp))));
        });

    private sealed class RemoteIpFilter(System.Net.IPAddress ip) : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) =>
            app =>
            {
                app.Use((ctx, n) =>
                {
                    ctx.Connection.RemoteIpAddress = ip;
                    return n();
                });
                next(app);
            };
    }

    private static async Task<HttpStatusCode> LoginFrom(HttpClient c, string xff)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { email = NewEmail(), password = Bad }) };
        req.Headers.Add("X-Forwarded-For", xff);
        return (await c.SendAsync(req)).StatusCode;
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC16_SpoofedForwardedFor_FromUntrustedPublicPeer_DoesNotGetAFreshBucket()
    {
        await using var host = HostFrom("198.51.100.7");
        var c = Anonymous(host);
        for (var i = 0; i < 10; i++)
        {
            await LoginFrom(c, "203.0.113.1");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginFrom(c, "203.0.113.99"));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC16b_BehindTrustedProxy_EachForwardedClientHasItsOwnBucket()
    {
        await using var host = HostFrom("127.0.0.1");
        var c = Anonymous(host);
        for (var i = 0; i < 10; i++)
        {
            await LoginFrom(c, "203.0.113.1");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginFrom(c, "203.0.113.1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFrom(c, "203.0.113.2"));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC17_LockoutAndRateLimit_Compose_EleventhIs429EvenForLockedAccount()
    {
        await using var host = LimitedHost();
        var c = Anonymous(host);
        var email = NewEmail();
        Assert.Equal(HttpStatusCode.Created, (await c.PostAsJsonAsync("/api/auth/register", new { email, password = Good })).StatusCode);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(c, email, Bad)).StatusCode);
        }

        for (var i = 0; i < 5; i++)
        {
            var r = await Login(c, email, Good);
            Assert.Equal("auth_locked_out", await Code(r));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(c, email, Good)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC18_RateLimitedBody_DoesNotLeakTheClientAddress()
    {
        await using var host = LimitedHost();
        var c = Anonymous(host);
        HttpResponseMessage last = null!;
        for (var i = 0; i < 11; i++)
        {
            last = await Login(c, NewEmail(), Bad);
        }

        var body = await last.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.DoesNotContain("127.0.0.1", body);
        Assert.DoesNotContain("::1", body);
    }
}
