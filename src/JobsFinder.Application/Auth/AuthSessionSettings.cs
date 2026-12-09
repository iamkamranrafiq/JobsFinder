using JobsFinder.Domain.Auth;

namespace JobsFinder.Application.Auth;

/// <summary>Refresh-token settings (D16 / F1.1-BR2). The host binds them from configuration.</summary>
public sealed record AuthSessionSettings(TimeSpan RefreshTokenLifetime)
{
    public AuthSessionSettings()
        : this(RefreshToken.DefaultLifetime)
    {
    }
}
