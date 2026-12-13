using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>
/// F1.1-AC6: given MFA is enabled, login requires a valid TOTP code. Every test registers its own account and acts
/// with that account's token; the shared <see cref="ApiFactory.TestUser"/> is never touched.
/// </summary>
[Collection(ApiTestGroup.Name)]
public class MfaTests(ApiFactory factory)
{
    private const string Password = "correct horse battery staple";
    private const string CookieName = "jf_refresh";

    private sealed record Account(string Email, Guid UserId, HttpClient Client);

    /// <summary>
    /// Codes for one account, from the key setup returned, at the real time. A time step can be used only once, so
    /// each code is for a step after the last one used, while staying within one step of now (the accepted drift).
    /// </summary>
    private sealed class Authenticator(string key)
    {
        private long? _lastStep;

        /// <summary>The time step of the last code <see cref="NextCode"/> handed out.</summary>
        public long? LastStep => _lastStep;

        public string NextCode()
        {
            var now = Totp.TimeStep(DateTimeOffset.UtcNow);
            var step = _lastStep is { } last ? Math.Max(last + 1, now - 1) : now;
            _lastStep = step;
            return Totp.Compute(Totp.DecodeKey(key), step);
        }

        /// <summary>The code <see cref="NextCode"/> would return, without using up its step.</summary>
        public string PeekCode()
        {
            var last = _lastStep;
            var code = NextCode();
            _lastStep = last;
            return code;
        }

