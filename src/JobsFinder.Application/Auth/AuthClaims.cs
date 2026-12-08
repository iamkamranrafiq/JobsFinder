namespace JobsFinder.Application.Auth;

/// <summary>Claim names in the access token (JWT registered names where one exists).</summary>
public static class AuthClaims
{
    public const string UserId = "sub";
    public const string Email = "email";

    /// <summary>The caller's tenant (F1.1-BR6). F1.2's <c>ITenantContext</c> reads it.</summary>
    public const string TenantId = "tenant_id";
}
