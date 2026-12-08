using JobsFinder.Application;
using JobsFinder.Application.Agent;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Entitlements;
using JobsFinder.Application.Matching;
using JobsFinder.Application.Notifications;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tailoring;
using JobsFinder.Application.Tracking;
using JobsFinder.UnitTests.Architecture;
using JobsFinder.UnitTests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Agent;

public sealed class ProviderPortsTests
{
    /// <summary>The provider interfaces of F1.4 (spec 3.9).</summary>
    public static readonly string[] ProviderInterfaces =
    [
        "IAgentService", "IAIProvider", "IJobSource", "ICvProfileService", "IMatchEngine", "IContentGenerator",
        "IApplicationChannel", "IBrowserAutomationService", "ICredentialVault", "IEntitlementService",
        "IApplicationTracker", "INotificationService",
    ];

    [Fact]
    [Trait("REQ", "F1.4-AC2")]
    public void EveryProviderInterface_IsDefinedInApplicationWithAFake_F1_4_AC2()
    {
        var ports = LayerRules.ApplicationPorts();
        var fakes = typeof(ProviderPortsTests).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .ToList();

        var missing = new List<string>();
        foreach (var name in ProviderInterfaces)
        {
            var port = ports.SingleOrDefault(p => p.Name == name);
            if (port is null)
            {
                missing.Add(name + " (not defined in Application)");
            }
            else if (!fakes.Any(port.IsAssignableFrom))
            {
                missing.Add(name + " (no fake)");
            }
        }

        Assert.True(missing.Count == 0, "Missing: " + string.Join(", ", missing));
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public async Task AgentLoop_ComposedFromDiWithFakes_Runs_F1_4_BR3()
    {
        await using var provider = Services().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<RunAgentCycleHandler>()
            .HandleAsync(new AgentCycleRequest(Guid.CreateVersion7()), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Single(result.Value!.Applications);
        Assert.Single(provider.GetRequiredService<FakeApplicationTracker>().Records);
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public async Task AgentLoop_SwappingAnAdapterRegistration_ChangesBehaviourOnly_F1_4_BR3()
    {
        // Same handler, same code: only the IMatchEngine registration differs.
        var services = Services();
        services.AddSingleton<IMatchEngine>(new FakeMatchEngine { ScoreFor = _ => 10 });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<RunAgentCycleHandler>()
            .HandleAsync(new AgentCycleRequest(Guid.CreateVersion7()), CancellationToken.None);

        Assert.Equal((1, 1), (result.Value!.Scored, result.Value.BelowThreshold));
        Assert.Empty(result.Value.Applications);
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddAgentLoop();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // The host's adapter choice; here every port gets a fake.
        services.AddSingleton<IJobSource>(new LoggingJobSource(new CallLog(), RunAgentCycleHandlerTests.Posting("a", DateTimeOffset.UnixEpoch)));
        services.AddSingleton<ICvProfileService, FakeCvProfileService>(_ => new FakeCvProfileService());
        services.AddSingleton<IMatchEngine>(new FakeMatchEngine());
        services.AddSingleton<IEntitlementService>(new FakeEntitlementService());
        services.AddSingleton<IContentGenerator>(new FakeContentGenerator());
        services.AddSingleton<IApplicationChannel>(new FakeApplicationChannel());
        services.AddSingleton(new FakeApplicationTracker());
        services.AddSingleton<IApplicationTracker>(sp => sp.GetRequiredService<FakeApplicationTracker>());
        services.AddSingleton<INotificationService>(new FakeNotificationService());
        return services;
    }
}
