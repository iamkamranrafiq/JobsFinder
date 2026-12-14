using JobsFinder.Domain.Auth;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// F1.2-AC4: every EF entity type is tenant-filtered unless it is deliberately shared. Model-only: the EF model is built
/// without opening a connection, so these tests need no Docker and no database (and are not in the ApiFactory group).
/// </summary>
public sealed class TenantFilterCoverageTests
{
    /// <summary>
    /// The only entity types that are not tenant-scoped, by category. Exact types, no wildcards: any new entity fails
    /// until it implements ITenantOwned or is added here on purpose, with its reason.
    /// </summary>
    internal static readonly IReadOnlyList<SharedEntityCategory> Allowlist =
    [
        new(
            "SharedBusinessTypes",
            "F1.2-BR2: every tenant sees the same postings and sources. JobSource is code (IJobSource), not an entity, so it is listed by name only.",
            [typeof(JobPosting)],
            ["JobSource"]),
        new(
            "SharedSourcingInfrastructure",
            "JF-25 decision Q1: a fetch run is the run of a shared source that fills the shared posting pool.",
            [typeof(FetchRun)],
            []),
        new(
            "IdentityTables",
            "JF-25 decision Q2: read at sign-in and refresh, before any tenant exists, and always keyed by the caller's own user.",
            [
                typeof(Tenant),
                typeof(AppUser),
                typeof(AuthSession),
                typeof(RefreshToken),
                typeof(IdentityUserClaim<Guid>),
                typeof(IdentityUserLogin<Guid>),
                typeof(IdentityUserToken<Guid>),
            ],
            []),
    ];

    /// <summary>Every tenant-scoped entity type, taken from the model itself (root, not owned, not shared).</summary>
    private static List<Type> TenantScopedTypes(IModel model)
    {
        var shared = Allowlist.SelectMany(c => c.Types).ToHashSet();
        return model.GetEntityTypes()
            .Where(e => e.BaseType is null && !e.IsOwned() && !e.HasSharedClrType && !shared.Contains(e.ClrType))
            .Select(e => e.ClrType)
            .ToList();
    }

