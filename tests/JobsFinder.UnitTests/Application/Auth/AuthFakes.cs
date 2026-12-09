using JobsFinder.Application.Auth;
using JobsFinder.Domain.Auth;

namespace JobsFinder.UnitTests.Application.Auth;

/// <summary>In-memory sessions and refresh tokens with the same semantics as the EF repository.</summary>
internal sealed class FakeAuthSessionRepository : IAuthSessionRepository
{
    public List<AuthSession> Sessions { get; } = [];
    public List<RefreshToken> Tokens { get; } = [];

    /// <summary>Accounts the lookup joins to, by id.</summary>
    public Dictionary<Guid, AuthUserDto> Users { get; } = [];

    /// <summary>When a token was consumed (the entity has no public way to set it; EF uses ExecuteUpdate).</summary>
    public Dictionary<Guid, DateTimeOffset> ConsumedAt { get; } = [];

    /// <summary>Simulates another request consuming the token between the lookup and the consume.</summary>
    public bool LoseConsumeRace { get; set; }

    public void Add(AuthSession session) => Sessions.Add(session);

    public void Add(RefreshToken token) => Tokens.Add(token);

    public Task<RefreshTokenLookup?> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var token = Tokens.SingleOrDefault(t => t.TokenHash == tokenHash);
        var session = token is null ? null : Sessions.Single(s => s.Id == token.SessionId);
        return Task.FromResult(token is null || session is null
            ? null
            : new RefreshTokenLookup(
                token.Id,
                session.Id,
                token.ExpiresAt,
                ConsumedAt.TryGetValue(token.Id, out var at) ? at : null,
                session.IsRevoked,
                Users[session.UserId]));
    }

    public Task<bool> TryConsumeAsync(Guid tokenId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (LoseConsumeRace)
        {
            ConsumedAt.TryAdd(tokenId, now);
            return Task.FromResult(false);
        }

        return Task.FromResult(ConsumedAt.TryAdd(tokenId, now));
    }

    public Task<bool> RevokeAsync(Guid sessionId, Guid userId, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken)
    {
        var session = Sessions.SingleOrDefault(s => s.Id == sessionId && s.UserId == userId && !s.IsRevoked);
        session?.Revoke(now, reason);
        return Task.FromResult(session is not null);
    }

    public Task<int> RevokeAllForUserAsync(Guid userId, DateTimeOffset now, SessionRevokedReason reason, CancellationToken cancellationToken)
    {
        var active = Sessions.Where(s => s.UserId == userId && !s.IsRevoked).ToList();
        active.ForEach(s => s.Revoke(now, reason));
        return Task.FromResult(active.Count);
    }

    public Task<bool> IsActiveAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult(Sessions.Any(s => s.Id == sessionId && s.UserId == userId && !s.IsRevoked));
}

internal sealed class FakeTokenIssuer(TimeProvider time) : IAccessTokenIssuer
{
    public int IssuedCount { get; private set; }

    public List<Guid> SessionIds { get; } = [];

    public AccessToken Issue(AuthUserDto user, Guid sessionId)
    {
        IssuedCount++;
        SessionIds.Add(sessionId);
        return new AccessToken($"token-for-{user.Id}-{IssuedCount}", time.GetUtcNow().AddMinutes(15));
    }
}

internal sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