        /// <summary>A code that matches none of the steps around now.</summary>
        public string WrongCode()
        {
            var bytes = Totp.DecodeKey(key);
            var now = Totp.TimeStep(DateTimeOffset.UtcNow);
            var valid = Enumerable.Range(-2, 5).Select(d => Totp.Compute(bytes, now + d)).ToHashSet();
            return Enumerable.Range(0, 10).Select(i => new string((char)('0' + i), 6)).First(c => !valid.Contains(c));
        }
    }

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private async Task<Account> RegisterAsync()
    {
        var email = $"mfa-{Guid.NewGuid():N}@example.com";
        var response = await Anonymous().PostAsJsonAsync("/api/auth/register", new { email, password = Password });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.AccessToken);
        return new Account(email, body.User.Id, client);
    }

    private static async Task<Authenticator> SetUpAsync(Account account)
    {
        var response = await account.Client.PostAsync("/api/auth/mfa/setup", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setup = (await response.Content.ReadFromJsonAsync<MfaSetupDto>())!;
        return new Authenticator(setup.SharedKey);
    }

    private static Task<HttpResponseMessage> PostCodeAsync(Account account, string path, string code) =>
        account.Client.PostAsJsonAsync(path, new { code });

    private async Task<(Account Account, Authenticator App)> RegisterWithMfaAsync()
    {
        var account = await RegisterAsync();
        var app = await SetUpAsync(account);
        var enabled = await PostCodeAsync(account, "/api/auth/mfa/enable", app.NextCode());
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        return (account, app);
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string password = Password) =>
        Anonymous().PostAsJsonAsync("/api/auth/login", new { email, password });

    private async Task<MfaChallengeDto> ChallengeAsync(string email)
    {
        var response = await LoginAsync(email);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MfaChallengeDto>())!;
    }

    private Task<HttpResponseMessage> VerifyAsync(string mfaToken, string code) =>
        Anonymous().PostAsJsonAsync("/api/auth/mfa/verify", new { mfaToken, code });

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }

    private static bool HasRefreshCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues(HeaderNames.SetCookie, out var values)
        && SetCookieHeaderValue.ParseList([.. values]).Any(c => c.Name == CookieName && !string.IsNullOrEmpty(c.Value.Value));

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> SessionCountAsync(Guid userId) =>
        WithDbAsync(db => db.AuthSessions.AsNoTracking().CountAsync(s => s.UserId == userId));

    private Task<int> FailedCountAsync(Guid userId) =>
        WithDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.AccessFailedCount).SingleAsync());

    [Fact]
    public async Task Login_MfaEnabled_ReturnsChallengeWithoutSession_F1_1_AC6()
    {
        var (account, _) = await RegisterWithMfaAsync();
        var sessionsBefore = await SessionCountAsync(account.UserId);

        var response = await LoginAsync(account.Email);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.False(HasRefreshCookie(response));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrEmpty(body.GetProperty("mfaToken").GetString()));
        Assert.InRange(
            body.GetProperty("expiresAt").GetDateTimeOffset(),
            DateTimeOffset.UtcNow.AddMinutes(AuthLimits.MfaChallengeMinutes - 1),
            DateTimeOffset.UtcNow.AddMinutes(AuthLimits.MfaChallengeMinutes + 1));
        Assert.False(body.TryGetProperty("accessToken", out _));
        Assert.Equal(sessionsBefore, await SessionCountAsync(account.UserId));
    }

    [Fact]
    public async Task VerifyMfa_ValidCode_SignsIn_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var challenge = await ChallengeAsync(account.Email);
        var sessionsBefore = await SessionCountAsync(account.UserId);

        var response = await VerifyAsync(challenge.MfaToken, app.NextCode());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(HasRefreshCookie(response));
        var body = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        Assert.Equal(account.UserId, body.User.Id);
        Assert.Equal(sessionsBefore + 1, await SessionCountAsync(account.UserId));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/mfa")).StatusCode);
    }

    [Fact]
    public async Task VerifyMfa_WrongCode_IsRefused_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var challenge = await ChallengeAsync(account.Email);
        var sessionsBefore = await SessionCountAsync(account.UserId);

        var response = await VerifyAsync(challenge.MfaToken, app.WrongCode());

        await AssertProblemAsync(response, HttpStatusCode.Unauthorized, "auth_mfa_invalid_code");
        Assert.False(HasRefreshCookie(response));
        Assert.Equal(sessionsBefore, await SessionCountAsync(account.UserId));
        Assert.Equal(1, await FailedCountAsync(account.UserId));
    }

    [Fact]
    public async Task VerifyMfa_ReplayedCode_IsRefused_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var code = app.NextCode();
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync((await ChallengeAsync(account.Email)).MfaToken, code)).StatusCode);

        // Someone who saw the code tries it again with the password, inside the same 30 seconds.
        var replay = await VerifyAsync((await ChallengeAsync(account.Email)).MfaToken, code);

        await AssertProblemAsync(replay, HttpStatusCode.Unauthorized, "auth_mfa_invalid_code");
    }

    private Task<long?> LastTimeStepAsync(Guid userId) =>
        WithDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.MfaLastTimeStep).SingleAsync());

    [Fact]
    public async Task VerifyMfa_CodeUsedToTurnMfaOn_IsRefusedAtSignIn_F1_1_AC6()
    {
        var account = await RegisterAsync();
        var app = await SetUpAsync(account);
        var enableCode = app.NextCode();
        Assert.Equal(HttpStatusCode.OK, (await PostCodeAsync(account, "/api/auth/mfa/enable", enableCode)).StatusCode);

        // Turning MFA on used the code's time step, and the step survives Identity's save of the user row.
        Assert.Equal(app.LastStep, await LastTimeStepAsync(account.UserId));

        // Someone who saw the enable code (and knows the password) cannot reuse it to sign in.
        var replay = await VerifyAsync((await ChallengeAsync(account.Email)).MfaToken, enableCode);

        await AssertProblemAsync(replay, HttpStatusCode.Unauthorized, "auth_mfa_invalid_code");
    }

    [Fact]
    public async Task DisableMfa_UsedTimeStepIsKept_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var disableCode = app.NextCode();

        Assert.Equal(HttpStatusCode.OK, (await PostCodeAsync(account, "/api/auth/mfa/disable", disableCode)).StatusCode);

        Assert.Equal(app.LastStep, await LastTimeStepAsync(account.UserId));
    }

    [Fact]
    public async Task VerifyMfa_ExpiredChallenge_IsRefused_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var stamp = await WithDbAsync(async db => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(
            (await db.Users.AsNoTracking().SingleAsync(u => u.Id == account.UserId)).SecurityStamp!))));
        var settings = factory.Services.GetRequiredService<JwtSettings>();
        var old = new FixedTime(DateTimeOffset.UtcNow.AddMinutes(-(AuthLimits.MfaChallengeMinutes + 1)));
        var expired = new JwtMfaChallengeTokens(settings, old).Issue(account.UserId, stamp);

        // The challenge is checked before the code, so this code's time step is not used up.
        await AssertProblemAsync(await VerifyAsync(expired.MfaToken, app.PeekCode()), HttpStatusCode.Unauthorized, "auth_mfa_challenge_expired");

        // The same token made now (same key, account and stamp) is accepted, so expiry alone refused the first one.
        var fresh = new JwtMfaChallengeTokens(settings, TimeProvider.System).Issue(account.UserId, stamp);
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(fresh.MfaToken, app.NextCode())).StatusCode);
    }

    [Fact]
    public async Task VerifyMfa_TamperedChallenge_IsRefused_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var token = (await ChallengeAsync(account.Email)).MfaToken;
        var tampered = token[..^4] + (token[^4] == 'A' ? 'B' : 'A') + token[^3..];

        await AssertProblemAsync(await VerifyAsync(tampered, app.NextCode()), HttpStatusCode.Unauthorized, "auth_mfa_challenge_expired");
        await AssertProblemAsync(await VerifyAsync("not-a-token", app.WrongCode()), HttpStatusCode.Unauthorized, "auth_mfa_challenge_expired");
    }

    [Fact]
    public async Task VerifyMfa_ChallengeFromBeforeMfaWasTurnedOff_IsRefused_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var challenge = await ChallengeAsync(account.Email);
        Assert.Equal(HttpStatusCode.OK, (await PostCodeAsync(account, "/api/auth/mfa/disable", app.NextCode())).StatusCode);

        var response = await VerifyAsync(challenge.MfaToken, "123456");

        await AssertProblemAsync(response, HttpStatusCode.Unauthorized, "auth_mfa_challenge_expired");
    }

    [Fact]
    public async Task MfaChallengeToken_IsNotAcceptedAsAccessToken_F1_1_AC6()
    {
        var (account, _) = await RegisterWithMfaAsync();
        var challenge = await ChallengeAsync(account.Email);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", challenge.MfaToken);

        await AssertProblemAsync(await client.GetAsync("/api/jobs"), HttpStatusCode.Unauthorized, "unauthenticated");
        await AssertProblemAsync(await client.GetAsync("/api/auth/mfa"), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task VerifyMfa_FiveWrongCodes_LocksAccount_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var token = (await ChallengeAsync(account.Email)).MfaToken;

        for (var i = 1; i < AuthLimits.MaxFailedSignInAttempts; i++)
        {
            await AssertProblemAsync(await VerifyAsync(token, app.WrongCode()), HttpStatusCode.Unauthorized, "auth_mfa_invalid_code");
        }

        await AssertProblemAsync(await VerifyAsync(token, app.WrongCode()), HttpStatusCode.Unauthorized, "auth_locked_out");

        // F1.1-AC3: locked, so even the right code and the right password are refused.
        await AssertProblemAsync(await VerifyAsync(token, app.NextCode()), HttpStatusCode.Unauthorized, "auth_locked_out");
        await AssertProblemAsync(await LoginAsync(account.Email), HttpStatusCode.Unauthorized, "auth_locked_out");
    }

    [Fact]
    public async Task Login_MfaEnabled_RightPasswordDoesNotResetFailedCount_F1_1_AC6()
    {
        var (account, app) = await RegisterWithMfaAsync();
        var token = (await ChallengeAsync(account.Email)).MfaToken;
        await VerifyAsync(token, app.WrongCode());
        await VerifyAsync(token, app.WrongCode());

        // A new password step must not wipe the wrong codes, or lockout could be dodged forever (BR3).
        var next = await ChallengeAsync(account.Email);
        Assert.Equal(2, await FailedCountAsync(account.UserId));

        // A complete sign-in does reset it.
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(next.MfaToken, app.NextCode())).StatusCode);
        Assert.Equal(0, await FailedCountAsync(account.UserId));
    }

    [Fact]
    public async Task Login_MfaDisabled_StillReturnsSessionDirectly_F1_1_AC6()
    {
        var account = await RegisterAsync();

        var response = await LoginAsync(account.Email);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(HasRefreshCookie(response));
        Assert.Equal(account.UserId, (await response.Content.ReadFromJsonAsync<AuthResultDto>())!.User.Id);
    }

    [Fact]
    public async Task Mfa_SetupEnableDisable_RoundTrip_F1_1_AC6()
    {
        var account = await RegisterAsync();
        Assert.False((await account.Client.GetFromJsonAsync<MfaStatusDto>("/api/auth/mfa"))!.Enabled);

        // Turning on before setup is refused.
        await AssertProblemAsync(await PostCodeAsync(account, "/api/auth/mfa/enable", "123456"), HttpStatusCode.Conflict, "auth_mfa_setup_required");

        var setupResponse = await account.Client.PostAsync("/api/auth/mfa/setup", null);
        Assert.Contains("no-store", setupResponse.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
        var setup = (await setupResponse.Content.ReadFromJsonAsync<MfaSetupDto>())!;
        Assert.Equal(32, setup.SharedKey.Length);
        Assert.StartsWith("otpauth://totp/JobsFinder:", setup.AuthenticatorUri, StringComparison.Ordinal);
        Assert.Contains($"secret={setup.SharedKey}", setup.AuthenticatorUri, StringComparison.Ordinal);
        Assert.Contains("issuer=JobsFinder", setup.AuthenticatorUri, StringComparison.Ordinal);
        var app = new Authenticator(setup.SharedKey);

        // Setup alone changes nothing about sign-in.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(account.Email)).StatusCode);

        var wrong = await PostCodeAsync(account, "/api/auth/mfa/enable", app.WrongCode());
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.True((await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty("Code", out _));

        var enabled = await PostCodeAsync(account, "/api/auth/mfa/enable", app.NextCode());
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        Assert.True((await enabled.Content.ReadFromJsonAsync<MfaStatusDto>())!.Enabled);
        Assert.True((await account.Client.GetFromJsonAsync<MfaStatusDto>("/api/auth/mfa"))!.Enabled);
        Assert.Equal(HttpStatusCode.Accepted, (await LoginAsync(account.Email)).StatusCode);

        // A second setup while on would silently swap the key: refused.
        await AssertProblemAsync(await account.Client.PostAsync("/api/auth/mfa/setup", null), HttpStatusCode.Conflict, "auth_mfa_already_enabled");

        Assert.Equal(HttpStatusCode.BadRequest, (await PostCodeAsync(account, "/api/auth/mfa/disable", app.WrongCode())).StatusCode);
        Assert.True((await account.Client.GetFromJsonAsync<MfaStatusDto>("/api/auth/mfa"))!.Enabled);

        var disabled = await PostCodeAsync(account, "/api/auth/mfa/disable", app.NextCode());
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.False((await disabled.Content.ReadFromJsonAsync<MfaStatusDto>())!.Enabled);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(account.Email)).StatusCode);
        await AssertProblemAsync(await PostCodeAsync(account, "/api/auth/mfa/disable", "123456"), HttpStatusCode.Conflict, "auth_mfa_not_enabled");
    }

    [Theory]
    [InlineData("GET", "/api/auth/mfa")]
    [InlineData("POST", "/api/auth/mfa/setup")]
    [InlineData("POST", "/api/auth/mfa/enable")]
    [InlineData("POST", "/api/auth/mfa/disable")]
    public async Task MfaEndpoints_Anonymous_Return401_F1_1_AC6(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { code = "123456" });
        }

        await AssertProblemAsync(await Anonymous().SendAsync(request), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
