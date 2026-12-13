using FluentValidation;

namespace JobsFinder.Application.Auth;

/// <summary>The shape of a TOTP code (F1.1-AC6): exactly <see cref="AuthLimits.TotpDigits"/> digits.</summary>
public static class MfaCodeRules
{
    public const string FormatMessage = "Enter the 6-digit code from your authenticator app.";

    public static IRuleBuilderOptions<T, string> MfaCode<T>(this IRuleBuilder<T, string> rule) =>
        rule.Must(code => code is { Length: AuthLimits.TotpDigits } && code.All(char.IsAsciiDigit))
            .WithMessage(FormatMessage);
}
