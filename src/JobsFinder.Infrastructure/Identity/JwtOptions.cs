namespace JobsFinder.Infrastructure.Identity;

/// <summary>Access- and refresh-token settings bound from <c>Auth:Jwt</c>. The signing key is a secret: user-secrets or env only.</summary>
public sealed class JwtOptions
{
    public const string SectionName = "Auth:Jwt";

    /// <summary>HMAC-SHA256 needs at least 256 bits.</summary>
    public const int MinKeyBytes = 32;

    public string Issuer { get; set; } = "JobsFinder";
    public string Audience { get; set; } = "JobsFinder";
    public string SigningKey { get; set; } = string.Empty;

    /// <summary>D16 / F1.1-BR2: access tokens live 15 minutes.</summary>
    public int AccessTokenMinutes { get; set; } = 15;

    /// <summary>D16 / F1.1-BR2: a refresh token lives 7 days after it is issued; every use rotates it.</summary>
    public int RefreshTokenDays { get; set; } = 7;
}
