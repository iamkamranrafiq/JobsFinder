namespace JobsFinder.Domain.Auth;

/// <summary>Why a signed-in session (a refresh-token family) was ended. Stored as a string.</summary>
public enum SessionRevokedReason
{
    /// <summary>The user signed out on this device.</summary>
    SignedOut,

    /// <summary>An already rotated refresh token was presented again (F1.1-AC5).</summary>
    RefreshTokenReuse,
}
