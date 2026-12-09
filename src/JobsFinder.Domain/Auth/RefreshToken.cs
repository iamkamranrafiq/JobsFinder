using JobsFinder.Domain.Common;

namespace JobsFinder.Domain.Auth;

/// <summary>
/// One refresh token of a session (F1.1-BR2). Only the SHA-256 hash of the token is kept. A token can be used
/// once: using it consumes it and issues the next token of the same session.
/// </summary>
public sealed class RefreshToken
{
    /// <summary>A SHA-256 hash as lowercase hex.</summary>
    public const int TokenHashLength = 64;

    /// <summary>D16 / F1.1-BR2: a refresh token is valid for 7 days after it is issued.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(7);

    // Required by EF Core; real instances go through Create.
    private RefreshToken()
    {
    }

    public Guid Id { get; private set; }
    public Guid SessionId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? ConsumedAt { get; private set; }

    public static RefreshToken Create(Guid sessionId, string tokenHash, DateTimeOffset now, TimeSpan lifetime)
    {
        if (sessionId == Guid.Empty)
        {
            throw new DomainException("A refresh token needs a session.");
        }

        if (tokenHash is null || tokenHash.Length != TokenHashLength || !tokenHash.All(char.IsAsciiHexDigitLower))
        {
            throw new DomainException($"A refresh token hash must be {TokenHashLength} lowercase hex characters.");
        }

        if (lifetime <= TimeSpan.Zero)
        {
            throw new DomainException("A refresh token lifetime must be positive.");
        }

        var createdAt = StoragePrecision.ToMicroseconds(now);
        return new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            SessionId = sessionId,
            TokenHash = tokenHash,
            CreatedAt = createdAt,
            ExpiresAt = createdAt + lifetime,
        };
    }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}
