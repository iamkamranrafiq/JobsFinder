using JobsFinder.Application.Auth;
using JobsFinder.Domain.Auth;
using JobsFinder.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.Infrastructure.Persistence.Repositories;

internal sealed class AuthSessionRepository(AppDbContext db) : IAuthSessionRepository
{
    public void Add(AuthSession session) => db.AuthSessions.Add(session);

    public void Add(RefreshToken token) => db.RefreshTokens.Add(token);

    public Task<RefreshTokenLookup?> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.RefreshTokens
            .AsNoTracking()
            .Where(t => t.TokenHash == tokenHash)
            .Join(db.AuthSessions, t => t.SessionId, s => s.Id, (t, s) => new { Token = t, Session = s })
            .Join(db.Users, x => x.Session.UserId, u => u.Id, (x, u) => new RefreshTokenLookup(
                x.Token.Id,
                x.Session.Id,
                x.Token.ExpiresAt,
                x.Token.ConsumedAt,
                x.Session.RevokedAt != null,
                new AuthUserDto(u.Id, u.TenantId, u.Email!)))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> TryConsumeAsync(Guid tokenId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var consumedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        var updated = await db.RefreshTokens
            .Where(t => t.Id == tokenId && t.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ConsumedAt, consumedAt), cancellationToken);
        return updated == 1;
    }

    public async Task<bool> RevokeAsync(
        Guid sessionId,
        Guid userId,
        DateTimeOffset now,
        SessionRevokedReason reason,
        CancellationToken cancellationToken)
    {
        var revoked = await Revoke(db.AuthSessions.Where(s => s.Id == sessionId && s.UserId == userId), now, reason, cancellationToken);
        return revoked == 1;
    }

    public Task<int> RevokeAllForUserAsync(Guid userId, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken) =>
        Revoke(db.AuthSessions.Where(s => s.UserId == userId), now, reason, cancellationToken);

    public Task<bool> IsActiveAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        db.AuthSessions
            .AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.UserId == userId && s.RevokedAt == null, cancellationToken);

    // The same change as AuthSession.Revoke, made only on sessions that are still active (first reason wins).
    private static Task<int> Revoke(IQueryable<AuthSession> sessions, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken)
    {
        var revokedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        return sessions
            .Where(s => s.RevokedAt == null)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.RevokedAt, revokedAt)
                    .SetProperty(x => x.RevokedReason, reason),
                cancellationToken);
    }
}
