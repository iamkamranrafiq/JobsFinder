using JobsFinder.Application.Auth;
using JobsFinder.Infrastructure.Identity;
using Microsoft.IdentityModel.JsonWebTokens;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>Infrastructure pieces of F1.1 that need no database.</summary>
public class IdentityInfrastructureTests
{
    [Theory]
    [InlineData("password123")]
    [InlineData("PASSWORD123")]
    [InlineData("1234567890")]
    [InlineData("qwertyuiop")]
    public async Task BreachedList_KnownPassword_IsFoundIgnoringCase_F1_1_BR1(string password)
    {
        Assert.True(await new EmbeddedBreachedPasswordList().ContainsAsync(password, CancellationToken.None));
    }

    [Fact]
    public async Task BreachedList_UncommonPassword_IsNotFound_F1_1_BR1()
    {
        Assert.False(await new EmbeddedBreachedPasswordList().ContainsAsync($"uncommon-{Guid.NewGuid()}", CancellationToken.None));
    }

    [Fact]
    public void BreachedList_IsLoadedFromTheEmbeddedResource_F1_1_BR1()
    {
        Assert.True(EmbeddedBreachedPasswordList.Count > 2000);
    }

    [Fact]
    public void JwtSettings_NoKeyOutsideDevelopment_StopsStartup_F1_1_AC7()
    {
        Assert.Throws<InvalidOperationException>(() => JwtSettings.From(new JwtOptions(), isDevelopment: false));
    }

    [Fact]
    public void JwtSettings_ShortKey_StopsStartup_F1_1_AC7()
    {
        Assert.Throws<InvalidOperationException>(() => JwtSettings.From(new JwtOptions { SigningKey = "too-short" }, isDevelopment: true));
    }

    [Fact]
    public void JwtSettings_NoKeyInDevelopment_UsesARandomKey_F1_1_AC7()
    {
        var a = JwtSettings.From(new JwtOptions(), isDevelopment: true);
        var b = JwtSettings.From(new JwtOptions(), isDevelopment: true);

        Assert.True(a.IsEphemeralKey);
        Assert.NotEqual(Convert.ToBase64String(a.Key.Key), Convert.ToBase64String(b.Key.Key));
    }

    [Fact]
    public void TokenIssuer_Token_Lives15MinutesAndCarriesTheTenantAndSession_F1_1_AC1()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var settings = JwtSettings.From(new JwtOptions { SigningKey = ApiFactory.TestSigningKey }, isDevelopment: false);
        var user = new AuthUserDto(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");

        var sessionId = Guid.NewGuid();

        var token = new JwtAccessTokenIssuer(settings, new FixedTime(now)).Issue(user, sessionId);

        Assert.Equal(now.AddMinutes(15), token.ExpiresAt);
        var jwt = new JsonWebToken(token.Value);
        Assert.Equal(user.Id.ToString(), jwt.Subject);
        Assert.Equal(user.TenantId.ToString(), jwt.GetClaim(AuthClaims.TenantId).Value);
        Assert.Equal(sessionId.ToString(), jwt.GetClaim(AuthClaims.SessionId).Value);
        Assert.Equal("HS256", jwt.Alg);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
