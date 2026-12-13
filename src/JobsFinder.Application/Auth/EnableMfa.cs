using FluentValidation;
using JobsFinder.Application.Common;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>A code from the authenticator app, to turn MFA on or off.</summary>
public sealed record MfaCodeCommand(string Code)
{
    public override string ToString() => $"{nameof(MfaCodeCommand)} {{ Code = *** }}";
}

public sealed class MfaCodeValidator : AbstractValidator<MfaCodeCommand>
{
    public MfaCodeValidator()
    {
        RuleFor(x => x.Code).MfaCode();
    }
}

/// <summary>F1.1-AC6: turns MFA on once a code shows the user's app holds the key from setup.</summary>
public sealed partial class EnableMfaHandler(
    IMfaService mfa,
    IValidator<MfaCodeCommand> validator,
    ILogger<EnableMfaHandler> logger)
{
    public async Task<Result<MfaStatusDto>> HandleAsync(Guid userId, MfaCodeCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        var result = await mfa.EnableAsync(userId, command.Code, cancellationToken);
        if (result.IsSuccess)
        {
            LogEnabled(logger, userId);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} turned MFA on")]
    private static partial void LogEnabled(ILogger logger, Guid userId);
}
