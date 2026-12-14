using JobsFinder.Domain.Applying;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Jobs;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Domain.Tenants;

namespace JobsFinder.UnitTests.Domain;

public class TenantOwnershipTests
{
    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void TenantOwnedEntities_AreEveryPrivateDataEntity_AndNotTheSharedOnes_F1_2_BR2()
    {
        var owned = typeof(ITenantOwned).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITenantOwned).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        Type[] expected =
        [
            typeof(ApplyRun),
            typeof(ApplyScreenshot),

            // F1.3: a job runs for the one tenant whose work it is; the worker's queue reads past the filter by name.
            typeof(BackgroundJob),
            typeof(CandidateProfile),
            typeof(CvDocument),
            typeof(Cycle),
            typeof(Job),
        ];
        Assert.Equal(expected.OrderBy(t => t.FullName, StringComparer.Ordinal), owned);

        // Shared (F1.2-BR2): every tenant sees the same postings; fetch runs belong to the shared sourcing pipeline.
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(JobPosting)));
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(FetchRun)));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public void Factories_NeverTakeATenant_F1_2_BR1()
    {
        // The server stamps the tenant on save; nothing upstream (a request, a handler) can hand one to an entity.
        var factories = typeof(ITenantOwned).Assembly.GetTypes()
            .Where(t => typeof(ITenantOwned).IsAssignableFrom(t) && t.IsClass)
            .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            .Where(m => typeof(ITenantOwned).IsAssignableFrom(m.ReturnType));

        Assert.All(factories, m => Assert.DoesNotContain(
            m.GetParameters(), p => p.Name!.Contains("tenant", StringComparison.OrdinalIgnoreCase)));
        Assert.All(
            typeof(ITenantOwned).Assembly.GetTypes().Where(t => typeof(ITenantOwned).IsAssignableFrom(t) && t.IsClass),
            t => Assert.False(t.GetProperty(nameof(ITenantOwned.TenantId))!.SetMethod!.IsPublic));
    }
}
