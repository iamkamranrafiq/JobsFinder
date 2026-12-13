using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Infrastructure.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobsFinder.IntegrationTests.QA.JF24;

/// <summary>Independent QA of JF-24: TOTP two-factor sign-in (F1.1-AC6). Every test registers its own user.</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class MfaQaTests(ApiFactory factory)
{
    private const string Pw = "qa-correct-horse-battery";
    private const string Cookie = "jf_refresh";

    private sealed class MovableTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    private HttpClient Anon(WebApplicationFactory<Program>? host = null)
    {
        var client = (host ?? factory).CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await Json(r)).TryGetProperty("code", out var c) ? c.GetString() : null;

    private static long Step(TimeProvider? t = null) => Totp.TimeStep((t ?? TimeProvider.System).GetUtcNow());

    private static string CodeFor(string key, long step) => Totp.Compute(Totp.DecodeKey(key), step);

    /// <summary>A 6-digit code that is wrong for every step within 3 of now.</summary>
    private static string WrongCode(string key, TimeProvider? t = null)
    {
        var s = Step(t);
        var valid = Enumerable.Range(-3, 7).Select(d => CodeFor(key, s + d)).ToHashSet();
        for (var i = 0; ; i++)
        {
            var c = (123456 + i).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            if (!valid.Contains(c))
            {
                return c;
            }
        }
    }

    private sealed class Account(HttpClient client, string email, string key, string access, MovableTime? time)
    {
        public HttpClient Client { get; } = client;
        public string Email { get; } = email;
        public string Key { get; } = key;
        public string Access { get; } = access;
        public TimeProvider Clock { get; } = time ?? (TimeProvider)TimeProvider.System;
        public string Code(long delta = 0) => CodeFor(Key, Step(Clock) + delta);
    }

    private static HttpRequestMessage Authed(HttpMethod m, string url, string bearer, object? body = null)
    {
        var req = new HttpRequestMessage(m, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        return req;
    }

    private async Task<(HttpClient Client, string Email, string Access)> RegisterAsync(WebApplicationFactory<Program>? host = null)
    {
        var client = Anon(host);
        var email = $"qa24-{Guid.NewGuid():N}@example.com";
        var r = await client.PostAsJsonAsync("/api/auth/register", new { email, password = Pw });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (client, email, (await Json(r)).GetProperty("accessToken").GetString()!);
    }

    /// <summary>Registers a user, sets MFA up and turns it on with the code of the step before now (drift).</summary>
    private async Task<Account> MfaUserAsync(WebApplicationFactory<Program>? host = null, MovableTime? time = null)
    {
        var (client, email, access) = await RegisterAsync(host);
        var setup = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", access));
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var key = (await Json(setup)).GetProperty("sharedKey").GetString()!;
        var clock = time is null ? TimeProvider.System : time;
        var enable = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code = CodeFor(key, Step(clock) - 1) }));
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        return new Account(client, email, key, access, time);
    }

    private static Task<HttpResponseMessage> Login(Account a, string? pw = null) =>
        a.Client.PostAsJsonAsync("/api/auth/login", new { email = a.Email, password = pw ?? Pw });

    private static Task<HttpResponseMessage> Verify(Account a, string token, string code) =>
        a.Client.PostAsJsonAsync("/api/auth/mfa/verify", new { mfaToken = token, code });

    private static async Task<string> ChallengeAsync(Account a)
    {
        var r = await Login(a);
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        return (await Json(r)).GetProperty("mfaToken").GetString()!;
    }

    private static bool HasRefreshCookie(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Set-Cookie", out var v) && v.Any(x => x.StartsWith(Cookie + "=", StringComparison.Ordinal));

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC01_LoginWithoutMfa_Unchanged_Returns200Session()
    {
        var (client, email, _) = await RegisterAsync();
        var r = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Pw });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True((await Json(r)).TryGetProperty("accessToken", out _));
        Assert.True(HasRefreshCookie(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC02_SetupAndEnable_ReturnsKeyAndTurnsStatusOn()
    {
        var (client, email, access) = await RegisterAsync();
        var s0 = await client.SendAsync(Authed(HttpMethod.Get, "/api/auth/mfa", access));
        Assert.False((await Json(s0)).GetProperty("enabled").GetBoolean());

        var setup = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", access));
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Contains("no-store", setup.Headers.CacheControl?.ToString());
        var body = await Json(setup);
        var key = body.GetProperty("sharedKey").GetString()!;
        Assert.Matches("^[A-Z2-7]+$", key);
        var uri = body.GetProperty("authenticatorUri").GetString()!;
        Assert.StartsWith("otpauth://totp/", uri);
        Assert.Contains("secret=" + key, uri);
        Assert.Contains(Uri.EscapeDataString(email), uri);

        // Still off until a valid code is given.
        Assert.False((await Json(await client.SendAsync(Authed(HttpMethod.Get, "/api/auth/mfa", access)))).GetProperty("enabled").GetBoolean());
        var en = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code = CodeFor(key, Step()) }));
        Assert.Equal(HttpStatusCode.OK, en.StatusCode);
        Assert.True((await Json(en)).GetProperty("enabled").GetBoolean());
        Assert.True((await Json(await client.SendAsync(Authed(HttpMethod.Get, "/api/auth/mfa", access)))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC03_MfaOn_RightPassword_Returns202ChallengeNoSessionNoCookie()
    {
        var a = await MfaUserAsync();
        var r = await Login(a);
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        Assert.False(HasRefreshCookie(r));
        Assert.Contains("no-store", r.Headers.CacheControl?.ToString());
        var body = await Json(r);
        Assert.False(body.TryGetProperty("accessToken", out _));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("mfaToken").GetString()));
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC03b_MfaOn_WrongPassword_Returns401InvalidCredentials()
    {
        var a = await MfaUserAsync();
        var r = await Login(a, "not-the-right-password");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_invalid_credentials", await Code(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC04_ValidCode_Returns200Session_AccessTokenAndRefreshWork()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        var r = await Verify(a, token, a.Code());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True(HasRefreshCookie(r));
        var access = (await Json(r)).GetProperty("accessToken").GetString()!;
        var status = await a.Client.SendAsync(Authed(HttpMethod.Get, "/api/auth/mfa", access));
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.True((await Json(status)).GetProperty("enabled").GetBoolean());

        var cookie = r.Headers.GetValues("Set-Cookie").First(x => x.StartsWith(Cookie + "=", StringComparison.Ordinal)).Split(';')[0];
        var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refresh.Headers.Add("Cookie", cookie);
        refresh.Headers.Add("X-JobsFinder-Client", "web");
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(refresh)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC05_WrongCode_Returns401InvalidCode()
    {
        var a = await MfaUserAsync();
        var r = await Verify(a, await ChallengeAsync(a), WrongCode(a.Key));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_invalid_code", await Code(r));
        Assert.False(HasRefreshCookie(r));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    [InlineData("12 456")]
    [InlineData("")]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC06_MalformedCode_Returns401NoSession(string code)
    {
        var a = await MfaUserAsync();
        var r = await Verify(a, await ChallengeAsync(a), code);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.False(HasRefreshCookie(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC06b_NullBody_DoesNotCreateSession()
    {
        var a = await MfaUserAsync();
        var r = await a.Client.PostAsJsonAsync("/api/auth/mfa/verify", new { });
        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.True((int)r.StatusCode is >= 400 and < 500, $"status {(int)r.StatusCode}");
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC07_ReplayedCode_SecondUseRejected()
    {
        var a = await MfaUserAsync();
        var code = a.Code();
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, await ChallengeAsync(a), code)).StatusCode);
        var again = await Verify(a, await ChallengeAsync(a), code);
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        Assert.Equal("auth_mfa_invalid_code", await Code(again));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC08_CodeUsedToEnableMfa_CannotBeReusedAtLogin()
    {
        var a = await MfaUserAsync(); // enabled with step-1
        var r = await Verify(a, await ChallengeAsync(a), a.Code(-1));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_invalid_code", await Code(r));
        // an older step than the enabling one is also rejected; a newer one works
        var older = await Verify(a, await ChallengeAsync(a), a.Code(-2));
        Assert.Equal(HttpStatusCode.Unauthorized, older.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, await ChallengeAsync(a), a.Code(1))).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC08b_CodeUsedToEnable_SameStep_RejectedAtLogin()
    {
        var (client, email, access) = await RegisterAsync();
        var key = (await Json(await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", access)))).GetProperty("sharedKey").GetString()!;
        var code = CodeFor(key, Step());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code }))).StatusCode);
        var a = new Account(client, email, key, access, null);
        var r = await Verify(a, await ChallengeAsync(a), code);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_invalid_code", await Code(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC09_PlusOneStepDrift_Accepted_PlusTwoAndMinusTwoRejected()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(a, token, a.Code(2))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(a, token, a.Code(-2))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(a, token, a.Code(3))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, token, a.Code(1))).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC09b_MinusOneStepDrift_AcceptedAtLogin()
    {
        var clock = new MovableTime();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); }));
        var a = await MfaUserAsync(host, clock); // enabled with step-1
        var token = await ChallengeAsync(a);
        clock.Offset = TimeSpan.FromSeconds(60);   // now is two steps later; step-1 relative to now is newer than the enabling step
        var r = await Verify(a, token, CodeFor(a.Key, Step(clock) - 1));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC10_TamperedOrGarbageChallenge_Returns401ChallengeExpired()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        var parts = token.Split('.');
        string Flip(string s) => (s[0] == 'A' ? 'B' : 'A') + s[1..];
        var tampered = new[]
        {
            $"{parts[0]}.{parts[1]}.{Flip(parts[2])}",
            $"{parts[0]}.{Flip(parts[1])}.{parts[2]}",
            $"{parts[0]}.{parts[1]}.",
            "garbage",
            " ",
            new string('a', 5000),
        };
        foreach (var bad in tampered)
        {
            var r = await Verify(a, bad, a.Code(1));
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("auth_mfa_challenge_expired", await Code(r));
        }

        // the real challenge still works afterwards (tampering did not burn it)
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, token, a.Code(1))).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC10b_AccessTokenAsChallenge_Returns401ChallengeExpired()
    {
        var a = await MfaUserAsync();
        var r = await Verify(a, a.Access, a.Code(1));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_challenge_expired", await Code(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC11_ChallengeOlderThanFiveMinutes_Expired_AndFreshOneStillValid()
    {
        var clock = new MovableTime();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); }));
        var a = await MfaUserAsync(host, clock);
        var late = await ChallengeAsync(a);
        var ok = await ChallengeAsync(a);
        clock.Offset = TimeSpan.FromSeconds(4 * 60 + 40);
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, ok, a.Code())).StatusCode);
        clock.Offset = TimeSpan.FromSeconds(5 * 60 + 5);
        var r = await Verify(a, late, a.Code());
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_challenge_expired", await Code(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC12_ChallengeToken_RejectedAsBearer()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        foreach (var (m, url) in new[] { (HttpMethod.Get, "/api/auth/mfa"), (HttpMethod.Post, "/api/auth/mfa/setup"), (HttpMethod.Get, "/api/jobs") })
        {
            var r = await a.Client.SendAsync(Authed(m, url, token));
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC13_FiveWrongCodes_LockAccount_RightCodeThenRefused()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        var wrong = WrongCode(a.Key);
        for (var i = 1; i <= 4; i++)
        {
            var r = await Verify(a, token, wrong);
            Assert.Equal("auth_mfa_invalid_code", await Code(r));
        }

        var fifth = await Verify(a, token, wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, fifth.StatusCode);
        Assert.Equal("auth_locked_out", await Code(fifth));

        var good = await Verify(a, token, a.Code(1));
        Assert.Equal(HttpStatusCode.Unauthorized, good.StatusCode);
        Assert.Equal("auth_locked_out", await Code(good));
        Assert.False(HasRefreshCookie(good));

        var pw = await Login(a);
        Assert.Equal(HttpStatusCode.Unauthorized, pw.StatusCode);
        Assert.Equal("auth_locked_out", await Code(pw));
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC14_PasswordStepDoesNotResetFailedCount()
    {
        var a = await MfaUserAsync();
        var wrong = WrongCode(a.Key);
        var t1 = await ChallengeAsync(a);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("auth_mfa_invalid_code", await Code(await Verify(a, t1, wrong)));
        }

        var t2 = await ChallengeAsync(a); // right password again
        Assert.Equal("auth_mfa_invalid_code", await Code(await Verify(a, t2, wrong))); // 4th overall
        Assert.Equal("auth_locked_out", await Code(await Verify(a, t2, wrong)));       // 5th overall
    }

    [Fact]
    [Trait("REQ", "F1.1-BR3")]
    public async Task TC14b_SuccessfulCode_ResetsFailedCount()
    {
        var a = await MfaUserAsync();
        var wrong = WrongCode(a.Key);
        var token = await ChallengeAsync(a);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal("auth_mfa_invalid_code", await Code(await Verify(a, token, wrong)));
        }

        Assert.Equal(HttpStatusCode.OK, (await Verify(a, token, a.Code(1))).StatusCode);
        var t2 = await ChallengeAsync(a);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal("auth_mfa_invalid_code", await Code(await Verify(a, t2, wrong)));
        }
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC15_EnableWithoutSetup_409_EnableWrongCode_400FieldError()
    {
        var (client, _, access) = await RegisterAsync();
        var noSetup = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code = "123456" }));
        Assert.Equal(HttpStatusCode.Conflict, noSetup.StatusCode);
        Assert.Equal("auth_mfa_setup_required", await Code(noSetup));

        var key = (await Json(await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", access)))).GetProperty("sharedKey").GetString()!;
        var wrong = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code = WrongCode(key) }));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.True((await Json(wrong)).GetProperty("errors").TryGetProperty("Code", out _));
        var malformed = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", access, new { code = "12ab" }));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.False((await Json(await client.SendAsync(Authed(HttpMethod.Get, "/api/auth/mfa", access)))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC16_WhenAlreadyOn_SetupAndEnable_Return409()
    {
        var a = await MfaUserAsync();
        var setup = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", a.Access));
        Assert.Equal(HttpStatusCode.Conflict, setup.StatusCode);
        Assert.Equal("auth_mfa_already_enabled", await Code(setup));
        var enable = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", a.Access, new { code = a.Code(1) }));
        Assert.Equal(HttpStatusCode.Conflict, enable.StatusCode);
        // the key must not have been rotated by the refused setup
        Assert.Equal(HttpStatusCode.OK, (await Verify(a, await ChallengeAsync(a), a.Code(1))).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC17_DisableWithValidCode_LoginReturnsToPlainSession()
    {
        var a = await MfaUserAsync();
        var r = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", a.Access, new { code = a.Code() }));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.False((await Json(r)).GetProperty("enabled").GetBoolean());
        var login = await Login(a);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True((await Json(login)).TryGetProperty("accessToken", out _));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC18_DisableWrongCode_400AndStaysOn_DisableWhenOff_409()
    {
        var a = await MfaUserAsync();
        var wrong = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", a.Access, new { code = WrongCode(a.Key) }));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Login(a)).StatusCode);

        // disable with the enabling code (replay) is refused too
        var replay = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", a.Access, new { code = a.Code(-1) }));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Login(a)).StatusCode);

        var (client, _, access) = await RegisterAsync();
        var off = await client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", access, new { code = "123456" }));
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);
        Assert.Equal("auth_mfa_not_enabled", await Code(off));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC19_OutstandingChallenge_DeadAfterMfaDisabled()
    {
        var a = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", a.Access, new { code = a.Code() }))).StatusCode);
        var r = await Verify(a, token, a.Code(1));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_challenge_expired", await Code(r));
        Assert.False(HasRefreshCookie(r));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC20_ReSetupAfterDisable_GivesNewKey_OldChallengeStaysDead()
    {
        var a = await MfaUserAsync();
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/disable", a.Access, new { code = a.Code() }))).StatusCode);
        var s = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", a.Access));
        var key2 = (await Json(s)).GetProperty("sharedKey").GetString()!;
        Assert.NotEqual(a.Key, key2);
        // abandoned setup: asking again rotates the key, and the first key no longer enables
        var key3 = (await Json(await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/setup", a.Access)))).GetProperty("sharedKey").GetString()!;
        Assert.NotEqual(key2, key3);
        var old = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", a.Access, new { code = CodeFor(key2, Step() + 1) }));
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        var ok = await a.Client.SendAsync(Authed(HttpMethod.Post, "/api/auth/mfa/enable", a.Access, new { code = CodeFor(key3, Step() + 1) }));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/auth/mfa")]
    [InlineData("POST", "/api/auth/mfa/setup")]
    [InlineData("POST", "/api/auth/mfa/enable")]
    [InlineData("POST", "/api/auth/mfa/disable")]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC21_ManagementEndpoints_WithoutToken_Return401(string method, string url)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            req.Content = JsonContent.Create(new { code = "123456" });
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Anon().SendAsync(req)).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC22_OtherUsersCode_AgainstMyChallenge_Rejected()
    {
        var a = await MfaUserAsync();
        var b = await MfaUserAsync();
        var token = await ChallengeAsync(a);
        var r = await Verify(a, token, b.Code(1));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("auth_mfa_invalid_code", await Code(r));
        // B is unaffected
        Assert.Equal(HttpStatusCode.OK, (await Verify(b, await ChallengeAsync(b), b.Code(1))).StatusCode);
    }

    [Fact]
    [Trait("REQ", "F1.1-BR4")]
    public async Task TC23_MfaVerify_IsRateLimitedPerIp_EleventhRequest429()
    {
        using var host = factory.WithWebHostBuilder(b => b.UseSetting("RateLimiting:Auth:PermitLimit", "10"));
        var client = Anon(host);
        HttpResponseMessage? last = null;
        for (var i = 1; i <= 10; i++)
        {
            last = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { mfaToken = "x", code = "123456" });
            Assert.Equal(HttpStatusCode.Unauthorized, last.StatusCode);
        }

        last = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { mfaToken = "x", code = "123456" });
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.Equal("auth_rate_limited", await Code(last));
        Assert.True(last.Headers.Contains("Retry-After"));
    }

    [Fact]
    [Trait("REQ", "F1.1-AC6")]
    public async Task TC24_SameCodeRacedAcrossChallenges_ExactlyOneSession()
    {
        var a = await MfaUserAsync();
        var tokens = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            tokens.Add(await ChallengeAsync(a));
        }

        var code = a.Code(1);
        var results = await Task.WhenAll(tokens.Select(t => Verify(a, t, code)));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
    }
}
