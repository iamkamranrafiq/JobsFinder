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

/// <summary>Signs an existing user in. Lockout after failed attempts is JF-23.</summary>
public sealed partial class LoginUserHandler(
    IIdentityService identity,
    AuthSessionIssuer sessions,
    IValidator<LoginUserCommand> validator,
    ILogger<LoginUserHandler> logger)
{
    public async Task<Result<SignedInSession>> HandleAsync(LoginUserCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        var user = await identity.FindByCredentialsAsync(command.Email.Trim(), command.Password, cancellationToken);
        if (user is null)
        {
            LogSignInFailed(logger);
            return AuthErrors.InvalidCredentials;
        }

        // Each sign-in starts its own session, so a second device does not end the first (F1.1 edge case).
        var session = await sessions.StartAsync(user, cancellationToken);
        LogSignedIn(logger, user.Id, user.TenantId);
        return session;
    }

    // Auth events (F1.5 turns these into audit rows). Ids only: the email is PII.
    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed in (tenant {TenantId})")]
    private static partial void LogSignedIn(ILogger logger, Guid userId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: sign-in failed (wrong email or password)")]
    private static partial void LogSignInFailed(ILogger logger);
}
