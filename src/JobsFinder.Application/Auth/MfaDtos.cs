namespace JobsFinder.Application.Auth;

/// <summary>
/// F1.1-AC6: the password was right and the account has MFA on. The client sends <see cref="MfaToken"/> back with a
/// TOTP code to <c>/auth/mfa/verify</c> before <see cref="ExpiresAt"/>; no session exists until then.
/// </summary>
public sealed record MfaChallengeDto(string MfaToken, DateTimeOffset ExpiresAt)
{
    // The token stands in for the password step; it never appears in logs or exception messages.
    public override string ToString() => $"{nameof(MfaChallengeDto)} {{ MfaToken = ***, ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// A new authenticator key for the signed-in user, before MFA is turned on. <see cref="SharedKey"/> is the base32 key
/// for typing into an app; <see cref="AuthenticatorUri"/> is the <c>otpauth://</c> URI the QR code shows.
/// </summary>
public sealed record MfaSetupDto(string SharedKey, string AuthenticatorUri)
{
    // The key is a secret; it never appears in logs or exception messages.
    public override string ToString() => $"{nameof(MfaSetupDto)} {{ SharedKey = ***, AuthenticatorUri = *** }}";
}

/// <summary>Whether the signed-in user's account asks for a TOTP code at sign-in (F1.1-AC6).</summary>
public sealed record MfaStatusDto(bool Enabled);

/// <summary>What a valid MFA challenge token says: whose password step it was, and the MFA state at that time.</summary>
public sealed record MfaChallengeClaims(Guid UserId, string MfaStamp);

/// <summary>
/// The result of a password sign-in: a session, or (F1.1-AC6) a challenge that needs a TOTP code first. Exactly
/// one of the two is set.
/// </summary>
public sealed record LoginOutcome
{
    private LoginOutcome(SignedInSession? session, MfaChallengeDto? challenge)
    {
        Session = session;
        Challenge = challenge;
    }

    public SignedInSession? Session { get; }

    public MfaChallengeDto? Challenge { get; }

    public static LoginOutcome SignedIn(SignedInSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new(session, null);
    }

    public static LoginOutcome MfaRequired(MfaChallengeDto challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        return new(null, challenge);
    }
}
