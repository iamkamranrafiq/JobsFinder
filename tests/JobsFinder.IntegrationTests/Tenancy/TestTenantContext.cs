using JobsFinder.Application.Auth;
using JobsFinder.Application.Tenancy;
using JobsFinder.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http;

namespace JobsFinder.IntegrationTests.Tenancy;

/// <summary>
/// The fake <see cref="ITenantContext"/> of the API test hosts (F1.2 technical notes). During a request it behaves like
/// the real one: the caller's tenant claim, or no tenant at all. Outside a request, a background job that named its
/// tenant (the cycle worker, through <see cref="ITenantScope"/>) runs for that tenant, as in the worker host. Anything
/// else outside a request (tests that seed or count rows through <c>factory.Services</c>) is the shared
/// <see cref="ApiFactory.TestUser"/>'s tenant, which is the tenant all those tests' HTTP calls run as. Isolation tests
/// always go through HTTP or a <see cref="FixedTenantContext"/>, so the fallback never applies to them.
/// </summary>
internal sealed class TestTenantContext(IHttpContextAccessor httpContextAccessor, ExplicitTenantContext scope) : ITenantContext
{
    public Guid? TenantId
    {
        get
        {
            if (httpContextAccessor.HttpContext is not { } http)
            {
                return scope.NamedTenantId ?? ApiFactory.TestUser.TenantId;
            }

            return http.User.Identity?.IsAuthenticated == true
                && Guid.TryParse(http.User.FindFirst(AuthClaims.TenantId)?.Value, out var tenantId)
                && tenantId != Guid.Empty
                    ? tenantId
                    : null;
        }
    }
}

/// <summary>A tenant context fixed to one tenant, for tests that seed or read another user's rows directly.</summary>
internal sealed class FixedTenantContext(Guid? tenantId) : ITenantContext
{
    public Guid? TenantId { get; } = tenantId;
}
