using System.Net.Http.Headers;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tenancy;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Cv;
using JobsFinder.IntegrationTests.Sourcing;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;

namespace JobsFinder.IntegrationTests;

/// <summary>
/// Boots the real API against a throwaway PostgreSQL container (Docker must be running).
/// Runs in Development so the API applies migrations on startup.
/// The AI provider and job source are replaced by scripted fakes: tests never call a real model or Apify.
/// Every endpoint requires sign-in (F1.1-BR5), so clients from <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/>
/// (including those of factories made with <c>WithWebHostBuilder</c>) carry a token for <see cref="TestUser"/>.
/// Tests of anonymous access remove the header. Access tokens name a session that must be active (F1.1-AC5), so
/// the test user, its tenant and its session are seeded at startup (<see cref="TestSessionSeeder"/>).
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>A test-only signing key (not a secret): it signs tokens for the throwaway test databases only.</summary>
    public const string TestSigningKey = "jobsfinder-integration-tests-signing-key-not-a-secret";

    /// <summary>The account test clients act as. It has no password: only <see cref="IssueToken"/> signs it in.</summary>
    public static readonly AuthUserDto TestUser = new(
        Guid.Parse("0193a000-0000-7000-8000-000000000001"),
        Guid.Parse("0193a000-0000-7000-8000-000000000002"),
        "integration-tests@example.com");

    /// <summary>The never-revoked session that <see cref="IssueToken"/>'s tokens belong to.</summary>
    public static readonly Guid TestSessionId = Guid.Parse("0193a000-0000-7000-8000-000000000003");

    /// <summary>The auth rate limit used by every host built from this factory: high enough never to be hit.</summary>
    public const string UnlimitedAuthRequests = "100000";

    private static readonly JwtSettings TestJwt = JwtSettings.From(new JwtOptions { SigningKey = TestSigningKey }, isDevelopment: false);

    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine").Build();

    /// <summary>Scripted model answers for the current test (shared; tests in the collection run sequentially).</summary>
    public ScriptedAIProvider AI { get; } = new();

    /// <summary>Scripted job source for the current test (shared; tests in the collection run sequentially).</summary>
    public ScriptedJobSource JobSource { get; } = new();

    public async Task InitializeAsync() => await _db.StartAsync();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _db.DisposeAsync();
        await base.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:JobsFinder", _db.GetConnectionString());
        // Never pick up a developer's real API key or token from user-secrets or env vars.
        builder.UseSetting("AI:Provider", "Stub");
        builder.UseSetting("Apify:Token", string.Empty);
        builder.UseSetting("Auth:Jwt:SigningKey", TestSigningKey);
        // F1.1-BR4: the suites call /api/auth/* far more than 10 times a minute from one (missing) client IP. The limit
        // is raised here, not switched off; AuthRateLimitTests builds its own host with the real limit.
        builder.UseSetting("RateLimiting:Auth:PermitLimit", UnlimitedAuthRequests);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAIProvider>();
            services.AddSingleton<IAIProvider>(AI);
            services.RemoveAll<IJobSource>();
            services.AddSingleton<IJobSource>(JobSource);
            services.AddHostedService<TestSessionSeeder>();
            // F1.2: requests use the caller's tenant claim; direct seeding outside a request belongs to TestUser.
            services.RemoveAll<ITenantContext>();
            services.AddScoped<ITenantContext, TestTenantContext>();
        });
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        SignInAsTestUser(client);
    }

    /// <summary>A fresh access token for <paramref name="user"/> (default <see cref="TestUser"/>), signed with the test key.</summary>
    public static string IssueToken(AuthUserDto? user = null, TimeProvider? time = null, Guid? sessionId = null) =>
        new JwtAccessTokenIssuer(TestJwt, time ?? TimeProvider.System).Issue(user ?? TestUser, sessionId ?? TestSessionId).Value;

    /// <summary>Adds a bearer token for <see cref="TestUser"/>; for clients not made by a factory (e.g. TestServer's).</summary>
    public static HttpClient SignInAsTestUser(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken());
        return client;
    }
}

/// <summary>
/// Inserts <see cref="ApiFactory.TestUser"/>, its tenant and <see cref="ApiFactory.TestSessionId"/> once the API has
/// migrated the database. Idempotent, because every factory (including <c>WithWebHostBuilder</c> ones) runs it.
/// </summary>
internal sealed class TestSessionSeeder(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = ApiFactory.TestUser;
        var now = DateTimeOffset.UtcNow;

        await db.Database.ExecuteSqlAsync(
            $"""INSERT INTO tenants ("Id", "CreatedAt") VALUES ({user.TenantId}, {now}) ON CONFLICT DO NOTHING""",
            cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO users ("Id", "TenantId", "UserName", "NormalizedUserName", "Email", "NormalizedEmail", "EmailConfirmed",
                "SecurityStamp", "ConcurrencyStamp", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
            VALUES ({user.Id}, {user.TenantId}, {user.Email}, {user.Email.ToUpperInvariant()}, {user.Email}, {user.Email.ToUpperInvariant()},
                true, {Guid.NewGuid().ToString()}, {Guid.NewGuid().ToString()}, false, false, false, 0)
            ON CONFLICT DO NOTHING
            """,
            cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""INSERT INTO auth_sessions ("Id", "UserId", "CreatedAt") VALUES ({ApiFactory.TestSessionId}, {user.Id}, {now}) ON CONFLICT DO NOTHING""",
            cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

[CollectionDefinition(Name)]
public sealed class ApiTestGroup : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
