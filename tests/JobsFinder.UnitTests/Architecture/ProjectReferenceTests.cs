using System.Xml.Linq;

namespace JobsFinder.UnitTests.Architecture;

/// <summary>
/// Project-level checks of the dependency rule. They catch a package or project reference even before any type
/// uses it, which the type-level checks cannot see (F1.4-AC1).
/// </summary>
public class ProjectReferenceTests
{
    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    [Trait("REQ", "F1.4-BR1")]
    public void DomainProject_ReferencesNoProjectsOrInfrastructurePackages_F1_4_AC1()
    {
        var violations = LayerRules.ForbiddenReferences(LayerRules.LoadProject(LayerRules.DomainProject), []);

        Assert.True(violations.Count == 0, "JobsFinder.Domain.csproj breaks the dependency rule: " + string.Join(", ", violations));
    }

    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    [Trait("REQ", "F1.4-BR1")]
    public void ApplicationProject_ReferencesOnlyDomainAndNoInfrastructurePackages_F1_4_AC1()
    {
        var violations = LayerRules.ForbiddenReferences(
            LayerRules.LoadProject(LayerRules.ApplicationProject), [LayerRules.DomainProject]);

        Assert.True(violations.Count == 0, "JobsFinder.Application.csproj breaks the dependency rule: " + string.Join(", ", violations));
    }

    [Theory]
    [Trait("REQ", "F1.4-AC1")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL")]
    [InlineData("Microsoft.Playwright")]
    [InlineData("Anthropic.SDK")]
    [InlineData("Apify.Client")]
    public void ProjectRule_FlagsInfrastructurePackageReference_F1_4_AC1(string packageId)
    {
        var project = XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="FluentValidation" Version="1.0.0" />
                <PackageReference Include="{packageId}" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        var violations = LayerRules.ForbiddenReferences(project, []);

        Assert.Equal([$"PackageReference {packageId}"], violations);
    }

    [Fact]
    [Trait("REQ", "F1.4-AC1")]
    public void ProjectRule_FlagsOuterProjectWebSdkAndFrameworkReference_F1_4_AC1()
    {
        var project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <ProjectReference Include="..\JobsFinder.Domain\JobsFinder.Domain.csproj" />
                <ProjectReference Include="..\JobsFinder.Infrastructure\JobsFinder.Infrastructure.csproj" />
              </ItemGroup>
            </Project>
            """);

        var violations = LayerRules.ForbiddenReferences(project, [LayerRules.DomainProject]);

        Assert.Equal(
            ["Sdk Microsoft.NET.Sdk.Web", "FrameworkReference Microsoft.AspNetCore.App", "ProjectReference JobsFinder.Infrastructure"],
            violations);
    }
}
