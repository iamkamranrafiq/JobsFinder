using System.Net.Sockets;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobsFinder.IntegrationTests.BackgroundJobs;

/// <summary>
/// F1.3 edge case "database unavailable": the worker defers a job only for a failure of the database that passes, and
/// treats anything else as an error in the work, which is retried and then dead-lettered with that error (F1.3-BR2). Uses
/// the real driver against a database that cannot be reached; needs no Docker.
/// </summary>
public sealed class TransientFailureDetectorTests
{
    private const string UnreachableDatabase = "Host=localhost;Port=1;Database=none;Username=none;Password=none";

    private readonly NpgsqlTransientFailureDetector _detector = new();

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public async Task UnreachableDatabase_ReadAndSave_AreTransient_F1_3_EDGE()
    {
        await using (var reader = Db(null))
        {
            var read = await Assert.ThrowsAnyAsync<Exception>(
                () => reader.BackgroundJobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).CountAsync());
            Assert.True(_detector.IsTransient(read), read.ToString());
        }

        await using var writer = Db(Guid.CreateVersion7());
        writer.Add(BackgroundJob.Enqueue(BackgroundJobType.Cycle, """{"cycleId":"0193b1f0-0000-7000-8000-000000000001"}""", DateTimeOffset.UtcNow));
        var save = await Assert.ThrowsAnyAsync<Exception>(() => writer.SaveChangesAsync());
        Assert.True(_detector.IsTransient(save), save.ToString());
    }

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public void LostConnection_WrappedAnyWay_IsTransient_F1_3_EDGE()
    {
        var lost = new NpgsqlException("The connection was lost.", new SocketException((int)SocketError.ConnectionReset));

        Assert.True(_detector.IsTransient(lost));
        Assert.True(_detector.IsTransient(new DbUpdateException("Save failed.", lost)));
        Assert.True(_detector.IsTransient(new InvalidOperationException("Outer.", new DbUpdateException("Save failed.", lost))));
        Assert.True(_detector.IsTransient(new AggregateException(new InvalidOperationException("Other."), lost)));

        // The driver's own timeouts are transient (JF-28 review N2: only those).
        Assert.True(_detector.IsTransient(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))));
    }

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public void AnswerOfAWorkingServer_OrAnErrorInTheWork_IsNotTransient_F1_3_EDGE()
    {
        var unique = new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);

        Assert.False(_detector.IsTransient(unique));
        Assert.False(_detector.IsTransient(new DbUpdateException("Save failed.", unique)));
        Assert.False(_detector.IsTransient(new InvalidOperationException("A bug.")));
        Assert.False(_detector.IsTransient(new DomainException("A finished cycle cannot change.")));
        Assert.False(_detector.IsTransient(new FormatException("A cycle job payload names a cycle.")));

        // A timeout that did not come from the database is an error in the work (JF-28 review N2).
        Assert.False(_detector.IsTransient(new TimeoutException("The page did not answer.")));
        Assert.False(_detector.IsTransient(new InvalidOperationException("Outer.", new TimeoutException("Inner."))));
    }

    private static AppDbContext Db(Guid? tenantId) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(UnreachableDatabase).Options,
        new FixedTenantContext(tenantId));
}
