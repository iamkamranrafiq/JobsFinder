using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;

namespace JobsFinder.Api.Auth;

/// <summary>
/// The refresh token travels only in this cookie, never in a body (F1.1-BR2). HttpOnly keeps it away from page
/// scripts; Path limits it to the auth endpoints; SameSite=Strict plus a required custom header on
/// <c>/refresh</c> is the anti-CSRF measure for this cookie flow (§3.18).
/// </summary>
internal static class RefreshTokenCookie
{
    public const string Name = "jf_refresh";
    public const string Path = "/api/auth";

    /// <summary>A header a cross-site form cannot send and a cross-site fetch cannot send without a CORS pre-flight.</summary>
    public const string ClientHeader = "X-JobsFinder-Client";
    public const string ClientHeaderValue = "web";

    public static readonly Error ClientHeaderRequired = new(
        "auth_client_header_required",
        $"The {ClientHeader} header is required.",
        ErrorType.Validation);

    public static bool HasClientHeader(HttpRequest request) =>
        string.Equals(request.Headers[ClientHeader], ClientHeaderValue, StringComparison.Ordinal);

    public static string? Read(HttpRequest request) =>
        request.Cookies.TryGetValue(Name, out var value) && !string.IsNullOrEmpty(value) ? value : null;

    public static void Append(HttpResponse response, IssuedRefreshToken token)
    {
        var options = Options();
        options.Expires = token.ExpiresAt;
        response.Cookies.Append(Name, token.Value, options);
    }

    public static void Delete(HttpResponse response) => response.Cookies.Delete(Name, Options());

    // Secure is fine on http://localhost (dev, compose, Playwright): browsers treat localhost as a secure context.
    private static CookieOptions Options() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = Path,
        IsEssential = true,
    };
}
