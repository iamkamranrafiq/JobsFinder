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
    // Verified when the email is unknown, so a wrong email costs as much time as a wrong password.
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

    public async Task<AuthUserDto?> FindByCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            passwordHasher.VerifyHashedPassword(new AppUser(), TimingHash.Value, password);
            return null;
        }

        return await users.CheckPasswordAsync(user, password)
            ? new AuthUserDto(user.Id, user.TenantId, user.Email!)
            : null;
    }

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
