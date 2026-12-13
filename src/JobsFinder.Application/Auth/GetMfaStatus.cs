using JobsFinder.Application.Common;

namespace JobsFinder.Application.Auth;

/// <summary>Whether the signed-in user has MFA on (F1.1-AC6). F3.6 (JF-97) uses it to require MFA for a mailbox.</summary>
public sealed class GetMfaStatusHandler(IMfaService mfa)
{
    public async Task<Result<MfaStatusDto>> HandleAsync(Guid userId, CancellationToken cancellationToken)
    {
        var enabled = await mfa.IsEnabledAsync(userId, cancellationToken);
        return enabled is { } on ? new MfaStatusDto(on) : AuthErrors.SessionExpired;
    }
}
