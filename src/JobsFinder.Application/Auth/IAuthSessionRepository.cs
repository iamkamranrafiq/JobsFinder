using JobsFinder.Domain.Auth;

namespace JobsFinder.Application.Auth;

/// <summary>Signed-in sessions and their refresh tokens (F1.1-AC4, F1.1-AC5, F1.1-BR2).</summary>
public interface IAuthSessionRepository
{
    void Add(AuthSession session);

    void Add(RefreshToken token);

    Task<RefreshTokenLookup?> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the token used, only if nobody has used it yet. False means it was already used: a reuse
    /// (two requests racing with the same token included).
    /// </summary>
    Task<bool> TryConsumeAsync(Guid tokenId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Revokes one session of the user. False if it does not exist or is already revoked.</summary>
    Task<bool> RevokeAsync(Guid sessionId, Guid userId, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken);

    /// <summary>Revokes every session of the user that is still active; returns how many were revoked.</summary>
    Task<int> RevokeAllForUserAsync(Guid userId, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken);

    /// <summary>True if the session exists, belongs to the user and is not revoked.</summary>
    Task<bool> IsActiveAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken);
}
