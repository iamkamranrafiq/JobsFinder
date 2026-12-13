namespace JobsFinder.Application.Auth;

/// <summary>Account limits, shared by the validators and the Identity configuration.</summary>
public static class AuthLimits
{
    /// <summary>F1.1-BR1 / D22: passwords are at least 10 characters.</summary>
    public const int PasswordMinLength = 10;

    /// <summary>Caps the hashing work one request can cause.</summary>
    public const int PasswordMaxLength = 128;

    public const int EmailMaxLength = 256;

    /// <summary>F1.1-BR3: this many consecutive wrong passwords lock the account.</summary>
    public const int MaxFailedSignInAttempts = 5;

    /// <summary>F1.1-BR3: how long a locked account refuses every sign-in.</summary>
    public const int LockoutMinutes = 15;

    /// <summary>F1.1-AC6: TOTP codes have 6 digits (RFC 6238, what authenticator apps show by default).</summary>
    public const int TotpDigits = 6;

    /// <summary>F1.1-AC6: a TOTP code changes every 30 seconds.</summary>
    public const int TotpPeriodSeconds = 30;

    /// <summary>F1.1-AC6: codes from one period before or after now are accepted, for clock drift (RFC 6238 §5.2).</summary>
    public const int TotpAllowedDriftSteps = 1;

    /// <summary>F1.1-AC6: how long the password step of an MFA sign-in stays valid while the code is entered.</summary>
    public const int MfaChallengeMinutes = 5;

    /// <summary>Caps the challenge token a client can send back.</summary>
    public const int MfaTokenMaxLength = 2048;
}
