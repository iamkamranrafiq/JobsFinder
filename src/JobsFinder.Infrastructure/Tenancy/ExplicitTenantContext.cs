using JobsFinder.Application.Tenancy;

namespace JobsFinder.Infrastructure.Tenancy;

/// <summary>
/// The tenant context of hosts without a signed-in user (background workers). It starts with no tenant, so nothing is
/// visible and nothing tenant-owned can be saved until the host names the tenant of the job it runs (F1.2-BR1).
/// One instance per scope; the tenant can be set once.
/// </summary>
internal sealed class ExplicitTenantContext : ITenantContext, ITenantScope
{
    public Guid? TenantId { get; private set; }

    public void Use(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
        }

        if (TenantId is { } current && current != tenantId)
        {
            throw new InvalidOperationException("This scope already runs for another tenant.");
        }

        TenantId = tenantId;
    }
}
