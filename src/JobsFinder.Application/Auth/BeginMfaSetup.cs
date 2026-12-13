using JobsFinder.Application.Common;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// F1.1-AC6: makes a new authenticator key for the signed-in user. MFA stays off until <see cref="EnableMfaHandler"/>
/// sees a code from it, so an abandoned setup changes nothing about sign-in.
/// </summary>
public sealed partial class BeginMfaSetupHandler(IMfaService mfa, ILogger<BeginMfaSetupHandler> logger)
{
    public async Task<Result<MfaSetupDto>> HandleAsync(Guid userId, CancellationToken cancellationToken)
    {
        var result = await mfa.BeginSetupAsync(userId, cancellationToken);
        if (result.IsSuccess)
        {
            LogSetupStarted(logger, userId);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} started MFA setup")]
    private static partial void LogSetupStarted(ILogger logger, Guid userId);
}
