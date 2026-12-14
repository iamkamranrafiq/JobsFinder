namespace JobsFinder.Domain.Tenants;

/// <summary>
/// Private data that belongs to one tenant (F1.2). Everything except the shared <c>JobPosting</c> and <c>JobSource</c>
/// is tenant-owned (F1.2-BR2). The server sets <see cref="TenantId"/> when the entity is first saved, from the signed-in
/// user; it is never taken from a request (F1.2-BR1), so the factories do not accept one.
/// </summary>
public interface ITenantOwned
{
    Guid TenantId { get; }
}
