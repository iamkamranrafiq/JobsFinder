using JobsFinder.Application.Common;

namespace JobsFinder.Application.Auth;

public static class AuthErrors
{
    public const string PasswordTooShortMessage = "Password must be at least 10 characters.";

    public const string PasswordBreachedMessage =
        "This password appears in a known data breach. Choose a different one.";

    public static readonly Error EmailTaken =
        Error.Conflict("auth_email_taken", "An account with this email already exists.");

    /// <summary>The same answer for an unknown email and a wrong password, so login does not reveal accounts.</summary>
    public static readonly Error InvalidCredentials =
        Error.Unauthorized("auth_invalid_credentials", "The email or password is incorrect.");

    /// <summary>
    /// F1.1-AC3: the account is locked after repeated wrong passwords; every sign-in is refused until the lock ends,
    /// even with the right password. Unknown emails never get this answer, and it states neither the unlock time nor
    /// any remaining attempts.
    /// </summary>
    public static readonly Error LockedOut =
        Error.Unauthorized(
            "auth_locked_out",
            $"Too many failed sign-in attempts. Your account is locked for up to {AuthLimits.LockoutMinutes} minutes; try again later.");

    /// <summary>
    /// The refresh token is missing, unknown, expired, already used, or its session was revoked. One answer for
    /// all of them, so a caller learns nothing about which (F1.1-AC4, F1.1-AC5).
    /// </summary>
    public static readonly Error SessionExpired =
        Error.Unauthorized("auth_session_expired", "Your session has ended. Sign in again.");

    public const string MfaCodeRejectedMessage = "The verification code is incorrect.";

    /// <summary>F1.1-AC6: the TOTP code at sign-in is wrong, expired or already used.</summary>
    public static readonly Error MfaInvalidCode =
        Error.Unauthorized("auth_mfa_invalid_code", MfaCodeRejectedMessage);

    /// <summary>
    /// F1.1-AC6: the challenge from the password step is missing, forged, older than 5 minutes, or no longer matches the
    /// account (MFA turned off or re-keyed). The user starts again with the password.
    /// </summary>
    public static readonly Error MfaChallengeExpired =
        Error.Unauthorized("auth_mfa_challenge_expired", "Your sign-in attempt expired. Sign in again.");

    public static readonly Error MfaAlreadyEnabled =
        Error.Conflict("auth_mfa_already_enabled", "Two-factor authentication is already on.");

    public static readonly Error MfaNotEnabled =
        Error.Conflict("auth_mfa_not_enabled", "Two-factor authentication is not on.");

    /// <summary>Turning MFA on before a key was set up.</summary>
    public static readonly Error MfaSetupRequired =
        Error.Conflict("auth_mfa_setup_required", "Set up two-factor authentication first.");

    /// <summary>A wrong code when turning MFA on or off: a field error on the form.</summary>
    public static readonly Error MfaCodeRejected =
        Error.Validation(new Dictionary<string, string[]> { ["Code"] = [MfaCodeRejectedMessage] });

    public static Error PasswordRejected(params string[] reasons) =>
        Error.Validation(new Dictionary<string, string[]> { [nameof(RegisterUserCommand.Password)] = reasons });
}
