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
    AppDbContext db) : IIdentityService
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
                await users.ResetAccessFailedCountAsync(user);
            }

            return CredentialCheck.Success(new AuthUserDto(user.Id, user.TenantId, user.Email!));
        }

        // F1.1-BR3: counts the failure; the 5th in a row sets LockoutEnd = now + 15 min and resets the count. A lost
        // concurrent update only under-counts (it never locks early), so the result is ignored.
        await users.AccessFailedAsync(user);
        return await users.IsLockedOutAsync(user)
            ? CredentialCheck.LockedNow(user.Id, user.LockoutEnd)
            : CredentialCheck.WrongPassword(user.Id, user.AccessFailedCount);
    }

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
}
