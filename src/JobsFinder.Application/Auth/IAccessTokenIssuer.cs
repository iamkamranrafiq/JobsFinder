namespace JobsFinder.Application.Auth;

/// <summary>Signs the access token that proves who is calling (JWT in Infrastructure).</summary>
public interface IAccessTokenIssuer
{
    AccessToken Issue(AuthUserDto user);
}
