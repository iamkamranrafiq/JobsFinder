using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Jobs;
using JobsFinder.Application.Sourcing;

namespace JobsFinder.UnitTests.Architecture;

/// <summary>Type-level checks of the dependency rule. A failure here fails the CI gate (F1.4-AC1).</summary>
public class LayerDependencyTests
{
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
        var adapters = LayerRules.PortImplementations(
            [LayerRules.DomainAssembly, LayerRules.ApplicationAssembly], LayerRules.ApplicationPorts());

        Assert.True(adapters.Count == 0, "Adapters belong in an outer project, chosen by DI and configuration: " + string.Join(", ", adapters));
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public void ApplicationPorts_DiscoversEveryOutboundPort_F1_4_BR3()
    {
        // Guard self-test: ports are found by reflection, including ones that were never listed by hand.
        var ports = LayerRules.ApplicationPorts();

        Assert.All(
            [typeof(IAIProvider), typeof(IJobSource), typeof(IBrowserAutomationService), typeof(IFormSession),
             typeof(ICvTextExtractor), typeof(IFetchRunner), typeof(IUnitOfWork), typeof(IJobRepository)],
            port => Assert.Contains(port, ports));
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public void AdapterRule_FlagsClassImplementingAPort_F1_4_BR3()
    {
        // Guard self-test: the fixture implements IFetchRunner, so the rule must report it.
        var adapters = LayerRules.PortImplementations(
            [typeof(Fixtures.PortAdapterFixture).Assembly], LayerRules.ApplicationPorts());

        Assert.Contains(typeof(Fixtures.PortAdapterFixture).FullName, adapters);
    }
}
