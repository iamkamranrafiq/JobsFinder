using JobsFinder.Application.Common;

namespace JobsFinder.Application.Auth;

/// <summary>
/// TOTP two-factor authentication for an account (F1.1-AC6), in Infrastructure on top of ASP.NET Core Identity.
/// Every code is checked against RFC 6238 (6 digits, 30 s, one step of drift), and a code's time step can be used
/// only once per account, so an observed code cannot be replayed.
/// </summary>
public interface IMfaService
{
    /// <summary>Whether MFA is on; null when the account does not exist.</summary>
    Task<bool?> IsEnabledAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Makes a new authenticator key while MFA is off (replacing any earlier unconfirmed one). Fails with
    /// <see cref="AuthErrors.MfaAlreadyEnabled"/> when MFA is on.
    /// </summary>
    Task<Result<MfaSetupDto>> BeginSetupAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Turns MFA on once <paramref name="code"/> proves the app has the key from setup.</summary>
    Task<Result<MfaStatusDto>> EnableAsync(Guid userId, string code, CancellationToken cancellationToken);

    /// <summary>Turns MFA off and forgets the key; needs a current code.</summary>
    Task<Result<MfaStatusDto>> DisableAsync(Guid userId, string code, CancellationToken cancellationToken);

    /// <summary>
    /// The code step of an MFA sign-in (F1.1-AC6):
    /// <list type="bullet">
    /// <item>The account must still have MFA on with the state in <paramref name="mfaStamp"/>, else Expired.</item>
    /// <item>A locked account is refused without checking the code (F1.1-AC3).</item>
    /// <item>A wrong or replayed code counts toward lockout like a wrong password (BR3).</item>
    /// <item>The right code resets the count.</item>
    /// </list>
    /// </summary>
    Task<CredentialCheck> CheckSignInCodeAsync(Guid userId, string mfaStamp, string code, CancellationToken cancellationToken);
}
