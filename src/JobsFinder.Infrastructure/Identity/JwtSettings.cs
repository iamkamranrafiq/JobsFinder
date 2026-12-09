using System.Security.Cryptography;
using System.Text;
using JobsFinder.Application.Auth;
using Microsoft.IdentityModel.Tokens;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>The resolved token settings shared by the issuer and the API's bearer validation.</summary>
public sealed class JwtSettings
{
    private JwtSettings(
        string issuer,
        string audience,
        SymmetricSecurityKey key,
        TimeSpan accessTokenLifetime,
        TimeSpan refreshTokenLifetime,
        bool isEphemeralKey)
    {
        Issuer = issuer;
        Audience = audience;
        Key = key;
        AccessTokenLifetime = accessTokenLifetime;
        RefreshTokenLifetime = refreshTokenLifetime;
        IsEphemeralKey = isEphemeralKey;
    }

    public string Issuer { get; }
    public string Audience { get; }
    public SymmetricSecurityKey Key { get; }
    public TimeSpan AccessTokenLifetime { get; }
    public TimeSpan RefreshTokenLifetime { get; }

    /// <summary>True when Development had no key configured and a random one was made for this process.</summary>
    public bool IsEphemeralKey { get; }

    /// <summary>
    /// Outside Development a missing or short key stops startup. In Development a missing key is replaced by a
    /// random per-process key, so no key is ever committed; tokens then stop working when the API restarts.
    /// </summary>
    public static JwtSettings From(JwtOptions options, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(options);

        var ephemeral = string.IsNullOrEmpty(options.SigningKey);
        if (ephemeral && !isDevelopment)
        {
            throw new InvalidOperationException(
                $"{JwtOptions.SectionName}:SigningKey is not set. Set it with user-secrets or an environment variable.");
        }

        var keyBytes = ephemeral ? RandomNumberGenerator.GetBytes(64) : Encoding.UTF8.GetBytes(options.SigningKey);
        if (keyBytes.Length < JwtOptions.MinKeyBytes)
        {
            throw new InvalidOperationException(
                $"{JwtOptions.SectionName}:SigningKey must be at least {JwtOptions.MinKeyBytes} bytes.");
        }

        if (options.AccessTokenMinutes <= 0)
        {
            throw new InvalidOperationException($"{JwtOptions.SectionName}:AccessTokenMinutes must be positive.");
        }

        if (options.RefreshTokenDays <= 0)
        {
            throw new InvalidOperationException($"{JwtOptions.SectionName}:RefreshTokenDays must be positive.");
        }

        return new JwtSettings(
            options.Issuer,
            options.Audience,
            new SymmetricSecurityKey(keyBytes),
            TimeSpan.FromMinutes(options.AccessTokenMinutes),
            TimeSpan.FromDays(options.RefreshTokenDays),
            ephemeral);
    }

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = Issuer,
        ValidateAudience = true,
        ValidAudience = Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = Key,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = AuthClaims.UserId,
    };
}
