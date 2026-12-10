using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.QA.JF22;

/// <summary>Independent QA of JF-22: rotating refresh tokens and reuse detection (F1.1-AC4, AC5, BR2).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class RefreshQaTests(ApiFactory factory)
{
    private const string GoodPassword = "qa-correct-horse-battery";
    private const string CookieName = "jf_refresh";
    private const string ClientHeader = "X-JobsFinder-Client";

    private static string NewEmail() => $"qa22-{Guid.NewGuid():N}@example.com";

    // The factory's clients carry the shared test user's bearer token; drop it so a test never signs that user out.
    private HttpClient NewClient()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static string? CookieValue(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        var line = values.FirstOrDefault(v => v.StartsWith(CookieName + "=", StringComparison.Ordinal));
        return line?.Split(';')[0][(CookieName.Length + 1)..];
    }

    private static string? RawCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(CookieName + "=", StringComparison.Ordinal))
            : null;

    /// <summary>A signed-in device: its access token and its current refresh token.</summary>
    private sealed record Device(string Access, string Refresh, Guid UserId, string Email);

    private async Task<Device> RegisterAsync()
    {
        var email = NewEmail();
        var response = await NewClient().PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await Json(response);
        return new Device(body.GetProperty("accessToken").GetString()!, CookieValue(response)!, body.GetProperty("user").GetProperty("id").GetGuid(), email);
    }

    private async Task<Device> LoginAsync(Device of)
    {
        var response = await NewClient().PostAsJsonAsync("/api/auth/login", new { email = of.Email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        return new Device(body.GetProperty("accessToken").GetString()!, CookieValue(response)!, of.UserId, of.Email);
    }

    private static HttpRequestMessage Post(string url, string? refresh, bool header = true, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (refresh is not null)
        {
            request.Headers.Add("Cookie", $"{CookieName}={refresh}");
        }

        if (header)
        {
            request.Headers.Add(ClientHeader, "web");
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return request;
    }

    private Task<HttpResponseMessage> RefreshAsync(string? refresh, bool header = true, string? bearer = null) =>
        NewClient().SendAsync(Post("/api/auth/refresh", refresh, header, bearer));

    private async Task<HttpStatusCode> JobsStatus(string access)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return (await NewClient().SendAsync(request)).StatusCode;
    }

    private static async Task AssertSessionExpired(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("auth_session_expired", (await Json(response)).GetProperty("code").GetString());
    }

    private sealed class PastTime(TimeSpan ago) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow - ago;
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC01_Refresh_ValidToken_ReturnsNewPair()
    {
        var device = await RegisterAsync();

        var response = await RefreshAsync(device.Refresh);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = await Json(response);
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("accessToken").GetString()));
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.Equal(device.Email, body.GetProperty("user").GetProperty("email").GetString());
        var next = CookieValue(response);
        Assert.False(string.IsNullOrEmpty(next));
        Assert.NotEqual(device.Refresh, next);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC02_Refresh_WithExpiredAccessToken_StillSucceeds()
    {
        var device = await RegisterAsync();
        var user = new AuthUserDto(device.UserId, Guid.NewGuid(), device.Email);
        var expired = ApiFactory.IssueToken(user, new PastTime(TimeSpan.FromHours(2)), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, await JobsStatus(expired));

        var response = await RefreshAsync(device.Refresh, bearer: expired);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC03_Refresh_NewAccessToken_WorksOnProtectedEndpoint()
    {
        var device = await RegisterAsync();
        var response = await RefreshAsync(device.Refresh);
        var access = (await Json(response)).GetProperty("accessToken").GetString()!;

        Assert.Equal(HttpStatusCode.OK, await JobsStatus(access));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC04_Refresh_OldTokenAfterRotation_Returns401()
    {
        var device = await RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(device.Refresh)).StatusCode);

        await AssertSessionExpired(await RefreshAsync(device.Refresh));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC05_Refresh_ChainOfFiveRotations_AllWork()
    {
        var token = (await RegisterAsync()).Refresh;
        for (var i = 0; i < 5; i++)
        {
            var response = await RefreshAsync(token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            token = CookieValue(response)!;
        }
    }

    [Fact]
    [Trait("REQ", "F1.1-AC5")]
    public async Task TC06_Reuse_RevokesAllSessionsOfUser()
    {
        var a = await RegisterAsync();
        var b = await LoginAsync(a);
        var rotated = await RefreshAsync(a.Refresh);
        var a2Access = (await Json(rotated)).GetProperty("accessToken").GetString()!;
        var a2Refresh = CookieValue(rotated)!;
        Assert.Equal(HttpStatusCode.OK, await JobsStatus(b.Access));

        await AssertSessionExpired(await RefreshAsync(a.Refresh));

        await AssertSessionExpired(await RefreshAsync(a2Refresh));
        await AssertSessionExpired(await RefreshAsync(b.Refresh));
        Assert.Equal(HttpStatusCode.Unauthorized, await JobsStatus(a2Access));
        Assert.Equal(HttpStatusCode.Unauthorized, await JobsStatus(b.Access));
        Assert.Equal(HttpStatusCode.Unauthorized, await JobsStatus(a.Access));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR2")]
    public async Task TC07_Login_SetsHardenedCookie_AndNoTokenInBody()
    {
        var device = await RegisterAsync();
        var response = await NewClient().PostAsJsonAsync("/api/auth/login", new { email = device.Email, password = GoodPassword });

        var raw = RawCookie(response);
        Assert.NotNull(raw);
        Assert.Contains("httponly", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth", raw, StringComparison.OrdinalIgnoreCase);
        var expiresPart = raw.Split(';').Select(p => p.Trim()).First(p => p.StartsWith("expires=", StringComparison.OrdinalIgnoreCase));
        var expires = DateTimeOffset.Parse(expiresPart["expires=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange((expires - DateTimeOffset.UtcNow).TotalDays, 6.9, 7.1);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(CookieValue(response)!, text, StringComparison.Ordinal);
        Assert.False((await Json(response)).TryGetProperty("refreshToken", out _));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR2")]
    public async Task TC08_Refresh_TokenPastSevenDays_Returns401()
    {
        var device = await RegisterAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync(
                $"""UPDATE refresh_tokens SET "ExpiresAt" = {DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE "SessionId" IN (SELECT "Id" FROM auth_sessions WHERE "UserId" = {device.UserId})""");
        }

        await AssertSessionExpired(await RefreshAsync(device.Refresh));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR2")]
    public async Task TC09_TwoDevices_HaveIndependentFamilies_BothStayValid()
    {
        var a = await RegisterAsync();
        var b = await LoginAsync(a);
        Assert.NotEqual(a.Refresh, b.Refresh);

        var ra = await RefreshAsync(a.Refresh);
        Assert.Equal(HttpStatusCode.OK, ra.StatusCode);
        var rb = await RefreshAsync(b.Refresh);
        Assert.Equal(HttpStatusCode.OK, rb.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await JobsStatus(a.Access));
        Assert.Equal(HttpStatusCode.OK, await JobsStatus(b.Access));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC10_Refresh_InvalidInputs_AreRejected()
    {
        var device = await RegisterAsync();

        await AssertSessionExpired(await RefreshAsync(null));
        await AssertSessionExpired(await RefreshAsync("garbage"));
        await AssertSessionExpired(await RefreshAsync(new string('a', 5000)));
        var tampered = device.Refresh[..^1] + (device.Refresh[^1] == 'A' ? 'B' : 'A');
        var tamperedResponse = await RefreshAsync(tampered);
        await AssertSessionExpired(tamperedResponse);
        Assert.Contains("expires=", RawCookie(tamperedResponse) ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var noHeader = await RefreshAsync(device.Refresh, header: false);
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
        var wrong = Post("/api/auth/refresh", device.Refresh, header: false);
        wrong.Headers.Add(ClientHeader, "mobile");
        Assert.Equal(HttpStatusCode.BadRequest, (await NewClient().SendAsync(wrong)).StatusCode);

        // None of the failed attempts killed the real session.
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(device.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC5")]
    public async Task TC11_Refresh_ParallelWithSameToken_OneWinsRestAreReuse()
    {
        var a = await RegisterAsync();
        var b = await LoginAsync(a);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RefreshAsync(a.Refresh)));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized));
        // A lost race counts as reuse: every session of the user is revoked.
        await AssertSessionExpired(await RefreshAsync(b.Refresh));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR2")]
    public async Task TC12_Register_IssuesUsableRefreshCookie()
    {
        var device = await RegisterAsync();
        Assert.False(string.IsNullOrEmpty(device.Refresh));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(device.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC5")]
    public async Task TC13_Reuse_DoesNotRevokeOtherUsersSessions()
    {
        var x = await RegisterAsync();
        var y = await RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(x.Refresh)).StatusCode);
        await AssertSessionExpired(await RefreshAsync(x.Refresh));

        Assert.Equal(HttpStatusCode.OK, await JobsStatus(y.Access));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(y.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC5")]
    public async Task TC14_OldTokenOfSignedOutSession_DoesNotRevokeOtherSessions()
    {
        var a = await RegisterAsync();
        var b = await LoginAsync(a);
        var logout = await NewClient().SendAsync(Post("/api/auth/logout", a.Refresh, bearer: a.Access));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        await AssertSessionExpired(await RefreshAsync(a.Refresh));

        Assert.Equal(HttpStatusCode.OK, await JobsStatus(b.Access));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(b.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC5")]
    public async Task TC15_Logout_WithBearer_EndsSession()
    {
        var a = await RegisterAsync();

        var response = await NewClient().SendAsync(Post("/api/auth/logout", null, header: false, bearer: a.Access));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await JobsStatus(a.Access));
        await AssertSessionExpired(await RefreshAsync(a.Refresh));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC16_Logout_WithCookieOnly_AfterAccessTokenExpired_EndsSessionOnly()
    {
        var a = await RegisterAsync();
        var b = await LoginAsync(a);

        var response = await NewClient().SendAsync(Post("/api/auth/logout", a.Refresh));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("expires=", RawCookie(response) ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertSessionExpired(await RefreshAsync(a.Refresh));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(b.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC7")]
    public async Task TC17_Logout_WithoutCredentials_Returns401()
    {
        var a = await RegisterAsync();

        var none = await NewClient().SendAsync(Post("/api/auth/logout", null, header: false));
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("application/problem+json", none.Content.Headers.ContentType?.MediaType);

        // The cookie alone, without the anti-CSRF header, must not sign anyone out.
        var noHeader = await NewClient().SendAsync(Post("/api/auth/logout", a.Refresh, header: false));
        Assert.Equal(HttpStatusCode.Unauthorized, noHeader.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(a.Refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR2")]
    public async Task TC18_Database_StoresOnlyHash_WithUniqueIndex()
    {
        var device = await RegisterAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hashes = await db.RefreshTokens
            .Where(t => db.AuthSessions.Any(s => s.Id == t.SessionId && s.UserId == device.UserId))
            .Select(t => t.TokenHash)
            .ToListAsync();

        Assert.Single(hashes);
        Assert.DoesNotContain(device.Refresh, hashes);
        Assert.Equal(64, hashes[0].Length);
        var unique = await db.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_indexes WHERE tablename = 'refresh_tokens' AND indexdef ILIKE '%UNIQUE%' AND indexdef ILIKE '%TokenHash%'")
            .SingleAsync();
        Assert.True(unique >= 1);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC4")]
    public async Task TC19_Refresh_WithGet_IsNotARefresh()
    {
        var response = await NewClient().GetAsync("/api/auth/refresh");
        // The fallback policy (F1.1-BR5) may answer 401 before routing answers 405; either way it is not a refresh.
        Assert.True(response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized, response.StatusCode.ToString());
        Assert.Null(CookieValue(response));
    }
}
