using JobsFinder.Application.Abstractions;
using JobsFinder.Domain.Auth;

namespace JobsFinder.Application.Auth;

/// <summary>
/// Starts and continues signed-in sessions: a refresh token (stored as a hash) plus an access token that names
/// the session. Shared by register, login and refresh.
/// </summary>
public sealed class AuthSessionIssuer(
    IAuthSessionRepository sessions,
    IAccessTokenIssuer accessTokens,
    IUnitOfWork unitOfWork,
    AuthSessionSettings settings,
    TimeProvider timeProvider)
{
    /// <summary>A new session for one device: every sign-in starts its own token family (F1.1 edge case).</summary>
    public async Task<SignedInSession> StartAsync(AuthUserDto user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        var session = AuthSession.Create(user.Id, timeProvider.GetUtcNow());
        sessions.Add(session);
        return await IssueAsync(user, session.Id, cancellationToken);
    }

    /// <summary>The next refresh token of an existing session, after the previous one was consumed (F1.1-AC4).</summary>
    public Task<SignedInSession> ContinueAsync(AuthUserDto user, Guid sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return IssueAsync(user, sessionId, cancellationToken);
    }

    private async Task<SignedInSession> IssueAsync(AuthUserDto user, Guid sessionId, CancellationToken cancellationToken)
    {
        var value = RefreshTokenSecret.NewToken();
        var token = RefreshToken.Create(sessionId, RefreshTokenSecret.Hash(value), timeProvider.GetUtcNow(), settings.RefreshTokenLifetime);
        sessions.Add(token);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        var access = accessTokens.Issue(user, sessionId);
        return new SignedInSession(
            new AuthResultDto(access.Value, access.ExpiresAt, user),
            new IssuedRefreshToken(value, token.ExpiresAt));
    }
}
