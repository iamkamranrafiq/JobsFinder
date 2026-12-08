using JobsFinder.Domain.Common;

namespace JobsFinder.Domain.Tenants;

/// <summary>
/// The owner of a set of private data (F1.1-BR6: tenant = user, 1:1). A tenant is created at registration.
/// Scoping data to a tenant (TenantId on entities, query filters) is F1.2.
/// </summary>
public sealed class Tenant
{
    // Required by EF Core; real instances go through Create.
    private Tenant()
    {
    }

    public Guid Id { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static Tenant Create(DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        CreatedAt = StoragePrecision.ToMicroseconds(now),
    };
}
