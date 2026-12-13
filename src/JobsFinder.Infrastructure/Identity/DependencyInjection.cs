using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.Infrastructure.Identity;

public static class IdentityDependencyInjection
{
    /// <summary>
    /// Accounts, password policy, TOTP MFA, access tokens and refresh-token sessions (F1.1). Only the API host calls this, so a worker host needs
    /// no signing key. Returns the token settings for the API's bearer validation.
    /// </summary>
    public static JwtSettings AddIdentityAuth(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        var options = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
        var settings = JwtSettings.From(options, isDevelopment);
        services.AddSingleton(settings);
        services.AddHostedService<JwtKeyStartupLog>();

        services
            .AddIdentityCore<AppUser>(o =>
            {
                // F1.1-BR1: length and the breached list only; no composition rules.
                o.Password.RequiredLength = AuthLimits.PasswordMinLength;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredUniqueChars = 1;
                o.User.RequireUniqueEmail = true;
                // The user name is the email, which the validator already checks.
                o.User.AllowedUserNameCharacters = string.Empty;
                // F1.1-BR3: 5 consecutive wrong passwords lock the account for 15 min (Identity's default is 5 min).
                o.Lockout.AllowedForNewUsers = true;
                o.Lockout.MaxFailedAccessAttempts = AuthLimits.MaxFailedSignInAttempts;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(AuthLimits.LockoutMinutes);
            })
            .AddPasswordValidator<BreachedPasswordValidator>()
            .AddEntityFrameworkStores<AppDbContext>();

        services.AddScoped<IdentityService>();
        services.AddScoped<IIdentityService>(sp => sp.GetRequiredService<IdentityService>());
        services.AddScoped<IMfaService>(sp => sp.GetRequiredService<IdentityService>());
        services.AddSingleton<IMfaChallengeTokens, JwtMfaChallengeTokens>();
        services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();
        services.AddSingleton(new AuthSessionSettings(settings.RefreshTokenLifetime));
        services.AddScoped<IAuthSessionRepository, AuthSessionRepository>();
        services.AddSingleton<IBreachedPasswordList, EmbeddedBreachedPasswordList>();

        return settings;
    }
}
