using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Domain.Auth;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>JF-22: rotating refresh tokens in an httpOnly cookie, with reuse detection (F1.1-AC4, AC5, BR2).</summary>
[Collection(ApiTestGroup.Name)]
public class RefreshTokenTests(ApiFactory factory)
{
    private const string GoodPassword = "correct horse battery staple";
    private const string CookieName = "jf_refresh";

    /// <summary>One signed-in device: its access token and its current refresh token.</summary>
    private sealed record Device(string AccessToken, string RefreshToken, AuthUserDto User);

    private static string NewEmail() => $"rt-{Guid.NewGuid():N}@example.com";

    private static IEnumerable<string> PropertyNames(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => PropertyNames(p.Value).Prepend(p.Name)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(PropertyNames),
            _ => [],
        };

    private static Task<HttpResponseMessage> LogoutAsync(HttpClient client, string? accessToken, string? refreshToken, bool clientHeader = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (refreshToken is not null)
        {
            request.Headers.Add(HeaderNames.Cookie, $"{CookieName}={refreshToken}");
        }

        if (clientHeader)
        {
            request.Headers.Add("X-JobsFinder-Client", "web");
        }

        return client.SendAsync(request);
    }

    // Cookies are handled by hand: the cookie is Secure and the test server speaks http.
    private HttpClient Anonymous()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static SetCookieHeaderValue? RefreshCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues(HeaderNames.SetCookie, out var values)
            ? SetCookieHeaderValue.ParseList([.. values]).LastOrDefault(c => c.Name == CookieName)
            : null;

    private static async Task<Device> ToDeviceAsync(HttpResponseMessage response)
    {
        var body = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        var cookie = RefreshCookie(response);
        Assert.NotNull(cookie);
        return new Device(body.AccessToken, cookie.Value.ToString(), body.User);
    }

