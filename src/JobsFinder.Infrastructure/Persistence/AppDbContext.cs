using System.Reflection;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Auth;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Jobs;
using JobsFinder.Domain.Sourcing;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobsFinder.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenantContext)
    : IdentityUserContext<AppUser, Guid>(options), IUnitOfWork
{
    /// <summary>
    /// The name of the query filter on every <see cref="ITenantOwned"/> entity (F1.2). Only cross-tenant system work (the
    /// worker's job queue) may switch it off, by name.
    /// </summary>
    public const string TenantFilter = "Tenant";

    private static readonly MethodInfo ConfigureTenantOwnedMethod =
        typeof(AppDbContext).GetMethod(nameof(ConfigureTenantOwned), BindingFlags.NonPublic | BindingFlags.Instance)!;

    /// <summary>
    /// Read by the query filters on every query, so each context instance filters by its own tenant. With no tenant the
    /// filter compares with NULL and no tenant data is visible (fail closed).
    /// </summary>
    private Guid? CurrentTenantId => tenantContext.TenantId;

    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<CvDocument> CvDocuments => Set<CvDocument>();

    public DbSet<CandidateProfile> CandidateProfiles => Set<CandidateProfile>();

    public DbSet<JobPosting> JobPostings => Set<JobPosting>();

    public DbSet<FetchRun> FetchRuns => Set<FetchRun>();

    public DbSet<ApplyRun> ApplyRuns => Set<ApplyRun>();

    public DbSet<ApplyScreenshot> ApplyScreenshots => Set<ApplyScreenshot>();

    public DbSet<Cycle> Cycles => Set<Cycle>();

    public DbSet<BackgroundJob> BackgroundJobs => Set<BackgroundJob>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // Identity's model first (F1.1), so the configurations in this assembly can rename and tighten it.
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // F1.2: every tenant-owned entity belongs to a tenant and is only ever seen by that tenant.
        foreach (var type in builder.Model.GetEntityTypes()
                     .Select(e => e.ClrType)
                     .Where(t => typeof(ITenantOwned).IsAssignableFrom(t))
                     .ToList())
        {
            ConfigureTenantOwnedMethod.MakeGenericMethod(type).Invoke(this, [builder]);
        }
    }

    private void ConfigureTenantOwned<T>(ModelBuilder builder)
        where T : class, ITenantOwned
    {
        var entity = builder.Entity<T>();
        entity.Property(e => e.TenantId).IsRequired();
        // Restrict: deleting a tenant and its data is F5.3's job, never a side effect.
        entity.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
        entity.HasQueryFilter(TenantFilter, e => e.TenantId == CurrentTenantId);
    }

    /// <inheritdoc />
    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Database.CurrentTransaction is not null)
        {
            return await work(cancellationToken);
        }

        await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
        var result = await work(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// <see cref="IUnitOfWork.SaveChangesAsync"/>: a unique-key violation surfaces as the persistence-neutral
    /// <see cref="UniqueConstraintViolationException"/> so Application handlers can turn expected races into conflicts.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTenant();
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            // Detach the failed inserts so the context does not retry them on a later save in the same scope.
            foreach (var entry in e.Entries)
            {
                entry.State = EntityState.Detached;
            }

            throw new UniqueConstraintViolationException("A unique constraint was violated.", e)
            {
                ConstraintName = pg.ConstraintName,
            };
        }
    }

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTenant();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>
    /// F1.2-BR1: the server sets the tenant of new tenant-owned rows from the current tenant, whatever the entity says,
    /// and a row never moves to another tenant. Without a tenant nothing tenant-owned is saved.
    /// </summary>
    private void StampTenant()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantOwned>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            if (CurrentTenantId is not { } tenantId)
            {
                throw new InvalidOperationException(
                    $"A {entry.Metadata.ClrType.Name} cannot be saved without a tenant context.");
            }

            var property = entry.Property(e => e.TenantId);
            if (entry.State == EntityState.Added)
            {
                property.CurrentValue = tenantId;
            }
            else if (property.OriginalValue != tenantId || property.CurrentValue != tenantId)
            {
                throw new InvalidOperationException(
                    $"A {entry.Metadata.ClrType.Name} of another tenant cannot be changed.");
            }
        }
    }
}
