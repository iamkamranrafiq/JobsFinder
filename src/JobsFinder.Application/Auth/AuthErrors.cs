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

    public static Error PasswordRejected(params string[] reasons) =>
        Error.Validation(new Dictionary<string, string[]> { [nameof(RegisterUserCommand.Password)] = reasons });
}
