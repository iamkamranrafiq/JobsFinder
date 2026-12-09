using JobsFinder.Domain.Common;

namespace JobsFinder.Domain.Auth;

/// <summary>
/// One signed-in device: a refresh-token family (F1.1-BR2). Every sign-in starts a new session, so two devices
/// have independent families. Access tokens carry the session id (<c>sid</c>) and stop working once it is revoked.
/// </summary>
public sealed class AuthSession
{
    // Required by EF Core; real instances go through Create.
    private AuthSession()
    {
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public SessionRevokedReason? RevokedReason { get; private set; }

    public bool IsRevoked => RevokedAt is not null;

    public static AuthSession Create(Guid userId, DateTimeOffset now)
    {
        if (userId == Guid.Empty)
        {
            throw new DomainException("A session needs a user.");
        }

        return new AuthSession
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            CreatedAt = StoragePrecision.ToMicroseconds(now),
        };
    }

    /// <summary>Ends the session. Revoking twice keeps the first time and reason.</summary>
    public void Revoke(DateTimeOffset now, SessionRevokedReason reason)
    {
        if (IsRevoked)
        {
            return;
        }

        RevokedAt = StoragePrecision.ToMicroseconds(now);
        RevokedReason = reason;
    }
}
