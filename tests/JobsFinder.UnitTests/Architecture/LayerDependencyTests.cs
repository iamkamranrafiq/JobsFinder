using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Sourcing;

namespace JobsFinder.UnitTests.Architecture;

/// <summary>Type-level checks of the dependency rule. A failure here fails the CI gate (F1.4-AC1).</summary>
public class LayerDependencyTests
{
    /// <summary>Outbound ports whose adapters must live in an outer project and be chosen by DI and configuration.</summary>
    private static readonly Type[] AdapterPorts = [typeof(IAIProvider), typeof(IJobSource), typeof(IBrowserAutomationService)];

    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    [Trait("REQ", "F1.4-BR1")]
    public void Domain_HasNoDependencyOnOuterLayersOrInfrastructurePackages_F1_4_AC1()
    {
        var violations = LayerRules.TypesDependingOn(
            LayerRules.DomainAssembly, LayerRules.DomainProject, LayerRules.ForbiddenForDomain);

        Assert.True(violations.Count == 0, "Domain types break the dependency rule: " + string.Join(", ", violations));
    }

    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    [Trait("REQ", "F1.4-BR1")]
    public void Application_HasNoDependencyOnOuterLayersOrInfrastructurePackages_F1_4_AC1()
    {
        var violations = LayerRules.TypesDependingOn(
            LayerRules.ApplicationAssembly, LayerRules.ApplicationProject, LayerRules.ForbiddenForApplication);

        Assert.True(violations.Count == 0, "Application types break the dependency rule: " + string.Join(", ", violations));
    }

    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    public void TypeRule_FlagsForbiddenNamespaceDependency_F1_4_AC1()
    {
        // Guard self-test: the fixture depends on Xunit, so a rule that forbids Xunit must report it.
        var violations = LayerRules.TypesDependingOn(
            typeof(Fixtures.ForbiddenDependencyFixture).Assembly,
            typeof(Fixtures.ForbiddenDependencyFixture).Namespace!,
            ["Xunit"]);

        Assert.Contains(typeof(Fixtures.ForbiddenDependencyFixture).FullName, violations);
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public void InnerLayers_ContainNoAdapterImplementations_F1_4_BR3()
    {
        var adapters = new[] { LayerRules.DomainAssembly, LayerRules.ApplicationAssembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .Where(type => AdapterPorts.Any(port => port.IsAssignableFrom(type)))
            .Select(type => type.FullName)
            .ToList();

        Assert.True(adapters.Count == 0, "Adapters belong in an outer project, chosen by DI and configuration: " + string.Join(", ", adapters));
    }
}
