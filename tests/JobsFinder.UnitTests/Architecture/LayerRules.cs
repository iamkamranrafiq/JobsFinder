using System.Reflection;
using System.Xml.Linq;
using JobsFinder.Domain.Sourcing;
using NetArchTest.Rules;

namespace JobsFinder.UnitTests.Architecture;

/// <summary>
/// The dependency rule (F1.4-BR1): references point inward only, and Domain and Application never reference
/// infrastructure packages. NetArchTest matches whole namespace segments, so "JobsFinder.Api" does not match
/// "JobsFinder.Application".
/// </summary>
internal static class LayerRules
{
    public static readonly Assembly DomainAssembly = typeof(JobPosting).Assembly;
    public static readonly Assembly ApplicationAssembly = typeof(JobsFinder.Application.DependencyInjection).Assembly;

    public const string DomainProject = "JobsFinder.Domain";
    public const string ApplicationProject = "JobsFinder.Application";

    /// <summary>Projects that sit outside Domain and Application.</summary>
    public static readonly string[] OuterLayerNamespaces =
    [
        "JobsFinder.Infrastructure",
        "JobsFinder.Api",
        "JobsFinder.BrowserAutomation",
        "JobsFinder.Worker",
    ];

    /// <summary>
    /// Namespaces of infrastructure SDKs: persistence, web host, browser automation, job sources and AI providers.
    /// </summary>
    public static readonly string[] InfrastructureNamespaces =
    [
        "Microsoft.EntityFrameworkCore",
        "Npgsql",
        "Microsoft.AspNetCore",
        "Microsoft.Playwright",
        "Apify",
        "Anthropic",
        "OpenAI",
        "Google.GenAI",
        "Google.Cloud.AIPlatform",
    ];

    /// <summary>NuGet package ids (exact, or as a dotted prefix) that only outer projects may reference.</summary>
    public static readonly string[] InfrastructurePackageIds =
    [
        "Microsoft.EntityFrameworkCore",
        "Npgsql",
        "Microsoft.AspNetCore",
        "Microsoft.Playwright",
        "Apify",
        "Anthropic",
        "OpenAI",
        "Google.GenAI",
        "Google.Cloud.AIPlatform",
        "Microsoft.Extensions.Http",
        "PdfPig",
        "DocumentFormat.OpenXml",
    ];

    public static string[] ForbiddenForDomain =>
        [ApplicationProject, .. OuterLayerNamespaces, .. InfrastructureNamespaces];

    public static string[] ForbiddenForApplication => [.. OuterLayerNamespaces, .. InfrastructureNamespaces];

    /// <summary>Full names of the types under <paramref name="rootNamespace"/> that use any forbidden namespace.</summary>
    public static IReadOnlyList<string> TypesDependingOn(Assembly assembly, string rootNamespace, string[] forbidden)
    {
        var result = Types.InAssembly(assembly)
            .That().ResideInNamespace(rootNamespace)
            .ShouldNot().HaveDependencyOnAny(forbidden)
            .GetResult();

        return result.IsSuccessful ? [] : [.. result.FailingTypeNames ?? []];
    }

    /// <summary>
    /// The references in a project file that break the rule: a web SDK, a framework reference, an infrastructure
    /// package, or a project reference that is not in <paramref name="allowedProjects"/>.
    /// </summary>
    public static IReadOnlyList<string> ForbiddenReferences(XDocument project, string[] allowedProjects)
    {
        var violations = new List<string>();
        var root = project.Root ?? throw new InvalidOperationException("The project file is empty.");

        var sdk = (string?)root.Attribute("Sdk") ?? string.Empty;
        if (!sdk.Equals("Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase))
        {
            violations.Add($"Sdk {sdk}");
        }

        foreach (var element in root.Descendants())
        {
            var include = (string?)element.Attribute("Include") ?? string.Empty;
            switch (element.Name.LocalName)
            {
                case "FrameworkReference":
                    violations.Add($"FrameworkReference {include}");
                    break;

                case "PackageReference" when IsInfrastructurePackage(include):
                    violations.Add($"PackageReference {include}");
                    break;

                case "ProjectReference":
                    var name = Path.GetFileNameWithoutExtension(include.Replace('\\', '/'));
                    if (!allowedProjects.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        violations.Add($"ProjectReference {name}");
                    }

                    break;
            }
        }

        return violations;
    }

    /// <summary>
    /// Every interface Application declares: its outbound ports (AI, job source, browser, CV extraction, fetch runner,
    /// persistence). Discovered by reflection so a new port is covered without editing this list (F1.4-BR3).
    /// </summary>
    public static Type[] ApplicationPorts() =>
        [.. ApplicationAssembly.GetTypes().Where(type => type.IsInterface)];

    /// <summary>Full names of the concrete classes in <paramref name="assemblies"/> that implement any of <paramref name="ports"/>.</summary>
    public static IReadOnlyList<string> PortImplementations(Assembly[] assemblies, Type[] ports) =>
        [.. assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .Where(type => type.GetInterfaces().Any(implemented => ports.Contains(
                implemented.IsGenericType ? implemented.GetGenericTypeDefinition() : implemented)))
            .Select(type => type.FullName ?? type.Name)];

    public static XDocument LoadProject(string projectName)
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", projectName, projectName + ".csproj");
        return XDocument.Load(path);
    }

    private static bool IsInfrastructurePackage(string packageId) =>
        InfrastructurePackageIds.Any(id =>
            packageId.Equals(id, StringComparison.OrdinalIgnoreCase)
            || packageId.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase));

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobsFinder.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("JobsFinder.slnx was not found above the test output folder.");
    }
}
