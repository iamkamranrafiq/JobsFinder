using JobsFinder.Domain.Auth;
using JobsFinder.Domain.Common;

namespace JobsFinder.UnitTests.Domain;

public class AuthSessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', RefreshToken.TokenHashLength);

    [Fact]
    public void AuthSession_Create_IsActiveWithOwnId_F1_1_Edge()
    {
        var userId = Guid.NewGuid();

        var a = AuthSession.Create(userId, Now);
        var b = AuthSession.Create(userId, Now);

        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(userId, a.UserId);
        Assert.Equal(Now, a.CreatedAt);
        Assert.False(a.IsRevoked);
    }

    [Fact]
    public void AuthSession_Create_WithoutUser_Throws_F1_1_BR2()
    {
        Assert.Throws<DomainException>(() => AuthSession.Create(Guid.Empty, Now));
    }

    [Fact]
    public void AuthSession_Revoke_KeepsTheFirstTimeAndReason_F1_1_AC5()
    {
        var session = AuthSession.Create(Guid.NewGuid(), Now);

        session.Revoke(Now.AddMinutes(1), SessionRevokedReason.RefreshTokenReuse);
        session.Revoke(Now.AddMinutes(2), SessionRevokedReason.SignedOut);

        Assert.True(session.IsRevoked);
        Assert.Equal(Now.AddMinutes(1), session.RevokedAt);
        Assert.Equal(SessionRevokedReason.RefreshTokenReuse, session.RevokedReason);
    }

    [Fact]
    public void RefreshToken_Create_ExpiresAfter7Days_F1_1_BR2()
    {
        var sessionId = Guid.NewGuid();

        var token = RefreshToken.Create(sessionId, Hash, Now, RefreshToken.DefaultLifetime);

        Assert.Equal(TimeSpan.FromDays(7), RefreshToken.DefaultLifetime);
        Assert.Equal(sessionId, token.SessionId);
        Assert.Equal(Now.AddDays(7), token.ExpiresAt);
        Assert.Null(token.ConsumedAt);
        Assert.False(token.IsExpired(Now.AddDays(7).AddTicks(-10)));
        Assert.True(token.IsExpired(Now.AddDays(7)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // upper case
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")] // not hex
    public void RefreshToken_Create_NotAHash_Throws_F1_1_BR2(string hash)
    {
        Assert.Throws<DomainException>(() => RefreshToken.Create(Guid.NewGuid(), hash, Now, RefreshToken.DefaultLifetime));
    }

    [Fact]
    public void RefreshToken_Create_NoSessionOrNoLifetime_Throws_F1_1_BR2()
    {
        Assert.Throws<DomainException>(() => RefreshToken.Create(Guid.Empty, Hash, Now, RefreshToken.DefaultLifetime));
        Assert.Throws<DomainException>(() => RefreshToken.Create(Guid.NewGuid(), Hash, Now, TimeSpan.Zero));
    }
}
