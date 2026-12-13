using Microsoft.AspNetCore.Identity;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// The Identity account. It lives in Infrastructure because ASP.NET Core Identity types may not reach Domain or
/// Application (F1.4-BR1). Each account owns exactly one tenant (F1.1-BR6).
/// </summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public Guid TenantId { get; set; }

    /// <summary>
    /// F1.1-AC6: the RFC 6238 time step of the last TOTP code accepted for this account. A code is accepted only for a
    /// later step, so a code seen by someone else cannot be used again. Null until the first code is used.
    /// </summary>
    public long? MfaLastTimeStep { get; set; }
}
