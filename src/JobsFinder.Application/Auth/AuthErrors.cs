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

    public static Error PasswordRejected(params string[] reasons) =>
        Error.Validation(new Dictionary<string, string[]> { [nameof(RegisterUserCommand.Password)] = reasons });
}
