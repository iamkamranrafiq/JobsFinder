using System.Net.Http.Headers;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Sourcing;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.IntegrationTests.Cv;
using JobsFinder.IntegrationTests.Sourcing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;

namespace JobsFinder.IntegrationTests;

/// <summary>
/// Boots the real API against a throwaway PostgreSQL container (Docker must be running).
/// Runs in Development so the API applies migrations on startup.
/// The AI provider and job source are replaced by scripted fakes: tests never call a real model or Apify.
/// Every endpoint requires sign-in (F1.1-BR5), so clients from <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/>
/// (including those of factories made with <c>WithWebHostBuilder</c>) carry a token for <see cref="TestUser"/>.
/// Tests of anonymous access remove the header.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>A test-only signing key (not a secret): it signs tokens for the throwaway test databases only.</summary>
    public const string TestSigningKey = "jobsfinder-integration-tests-signing-key-not-a-secret";

    /// <summary>The account test clients act as. It has no row in the database; the token alone signs it in.</summary>
    public static readonly AuthUserDto TestUser = new(
        Guid.Parse("0193a000-0000-7000-8000-000000000001"),
        Guid.Parse("0193a000-0000-7000-8000-000000000002"),
        "integration-tests@example.com");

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
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAIProvider>();
            services.AddSingleton<IAIProvider>(AI);
            services.RemoveAll<IJobSource>();
            services.AddSingleton<IJobSource>(JobSource);
        });
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        SignInAsTestUser(client);
    }

    /// <summary>A fresh access token for <paramref name="user"/> (default <see cref="TestUser"/>), signed with the test key.</summary>
    public static string IssueToken(AuthUserDto? user = null, TimeProvider? time = null) =>
        new JwtAccessTokenIssuer(TestJwt, time ?? TimeProvider.System).Issue(user ?? TestUser).Value;

    /// <summary>Adds a bearer token for <see cref="TestUser"/>; for clients not made by a factory (e.g. TestServer's).</summary>
    public static HttpClient SignInAsTestUser(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken());
        return client;
    }
}

[CollectionDefinition(Name)]
public sealed class ApiTestGroup : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
