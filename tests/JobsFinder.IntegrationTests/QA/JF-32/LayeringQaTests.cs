using System.Reflection;
using System.Xml.Linq;
using JobsFinder.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.QA.JF32;

/// <summary>Independent QA of JF-32: inward-only layering, checked on the compiled assemblies and csproj files.</summary>
[Trait("Category", "QA")]
public sealed class LayeringQaTests
{
    private static readonly string[] OuterLayers =
        ["JobsFinder.Infrastructure", "JobsFinder.Api", "JobsFinder.Worker", "JobsFinder.BrowserAutomation"];

    private static readonly string[] ForbiddenPrefixes =
        ["Microsoft.EntityFrameworkCore", "Npgsql", "Microsoft.Playwright", "Apify", "Anthropic"];

    private static Assembly Domain => typeof(JobsFinder.Domain.Common.DomainException).Assembly;
    private static Assembly Application => typeof(IAIProvider).Assembly;

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobsFinder.slnx"))) return dir.FullName;
        }

        throw new InvalidOperationException("JobsFinder.slnx not found");
    }

    private static void None(IEnumerable<string> offenders) =>
        Assert.True(!offenders.Any(), "Violations: " + string.Join(", ", offenders));

    private static IEnumerable<string> Refs(Assembly a) => a.GetReferencedAssemblies().Select(r => r.Name!);

    private static HashSet<string> Closure(Assembly start)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<Assembly>([start]);
        while (queue.Count > 0)
        {
            var a = queue.Dequeue();
            foreach (var r in a.GetReferencedAssemblies())
            {
                if (!seen.Add(r.Name!)) continue;
                try { queue.Enqueue(Assembly.Load(r)); } catch (FileNotFoundException) { }
            }
        }

        return seen;
    }

    [Fact, Trait("REQ", "F1.4-AC1")]
    public void TC01_Domain_DoesNotReferenceOuterLayers() =>
        None(Refs(Domain).Where(r => OuterLayers.Contains(r) || r == "JobsFinder.Application"));

    [Fact, Trait("REQ", "F1.4-AC1")]
    public void TC02_Application_DoesNotReferenceOuterLayers() =>
        None(Refs(Application).Where(r => OuterLayers.Contains(r)));

    [Fact, Trait("REQ", "F1.4-BR1")]
    public void TC03_DomainAndApplication_DoNotReferenceForbiddenSdks()
    {
        foreach (var a in new[] { Domain, Application })
        {
            None(Refs(a).Where(r => ForbiddenPrefixes.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase))));
        }
    }

    [Theory, Trait("REQ", "F1.4-BR1")]
    [InlineData("JobsFinder.Domain")]
    [InlineData("JobsFinder.Application")]
    public void TC04_Csproj_HasNoForbiddenReferences(string project)
    {
        var path = Path.Combine(Root(), "src", project, project + ".csproj");
        var doc = XDocument.Load(path);
        var pkgs = doc.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? "").ToList();
        var projs = doc.Descendants("ProjectReference").Select(e => (string?)e.Attribute("Include") ?? "").ToList();
        None(pkgs.Where(p => ForbiddenPrefixes.Any(f => p.StartsWith(f, StringComparison.OrdinalIgnoreCase))));
        None(projs.Where(p => OuterLayers.Any(o => p.Contains(o))));
        if (project == "JobsFinder.Domain") None(projs);
    }

    [Fact, Trait("REQ", "F1.4-BR1")]
    public void TC07_Application_TransitiveClosure_HasNoEfCoreOrNpgsql() =>
        None(Closure(Application).Where(r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || r.StartsWith("Npgsql", StringComparison.Ordinal)));

    [Fact, Trait("REQ", "F1.4-AC1")]
    public void TC11_Domain_TransitiveClosure_HasNoApplicationOrOuter() =>
        None(Closure(Domain).Where(r => r.StartsWith("JobsFinder.", StringComparison.Ordinal) && r != "JobsFinder.Domain"));

    [Fact, Trait("REQ", "F1.4-BR3")]
    public void TC08_ApplicationPorts_HaveNoImplementationInInnerLayers()
    {
        var ports = Application.GetTypes().Where(t => t.IsInterface && t.IsPublic && t.Name.StartsWith('I')).ToList();
        Assert.NotEmpty(ports);
        foreach (var port in ports)
        {
            var inner = Domain.GetTypes().Concat(Application.GetTypes())
                .Where(t => t is { IsClass: true, IsAbstract: false } && port.IsAssignableFrom(t)).ToList();
            Assert.True(inner.Count == 0, $"{port.Name} implemented in inner layer: {string.Join(",", inner.Select(t => t.FullName))}");
        }
    }

    [Fact, Trait("REQ", "F1.4-BR3")]
    public void TC08b_EveryRepositoryPort_HasAnInfrastructureAdapter()
    {
        var infra = typeof(JobsFinder.Infrastructure.DependencyInjection).Assembly;
        var ports = Application.GetTypes().Where(t => t.IsInterface && t.IsPublic && t.Name.EndsWith("Repository", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(ports);
        foreach (var port in ports)
        {
            Assert.True(infra.GetTypes().Any(t => t is { IsClass: true, IsAbstract: false } && port.IsAssignableFrom(t)),
                $"No Infrastructure adapter for {port.Name}");
        }
    }
}

[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class AdapterWiringQaTests(ApiFactory factory)
{
    [Fact, Trait("REQ", "F1.4-BR3")]
    public void TC09_Ports_ResolveFromDi()
    {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.NotNull(sp.GetRequiredService<IAIProvider>());
        Assert.NotNull(sp.GetRequiredService<JobsFinder.Application.Sourcing.IJobSource>());
        Assert.NotNull(sp.GetRequiredService<JobsFinder.Application.Jobs.IJobRepository>());
        Assert.NotNull(sp.GetRequiredService<IUnitOfWork>());
    }
}
