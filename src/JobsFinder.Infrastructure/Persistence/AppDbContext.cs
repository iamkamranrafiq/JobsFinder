using JobsFinder.Application.Abstractions;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Auth;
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

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityUserContext<AppUser, Guid>(options), IUnitOfWork
{
    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<CvDocument> CvDocuments => Set<CvDocument>();

    public DbSet<CandidateProfile> CandidateProfiles => Set<CandidateProfile>();

    public DbSet<JobPosting> JobPostings => Set<JobPosting>();

    public DbSet<FetchRun> FetchRuns => Set<FetchRun>();

    public DbSet<ApplyRun> ApplyRuns => Set<ApplyRun>();

    public DbSet<ApplyScreenshot> ApplyScreenshots => Set<ApplyScreenshot>();

    public DbSet<Cycle> Cycles => Set<Cycle>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // Identity's model first (F1.1), so the configurations in this assembly can rename and tighten it.
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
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
}
