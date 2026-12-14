namespace JobsFinder.Application.Tenancy;

/// <summary>
/// The tenant the current unit of work runs for (F1.2). Persistence filters every tenant-owned read by it and stamps it
/// on every tenant-owned insert. It comes from the signed-in user (the access token's tenant claim) or, in a background
/// host, is set explicitly per job through <see cref="TenantJobRunner"/>; it is never taken from a request body
/// (F1.2-BR1).
/// </summary>
public interface ITenantContext
{
    /// <summary>
    /// The current tenant. A request without one gets <see langword="null"/> (then no tenant data is visible). A
    /// background host throws <see cref="MissingTenantContextException"/> instead until the job has named its tenant,
    /// so a job without one fails rather than running unfiltered (F1.2-BR3).
    /// </summary>
    Guid? TenantId { get; }
}
