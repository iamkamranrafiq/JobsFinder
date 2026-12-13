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
}
