namespace JobsFinder.Application.Auth;

/// <summary>The signed-in account. <see cref="TenantId"/> is the tenant created with it (F1.1-BR6).</summary>
public sealed record AuthUserDto(Guid Id, Guid TenantId, string Email);

/// <summary>
/// What register, login and refresh return in the body: a bearer access token and who it belongs to (F1.1-AC1).
/// The refresh token is never in the body; the API puts it in an httpOnly cookie.
/// </summary>
public sealed record AuthResultDto(string AccessToken, DateTimeOffset ExpiresAt, AuthUserDto User);

/// <summary>A signed access token and when it stops being accepted.</summary>
public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>A new refresh token in plain text (only its hash is stored) and when it expires (F1.1-BR2).</summary>
public sealed record IssuedRefreshToken(string Value, DateTimeOffset ExpiresAt)
{
    // The token never appears in logs or exception messages.
    public override string ToString() => $"{nameof(IssuedRefreshToken)} {{ Value = ***, ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>A signed-in session: the response body and the refresh token the API sets as a cookie.</summary>
public sealed record SignedInSession(AuthResultDto Body, IssuedRefreshToken RefreshToken);

/// <summary>A stored refresh token found by its hash, with its session and the account it signs in.</summary>
public sealed record RefreshTokenLookup(
    Guid TokenId,
    Guid SessionId,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt,
    bool SessionRevoked,
    AuthUserDto User);
