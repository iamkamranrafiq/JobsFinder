using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Auth;
using System.Security.Cryptography;
using System.Text;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// Accounts through ASP.NET Core Identity; passwords are hashed with its PBKDF2 hasher (F1.1-BR1). TOTP MFA
/// (F1.1-AC6) uses Identity's authenticator key store and <c>TwoFactorEnabled</c> flag, with codes checked by
/// <see cref="Totp"/>. The key is stored as Identity stores it (plain base32 in <c>user_tokens</c>) until the
/// credential vault (F1.6, JF-39) can encrypt it.
/// </summary>
internal sealed class IdentityService(
    UserManager<AppUser> users,
    IPasswordHasher<AppUser> passwordHasher,
    AppDbContext db,
    TimeProvider timeProvider) : IIdentityService, IMfaService
{
    // Identity's own names for the authenticator key token (UserStoreBase keeps them internal).
    private const string AuthenticatorKeyProvider = "[AspNetUserStore]";
    private const string AuthenticatorKeyName = "AuthenticatorKey";
    private const string AuthenticatorIssuer = "JobsFinder";

    // Verified when the email is unknown or the account locked, so those cost as much time as a wrong password.
    private static readonly Lazy<string> TimingHash =
        new(() => new PasswordHasher<AppUser>().HashPassword(new AppUser(), Guid.NewGuid().ToString()));

    public async Task<Result<AuthUserDto>> CreateUserAsync(
        string email,
        string password,
        Tenant tenant,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        // UserManager has no per-call token; stop before any work if the request is already gone.
        cancellationToken.ThrowIfCancellationRequested();

        var user = new AppUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            TenantId = tenant.Id,
        };

        // UserManager saves the context once, so the tenant and the user are written in one transaction.
        db.Tenants.Add(tenant);
        IdentityResult result;
        try
        {
            result = await users.CreateAsync(user, password);
        }
        catch (UniqueConstraintViolationException)
        {
            // Two registrations raced for the same email; the unique index decided.
            Detach(tenant, user);
            return AuthErrors.EmailTaken;
        }

        if (!result.Succeeded)
        {
            Detach(tenant, user);
            return ToError(result.Errors);
        }

        return new AuthUserDto(user.Id, user.TenantId, user.Email!);
    }

    public async Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            SpendHashingTime(password);
            return CredentialCheck.UnknownAccount();
        }

        // F1.1-AC3: a locked account is refused even with the right password. The password is not checked and the
        // attempt is not counted, so the lock is never extended (as SignInManager does).
        if (await users.IsLockedOutAsync(user))
        {
            SpendHashingTime(password);
            return CredentialCheck.StillLocked(user.Id);
        }

        if (await users.CheckPasswordAsync(user, password))
        {
            // F1.1-AC6: with MFA on, the right password is only half a sign-in. The failed count is reset by the code
            // step, so "right password, then wrong codes" can never escape the lockout (BR3).
            if (user.TwoFactorEnabled)
            {
                return CredentialCheck.NeedsMfa(ToDto(user), MfaStamp(user));
            }

            if (user.AccessFailedCount > 0)
            {
                await ResetFailedCountAsync(user.Id, cancellationToken);
            }

            return CredentialCheck.Success(ToDto(user));
        }

        return await CountFailureAsync(user.Id, cancellationToken);
    }

    public async Task<bool?> IsEnabledAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (bool?)u.TwoFactorEnabled)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<Result<MfaSetupDto>> BeginSetupAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return AuthErrors.SessionExpired;
        }

        if (user.TwoFactorEnabled)
        {
            return AuthErrors.MfaAlreadyEnabled;
        }

        // A new 160-bit key each time, so a key shown in an abandoned setup is never the one that gets turned on.
        var reset = await users.ResetAuthenticatorKeyAsync(user);
        if (!reset.Succeeded)
        {
            throw new InvalidOperationException($"Could not store a new authenticator key: {string.Join(", ", reset.Errors.Select(e => e.Code))}");
        }

        var key = await users.GetAuthenticatorKeyAsync(user)
            ?? throw new InvalidOperationException("The authenticator key was not stored.");
        return new MfaSetupDto(key, AuthenticatorUri(user.Email!, key));
    }

    public async Task<Result<MfaStatusDto>> EnableAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return AuthErrors.SessionExpired;
        }

        if (user.TwoFactorEnabled)
        {
            return AuthErrors.MfaAlreadyEnabled;
        }

        var key = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            return AuthErrors.MfaSetupRequired;
        }

        if (!await TryUseCodeAsync(user, key, code, cancellationToken))
        {
            return AuthErrors.MfaCodeRejected;
        }

        // Also changes the security stamp, which ends any MFA challenge issued before (none can exist while MFA is off).
        EnsureSucceeded(await users.SetTwoFactorEnabledAsync(user, true));
        return new MfaStatusDto(true);
    }

    public async Task<Result<MfaStatusDto>> DisableAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return AuthErrors.SessionExpired;
        }

        var key = await users.GetAuthenticatorKeyAsync(user);
        if (!user.TwoFactorEnabled || string.IsNullOrEmpty(key))
        {
            return AuthErrors.MfaNotEnabled;
        }

        if (!await TryUseCodeAsync(user, key, code, cancellationToken))
        {
            return AuthErrors.MfaCodeRejected;
        }

        // Turning it off changes the security stamp, so a challenge from an earlier password step stops working.
        // The used time step survives (TryUseCodeAsync set it on the tracked user too), and is kept after MFA is off:
        // time only moves forward, so it can never block a later code.
        EnsureSucceeded(await users.SetTwoFactorEnabledAsync(user, false));
        EnsureSucceeded(await users.RemoveAuthenticationTokenAsync(user, AuthenticatorKeyProvider, AuthenticatorKeyName));
        return new MfaStatusDto(false);
    }

    public async Task<CredentialCheck> CheckSignInCodeAsync(Guid userId, string mfaStamp, string code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || !user.TwoFactorEnabled || !FixedTimeEquals(MfaStamp(user), mfaStamp))
        {
            return CredentialCheck.ChallengeExpired();
        }

        // F1.1-AC3: a locked account is refused without checking the code, and the attempt is not counted.
        if (await users.IsLockedOutAsync(user))
        {
            return CredentialCheck.StillLocked(user.Id);
        }

        var key = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            return CredentialCheck.ChallengeExpired();
        }

        var step = Totp.Verify(Totp.DecodeKey(key), code, timeProvider.GetUtcNow());
        if (step is null)
        {
            return await CountFailureAsync(user.Id, cancellationToken);
        }

        // One atomic UPDATE: the step must be newer than the last one used (a replayed code, or two requests racing
        // with the same code, update nothing), the account must not have been locked meanwhile, and the sign-in is
        // complete, so the failed count goes back to 0 (BR3).
        var now = timeProvider.GetUtcNow();
        var accepted = await db.Users
            .Where(u => u.Id == user.Id
                && (u.MfaLastTimeStep == null || u.MfaLastTimeStep < step)
                && !(u.LockoutEnabled && u.LockoutEnd != null && u.LockoutEnd > now))
            .ExecuteUpdateAsync(
                u => u
                    .SetProperty(x => x.MfaLastTimeStep, step)
                    .SetProperty(x => x.AccessFailedCount, 0)
                    .SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString()),
                cancellationToken);

        // A replayed code counts as a wrong one.
        return accepted == 1
            ? CredentialCheck.Success(ToDto(user))
            : await CountFailureAsync(user.Id, cancellationToken);
    }

    /// <summary>
    /// F1.1-AC6: checks a code when turning MFA on or off, and uses up its time step (same replay rule as sign-in).
    /// Not counted toward lockout: the caller is already signed in, and the auth rate limit caps guessing (BR4).
    /// The guarded UPDATE decides atomically whether the step is new. The step is then also set on the tracked
    /// <paramref name="user"/>, because the caller's next UserManager write saves the whole row from the tracked
    /// entity and would otherwise put the old step back, undoing the replay guard.
    /// </summary>
    private async Task<bool> TryUseCodeAsync(AppUser user, string key, string code, CancellationToken cancellationToken)
    {
        var step = Totp.Verify(Totp.DecodeKey(key), code, timeProvider.GetUtcNow());
        if (step is null)
        {
            return false;
        }

        var userId = user.Id;
        var updated = await db.Users
            .Where(u => u.Id == userId && (u.MfaLastTimeStep == null || u.MfaLastTimeStep < step))
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.MfaLastTimeStep, step), cancellationToken);
        if (updated != 1)
        {
            return false;
        }

        user.MfaLastTimeStep = step;
        return true;
    }

    /// <summary>
    /// A fingerprint of the account's security stamp, which Identity changes whenever MFA is turned on or off or the key
    /// is reset. A challenge carries it, so a challenge from before such a change is refused.
    /// </summary>
    private static string MfaStamp(AppUser user) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(user.SecurityStamp ?? string.Empty)));

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string AuthenticatorUri(string email, string key) =>
        $"otpauth://totp/{Uri.EscapeDataString(AuthenticatorIssuer)}:{Uri.EscapeDataString(email)}"
        + $"?secret={key}&issuer={Uri.EscapeDataString(AuthenticatorIssuer)}&algorithm=SHA1"
        + $"&digits={AuthLimits.TotpDigits}&period={AuthLimits.TotpPeriodSeconds}";

    private static AuthUserDto ToDto(AppUser user) => new(user.Id, user.TenantId, user.Email!);

    private static void EnsureSucceeded(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"Identity update failed: {string.Join(", ", result.Errors.Select(e => e.Code))}");
        }
    }

    /// <summary>
    /// F1.1-BR3: counts a wrong password in one atomic UPDATE, so parallel attempts can never lose an increment
    /// (UserManager.AccessFailedAsync is a read-modify-write). The attempt that brings the count to the limit sets
    /// LockoutEnd = now + 15 min and resets the count, as Identity does. The WHERE clause skips an account that is
    /// locked by then (PostgreSQL re-checks it after waiting on a concurrent update's row lock), so an attempt
    /// while locked is refused, not counted, and never extends the lock (F1.1-AC3).
    /// </summary>
    private async Task<CredentialCheck> CountFailureAsync(Guid userId, CancellationToken cancellationToken)
    {
        var lockout = users.Options.Lockout;
        var now = timeProvider.GetUtcNow();
        var lockedUntil = now.Add(lockout.DefaultLockoutTimeSpan);
        var maxAttempts = lockout.MaxFailedAccessAttempts;
        var concurrencyStamp = Guid.NewGuid().ToString();

        var rows = await db.Database.SqlQuery<FailedAttemptRow>($"""
            UPDATE users
            SET "AccessFailedCount" = CASE
                    WHEN "LockoutEnabled" AND "AccessFailedCount" + 1 >= {maxAttempts} THEN 0
                    ELSE "AccessFailedCount" + 1
                END,
                "LockoutEnd" = CASE
                    WHEN "LockoutEnabled" AND "AccessFailedCount" + 1 >= {maxAttempts} THEN {lockedUntil}
                    ELSE "LockoutEnd"
                END,
                "ConcurrencyStamp" = {concurrencyStamp}
            WHERE "Id" = {userId}
              AND NOT ("LockoutEnabled" AND "LockoutEnd" IS NOT NULL AND "LockoutEnd" > {now})
            RETURNING "AccessFailedCount", "LockoutEnd"
            """).ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            // A parallel attempt locked the account after our IsLockedOutAsync check: refused, not counted.
            return CredentialCheck.StillLocked(userId);
        }

        var row = rows[0];
        return row.LockoutEnd is { } end && end > now
            ? CredentialCheck.LockedNow(userId, end)
            : CredentialCheck.WrongPassword(userId, row.AccessFailedCount);
    }

    // F1.1-BR3: a right password ends the run of failures. Atomic too, so it cannot overwrite a parallel lock.
    private Task<int> ResetFailedCountAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users
            .Where(u => u.Id == userId && u.AccessFailedCount > 0)
            .ExecuteUpdateAsync(
                u => u
                    .SetProperty(x => x.AccessFailedCount, 0)
                    .SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString()),
                cancellationToken);

    // Verifies a throwaway hash so that an unknown or locked account answers as slowly as a password check.
    private void SpendHashingTime(string password) =>
        passwordHasher.VerifyHashedPassword(new AppUser(), TimingHash.Value, password);

    private void Detach(Tenant tenant, AppUser user)
    {
        db.Entry(tenant).State = EntityState.Detached;
        db.Entry(user).State = EntityState.Detached;
    }

    private static Error ToError(IEnumerable<IdentityError> errors)
    {
        var list = errors.ToList();
        if (list.Exists(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return AuthErrors.EmailTaken;
        }

        var details = list
            .GroupBy(e => e.Code.StartsWith("Password", StringComparison.Ordinal)
                ? nameof(RegisterUserCommand.Password)
                : nameof(RegisterUserCommand.Email))
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => e.Code == nameof(IdentityErrorDescriber.PasswordTooShort)
                    ? AuthErrors.PasswordTooShortMessage
                    : e.Description).ToArray());

        return Error.Validation(details);
    }

    // The row RETURNING gives back after a failed attempt is counted.
    private sealed class FailedAttemptRow
    {
        public int AccessFailedCount { get; init; }

        public DateTimeOffset? LockoutEnd { get; init; }
    }
}
