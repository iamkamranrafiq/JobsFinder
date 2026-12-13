using FluentValidation;
using JobsFinder.Application.Common;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

public sealed record LoginUserCommand(string Email, string Password)
{
    // The password never appears in logs or exception messages.
    public override string ToString() => $"{nameof(LoginUserCommand)} {{ Email = ***, Password = *** }}";
}

public sealed class LoginUserValidator : AbstractValidator<LoginUserCommand>
{
    public LoginUserValidator()
    {
        RuleFor(x => x.Email).NotEmpty().MaximumLength(AuthLimits.EmailMaxLength);
        RuleFor(x => x.Password).NotEmpty().MaximumLength(AuthLimits.PasswordMaxLength);
    }
}

/// <summary>
/// Signs an existing user in. Five consecutive wrong passwords lock the account for 15 minutes, and a locked account
/// is refused even with the right password (F1.1-AC3, BR3; the counting is Identity's lockout).
/// F1.1-AC6: when the account has MFA on, the right password only earns a short-lived challenge; the session starts
/// in <see cref="VerifyMfaSignInHandler"/> once a valid TOTP code is given.
/// </summary>
public sealed partial class LoginUserHandler(
    IIdentityService identity,
    AuthSessionIssuer sessions,
    IMfaChallengeTokens challenges,
    IValidator<LoginUserCommand> validator,
    ILogger<LoginUserHandler> logger)
{
    public async Task<Result<LoginOutcome>> HandleAsync(LoginUserCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        var check = await identity.CheckCredentialsAsync(command.Email.Trim(), command.Password, cancellationToken);
        switch (check.Status)
        {
            case CredentialCheckStatus.Succeeded:
                break;

            case CredentialCheckStatus.MfaRequired:
                // F1.1-AC6: no session and no refresh token yet, only the challenge for the code step.
                LogMfaRequired(logger, check.User!.Id);
                return LoginOutcome.MfaRequired(challenges.Issue(check.User.Id, check.MfaStamp!));

            case CredentialCheckStatus.LockedOut:
                LogLockout(check);
                return AuthErrors.LockedOut;

            default:
                if (check.AccountId is { } accountId)
                {
                    LogWrongPassword(logger, accountId, check.FailedAttempts, AuthLimits.MaxFailedSignInAttempts);
                }
                else
                {
                    LogSignInFailed(logger);
                }

                return AuthErrors.InvalidCredentials;
        }

        var user = check.User!;
        // Each sign-in starts its own session, so a second device does not end the first (F1.1 edge case).
        var session = await sessions.StartAsync(user, cancellationToken);
        LogSignedIn(logger, user.Id, user.TenantId);
        return LoginOutcome.SignedIn(session);
    }

    private void LogLockout(CredentialCheck check)
    {
        var accountId = check.AccountId.GetValueOrDefault();
        if (check.LockedUntil is { } until)
        {
            LogLockedOut(logger, accountId, AuthLimits.MaxFailedSignInAttempts, until);
        }
        else
        {
            LogRefusedWhileLocked(logger, accountId);
        }
    }

    // Auth events (F1.5 turns these into audit rows). Ids only: the email is PII.
    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed in (tenant {TenantId})")]
    private static partial void LogSignedIn(ILogger logger, Guid userId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} passed the password step, MFA code required")]
    private static partial void LogMfaRequired(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: sign-in failed (wrong email or password)")]
    private static partial void LogSignInFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: sign-in failed for user {UserId}, wrong password ({FailedAttempts} of {MaxAttempts})")]
    private static partial void LogWrongPassword(ILogger logger, Guid userId, int failedAttempts, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: user {UserId} locked out after {MaxAttempts} failed sign-ins (until {LockedUntil:O})")]
    private static partial void LogLockedOut(ILogger logger, Guid userId, int maxAttempts, DateTimeOffset lockedUntil);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: sign-in refused, user {UserId} is locked out")]
    private static partial void LogRefusedWhileLocked(ILogger logger, Guid userId);
}
