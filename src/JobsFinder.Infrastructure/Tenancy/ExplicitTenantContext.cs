using JobsFinder.Application.Tenancy;

namespace JobsFinder.Infrastructure.Tenancy;

/// <summary>
/// The tenant context of hosts without a signed-in user (background workers). It starts with no tenant, and the host
/// names the tenant of the job it runs through <see cref="TenantJobRunner"/>. Until then, reading the tenant throws
/// <see cref="MissingTenantContextException"/>, so a tenant-filtered query or a tenant-owned save in a scope that never
/// named its tenant fails with an error instead of quietly seeing nothing (F1.2-BR3). Statements that switch the tenant
/// filter off by name (the worker's cross-tenant queue) and work on shared data never read it.
/// One instance per scope; the tenant can be set once.
/// </summary>
internal sealed class ExplicitTenantContext : ITenantContext, ITenantScope
{
    /// <summary>The tenant named by <see cref="Use"/>, or <see langword="null"/> before that. Never throws.</summary>
    public Guid? NamedTenantId { get; private set; }

    Guid? ITenantContext.TenantId => NamedTenantId ?? throw new MissingTenantContextException(
        "Tenant data was reached in a background scope that has not named its tenant; nothing was read or saved.");

    public void Use(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
        }

        if (NamedTenantId is { } current && current != tenantId)
        {
            throw new InvalidOperationException("This scope already runs for another tenant.");
        }

        NamedTenantId = tenantId;
    }
}
