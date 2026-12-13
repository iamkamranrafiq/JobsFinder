using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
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

/// <summary>A unit of work whose transaction rolls the fake repository back when the work throws, like the database.</summary>
internal sealed class FakeAuthUnitOfWork(FakeAuthSessionRepository repository) : IUnitOfWork
{
    public int Transactions { get; private set; }

    /// <summary>The next save throws, e.g. the database went away.</summary>
    public bool FailNextSave { get; set; }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        if (FailNextSave)
        {
            FailNextSave = false;
            throw new InvalidOperationException("The save failed.");
        }

        return Task.FromResult(1);
    }

    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        Transactions++;
        var consumed = new Dictionary<Guid, DateTimeOffset>(repository.ConsumedAt);
        var tokens = repository.Tokens.ToList();
        try
        {
            return await work(cancellationToken);
        }
        catch
        {
            repository.ConsumedAt.Clear();
            foreach (var (id, at) in consumed)
            {
                repository.ConsumedAt[id] = at;
            }

            repository.Tokens.Clear();
            repository.Tokens.AddRange(tokens);
            throw;
        }
    }
}

/// <summary>Challenge tokens as opaque strings, remembered with their claims; "expired" ones read back as null.</summary>
internal sealed class FakeMfaChallengeTokens(TimeProvider time) : IMfaChallengeTokens
{
    public Dictionary<string, MfaChallengeClaims> Issued { get; } = [];

    public HashSet<string> Expired { get; } = [];

    public MfaChallengeDto Issue(Guid userId, string mfaStamp)
    {
        var token = $"challenge-{Issued.Count + 1}";
        Issued[token] = new MfaChallengeClaims(userId, mfaStamp);
        return new MfaChallengeDto(token, time.GetUtcNow().AddMinutes(AuthLimits.MfaChallengeMinutes));
    }

    public Task<MfaChallengeClaims?> ReadAsync(string token, CancellationToken cancellationToken) =>
        Task.FromResult(!Expired.Contains(token) && Issued.TryGetValue(token, out var claims) ? claims : null);
}

/// <summary>Returns a scripted result for the sign-in code check and records what it was asked.</summary>
internal sealed class FakeMfaService : IMfaService
{
    public CredentialCheck NextSignInCheck { get; set; } = CredentialCheck.ChallengeExpired();

    public List<(Guid UserId, string Stamp, string Code)> SignInChecks { get; } = [];

    public List<(Guid UserId, string Code)> Disabled { get; } = [];

    public List<(Guid UserId, string Code)> Enabled { get; } = [];

    public Task<bool?> IsEnabledAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<bool?>(false);

    public Task<Result<MfaSetupDto>> BeginSetupAsync(Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult<Result<MfaSetupDto>>(new MfaSetupDto("KEY", "otpauth://totp/x"));

    public Task<Result<MfaStatusDto>> EnableAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        Enabled.Add((userId, code));
        return Task.FromResult<Result<MfaStatusDto>>(new MfaStatusDto(true));
    }

    public Task<Result<MfaStatusDto>> DisableAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        Disabled.Add((userId, code));
        return Task.FromResult<Result<MfaStatusDto>>(new MfaStatusDto(false));
    }

    public Task<CredentialCheck> CheckSignInCodeAsync(Guid userId, string mfaStamp, string code, CancellationToken cancellationToken)
    {
        SignInChecks.Add((userId, mfaStamp, code));
        return Task.FromResult(NextSignInCheck);
    }
}
