using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JobsFinder.Infrastructure.Persistence.Configurations;

/// <summary>Applied after Identity's own model, so it renames the table and tightens the email index.</summary>
internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> builder)
    {
        builder.ToTable("users");
        builder.Property(u => u.Id).ValueGeneratedNever();

        // F1.1-BR6: tenant = user, 1:1. WithOne makes the TenantId index unique.
        builder.HasOne<Tenant>()
            .WithOne()
            .HasForeignKey<AppUser>(u => u.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        // Identity's index is not unique; the database must settle two registrations racing for one email.
        builder.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
    }
}
