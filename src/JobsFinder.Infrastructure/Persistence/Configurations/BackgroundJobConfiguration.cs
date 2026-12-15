using JobsFinder.Domain.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JobsFinder.Infrastructure.Persistence.Configurations;

internal sealed class BackgroundJobConfiguration : IEntityTypeConfiguration<BackgroundJob>
{
    public void Configure(EntityTypeBuilder<BackgroundJob> builder)
    {
        builder.ToTable("background_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).ValueGeneratedNever();

        builder.Property(j => j.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(j => j.State).HasConversion<string>().HasMaxLength(20);
        builder.Property(j => j.Payload).HasColumnType("jsonb");
        builder.Property(j => j.LastError).HasMaxLength(BackgroundJob.MaxErrorLength);
        builder.Ignore(j => j.IsFinished);

        // The worker claims the oldest queued job that is due; NextRunAt only filters the few queued rows. The operator lists
        // dead letters (State = Failed) through the same index (F1.3-AC2).
        builder.HasIndex(j => new { j.State, j.CreatedAt });
    }
}
