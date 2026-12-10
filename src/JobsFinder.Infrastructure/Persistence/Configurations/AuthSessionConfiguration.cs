using JobsFinder.Domain.Auth;
using JobsFinder.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JobsFinder.Infrastructure.Persistence.Configurations;

internal sealed class AuthSessionConfiguration : IEntityTypeConfiguration<AuthSession>
{
    public void Configure(EntityTypeBuilder<AuthSession> builder)
    {
        builder.ToTable("auth_sessions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.RevokedReason).HasConversion<string>().HasMaxLength(32);
        builder.Ignore(s => s.IsRevoked);

        // Deleting an account deletes its sessions and their refresh tokens (F5.3).
        builder.HasOne<AppUser>()
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // Reuse revokes every session of the user (F1.1-AC5).
        builder.HasIndex(s => s.UserId);
    }
}