    private static async Task<Device> RegisterAsync(HttpClient client, string email)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ToDeviceAsync(response);
    }

    private static async Task<Device> LoginAsync(HttpClient client, string email)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ToDeviceAsync(response);
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string? refreshToken, bool clientHeader = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        if (refreshToken is not null)
        {
            request.Headers.Add(HeaderNames.Cookie, $"{CookieName}={refreshToken}");
        }

        if (clientHeader)
        {
            request.Headers.Add("X-JobsFinder-Client", "web");
        }

        return client.SendAsync(request);
    }

    private static async Task<HttpStatusCode> GetJobsStatusAsync(HttpClient client, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (await client.SendAsync(request)).StatusCode;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }

    private static string Sha256Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<List<AuthSession>> SessionsOfAsync(Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuthSessions.AsNoTracking().Where(s => s.UserId == userId).ToListAsync();
    }

    [Fact]
    public async Task Refresh_ExpiredAccessTokenValidCookie_ReturnsNewPairAndOldTokenStopsWorking_F1_1_AC4()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        // The access token has expired; only the refresh cookie matters.
        var sid = Guid.Parse(new JsonWebToken(device.AccessToken).GetClaim(AuthClaims.SessionId).Value);
        var expired = ApiFactory.IssueToken(device.User, new ShiftedTime(TimeSpan.FromHours(-1)), sid);
        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, expired));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expired);
        request.Headers.Add(HeaderNames.Cookie, $"{CookieName}={device.RefreshToken}");
        request.Headers.Add("X-JobsFinder-Client", "web");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var next = await ToDeviceAsync(response);
        Assert.NotEqual(device.RefreshToken, next.RefreshToken);
        Assert.NotEqual(device.AccessToken, next.AccessToken);
        Assert.Equal(device.User, next.User);
        Assert.Equal(sid.ToString(), new JsonWebToken(next.AccessToken).GetClaim(AuthClaims.SessionId).Value);
        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, next.AccessToken));

        // The old refresh token stops working.
        await AssertProblemAsync(await RefreshAsync(client, device.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");
    }

    [Fact]
    public async Task Refresh_RotatesOnEveryUse_F1_1_AC4()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());
        var seen = new HashSet<string> { device.RefreshToken };

        for (var i = 0; i < 3; i++)
        {
            var response = await RefreshAsync(client, device.RefreshToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            device = await ToDeviceAsync(response);
            Assert.True(seen.Add(device.RefreshToken), "A refresh returned a token that was already issued.");
        }

        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, device.AccessToken));
    }

    [Fact]
    public async Task SignIn_SetsHttpOnlySecureStrictCookieScopedToAuth_AndBodyHasNoRefreshToken_F1_1_AC4()
    {
        using var client = Anonymous();
        var email = NewEmail();
        await RegisterAsync(client, email);

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = GoodPassword });

        var cookie = RefreshCookie(response);
        Assert.NotNull(cookie);
        Assert.True(cookie.HttpOnly);
        Assert.True(cookie.Secure);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, cookie.SameSite);
        Assert.Equal("/api/auth", cookie.Path.ToString());

        // The token value is nowhere in the body, and no property carries a refresh token.
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(cookie.Value.ToString(), body, StringComparison.Ordinal);
        Assert.DoesNotContain(PropertyNames(JsonDocument.Parse(body).RootElement), n => n.Contains("refresh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Refresh_NoCookie_Returns401_F1_1_AC4()
    {
        using var client = Anonymous();

        await AssertProblemAsync(await RefreshAsync(client, refreshToken: null), HttpStatusCode.Unauthorized, "auth_session_expired");
    }

    [Theory]
    [InlineData("not-a-real-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Refresh_UnknownCookie_Returns401AndClearsTheCookie_F1_1_AC4(string token)
    {
        using var client = Anonymous();

        var response = await RefreshAsync(client, token);

        await AssertProblemAsync(response, HttpStatusCode.Unauthorized, "auth_session_expired");
        var cleared = RefreshCookie(response);
        Assert.NotNull(cleared);
        Assert.True(cleared.Expires < DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Refresh_NoClientHeader_Returns400AndKeepsTheTokenUsable_F1_1_AC4()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        await AssertProblemAsync(await RefreshAsync(client, device.RefreshToken, clientHeader: false), HttpStatusCode.BadRequest, "auth_client_header_required");

        // Refused before the token was looked at, so it was not consumed.
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, device.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Refresh_ReusedToken_RevokesEverySessionOfTheUser_F1_1_AC5()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var laptop = await RegisterAsync(client, email);
        var phone = await LoginAsync(client, email);

        var rotated = await ToDeviceAsync(await RefreshAsync(client, laptop.RefreshToken));

        // Someone presents the already rotated token.
        await AssertProblemAsync(await RefreshAsync(client, laptop.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");

        // Every session of the user is over: refresh tokens and access tokens alike.
        await AssertProblemAsync(await RefreshAsync(client, rotated.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");
        await AssertProblemAsync(await RefreshAsync(client, phone.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");
        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, rotated.AccessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, phone.AccessToken));

        var sessions = await SessionsOfAsync(laptop.User.Id);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.Equal(SessionRevokedReason.RefreshTokenReuse, s.RevokedReason));
    }

    [Fact]
    public async Task Refresh_ReusedTokenOfARevokedSession_DoesNotEndLaterSessions_F1_1_AC5()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var stolen = await RegisterAsync(client, email);
        await RefreshAsync(client, stolen.RefreshToken);
        await RefreshAsync(client, stolen.RefreshToken); // reuse: everything revoked

        // The user signs in again; the old stolen token must not keep ending the new session.
        var fresh = await LoginAsync(client, email);
        await AssertProblemAsync(await RefreshAsync(client, stolen.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");

        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, fresh.AccessToken));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, fresh.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Refresh_SameTokenTwiceConcurrently_OneSucceedsAndReuseIsDetected_F1_1_AC5()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        var responses = await Task.WhenAll(RefreshAsync(client, device.RefreshToken), RefreshAsync(client, device.RefreshToken));

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.Unauthorized],
            responses.Select(r => r.StatusCode).Order().ToArray());
        var session = Assert.Single(await SessionsOfAsync(device.User.Id));
        Assert.Equal(SessionRevokedReason.RefreshTokenReuse, session.RevokedReason);
    }

    [Fact]
    public async Task Refresh_ExpiredRefreshToken_Returns401_F1_1_BR2()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hash = Sha256Hex(device.RefreshToken);
            var past = DateTimeOffset.UtcNow.AddSeconds(-1);
            Assert.Equal(1, await db.RefreshTokens.Where(t => t.TokenHash == hash).ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, past)));
        }

        await AssertProblemAsync(await RefreshAsync(client, device.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");

        // Expiry is not reuse: the session itself is not revoked.
        Assert.Null(Assert.Single(await SessionsOfAsync(device.User.Id)).RevokedAt);
    }

    [Fact]
    public async Task Refresh_CookieAndTokenExpireIn7Days_AccessTokenIn15Minutes_F1_1_BR2()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        var response = await RefreshAsync(client, device.RefreshToken);

        var cookie = RefreshCookie(response);
        Assert.NotNull(cookie);
        var sevenDays = DateTimeOffset.UtcNow.AddDays(7);
        Assert.InRange(cookie.Expires!.Value, sevenDays.AddMinutes(-1), sevenDays.AddMinutes(1));
        var body = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        Assert.InRange(body.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hash = Sha256Hex(cookie.Value.ToString());
        var stored = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == hash);
        Assert.InRange(stored.ExpiresAt, sevenDays.AddMinutes(-1), sevenDays.AddMinutes(1));
    }

    [Fact]
    public async Task RefreshTokens_StoredHashedNotRaw_F1_1_BR2()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hash = Sha256Hex(device.RefreshToken);
        Assert.True(await db.RefreshTokens.AsNoTracking().AnyAsync(t => t.TokenHash == hash));
        Assert.False(await db.RefreshTokens.AsNoTracking().AnyAsync(t => t.TokenHash == device.RefreshToken));
    }

    [Fact]
    public async Task Login_SecondDevice_GetsOwnFamilyAndBothStayValid_F1_1_Edge()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var laptop = await RegisterAsync(client, email);
        var phone = await LoginAsync(client, email);

        Assert.NotEqual(
            new JsonWebToken(laptop.AccessToken).GetClaim(AuthClaims.SessionId).Value,
            new JsonWebToken(phone.AccessToken).GetClaim(AuthClaims.SessionId).Value);

        var laptopNext = await ToDeviceAsync(await RefreshAsync(client, laptop.RefreshToken));
        var phoneNext = await ToDeviceAsync(await RefreshAsync(client, phone.RefreshToken));

        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, laptopNext.AccessToken));
        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, phoneNext.AccessToken));
        Assert.Equal(2, (await SessionsOfAsync(laptop.User.Id)).Count(s => s.RevokedAt is null));
    }

    [Fact]
    public async Task Logout_RevokesThisSessionOnly_AccessAndRefreshStopWorking_F1_1_AC5()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var laptop = await RegisterAsync(client, email);
        var phone = await LoginAsync(client, email);

        using var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", laptop.AccessToken);
        var response = await client.SendAsync(logout);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cleared = RefreshCookie(response);
        Assert.NotNull(cleared);
        Assert.True(cleared.Expires < DateTimeOffset.UtcNow);
        Assert.Equal("/api/auth", cleared.Path.ToString());

        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, laptop.AccessToken));
        await AssertProblemAsync(await RefreshAsync(client, laptop.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");

        // The other device is untouched.
        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, phone.AccessToken));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, phone.RefreshToken)).StatusCode);
        var sessions = await SessionsOfAsync(laptop.User.Id);
        Assert.Equal(SessionRevokedReason.SignedOut, Assert.Single(sessions, s => s.RevokedAt is not null).RevokedReason);
    }

    [Fact]
    public async Task ProtectedEndpoint_TokenForUnknownSession_Returns401_F1_1_AC5()
    {
        using var client = Anonymous();

        var unknownSession = ApiFactory.IssueToken(sessionId: Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, unknownSession));
        Assert.Equal(HttpStatusCode.OK, await GetJobsStatusAsync(client, ApiFactory.IssueToken()));
    }

    [Fact]
    public async Task ProtectedEndpoint_SessionOfAnotherUser_Returns401_F1_1_AC5()
    {
        using var client = Anonymous();
        var other = await RegisterAsync(client, NewEmail());
        var otherSid = Guid.Parse(new JsonWebToken(other.AccessToken).GetClaim(AuthClaims.SessionId).Value);

        // A token for the test user that names someone else's session is refused.
        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, ApiFactory.IssueToken(sessionId: otherSid)));
    }

    [Fact]
    public async Task ProtectedEndpoint_ValidTokenWithoutSessionClaim_Returns401ProblemDetails_F1_1_AC5()
    {
        using var client = Anonymous();
        // Correctly signed, right issuer and audience, unexpired, the test user's real claims: only `sid` is missing,
        // like every access token issued before JF-22.
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiFactory.TestSigningKey));
        var noSid = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "JobsFinder",
            Audience = "JobsFinder",
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                [AuthClaims.UserId] = ApiFactory.TestUser.Id.ToString(),
                [AuthClaims.Email] = ApiFactory.TestUser.Email,
                [AuthClaims.TenantId] = ApiFactory.TestUser.TenantId.ToString(),
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", noSid);

        await AssertProblemAsync(await client.SendAsync(request), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Logout_ExpiredAccessTokenWithRefreshCookie_RevokesSessionAndClearsCookie_F1_1_AC5()
    {
        using var client = Anonymous();
        var email = NewEmail();
        var laptop = await RegisterAsync(client, email);
        var phone = await LoginAsync(client, email);
        var sid = Guid.Parse(new JsonWebToken(laptop.AccessToken).GetClaim(AuthClaims.SessionId).Value);
        var expired = ApiFactory.IssueToken(laptop.User, new ShiftedTime(TimeSpan.FromHours(-1)), sid);

        var response = await LogoutAsync(client, expired, laptop.RefreshToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cleared = RefreshCookie(response);
        Assert.NotNull(cleared);
        Assert.True(cleared.Expires < DateTimeOffset.UtcNow);

        // The cookie can no longer be swapped for an access token; the other device is untouched.
        await AssertProblemAsync(await RefreshAsync(client, laptop.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");
        var sessions = await SessionsOfAsync(laptop.User.Id);
        Assert.Equal(SessionRevokedReason.SignedOut, sessions.Single(s => s.Id == sid).RevokedReason);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, phone.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Logout_RefreshCookieOnly_RevokesSession_F1_1_AC5()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        Assert.Equal(HttpStatusCode.NoContent, (await LogoutAsync(client, accessToken: null, device.RefreshToken)).StatusCode);

        await AssertProblemAsync(await RefreshAsync(client, device.RefreshToken), HttpStatusCode.Unauthorized, "auth_session_expired");
        Assert.Equal(HttpStatusCode.Unauthorized, await GetJobsStatusAsync(client, device.AccessToken));
    }

    [Fact]
    public async Task Logout_CookieWithoutClientHeaderAndNoAccessToken_Returns401AndKeepsTheSession_F1_1_AC5()
    {
        using var client = Anonymous();
        var device = await RegisterAsync(client, NewEmail());

        // A cross-site form cannot send the header, so it cannot sign the user out through the cookie.
        await AssertProblemAsync(
            await LogoutAsync(client, accessToken: null, device.RefreshToken, clientHeader: false),
            HttpStatusCode.Unauthorized,
            "unauthenticated");

        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, device.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Logout_ExpiredAccessTokenAndNoCookie_Returns401_F1_1_AC7()
    {
        using var client = Anonymous();
        var expired = ApiFactory.IssueToken(time: new ShiftedTime(TimeSpan.FromHours(-1)));

        var response = await LogoutAsync(client, expired, refreshToken: null);

        await AssertProblemAsync(response, HttpStatusCode.Unauthorized, "unauthenticated");
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    private sealed class ShiftedTime(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
    }
}
