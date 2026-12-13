namespace JobsFinder.Application.Auth;

public enum CredentialCheckStatus
{
    /// <summary>The email and password match an account that is not locked.</summary>
    Succeeded,

    /// <summary>Unknown email or wrong password (the account, if any, is not locked).</summary>
    Invalid,

    /// <summary>The account is locked after repeated wrong passwords (F1.1-AC3).</summary>
    LockedOut,

    /// <summary>
    /// The password is right but the account has MFA on, so a TOTP code is still needed (F1.1-AC6). The failed-attempt
    /// count is not reset yet: only a complete sign-in resets it.
    /// </summary>
    MfaRequired,

    /// <summary>
    /// The MFA sign-in attempt no longer applies: the account is gone, MFA was turned off, or the key changed since the
    /// password step (F1.1-AC6). The user must sign in again.
    /// </summary>
    Expired,
}

/// <summary>
/// The outcome of <see cref="IIdentityService.CheckCredentialsAsync"/>. Besides the status it carries what the
/// auth events need (F1.5 turns them into audit rows): ids and counts only, never the email.
/// </summary>
/// <param name="User">The signed-in account; set only when <see cref="Status"/> is Succeeded.</param>
/// <param name="AccountId">The account the attempt was for; null when the email is unknown.</param>
/// <param name="FailedAttempts">Consecutive wrong passwords so far, for an Invalid attempt on a known account.</param>
/// <param name="LockedUntil">When the lock ends; set only by the attempt that locked the account.</param>
/// <param name="MfaStamp">
/// For <see cref="CredentialCheckStatus.MfaRequired"/>: an opaque fingerprint of the account's MFA state, put in the
/// challenge so that the challenge stops working when MFA is turned off or re-keyed.
/// </param>
public sealed record CredentialCheck(
    CredentialCheckStatus Status,
    AuthUserDto? User = null,
    Guid? AccountId = null,
    int FailedAttempts = 0,
    DateTimeOffset? LockedUntil = null,
    string? MfaStamp = null)
{
    public static CredentialCheck Success(AuthUserDto user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new(CredentialCheckStatus.Succeeded, user, user.Id);
    }

    /// <summary>F1.1-AC6: the password is right, and a TOTP code must follow before a session starts.</summary>
    public static CredentialCheck NeedsMfa(AuthUserDto user, string mfaStamp)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(mfaStamp);
        return new(CredentialCheckStatus.MfaRequired, user, user.Id, MfaStamp: mfaStamp);
    }

    /// <summary>F1.1-AC6: the MFA challenge no longer matches the account.</summary>
    public static CredentialCheck ChallengeExpired() => new(CredentialCheckStatus.Expired);

    public static CredentialCheck UnknownAccount() => new(CredentialCheckStatus.Invalid);

    /// <summary>A wrong password, or a wrong TOTP code (F1.1-AC6): both count toward lockout (BR3).</summary>
    public static CredentialCheck WrongPassword(Guid accountId, int failedAttempts) =>
        new(CredentialCheckStatus.Invalid, AccountId: accountId, FailedAttempts: failedAttempts);

    /// <summary>This attempt reached the limit and locked the account until <paramref name="lockedUntil"/>.</summary>
    public static CredentialCheck LockedNow(Guid accountId, DateTimeOffset? lockedUntil) =>
        new(CredentialCheckStatus.LockedOut, AccountId: accountId, LockedUntil: lockedUntil);

    /// <summary>The account was already locked; the attempt was refused without checking the password.</summary>
    public static CredentialCheck StillLocked(Guid accountId) =>
        new(CredentialCheckStatus.LockedOut, AccountId: accountId);
}
