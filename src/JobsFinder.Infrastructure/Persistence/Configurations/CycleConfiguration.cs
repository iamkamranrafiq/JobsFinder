using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JobsFinder.Infrastructure.Persistence.Configurations;

internal sealed class CycleConfiguration : IEntityTypeConfiguration<Cycle>
{
    public void Configure(EntityTypeBuilder<Cycle> builder)
    {
        builder.ToTable("cycles");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();

        builder.Property(c => c.Mode).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Stage).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Reason).HasConversion<string>().HasMaxLength(30);
        builder.Ignore(c => c.IsFinished);

        builder.HasOne<JobPosting>()
            .WithMany()
            .HasForeignKey(c => c.JobPostingId)
            .OnDelete(DeleteBehavior.Restrict);

        // Deleting a CV deletes its runs and screenshots; the cycle keeps its outcome without them.
        builder.HasOne<ApplyRun>()
            .WithMany()
            .HasForeignKey(c => c.ApplyRunId)
            .OnDelete(DeleteBehavior.SetNull);

        // The worker takes the oldest queued cycle.
        builder.HasIndex(c => new { c.Status, c.CreatedAt });
    }
}
