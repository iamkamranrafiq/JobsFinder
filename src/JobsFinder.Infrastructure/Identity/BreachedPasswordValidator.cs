using JobsFinder.Application.Auth;
using Microsoft.AspNetCore.Identity;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// F1.1-BR1 inside Identity: every password set through <see cref="UserManager{TUser}"/> (registration, and later
/// operator provisioning or password changes) is checked against the breached list. The register handler checks
/// first and stops early, so a user sees the reason once.
/// </summary>
internal sealed class BreachedPasswordValidator(IBreachedPasswordList breachedPasswords) : IPasswordValidator<AppUser>
{
    /// <summary>Starts with "Password" so <see cref="IdentityService"/> reports it under the password field.</summary>
    public const string ErrorCode = "PasswordBreached";

    public async Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password)
    {
        if (password is not null && await breachedPasswords.ContainsAsync(password, CancellationToken.None))
        {
            return IdentityResult.Failed(new IdentityError { Code = ErrorCode, Description = AuthErrors.PasswordBreachedMessage });
        }

        return IdentityResult.Success;
    }
}
