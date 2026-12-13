using FluentValidation;
using JobsFinder.Application.Common;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>The code step of an MFA sign-in: the challenge from the password step plus the TOTP code (F1.1-AC6).</summary>
public sealed record VerifyMfaSignInCommand(string MfaToken, string Code)
{
    // Neither the challenge nor the code appears in logs or exception messages.
    public override string ToString() => $"{nameof(VerifyMfaSignInCommand)} {{ MfaToken = ***, Code = *** }}";
}

public sealed class VerifyMfaSignInValidator : AbstractValidator<VerifyMfaSignInCommand>
{
    public VerifyMfaSignInValidator()
    {
        RuleFor(x => x.MfaToken).NotEmpty().MaximumLength(AuthLimits.MfaTokenMaxLength);
        RuleFor(x => x.Code).MfaCode();
    }
}

/// <summary>
/// F1.1-AC6: with MFA on, a session starts only here, after a valid TOTP code for a live challenge. A wrong code
/// counts toward lockout like a wrong password (BR3), and a locked account is refused even with the right code (AC3).
/// </summary>
public sealed partial class VerifyMfaSignInHandler(
    IMfaService mfa,
    IMfaChallengeTokens challenges,
    AuthSessionIssuer sessions,
    IValidator<VerifyMfaSignInCommand> validator,
    ILogger<VerifyMfaSignInHandler> logger)
{
    public async Task<Result<SignedInSession>> HandleAsync(VerifyMfaSignInCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // A malformed request is answered like a wrong code or a dead challenge: nothing more is revealed.
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.Errors.Exists(e => e.PropertyName == nameof(VerifyMfaSignInCommand.MfaToken))
                ? AuthErrors.MfaChallengeExpired
                : AuthErrors.MfaInvalidCode;
        }

        var challenge = await challenges.ReadAsync(command.MfaToken, cancellationToken);
        if (challenge is null)
        {
            return AuthErrors.MfaChallengeExpired;
        }

        var check = await mfa.CheckSignInCodeAsync(challenge.UserId, challenge.MfaStamp, command.Code, cancellationToken);
        switch (check.Status)
        {
            case CredentialCheckStatus.Succeeded:
                break;

            case CredentialCheckStatus.LockedOut:
                if (check.LockedUntil is { } until)
                {
                    LogLockedOut(logger, challenge.UserId, AuthLimits.MaxFailedSignInAttempts, until);
                }
                else
                {
                    LogRefusedWhileLocked(logger, challenge.UserId);
                }

                return AuthErrors.LockedOut;

            case CredentialCheckStatus.Invalid:
                LogWrongCode(logger, challenge.UserId, check.FailedAttempts, AuthLimits.MaxFailedSignInAttempts);
                return AuthErrors.MfaInvalidCode;

            default:
                return AuthErrors.MfaChallengeExpired;
        }

        var user = check.User!;
        var session = await sessions.StartAsync(user, cancellationToken);
        LogSignedIn(logger, user.Id, user.TenantId);
        return session;
    }

    // Auth events (F1.5 turns these into audit rows). Ids only.
    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed in with MFA (tenant {TenantId})")]
    private static partial void LogSignedIn(ILogger logger, Guid userId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: MFA sign-in failed for user {UserId}, wrong code ({FailedAttempts} of {MaxAttempts})")]
    private static partial void LogWrongCode(ILogger logger, Guid userId, int failedAttempts, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: user {UserId} locked out after {MaxAttempts} failed sign-ins (until {LockedUntil:O})")]
    private static partial void LogLockedOut(ILogger logger, Guid userId, int maxAttempts, DateTimeOffset lockedUntil);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: MFA sign-in refused, user {UserId} is locked out")]
    private static partial void LogRefusedWhileLocked(ILogger logger, Guid userId);
}
