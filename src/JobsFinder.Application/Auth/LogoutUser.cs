using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>
/// Signs the user out. Access tokens are stateless, so this only records the event; the client discards its
/// token. Revoking refresh tokens on logout comes with JF-22.
/// </summary>
public sealed partial class LogoutUserHandler(ILogger<LogoutUserHandler> logger)
{
    public void Handle(Guid userId) => LogSignedOut(logger, userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} signed out")]
    private static partial void LogSignedOut(ILogger logger, Guid userId);
}
