namespace JobsFinder.Application.Auth;

/// <summary>
/// F1.1-AC6: the short-lived token that links the password step of an MFA sign-in to the code step. It is signed,
/// lasts <see cref="AuthLimits.MfaChallengeMinutes"/> minutes, and is never accepted as an access token.
/// </summary>
public interface IMfaChallengeTokens
{
    MfaChallengeDto Issue(Guid userId, string mfaStamp);

    /// <summary>The claims of a genuine, unexpired challenge; null for anything else.</summary>
    Task<MfaChallengeClaims?> ReadAsync(string token, CancellationToken cancellationToken);
}
