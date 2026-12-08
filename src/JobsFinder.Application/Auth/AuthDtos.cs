namespace JobsFinder.Application.Auth;

/// <summary>The signed-in account. <see cref="TenantId"/> is the tenant created with it (F1.1-BR6).</summary>
public sealed record AuthUserDto(Guid Id, Guid TenantId, string Email);

/// <summary>What register and login return: a bearer access token and who it belongs to (F1.1-AC1).</summary>
public sealed record AuthResultDto(string AccessToken, DateTimeOffset ExpiresAt, AuthUserDto User);

/// <summary>A signed access token and when it stops being accepted.</summary>
public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);
