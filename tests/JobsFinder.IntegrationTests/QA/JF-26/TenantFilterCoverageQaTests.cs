using JobsFinder.Domain.Auth;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JobsFinder.IntegrationTests.QA.JF26;

/// <summary>Independent QA of the F1.2-AC4 / BR2 model audit. Model-only: no Docker, no ApiFactory.</summary>
[Trait("Category", "QA")]
public sealed class TenantFilterCoverageQaTests
{
    private static readonly Guid FixedTenant = Guid.NewGuid();

    private static readonly IReadOnlyList<SharedEntityCategory> None = [];

    private static IModel Build(QaContext db)
    {
        using (db)
        {
            return db.Model;
        }
    }

    private static IReadOnlyList<string> Audit(QaContext db, IReadOnlyList<SharedEntityCategory>? allowlist = null) =>
        TenantFilterCoverage.FindViolations(Build(db), allowlist ?? None);

    private static IModel RealModel()
    {
        using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=model-only").Options,
            new FixedTenantContext(null));
        return db.Model;
    }

    private static readonly Type[] ApprovedShared =
    [
        typeof(JobPosting), typeof(FetchRun), typeof(Tenant), typeof(AppUser), typeof(AuthSession), typeof(RefreshToken),
        typeof(IdentityUserClaim<Guid>), typeof(IdentityUserLogin<Guid>), typeof(IdentityUserToken<Guid>),
    ];

    private static IReadOnlyList<SharedEntityCategory> ApprovedAllowlist() =>
    [
        new("SharedBusinessTypes", "qa", [typeof(JobPosting)], ["JobSource"]),
        new("SharedSourcingInfrastructure", "qa", [typeof(FetchRun)], []),
        new("IdentityTables", "qa", ApprovedShared.Skip(2).ToArray(), []),
    ];

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC01_RealModel_PassesWithApprovedAllowlist()
    {
        var violations = TenantFilterCoverage.FindViolations(RealModel(), ApprovedAllowlist());
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC02_ValidThrowawayModel_HasNoViolations() =>
        Assert.Empty(Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, c.Valid<Good>()))));

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC03_EntityWithoutMarkerOrFilter_IsReported()
    {
        var v = Audit(new QaContext((c, b) => b.Entity<Unmarked>()));
        Assert.Contains(v, x => x.StartsWith(nameof(Unmarked), StringComparison.Ordinal) && x.Contains("not tenant-filtered", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC04_WrongFilterName_IsReported()
    {
        var v = Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter("SoftDelete", c.Valid<Good>())));
        Assert.Contains(v, x => x.StartsWith(nameof(Good), StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC05a_FilterOnConstantTenant_IsReported()
    {
        var fixedId = FixedTenant;
        var v = Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == fixedId)));
        Assert.Contains(v, x => x.StartsWith(nameof(Good), StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC05b_FilterAlwaysTrue_IsReported()
    {
        var v = Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, e => true)));
        Assert.Contains(v, x => x.StartsWith(nameof(Good), StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC05c_FilterOnOtherContextMember_IsReported()
    {
        var v = Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == c.DefaultTenant)));
        Assert.Contains(v, x => x.StartsWith(nameof(Good), StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC06_NullableTenantId_IsReported()
    {
        var v = Audit(new QaContext((c, b) => b.Entity<NullableTenant>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == c.CurrentTenantId)));
        Assert.Contains(v, x => x.StartsWith(nameof(NullableTenant), StringComparison.Ordinal) && x.Contains("required Guid", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC07_SubclassOfSharedRoot_IsReportedUnlessListed()
    {
        SharedEntityCategory root = new("Shared", "qa", [typeof(SharedRoot)], []);
        var v = Audit(new QaContext((c, b) => { b.Entity<SharedRoot>(); b.Entity<SharedChild>(); }), [root]);
        Assert.Contains(v, x => x.StartsWith(nameof(SharedChild), StringComparison.Ordinal) && x.Contains("derives from", StringComparison.Ordinal));

        SharedEntityCategory both = new("Shared", "qa", [typeof(SharedRoot), typeof(SharedChild)], []);
        Assert.Empty(Audit(new QaContext((c, b) => { b.Entity<SharedRoot>(); b.Entity<SharedChild>(); }), [both]));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC08_OwnedTypeFollowsItsOwner()
    {
        var bad = Audit(new QaContext((c, b) => b.Entity<OwnerEntity>().OwnsOne(o => o.Address)));
        Assert.Contains(bad, x => x.Contains("owned by OwnerEntity", StringComparison.Ordinal));
        Assert.Contains(bad, x => x.StartsWith(nameof(OwnerEntity), StringComparison.Ordinal));

        var good = Audit(new QaContext((c, b) =>
        {
            b.Entity<OwnerEntity>().OwnsOne(o => o.Address);
            b.Entity<OwnerEntity>().HasQueryFilter(AppDbContext.TenantFilter, c.Valid<OwnerEntity>());
        }));
        Assert.Empty(good);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC09_ReversedOperandOrder_IsAccepted() =>
        Assert.Empty(Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, c.Reversed<Good>()))));

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void JF26_TC10_FilteredSharedType_IsReported()
    {
        SharedEntityCategory shared = new("Shared", "qa", [typeof(Good)], []);
        var v = Audit(new QaContext((c, b) => b.Entity<Good>().HasQueryFilter(AppDbContext.TenantFilter, c.Valid<Good>())), [shared]);
        Assert.Contains(v, x => x.Contains("is shared (Shared) but has a tenant filter", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void JF26_TC11_RealAllowlist_MatchesApprovedCategoriesExactly()
    {
        var actual = TenantFilterCoverageTests.Allowlist;
        Assert.Equal(["SharedBusinessTypes", "SharedSourcingInfrastructure", "IdentityTables"], actual.Select(c => c.Name));
        Assert.Equal([typeof(JobPosting)], actual[0].Types);
        Assert.Equal(["JobSource"], actual[0].NamesOnly);
        Assert.Equal([typeof(FetchRun)], actual[1].Types);
        Assert.Equal(ApprovedShared.Skip(2).Select(t => t.FullName).Order(), actual[2].Types.Select(t => t.FullName).Order());
        Assert.All(actual.Skip(1), c => Assert.Empty(c.NamesOnly));

        var model = RealModel();
        // JobSource is code, not an entity; JobPosting is genuinely unfiltered; every other root has the Tenant filter.
        Assert.DoesNotContain(model.GetEntityTypes(), e => e.ClrType.Name == "JobSource");
        var unfilteredRoots = model.GetEntityTypes()
            .Where(e => e.BaseType is null && !e.IsOwned() && !e.GetDeclaredQueryFilters().Any(f => f.Key == AppDbContext.TenantFilter))
            .Select(e => e.ClrType.FullName).Order().ToList();
        Assert.Equal(ApprovedShared.Select(t => t.FullName).Order(), unfilteredRoots);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void JF26_TC12_RealModel_AnyMissingAllowlistEntry_IsReported()
    {
        var model = RealModel();
        foreach (var dropped in ApprovedShared)
        {
            var list = ApprovedAllowlist()
                .Select(c => c with { Types = c.Types.Where(t => t != dropped).ToList() }).ToList();
            var v = TenantFilterCoverage.FindViolations(model, list);
            Assert.True(v.Any(x => x.Contains(dropped.Name.Split('`')[0], StringComparison.Ordinal)), $"dropping {dropped.Name} was not reported");
        }
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void JF26_TC12b_RealModel_ExtraAllowlistedTenantEntity_OrStaleEntry_IsReported()
    {
        var model = RealModel();
        var tenantOwned = model.GetEntityTypes().First(e => e.BaseType is null && !e.IsOwned()
            && e.GetDeclaredQueryFilters().Any(f => f.Key == AppDbContext.TenantFilter)).ClrType;
        var extra = new SharedEntityCategory("Extra", "qa", [tenantOwned], []);
        Assert.Contains(TenantFilterCoverage.FindViolations(model, [.. ApprovedAllowlist(), extra]),
            x => x.Contains("shared (Extra) but has a tenant filter", StringComparison.Ordinal));

        var stale = new SharedEntityCategory("Stale", "qa", [typeof(Good)], []);
        Assert.Contains(TenantFilterCoverage.FindViolations(model, [.. ApprovedAllowlist(), stale]),
            x => x.Contains("not an entity type in the model", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void JF26_TC13_CiShardFilters_SelectTenancyTests()
    {
        var dir = AppContext.BaseDirectory;
        string? ci = null;
        for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, ".github", "workflows", "ci.yml");
            if (File.Exists(p)) { ci = p; break; }
        }

        Assert.NotNull(ci);
        var text = File.ReadAllText(ci!);
        // The catch-all shard excludes only Applying. and QA.; Tenancy tests are therefore in it.
        Assert.Contains("FullyQualifiedName!~JobsFinder.IntegrationTests.Applying.&FullyQualifiedName!~JobsFinder.IntegrationTests.QA.", text, StringComparison.Ordinal);
        Assert.Contains("JobsFinder.IntegrationTests.QA.", text, StringComparison.Ordinal);
        Assert.Contains("JobsFinder.IntegrationTests.Tenancy", typeof(TenantFilterCoverageTests).FullName!, StringComparison.Ordinal);
        Assert.DoesNotContain("IntegrationTests.Tenancy", text.Replace("JobsFinder.IntegrationTests.Tenancy.TenantIsolation", ""), StringComparison.Ordinal);
    }

    // --- throwaway model shapes ---
    private sealed class QaContext(Action<QaContext, ModelBuilder> configure) : DbContext
    {
        public Guid? CurrentTenantId => Database is null ? Guid.Empty : null;
        public Guid DefaultTenant => Database is null ? Guid.NewGuid() : Guid.Empty;

        public System.Linq.Expressions.Expression<Func<T, bool>> Valid<T>() where T : class, IQaTenant => e => e.TenantId == CurrentTenantId;

        public System.Linq.Expressions.Expression<Func<T, bool>> Reversed<T>() where T : class, IQaTenant => e => CurrentTenantId == e.TenantId;

        protected override void OnConfiguring(DbContextOptionsBuilder o) =>
            o.UseNpgsql("Host=model-only").ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, NoCache>();

        protected override void OnModelCreating(ModelBuilder b) => configure(this, b);
    }

    private sealed class NoCache : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new object();
    }

    private interface IQaTenant { Guid TenantId { get; } }

    private sealed class Good : IQaTenant { public Guid Id { get; set; } public Guid TenantId { get; set; } }

    private sealed class Unmarked { public Guid Id { get; set; } public string Name { get; set; } = ""; }

    private sealed class NullableTenant { public Guid Id { get; set; } public Guid? TenantId { get; set; } }

    private class SharedRoot { public Guid Id { get; set; } }

    private sealed class SharedChild : SharedRoot { public string X { get; set; } = ""; }

    private sealed class OwnerEntity : IQaTenant
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Addr Address { get; set; } = new();
    }

    private sealed class Addr { public string City { get; set; } = ""; }
}
