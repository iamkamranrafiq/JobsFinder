using System.Net;
using System.Net.Http.Json;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>
/// F1.1-BR6 (tenant = user, 1:1) and F1.1-BR1: a refused registration never leaves a tenant row behind, and the
/// breached-password rule holds for every password that goes through Identity. The collection runs one test at a
/// time, so counting tenant rows before and after is safe.
/// </summary>
[Collection(ApiTestGroup.Name)]
public class TenantIntegrityTests(ApiFactory factory)
{
    private const string GoodPassword = "correct horse battery staple";

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private HttpClient Anonymous()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private async Task<int> TenantCountAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().CountAsync();
    }

    [Theory]
    [InlineData("short")]
    [InlineData("password123")]
    public async Task Register_RefusedPassword_CreatesNoTenant_F1_1_AC2(string password)
    {
        using var client = Anonymous();
        var before = await TenantCountAsync();

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email = NewEmail(), password });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await TenantCountAsync());
    }

    [Fact]
    public async Task Register_DuplicateEmail_CreatesNoTenant_F1_1_BR6()
    {
        using var client = Anonymous();
        var email = NewEmail();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword })).StatusCode);
        var before = await TenantCountAsync();

        var again = await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword });

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(before, await TenantCountAsync());
    }

    [Fact]
    public async Task Register_SameEmailInParallel_OneAccountAndOneTenant_F1_1_BR6()
    {
        using var first = Anonymous();
        using var second = Anonymous();
        var email = NewEmail();
        var before = await TenantCountAsync();

        var responses = await Task.WhenAll(
            first.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword }),
            second.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword }));

        Assert.Equal(
            [HttpStatusCode.Created, HttpStatusCode.Conflict],
            responses.Select(r => r.StatusCode).Order().ToArray());
        Assert.Equal(before + 1, await TenantCountAsync());
    }

    [Fact]
    public async Task IdentityPipeline_BreachedPassword_IsRefusedForAnyUserManagerPath_F1_1_BR1()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { Id = Guid.CreateVersion7(), UserName = NewEmail(), TenantId = Guid.NewGuid() };
        user.Email = user.UserName;

        var created = await users.CreateAsync(user, "Password123");

        Assert.False(created.Succeeded);
        var error = Assert.Single(created.Errors);
        Assert.Equal(BreachedPasswordValidator.ErrorCode, error.Code);
        Assert.Equal(AuthErrors.PasswordBreachedMessage, error.Description);
    }

    [Fact]
    public async Task IdentityService_BreachedPassword_ReportedOnceUnderPasswordAndNoTenant_F1_1_BR1()
    {
        var before = await TenantCountAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<IIdentityService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var result = await identity.CreateUserAsync(NewEmail(), "password123", Tenant.Create(DateTimeOffset.UtcNow), CancellationToken.None);
        // A later save in the same scope must not write the refused tenant.
        await db.SaveChangesAsync(CancellationToken.None);

        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal([AuthErrors.PasswordBreachedMessage], result.Error.Details![nameof(RegisterUserCommand.Password)]);
        Assert.Equal(before, await TenantCountAsync());
    }

    [Fact]
    public async Task IdentityService_UniqueIndexRace_ReturnsEmailTakenAndNoTenant_F1_1_BR6()
    {
        using var client = Anonymous();
        var email = NewEmail();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/register", new { email, password = GoodPassword })).StatusCode);
        var before = await TenantCountAsync();

        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Without Identity's own duplicate check, the unique index is what refuses the second account, as in a race.
        users.UserValidators.Clear();
        var identity = new IdentityService(users, scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>(), db, TimeProvider.System);

        var result = await identity.CreateUserAsync(email.ToUpperInvariant(), GoodPassword, Tenant.Create(DateTimeOffset.UtcNow), CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);

        Assert.Equal(AuthErrors.EmailTaken, result.Error);
        Assert.Equal(before, await TenantCountAsync());
    }
}
