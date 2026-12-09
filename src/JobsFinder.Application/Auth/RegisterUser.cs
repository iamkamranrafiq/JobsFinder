using FluentValidation;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// Only an email and a password are bound: anything else in the body (a role, a tenant id) is ignored.
/// </summary>
public sealed record RegisterUserCommand(string Email, string Password)
{
    // The password never appears in logs or exception messages.
    public override string ToString() => $"{nameof(RegisterUserCommand)} {{ Email = ***, Password = *** }}";
}

public sealed class RegisterUserValidator : AbstractValidator<RegisterUserCommand>
{
    public RegisterUserValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(AuthLimits.EmailMaxLength);
        RuleFor(x => x.Password)
            .NotEmpty()
            .MinimumLength(AuthLimits.PasswordMinLength).WithMessage(AuthErrors.PasswordTooShortMessage)
            .MaximumLength(AuthLimits.PasswordMaxLength);
    }
}

/// <summary>F1.1-AC1: creates the tenant and the account together, then signs the new user in.</summary>
public sealed partial class RegisterUserHandler(
    IIdentityService identity,
    IBreachedPasswordList breachedPasswords,
    IAccessTokenIssuer tokens,
    IValidator<RegisterUserCommand> validator,
    TimeProvider timeProvider,
    ILogger<RegisterUserHandler> logger)
{
    public async Task<Result<AuthResultDto>> HandleAsync(RegisterUserCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        // F1.1-AC2: refused with the reason.
        if (await breachedPasswords.ContainsAsync(command.Password, cancellationToken))
        {
            return AuthErrors.PasswordRejected(AuthErrors.PasswordBreachedMessage);
        }

        var tenant = Tenant.Create(timeProvider.GetUtcNow());
        var created = await identity.CreateUserAsync(command.Email.Trim(), command.Password, tenant, cancellationToken);
        if (!created.IsSuccess)
        {
            return created.Error!;
        }

        var user = created.Value!;
        LogRegistered(logger, user.Id, user.TenantId);

        var token = tokens.Issue(user);
        return new AuthResultDto(token.Value, token.ExpiresAt, user);
    }

    // Auth events (F1.5 turns these into audit rows). Ids only: the email is PII.
    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} registered with tenant {TenantId}")]
    private static partial void LogRegistered(ILogger logger, Guid userId, Guid tenantId);
}
