using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>Accounts through ASP.NET Core Identity; passwords are hashed with its PBKDF2 hasher (F1.1-BR1).</summary>
internal sealed class IdentityService(
    UserManager<AppUser> users,
    IPasswordHasher<AppUser> passwordHasher,
    AppDbContext db,
    TimeProvider timeProvider) : IIdentityService
{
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
            if (user.AccessFailedCount > 0)
            {
                await ResetFailedCountAsync(user.Id, cancellationToken);
            }

            return CredentialCheck.Success(new AuthUserDto(user.Id, user.TenantId, user.Email!));
        }

        return await CountFailureAsync(user.Id, cancellationToken);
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
