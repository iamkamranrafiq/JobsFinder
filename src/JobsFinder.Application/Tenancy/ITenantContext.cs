namespace JobsFinder.Application.Tenancy;

/// <summary>
/// The tenant the current unit of work runs for (F1.2). Persistence filters every tenant-owned read by it and stamps it
/// on every tenant-owned insert. It comes from the signed-in user (the access token's tenant claim) or, in a background
/// host, is set explicitly per job; it is never taken from a request body (F1.2-BR1).
/// </summary>
public interface ITenantContext
{
    /// <summary>The current tenant, or <see langword="null"/> when there is none (then no tenant data is visible).</summary>
    Guid? TenantId { get; }
}
