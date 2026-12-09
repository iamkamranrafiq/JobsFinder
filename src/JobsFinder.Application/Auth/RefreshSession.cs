using FluentValidation;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Auth;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Auth;

/// <summary>The refresh token the client presents (the API reads it from the httpOnly cookie).</summary>
public sealed record RefreshSessionCommand(string RefreshToken)
{
    // The token never appears in logs or exception messages.
    public override string ToString() => $"{nameof(RefreshSessionCommand)} {{ RefreshToken = *** }}";
}

public sealed class RefreshSessionValidator : AbstractValidator<RefreshSessionCommand>
{
    public RefreshSessionValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty().MaximumLength(RefreshTokenSecret.MaxLength);
    }
}

/// <summary>
/// F1.1-AC4: swaps a valid refresh token for a new pair and consumes the old one (rotation, F1.1-BR2).
/// F1.1-AC5: a token that was already consumed is a reuse, so every session of the user is revoked.
/// </summary>
public sealed partial class RefreshSessionHandler(
    IAuthSessionRepository sessions,
    AuthSessionIssuer issuer,
    IUnitOfWork unitOfWork,
    IValidator<RefreshSessionCommand> validator,
    TimeProvider timeProvider,
    ILogger<RefreshSessionHandler> logger)
{
    public async Task<Result<SignedInSession>> HandleAsync(RefreshSessionCommand command, CancellationToken cancellationToken)
    {
        // A malformed cookie is answered like an unknown one: there is nothing for the client to correct.
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return AuthErrors.SessionExpired;
        }

        var now = timeProvider.GetUtcNow();
        var token = await sessions.FindByTokenHashAsync(RefreshTokenSecret.Hash(command.RefreshToken), cancellationToken);

        // A revoked session (signed out, or already revoked for reuse) is simply over. Checked before reuse, so an
        // old token from a dead session cannot keep revoking the sessions the user starts afterwards.
        if (token is null || token.SessionRevoked)
        {
            return AuthErrors.SessionExpired;
        }

        if (token.ConsumedAt is not null)
        {
            return await RevokeAllForReuseAsync(token, now, cancellationToken);
        }

        if (now >= token.ExpiresAt)
        {
            return AuthErrors.SessionExpired;
        }

        // Consume and issue in one transaction: if the next token cannot be saved, the old one is not left consumed
        // (a retry would otherwise look like reuse and revoke every device). The consume itself is atomic: of two
        // requests racing with the same token, one wins and the other is a reuse.
        var next = await unitOfWork.ExecuteInTransactionAsync<SignedInSession?>(
            async ct => await sessions.TryConsumeAsync(token.TokenId, now, ct)
                ? await issuer.ContinueAsync(token.User, token.SessionId, ct)
                : null,
            cancellationToken);
        if (next is null)
        {
            return await RevokeAllForReuseAsync(token, now, cancellationToken);
        }

        LogRefreshed(logger, token.User.Id, token.SessionId);
        return next;
    }

    private async Task<Result<SignedInSession>> RevokeAllForReuseAsync(RefreshTokenLookup token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var revoked = await sessions.RevokeAllForUserAsync(token.User.Id, now, SessionRevokedReason.RefreshTokenReuse, cancellationToken);
        LogReuseDetected(logger, token.User.Id, token.SessionId, revoked);
        return AuthErrors.SessionExpired;
    }

    // Auth events (F1.5 turns these into audit rows). Ids only: never the token or the email.
    [LoggerMessage(Level = LogLevel.Information, Message = "Auth: user {UserId} refreshed session {SessionId}")]
    private static partial void LogRefreshed(ILogger logger, Guid userId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: refresh token reuse in session {SessionId} of user {UserId}; revoked {Revoked} session(s)")]
    private static partial void LogReuseDetected(ILogger logger, Guid userId, Guid sessionId, int revoked);
}
