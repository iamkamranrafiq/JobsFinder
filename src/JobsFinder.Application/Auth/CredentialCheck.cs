namespace JobsFinder.Application.Auth;

public enum CredentialCheckStatus
{
    /// <summary>The email and password match an account that is not locked.</summary>
    Succeeded,

    /// <summary>Unknown email or wrong password (the account, if any, is not locked).</summary>
    Invalid,

    /// <summary>The account is locked after repeated wrong passwords (F1.1-AC3).</summary>
    LockedOut,
}

/// <summary>
/// The outcome of <see cref="IIdentityService.CheckCredentialsAsync"/>. Besides the status it carries what the
/// auth events need (F1.5 turns them into audit rows): ids and counts only, never the email.
/// </summary>
/// <param name="User">The signed-in account; set only when <see cref="Status"/> is Succeeded.</param>
/// <param name="AccountId">The account the attempt was for; null when the email is unknown.</param>
/// <param name="FailedAttempts">Consecutive wrong passwords so far, for an Invalid attempt on a known account.</param>
/// <param name="LockedUntil">When the lock ends; set only by the attempt that locked the account.</param>
public sealed record CredentialCheck(
    CredentialCheckStatus Status,
    AuthUserDto? User = null,
    Guid? AccountId = null,
    int FailedAttempts = 0,
    DateTimeOffset? LockedUntil = null)
{
    public static CredentialCheck Success(AuthUserDto user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new(CredentialCheckStatus.Succeeded, user, user.Id);
    }

    public static CredentialCheck UnknownAccount() => new(CredentialCheckStatus.Invalid);

    public static CredentialCheck WrongPassword(Guid accountId, int failedAttempts) =>
        new(CredentialCheckStatus.Invalid, AccountId: accountId, FailedAttempts: failedAttempts);

    /// <summary>This attempt reached the limit and locked the account until <paramref name="lockedUntil"/>.</summary>
    public static CredentialCheck LockedNow(Guid accountId, DateTimeOffset? lockedUntil) =>
        new(CredentialCheckStatus.LockedOut, AccountId: accountId, LockedUntil: lockedUntil);

    /// <summary>The account was already locked; the attempt was refused without checking the password.</summary>
    public static CredentialCheck StillLocked(Guid accountId) =>
        new(CredentialCheckStatus.LockedOut, AccountId: accountId);
}
