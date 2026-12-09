using JobsFinder.Domain.Auth;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// Signs the user out on this device: the current session is revoked, so its refresh token and its access tokens
/// stop working. Sessions on other devices stay signed in.
/// </summary>
public sealed partial class LogoutUserHandler(
    IAuthSessionRepository sessions,
    TimeProvider timeProvider,
    ILogger<LogoutUserHandler> logger)
{
    public async Task HandleAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        await sessions.RevokeAsync(sessionId, userId, timeProvider.GetUtcNow(), SessionRevokedReason.SignedOut, cancellationToken);
        LogSignedOut(logger, userId, sessionId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed out of session {SessionId}")]
    private static partial void LogSignedOut(ILogger logger, Guid userId, Guid sessionId);
}
