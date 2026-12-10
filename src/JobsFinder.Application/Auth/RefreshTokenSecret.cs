using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace JobsFinder.Application.Auth;

/// <summary>Makes refresh tokens and the hash that is stored instead of them (F1.1-BR2).</summary>
public static class RefreshTokenSecret
{
    /// <summary>256 random bits.</summary>
    public const int TokenBytes = 32;

    /// <summary>A generous upper bound on what a client may send; a real token is 43 characters.</summary>
    public const int MaxLength = 128;

    /// <summary>A new token: 256 random bits, base64url without padding (cookie-safe).</summary>
    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));

    /// <summary>SHA-256 of the token as lowercase hex. A token with 256 bits of entropy needs no salt.</summary>
    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}
