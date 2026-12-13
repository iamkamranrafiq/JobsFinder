using JobsFinder.Application.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// F1.1-AC6: the MFA challenge as an HS256 JWT signed with the access-token key, but for a different audience
/// (<c>{Audience}/mfa</c>). The API's bearer validation only accepts the access-token audience, so a challenge can
/// never be used as an access token. It lasts <see cref="AuthLimits.MfaChallengeMinutes"/> minutes and carries the
/// account's MFA stamp, so turning MFA off or re-keying it ends every outstanding challenge.
/// </summary>
internal sealed class JwtMfaChallengeTokens(JwtSettings settings, TimeProvider timeProvider) : IMfaChallengeTokens
{
    public const string AudienceSuffix = "/mfa";
    private const string MfaStampClaim = "mfa_stamp";

    private static readonly JsonWebTokenHandler Handler = new();

    private string Audience => settings.Audience + AudienceSuffix;

    public MfaChallengeDto Issue(Guid userId, string mfaStamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(mfaStamp);

        var now = timeProvider.GetUtcNow();
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds((now + TimeSpan.FromMinutes(AuthLimits.MfaChallengeMinutes)).ToUnixTimeSeconds());
        var token = Handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new SigningCredentials(settings.Key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                [AuthClaims.UserId] = userId.ToString(),
                [MfaStampClaim] = mfaStamp,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString(),
            },
        });

        return new MfaChallengeDto(token, expiresAt);
    }

    public async Task<MfaChallengeClaims?> ReadAsync(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(token) || token.Length > AuthLimits.MfaTokenMaxLength)
        {
            return null;
        }

        // Lifetime is checked below against TimeProvider (testable), not by the handler's own clock.
        var result = await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = settings.Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = settings.Key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateLifetime = false,
            RequireExpirationTime = true,
        });

        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
        {
            return null;
        }

        if (timeProvider.GetUtcNow() >= new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero))
        {
            return null;
        }

        return jwt.TryGetPayloadValue<string>(AuthClaims.UserId, out var sub)
            && Guid.TryParse(sub, out var userId)
            && jwt.TryGetPayloadValue<string>(MfaStampClaim, out var stamp)
            && !string.IsNullOrEmpty(stamp)
                ? new MfaChallengeClaims(userId, stamp)
                : null;
    }
}
