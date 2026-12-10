namespace JobsFinder.Application.Auth;

/// <summary>Signs the access token that proves who is calling (JWT in Infrastructure).</summary>
public interface IAccessTokenIssuer
{
    /// <summary>A token for <paramref name="user"/> in the signed-in session <paramref name="sessionId"/>.</summary>
    AccessToken Issue(AuthUserDto user, Guid sessionId);
}
