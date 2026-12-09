namespace JobsFinder.Application.Auth;

/// <summary>
/// Whether an access token's session is still signed in. The API asks on every authenticated request, so a
/// sign-out or a reuse revocation (F1.1-AC5) ends the access tokens of that session at once.
/// </summary>
public sealed class IsSessionActiveHandler(IAuthSessionRepository sessions)
{
    public Task<bool> HandleAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        sessionId == Guid.Empty || userId == Guid.Empty
            ? Task.FromResult(false)
            : sessions.IsActiveAsync(sessionId, userId, cancellationToken);
}
