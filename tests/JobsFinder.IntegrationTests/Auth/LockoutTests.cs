using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>F1.1-AC3 / BR3: five wrong passwords in a row lock the account for 15 minutes.</summary>
[Collection(ApiTestGroup.Name)]
public class LockoutTests(ApiFactory factory)
{
    private const string GoodPassword = "correct horse battery staple";
    private const string WrongPassword = "not the right password";

    private static string NewEmail() => $"lockout-{Guid.NewGuid():N}@example.com";

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private async Task<(HttpClient Client, string Email, Guid UserId)> RegisterAsync()
    {
        var client = Anonymous();
        var email = NewEmail();
        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<AuthResultDto>())!;
        return (client, email, body.User.Id);
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        client.PostAsJsonAsync("/api/auth/login", new { email, password });

    private static async Task AssertProblemAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }

    private async Task<(DateTimeOffset? LockoutEnd, int FailedCount, bool LockoutEnabled)> LockStateAsync(Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        return (user.LockoutEnd, user.AccessFailedCount, user.LockoutEnabled);
    }

    private async Task<int> SessionCountAsync(Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuthSessions.AsNoTracking().CountAsync(s => s.UserId == userId);
    }

    private static async Task FailAsync(HttpClient client, string email, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_invalid_credentials");
        }
    }

    [Fact]
    public async Task Login_FifthWrongPassword_LocksAccountFor15Minutes_F1_1_AC3()
    {
        var (client, email, userId) = await RegisterAsync();
        Assert.True((await LockStateAsync(userId)).LockoutEnabled);

        await FailAsync(client, email, 4);
        var fifth = await LoginAsync(client, email, WrongPassword);

        await AssertProblemAsync(fifth, "auth_locked_out");
        var (lockoutEnd, failedCount, _) = await LockStateAsync(userId);
        Assert.NotNull(lockoutEnd);
        Assert.InRange(lockoutEnd.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.Equal(0, failedCount);
    }

    [Fact]
    public async Task Login_SixthAttemptWithCorrectPassword_IsRefused_F1_1_AC3()
    {
        var (client, email, userId) = await RegisterAsync();
        var sessionsBefore = await SessionCountAsync(userId);
        await FailAsync(client, email, 4);
        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");

        var sixth = await LoginAsync(client, email, GoodPassword);

        await AssertProblemAsync(sixth, "auth_locked_out");
        Assert.False(sixth.Headers.Contains("Set-Cookie"));
        Assert.Equal(sessionsBefore, await SessionCountAsync(userId));
    }

    [Fact]
    public async Task Login_WhileLocked_DoesNotExtendTheLockout_F1_1_BR3()
    {
        var (client, email, userId) = await RegisterAsync();
        await FailAsync(client, email, 4);
        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");
        var (lockedUntil, _, _) = await LockStateAsync(userId);

        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");
        await AssertProblemAsync(await LoginAsync(client, email, GoodPassword), "auth_locked_out");

        var (after, failedCount, _) = await LockStateAsync(userId);
        Assert.Equal(lockedUntil, after);
        Assert.Equal(0, failedCount);
    }

    [Fact]
    public async Task Login_AfterLockoutExpires_CorrectPasswordSignsIn_F1_1_BR3()
    {
        var (client, email, userId) = await RegisterAsync();
        await FailAsync(client, email, 4);
        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");

        // Identity reads the real clock, so the 15 minutes are made to have passed in the database.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnd, DateTimeOffset.UtcNow.AddSeconds(-1)));
        }

        var response = await LoginAsync(client, email, GoodPassword);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await LockStateAsync(userId)).FailedCount);
    }

    [Fact]
    public async Task Login_SuccessBeforeFifthFailure_ResetsTheCount_F1_1_BR3()
    {
        var (client, email, userId) = await RegisterAsync();
        await FailAsync(client, email, 4);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, email, GoodPassword)).StatusCode);
        Assert.Equal(0, (await LockStateAsync(userId)).FailedCount);

        // Four more wrong passwords: not five in a row, so still not locked.
        await FailAsync(client, email, 4);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, email, GoodPassword)).StatusCode);
        Assert.Null((await LockStateAsync(userId)).LockoutEnd);
    }

    [Fact]
    public async Task Login_ParallelWrongPasswords_CountEveryAttempt_F1_1_BR3()
    {
        var (client, email, userId) = await RegisterAsync();

        // One below the limit, all at once: the atomic increment must not lose any of them.
        var responses = await Task.WhenAll(Enumerable.Range(0, AuthLimits.MaxFailedSignInAttempts - 1)
            .Select(_ => LoginAsync(client, email, WrongPassword)));

        foreach (var response in responses)
        {
            await AssertProblemAsync(response, "auth_invalid_credentials");
        }

        var (lockoutEnd, failedCount, _) = await LockStateAsync(userId);
        Assert.Null(lockoutEnd);
        Assert.Equal(AuthLimits.MaxFailedSignInAttempts - 1, failedCount);
        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");
    }

    [Fact]
    public async Task Login_ManyParallelWrongPasswords_LockOnceAndRefuseTheRightPassword_F1_1_AC3()
    {
        var (client, email, userId) = await RegisterAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => LoginAsync(client, email, WrongPassword)));

        var codes = new List<string?>();
        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            codes.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        // Exactly the first four are counted as wrong passwords; the fifth locks, the rest are refused uncounted.
        Assert.Equal(AuthLimits.MaxFailedSignInAttempts - 1, codes.Count(c => c == "auth_invalid_credentials"));
        var (lockoutEnd, failedCount, _) = await LockStateAsync(userId);
        Assert.NotNull(lockoutEnd);
        Assert.InRange(lockoutEnd.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.Equal(0, failedCount);
        await AssertProblemAsync(await LoginAsync(client, email, GoodPassword), "auth_locked_out");
    }

    [Fact]
    public async Task Login_UnknownEmail_NeverReportsLockout_F1_1_AC3()
    {
        using var client = Anonymous();
        var email = NewEmail();

        for (var i = 0; i < AuthLimits.MaxFailedSignInAttempts + 1; i++)
        {
            await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_invalid_credentials");
        }
    }

    [Fact]
    public async Task Login_OneAccountLocked_OtherAccountsStillSignIn_F1_1_AC3()
    {
        var (client, email, _) = await RegisterAsync();
        var (_, otherEmail, _) = await RegisterAsync();
        await FailAsync(client, email, 4);
        await AssertProblemAsync(await LoginAsync(client, email, WrongPassword), "auth_locked_out");

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, otherEmail, GoodPassword)).StatusCode);
    }

    [Fact]
    public void IdentityOptions_Lockout_Is5AttemptsFor15Minutes_F1_1_BR3()
    {
        var lockout = factory.Services.GetRequiredService<IOptions<IdentityOptions>>().Value.Lockout;

        Assert.True(lockout.AllowedForNewUsers);
        Assert.Equal(5, lockout.MaxFailedAccessAttempts);
        Assert.Equal(TimeSpan.FromMinutes(15), lockout.DefaultLockoutTimeSpan);
    }
}
