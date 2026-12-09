namespace JobsFinder.Application.Auth;

/// <summary>Claim names in the access token (JWT registered names where one exists).</summary>
public static class AuthClaims
{
    public const string UserId = "sub";
    public const string Email = "email";

    /// <summary>The caller's tenant (F1.1-BR6). F1.2's <c>ITenantContext</c> reads it.</summary>
    public const string TenantId = "tenant_id";

    /// <summary>
    /// The signed-in session (refresh-token family) the token belongs to. A token whose session is revoked is
    /// refused (F1.1-AC5, sign-out).
    /// </summary>
    public const string SessionId = "sid";
}
