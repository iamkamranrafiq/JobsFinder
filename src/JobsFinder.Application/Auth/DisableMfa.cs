using FluentValidation;
using JobsFinder.Application.Common;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// Turns MFA off. It needs a current code, so a stolen access token alone cannot remove the second factor.
/// </summary>
public sealed partial class DisableMfaHandler(
    IMfaService mfa,
    IValidator<MfaCodeCommand> validator,
    ILogger<DisableMfaHandler> logger)
{
    public async Task<Result<MfaStatusDto>> HandleAsync(Guid userId, MfaCodeCommand command, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        // F3.6-BR2 (JF-97): while a mailbox is connected, MFA cannot be turned off. No mailbox exists before F3.6, so
        // there is nothing to check yet; JF-97 adds the refusal here, before the code is checked.
        var result = await mfa.DisableAsync(userId, command.Code, cancellationToken);
        if (result.IsSuccess)
        {
            LogDisabled(logger, userId);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} turned MFA off")]
    private static partial void LogDisabled(ILogger logger, Guid userId);
}
