using System.Security.Claims;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Tenancy;

namespace JobsFinder.Api.Auth;

/// <summary>
/// F1.2-BR1: the tenant of the signed-in caller, taken only from the validated access token's tenant claim. A request
/// body or query can never name a tenant. No user, or no usable claim, means no tenant (nothing visible).
/// </summary>
internal sealed class ClaimsTenantContext(IHttpContextAccessor httpContextAccessor) : ITenantContext
{
    public Guid? TenantId => From(httpContextAccessor.HttpContext?.User);

    public static Guid? From(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(AuthClaims.TenantId), out var tenantId)
        && tenantId != Guid.Empty
            ? tenantId
            : null;
}
