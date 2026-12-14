using JobsFinder.Domain.Jobs;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// F1.2-BR1 below the endpoints: the tenant is set by the server on save, a row never changes tenant, and without a
/// tenant nothing tenant-owned is visible or saved (fail closed). Uses the fake tenant context from the technical notes.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class TenantPersistenceTests(ApiFactory factory)
{
    private static Job NewJob() => Job.Create(
        "Backend Engineer", "Acme", null, RemotePolicy.Remote, new Uri(TenancySupport.NewJobUrl()),
        DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

    private async Task<bool> ExistsAnywhereAsync(Guid jobId)
    {
        await using var db = TenancySupport.Db(factory, null);
        return await db.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter]).AnyAsync(j => j.Id == jobId);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task SaveChanges_NoTenant_ThrowsAndStoresNothing_F1_2_BR1()
    {
        var job = NewJob();
        await using var db = TenancySupport.Db(factory, null);
        db.Add(job);

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.False(await ExistsAnywhereAsync(job.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task SaveChanges_StampsCurrentTenant_WhateverTheEntitySays_F1_2_BR1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var job = NewJob();
        await using (var db = TenancySupport.Db(factory, a.TenantId))
        {
            db.Add(job);
            db.Entry(job).Property(j => j.TenantId).CurrentValue = b.TenantId;
            await db.SaveChangesAsync();
        }

        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Job>(factory, job.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task Query_NoTenant_ReturnsNoTenantRows_F1_2_BR1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        var job = await TenancySupport.CreateJobAsync(a.Client);

        await using var none = TenancySupport.Db(factory, null);
        await using var other = TenancySupport.Db(factory, Guid.NewGuid());
        await using var own = TenancySupport.Db(factory, a.TenantId);

        Assert.False(await none.Jobs.AnyAsync(j => j.Id == job.Id));
        Assert.Empty(await none.Jobs.Take(1).ToListAsync());
        Assert.False(await other.Jobs.AnyAsync(j => j.Id == job.Id));
        Assert.True(await own.Jobs.AnyAsync(j => j.Id == job.Id));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR1")]
    public async Task SaveChanges_MovingRowToAnotherTenant_Throws_F1_2_BR1()
    {
        using var a = await TenancySupport.RegisterAsync(factory);
        using var b = await TenancySupport.RegisterAsync(factory);
        var created = await TenancySupport.CreateJobAsync(a.Client);

        await using (var db = TenancySupport.Db(factory, a.TenantId))
        {
            var job = await db.Jobs.SingleAsync(j => j.Id == created.Id);
            db.Entry(job).Property(j => j.TenantId).CurrentValue = b.TenantId;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // B's context cannot change A's row either, even with the row in hand.
        await using (var db = TenancySupport.Db(factory, b.TenantId))
        {
            await using var reader = TenancySupport.Db(factory, a.TenantId);
            var job = await reader.Jobs.AsNoTracking().SingleAsync(j => j.Id == created.Id);
            db.Attach(job);
            db.Entry(job).Property(j => j.Title).CurrentValue = "Changed";
            db.Entry(job).Property(j => j.Title).IsModified = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        Assert.Equal(a.TenantId, await TenancySupport.StoredTenantAsync<Job>(factory, created.Id));
    }

    [Theory]
    [Trait("REQ", "F1.2-BR1")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migration_BackfillsRowsToEarliestTenant_OrDeletesOrphans_F1_2_BR1(bool hasTenant)
    {
        var shared = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("JobsFinder")!;
        var connection = new NpgsqlConnectionStringBuilder(shared) { Database = $"tenancy_{Guid.NewGuid():N}", Pooling = false }.ConnectionString;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options, new FixedTenantContext(null));
        try
        {
            var all = db.Database.GetMigrations().ToList();
            var index = all.FindIndex(m => m.EndsWith("_AddTenantIdToTenantData", StringComparison.Ordinal));
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(all[index - 1]);

            var first = Guid.NewGuid();
            if (hasTenant)
            {
                await db.Database.ExecuteSqlAsync($"""INSERT INTO tenants ("Id", "CreatedAt") VALUES ({first}, {DateTimeOffset.UtcNow.AddDays(-2)})""");
                await db.Database.ExecuteSqlAsync($"""INSERT INTO tenants ("Id", "CreatedAt") VALUES ({Guid.NewGuid()}, {DateTimeOffset.UtcNow.AddDays(-1)})""");
            }

            var jobId = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO jobs ("Id", "Title", "Company", "RemotePolicy", "Url", "PostedAt", "CreatedAt")
                VALUES ({jobId}, 'Engineer', 'Acme', 'Remote', 'https://example.com/old', {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow})
                """);

            await migrator.MigrateAsync(all[index]);

            var owners = await db.Jobs.IgnoreQueryFilters([AppDbContext.TenantFilter])
                .Where(j => j.Id == jobId).Select(j => j.TenantId).ToListAsync();
            Assert.Equal(hasTenant ? [first] : [], owners);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
