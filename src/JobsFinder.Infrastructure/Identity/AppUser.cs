using Microsoft.AspNetCore.Identity;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// The Identity account. It lives in Infrastructure because ASP.NET Core Identity types may not reach Domain or
/// Application (F1.4-BR1). Each account owns exactly one tenant (F1.1-BR6).
/// </summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public Guid TenantId { get; set; }
}
