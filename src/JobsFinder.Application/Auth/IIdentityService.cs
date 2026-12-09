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

    /// <summary>The account for this email and password, or null when either is wrong.</summary>
    Task<AuthUserDto?> FindByCredentialsAsync(string email, string password, CancellationToken cancellationToken);
}
