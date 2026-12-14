namespace JobsFinder.Application.Tenancy;

/// <summary>
/// Names the tenant a background job runs for (F1.2). A host without a signed-in user (the cycle worker) starts every
/// scope with no tenant and calls <see cref="Use"/> once, before any tenant data is read or saved.
/// </summary>
public interface ITenantScope
{
    /// <summary>Runs the rest of this scope for <paramref name="tenantId"/>. A scope cannot switch to another tenant.</summary>
    void Use(Guid tenantId);
}