    private static AppDbContext ModelOnlyDb(Guid? tenantId) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=model-only").Options,
        new FixedTenantContext(tenantId));

    private static IModel AppModel()
    {
        using var db = ModelOnlyDb(null);
        return db.Model;
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void EveryEntityType_IsTenantFilteredOrExplicitlyShared_F1_2_AC4()
    {
        var violations = TenantFilterCoverage.FindViolations(AppModel(), Allowlist);

        Assert.True(violations.Count == 0, "Tenant filter coverage (F1.2-AC4):" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void TenantFilters_CompareTenantIdWithTheCurrentContextsTenant_F1_2_AC4()
    {
        var model = AppModel();
        var tenantScoped = TenantScopedTypes(model);
        Assert.NotEmpty(tenantScoped);
        foreach (var type in tenantScoped)
        {
            var entityType = model.FindEntityType(type);
            Assert.NotNull(entityType);
            Assert.Null(TenantFilterCoverage.TenantFilterProblem(entityType));
        }

        // Cross-check that the filter reaches SQL with each context's own tenant, not a value fixed at model build time.
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        using var dbA = ModelOnlyDb(tenantA);
        using var dbB = ModelOnlyDb(tenantB);
        foreach (var type in tenantScoped)
        {
            var sqlA = QueryString(dbA, type);
            var sqlB = QueryString(dbB, type);
            Assert.Contains("\"TenantId\" = @", sqlA, StringComparison.Ordinal);
            Assert.Contains(tenantA.ToString(), sqlA, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(tenantB.ToString(), sqlA, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(tenantB.ToString(), sqlB, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void SharedTypes_AreMappedAndHaveNoTenantFilter_F1_2_BR2()
    {
        var model = AppModel();
        foreach (var type in Allowlist.SelectMany(c => c.Types))
        {
            var entityType = model.FindEntityType(type);
            Assert.NotNull(entityType);
            Assert.Empty(entityType.GetDeclaredQueryFilters());
        }

        using var db = ModelOnlyDb(Guid.NewGuid());
        Assert.DoesNotContain("TenantId", db.JobPostings.ToQueryString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void Allowlist_HasNoStaleEntries_F1_2_BR2()
    {
        var stale = new SharedEntityCategory("Test", "test", [typeof(TenantFilterCoverageTests)], ["JobSource"]);

        var violations = TenantFilterCoverage.FindViolations(AppModel(), [.. Allowlist, stale]);

        // A listed type that is not mapped is reported; a name-only entry (JobSource) is not.
        var violation = Assert.Single(violations);
        Assert.Contains(nameof(TenantFilterCoverageTests), violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_AcceptsACorrectlyFilteredModel_F1_2_AC4()
    {
        Assert.Empty(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.Valid), []));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_FlagsAnUnfilteredEntity_F1_2_AC4()
    {
        var violation = Assert.Single(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.Unfiltered), []));

        Assert.Contains(nameof(AuditNote), violation, StringComparison.Ordinal);
        Assert.Contains("no query filter named 'Tenant'", violation, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("REQ", "F1.2-AC4")]
    [InlineData(AuditScenario.FilterOnOtherProperty, "does not compare TenantId")]
    [InlineData(AuditScenario.FilterOnConstantTenant, "does not compare TenantId")]
    [InlineData(AuditScenario.FilterOnOtherContextMember, "does not compare TenantId")]
    [InlineData(AuditScenario.AnonymousFilter, "no query filter named 'Tenant'")]
    [InlineData(AuditScenario.FilterWithOtherName, "no query filter named 'Tenant'")]
    [InlineData(AuditScenario.NullableTenantId, "no required Guid TenantId")]
    public void Audit_FlagsAFilterThatDoesNotFilterByTheCurrentTenant_F1_2_AC4(AuditScenario scenario, string expected)
    {
        var violation = Assert.Single(TenantFilterCoverage.FindViolations(AuditModel(scenario), []));

        Assert.Contains(expected, violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_FlagsAnOwnedTypeOfAnUnfilteredOwner_AndAcceptsOneOfAFilteredOwner_F1_2_AC4()
    {
        Assert.Empty(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.OwnedByFiltered), []));

        var violations = TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.OwnedByUnfiltered), []);

        Assert.Equal(2, violations.Count);
        Assert.Contains(violations, v => v.StartsWith($"{nameof(AuditOwner)} is not tenant-filtered", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains($"owned by {nameof(AuditOwner)}", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_FlagsAPropertyBagJoinEntity_F1_2_AC4()
    {
        var violation = Assert.Single(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.ManyToMany), []));

        Assert.Contains("AuditTagAuditTaggedNote (Dictionary<string, object>) is not tenant-filtered", violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR2")]
    public void Audit_FlagsASharedTypeThatIsFiltered_F1_2_BR2()
    {
        SharedEntityCategory shared = new("SharedBusinessTypes", "test", [typeof(AuditNote)], []);

        Assert.Empty(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.Unfiltered), [shared]));
        var violation = Assert.Single(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.Valid), [shared]));
        Assert.Contains("is shared (SharedBusinessTypes) but has a tenant filter", violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_FlagsADerivedTypeOfASharedRoot_UnlessListedItself_F1_2_AC4()
    {
        SharedEntityCategory sharedRoot = new("IdentityTables", "test", [typeof(AuditBaseRecord)], []);

        var violation = Assert.Single(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.DerivedOfUnfilteredRoot), [sharedRoot]));
        Assert.Contains(
            $"{nameof(AuditDerivedRecord)} derives from {nameof(AuditBaseRecord)}, which is shared (IdentityTables)",
            violation,
            StringComparison.Ordinal);

        // Listing the child by its exact type is the deliberate way to share it too.
        SharedEntityCategory sharedBoth = new("IdentityTables", "test", [typeof(AuditBaseRecord), typeof(AuditDerivedRecord)], []);
        Assert.Empty(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.DerivedOfUnfilteredRoot), [sharedBoth]));
    }

    [Fact]
    [Trait("REQ", "F1.2-AC4")]
    public void Audit_AcceptsADerivedTypeOfAFilteredRoot_F1_2_AC4()
    {
        // The child inherits the root's tenant filter (EF only allows filters on the root).
        Assert.Empty(TenantFilterCoverage.FindViolations(AuditModel(AuditScenario.DerivedOfFilteredRoot), []));
    }

    private static string QueryString(AppDbContext db, Type type) =>
        ((IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(type).Invoke(db, null)!).ToQueryString();

    private static IModel AuditModel(AuditScenario scenario)
    {
        using var db = new AuditDbContext(scenario);
        return db.Model;
    }

    public enum AuditScenario
    {
        Valid,
        Unfiltered,
        FilterOnOtherProperty,
        FilterOnConstantTenant,
        FilterOnOtherContextMember,
        AnonymousFilter,
        FilterWithOtherName,
        NullableTenantId,
        OwnedByFiltered,
        OwnedByUnfiltered,
        ManyToMany,
        DerivedOfUnfilteredRoot,
        DerivedOfFilteredRoot,
    }

    /// <summary>A tiny model per scenario, filtered the same way AppDbContext filters (a context property, read per query).</summary>
    private sealed class AuditDbContext(AuditScenario scenario) : DbContext
    {
        public AuditScenario Scenario { get; } = scenario;

        private Guid? CurrentTenantId { get; }

        /// <summary>A context member that is not the current tenant (e.g. a fixed default); filtering on it must fail.</summary>
        private Guid? DefaultTenantId { get; } = Guid.Empty;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder
            .UseNpgsql("Host=model-only")
            .ReplaceService<IModelCacheKeyFactory, ScenarioModelCacheKeyFactory>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            switch (Scenario)
            {
                case AuditScenario.Valid:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    break;
                case AuditScenario.Unfiltered:
                    modelBuilder.Entity<AuditNote>();
                    break;
                case AuditScenario.FilterOnOtherProperty:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter(AppDbContext.TenantFilter, e => e.Status == "open");
                    break;
                case AuditScenario.FilterOnConstantTenant:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == Guid.Empty);
                    break;
                case AuditScenario.FilterOnOtherContextMember:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == DefaultTenantId);
                    break;
                case AuditScenario.AnonymousFilter:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
                    break;
                case AuditScenario.FilterWithOtherName:
                    modelBuilder.Entity<AuditNote>().HasQueryFilter("SoftDelete", e => e.TenantId == CurrentTenantId);
                    break;
                case AuditScenario.NullableTenantId:
                    modelBuilder.Entity<AuditNullableNote>()
                        .HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    break;
                case AuditScenario.OwnedByFiltered:
                    modelBuilder.Entity<AuditOwner>(b =>
                    {
                        b.OwnsOne(e => e.Address);
                        b.HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    });
                    break;
                case AuditScenario.OwnedByUnfiltered:
                    modelBuilder.Entity<AuditOwner>().OwnsOne(e => e.Address);
                    break;
                case AuditScenario.ManyToMany:
                    modelBuilder.Entity<AuditTaggedNote>(b =>
                    {
                        b.HasMany(e => e.Tags).WithMany(t => t.Notes);
                        b.HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    });
                    modelBuilder.Entity<AuditTag>().HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    break;
                case AuditScenario.DerivedOfUnfilteredRoot:
                    modelBuilder.Entity<AuditBaseRecord>();
                    modelBuilder.Entity<AuditDerivedRecord>();
                    break;
                case AuditScenario.DerivedOfFilteredRoot:
                    modelBuilder.Entity<AuditBaseRecord>()
                        .HasQueryFilter(AppDbContext.TenantFilter, e => e.TenantId == CurrentTenantId);
                    modelBuilder.Entity<AuditDerivedRecord>();
                    break;
                default:
                    throw new InvalidOperationException($"Unknown scenario {Scenario}.");
            }
        }
    }

    /// <summary>EF caches one model per context type; each audit scenario needs its own.</summary>
    private sealed class ScenarioModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((AuditDbContext)context).Scenario, designTime);
    }

    private sealed class AuditNote
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Status { get; set; } = "";
    }

    private sealed class AuditTaggedNote
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public List<AuditTag> Tags { get; } = [];
    }

    private sealed class AuditTag
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public List<AuditTaggedNote> Notes { get; } = [];
    }

    /// <summary>A non-sealed root, like Identity's token/claim/login types, and a TPH child of it.</summary>
    private class AuditBaseRecord
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }
    }

    private sealed class AuditDerivedRecord : AuditBaseRecord
    {
        public string Secret { get; set; } = "";
    }

    private sealed class AuditNullableNote
    {
        public Guid Id { get; set; }

        public Guid? TenantId { get; set; }
    }

    private sealed class AuditOwner
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public AuditAddress Address { get; set; } = new();
    }

    private sealed class AuditAddress
    {
        public string City { get; set; } = "";
    }
}
