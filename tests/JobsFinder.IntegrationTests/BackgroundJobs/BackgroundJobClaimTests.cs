using System.Data;
using System.Data.Common;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.Infrastructure.Persistence.Repositories;
using JobsFinder.IntegrationTests.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JobsFinder.IntegrationTests.BackgroundJobs;

/// <summary>
/// How the real claim reads a stored row whose type this build does not know (JF-29 review N1). EF Core builds the query
/// and reads the row as it does in production; only the database's answer is made up, so it needs no Docker. The same on
/// PostgreSQL, through the worker: <see cref="Cycles.DeadLetterTests"/>.
/// </summary>
public sealed class BackgroundJobClaimTests
{
    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task TryClaimNext_TypeThisBuildDoesNotKnow_IsClaimedWithItsStoredName_F1_3_AC2()
    {
        // The columns of the claim, in its order.
        using var rows = new DataTable();
        rows.Columns.Add("Id", typeof(Guid));
        rows.Columns.Add("Type", typeof(string));
        rows.Columns.Add("TenantId", typeof(Guid));
        rows.Columns.Add("Payload", typeof(string));
        rows.Columns.Add("Attempt", typeof(int));
        rows.Columns.Add("LastError", typeof(string));
        var (id, tenantId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        rows.Rows.Add(id, "MadeUpType", tenantId, "{}", 1, DBNull.Value);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=none;Username=none;Password=none")
            .AddInterceptors(new NoConnection(), new StoredRows(rows))
            .Options;
        await using var db = new AppDbContext(options, new FixedTenantContext(null));

        var claimed = await new BackgroundJobRepository(db).TryClaimNextAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal((id, "MadeUpType", tenantId, 1), (claimed!.Id, claimed.Type, claimed.TenantId, claimed.Attempt));
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>Answers a query with <paramref name="rows"/>, and an update with one changed row.</summary>
    private sealed class StoredRows(DataTable rows) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(rows.CreateDataReader()));

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
    }
}
