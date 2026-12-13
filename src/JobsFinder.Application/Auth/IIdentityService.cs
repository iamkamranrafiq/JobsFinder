using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;

namespace JobsFinder.Application.Auth;

/// <summary>User accounts and password hashing (ASP.NET Core Identity in Infrastructure).</summary>
public interface IIdentityService
{
    /// <summary>
    /// Creates the account for <paramref name="tenant"/>; the tenant and the user are saved in one transaction.
    /// Fails with <see cref="AuthErrors.EmailTaken"/> or a validation error on the password.
    /// </summary>
    Task<Result<AuthUserDto>> CreateUserAsync(string email, string password, Tenant tenant, CancellationToken cancellationToken);

    /// <summary>
    /// Checks this email and password (F1.1-AC3, BR3):
    /// <list type="bullet">
    /// <item>A locked account is refused without checking the password, and the attempt is not counted.</item>
    /// <item>A wrong password counts toward lockout; the attempt that reaches the limit locks the account.</item>
    /// <item>The right password resets the count.</item>
    /// <item>An unknown email is <see cref="CredentialCheckStatus.Invalid"/> and is never reported as locked.</item>
    /// </list>
    /// </summary>
    Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken);
}
