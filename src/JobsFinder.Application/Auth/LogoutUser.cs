using JobsFinder.Domain.Auth;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// What identifies the session to sign out: the <c>sub</c>/<c>sid</c> of a still-valid access token, the refresh
/// token from the cookie, or both. The cookie alone is enough, so signing out after the 15-min access token has
/// expired still ends the session.
/// </summary>
public sealed record LogoutUserCommand(Guid? UserId, Guid? SessionId, string? RefreshToken)
{
    // The token never appears in logs or exception messages.
    public override string ToString() =>
        $"{nameof(LogoutUserCommand)} {{ UserId = {UserId}, SessionId = {SessionId}, RefreshToken = *** }}";
}

/// <summary>
/// Signs the user out on this device: the session is revoked, so its refresh token and its access tokens stop
/// working. Sessions on other devices stay signed in.
/// </summary>
public sealed partial class LogoutUserHandler(
    IAuthSessionRepository sessions,
    TimeProvider timeProvider,
    ILogger<LogoutUserHandler> logger)
{
    public async Task HandleAsync(LogoutUserCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var now = timeProvider.GetUtcNow();

        if (command.UserId is { } userId && command.SessionId is { } sessionId)
        {
            await sessions.RevokeAsync(sessionId, userId, now, SessionRevokedReason.SignedOut, cancellationToken);
            LogSignedOut(logger, userId, sessionId);
        }

        if (string.IsNullOrEmpty(command.RefreshToken) || command.RefreshToken.Length > RefreshTokenSecret.MaxLength)
        {
            return;
        }

        // Signing out is not a refresh: an already used token just ends its session, it is not treated as reuse.
        var token = await sessions.FindByTokenHashAsync(RefreshTokenSecret.Hash(command.RefreshToken), cancellationToken);
        if (token is not null && !token.SessionRevoked
            && await sessions.RevokeAsync(token.SessionId, token.User.Id, now, SessionRevokedReason.SignedOut, cancellationToken))
        {
            LogSignedOut(logger, token.User.Id, token.SessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed out of session {SessionId}")]
    private static partial void LogSignedOut(ILogger logger, Guid userId, Guid sessionId);
}
