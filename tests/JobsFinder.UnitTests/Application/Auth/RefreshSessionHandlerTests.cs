using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Auth;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Auth;

/// <summary>JF-22: refresh-token rotation, reuse detection, sign-out and session checks.</summary>
public class RefreshSessionHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly AuthUserDto Ada = new(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");

    private readonly MutableTimeProvider _time = new(Start);
    private readonly FakeAuthSessionRepository _sessions = new();
    private readonly FakeAuthUnitOfWork _unitOfWork;
    private readonly FakeTokenIssuer _tokens;

    public RefreshSessionHandlerTests()
    {
        _tokens = new FakeTokenIssuer(_time);
        _unitOfWork = new FakeAuthUnitOfWork(_sessions);
        _sessions.Users[Ada.Id] = Ada;
    }

    private AuthSessionIssuer Issuer() => new(_sessions, _tokens, _unitOfWork, new AuthSessionSettings(), _time);

    private RefreshSessionHandler CreateRefresh() =>
        new(_sessions, Issuer(), _unitOfWork, new RefreshSessionValidator(), _time, NullLogger<RefreshSessionHandler>.Instance);

    private LogoutUserHandler CreateLogout() => new(_sessions, _time, NullLogger<LogoutUserHandler>.Instance);

    private Task<SignedInSession> SignInAsync() => Issuer().StartAsync(Ada, CancellationToken.None);

    private Task<Result<SignedInSession>> RefreshAsync(string token) =>
        CreateRefresh().HandleAsync(new RefreshSessionCommand(token), CancellationToken.None);

    private static void AssertSessionExpired<T>(Result<T> result)
    {
        Assert.Equal(ErrorType.Unauthorized, result.Error!.Type);
        Assert.Equal("auth_session_expired", result.Error.Code);
    }

    [Fact]
    public async Task Handle_ValidToken_ReturnsNewPairAndConsumesOld_F1_1_AC4()
    {
        var signedIn = await SignInAsync();
        _time.Now = Start.AddMinutes(20); // the access token has expired

        var result = await RefreshAsync(signedIn.RefreshToken.Value);

        Assert.True(result.IsSuccess);
        var next = result.Value!;
        Assert.NotEqual(signedIn.RefreshToken.Value, next.RefreshToken.Value);
        Assert.NotEqual(signedIn.Body.AccessToken, next.Body.AccessToken);
        Assert.Equal(_time.Now.AddMinutes(15), next.Body.ExpiresAt);
        Assert.Equal(Ada, next.Body.User);

        // Same session (family), a second token in it, and the first one is consumed.
        var session = Assert.Single(_sessions.Sessions);
        Assert.Equal([session.Id, session.Id], _tokens.SessionIds);
        Assert.Equal(2, _sessions.Tokens.Count);
        Assert.Contains(_sessions.Tokens[0].Id, _sessions.ConsumedAt.Keys);
        Assert.DoesNotContain(_sessions.Tokens[1].Id, _sessions.ConsumedAt.Keys);
    }

    [Fact]
    public async Task Handle_OldTokenAfterRotation_IsRefused_F1_1_AC4()
    {
        var signedIn = await SignInAsync();
        await RefreshAsync(signedIn.RefreshToken.Value);

        AssertSessionExpired(await RefreshAsync(signedIn.RefreshToken.Value));
    }

    [Fact]
    public async Task Handle_ConsumedToken_RevokesAllUserSessionsAndReturns401_F1_1_AC5()
    {
        var laptop = await SignInAsync();
        var phone = await SignInAsync();
        var other = new AuthUserDto(Guid.NewGuid(), Guid.NewGuid(), "grace@example.com");
        _sessions.Users[other.Id] = other;
        await Issuer().StartAsync(other, CancellationToken.None);
        var rotated = (await RefreshAsync(laptop.RefreshToken.Value)).Value!;

        var reuse = await RefreshAsync(laptop.RefreshToken.Value);

        AssertSessionExpired(reuse);
        var adas = _sessions.Sessions.Where(s => s.UserId == Ada.Id).ToList();
        Assert.Equal(2, adas.Count);
        Assert.All(adas, s => Assert.Equal(SessionRevokedReason.RefreshTokenReuse, s.RevokedReason));
        Assert.False(_sessions.Sessions.Single(s => s.UserId == other.Id).IsRevoked);
        AssertSessionExpired(await RefreshAsync(rotated.RefreshToken.Value));
        AssertSessionExpired(await RefreshAsync(phone.RefreshToken.Value));
    }

    [Fact]
    public async Task Handle_LostConsumeRace_IsTreatedAsReuse_F1_1_AC5()
    {
        var signedIn = await SignInAsync();
        _sessions.LoseConsumeRace = true;

        AssertSessionExpired(await RefreshAsync(signedIn.RefreshToken.Value));

        Assert.Equal(SessionRevokedReason.RefreshTokenReuse, Assert.Single(_sessions.Sessions).RevokedReason);
        Assert.Single(_sessions.Tokens); // no new token was issued
    }

    [Fact]
    public async Task Handle_ConsumedTokenOfRevokedSession_DoesNotRevokeNewerSessions_F1_1_AC5()
    {
        var stolen = await SignInAsync();
        await RefreshAsync(stolen.RefreshToken.Value);
        await RefreshAsync(stolen.RefreshToken.Value); // reuse: everything revoked
        var fresh = await SignInAsync();

        AssertSessionExpired(await RefreshAsync(stolen.RefreshToken.Value));

        Assert.False(_sessions.Sessions.Single(s => s.Id == _tokens.SessionIds[^1]).IsRevoked);
        Assert.True((await RefreshAsync(fresh.RefreshToken.Value)).IsSuccess);
    }

    [Fact]
    public async Task Handle_ExpiredRefreshToken_Returns401WithoutRevoking_F1_1_BR2()
    {
        var signedIn = await SignInAsync();
        _time.Now = Start + RefreshToken.DefaultLifetime;

        AssertSessionExpired(await RefreshAsync(signedIn.RefreshToken.Value));

        Assert.False(Assert.Single(_sessions.Sessions).IsRevoked);
    }

    [Fact]
    public async Task Handle_TokenJustBefore7Days_IsAccepted_AndTheNextLasts7DaysMore_F1_1_BR2()
    {
        var signedIn = await SignInAsync();
        Assert.Equal(Start.AddDays(7), signedIn.RefreshToken.ExpiresAt);
        _time.Now = Start.AddDays(7).AddSeconds(-1);

        var result = await RefreshAsync(signedIn.RefreshToken.Value);

        Assert.Equal(_time.Now.AddDays(7), result.Value!.RefreshToken.ExpiresAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown-token")]
    public async Task Handle_EmptyOrUnknownToken_Returns401_F1_1_AC4(string token)
    {
        await SignInAsync();

        AssertSessionExpired(await RefreshAsync(token));
    }

    [Fact]
    public async Task Handle_OverlongToken_Returns401WithoutLookup_F1_1_AC4()
    {
        AssertSessionExpired(await RefreshAsync(new string('a', RefreshTokenSecret.MaxLength + 1)));
    }

    [Fact]
    public async Task Handle_SignedOutSession_Returns401_F1_1_AC4()
    {
        var signedIn = await SignInAsync();
        await CreateLogout().HandleAsync(new LogoutUserCommand(Ada.Id, _tokens.SessionIds[0], null), CancellationToken.None);

        AssertSessionExpired(await RefreshAsync(signedIn.RefreshToken.Value));
    }

    [Fact]
    public async Task Handle_Login_StartsNewSession_F1_1_Edge()
    {
        var laptop = await SignInAsync();
        var phone = await SignInAsync();

        Assert.Equal(2, _sessions.Sessions.Count);
        Assert.NotEqual(_tokens.SessionIds[0], _tokens.SessionIds[1]);
        Assert.True((await RefreshAsync(laptop.RefreshToken.Value)).IsSuccess);
        Assert.True((await RefreshAsync(phone.RefreshToken.Value)).IsSuccess);
    }

    [Fact]
    public async Task Logout_RevokesCurrentSessionOnly_F1_1_AC5()
    {
        await SignInAsync();
        await SignInAsync();

        await CreateLogout().HandleAsync(new LogoutUserCommand(Ada.Id, _tokens.SessionIds[0], null), CancellationToken.None);

        Assert.Equal(SessionRevokedReason.SignedOut, _sessions.Sessions[0].RevokedReason);
        Assert.False(_sessions.Sessions[1].IsRevoked);
    }

    [Fact]
    public async Task Logout_SessionOfAnotherUser_RevokesNothing_F1_1_AC5()
    {
        await SignInAsync();

        await CreateLogout().HandleAsync(new LogoutUserCommand(Guid.NewGuid(), _tokens.SessionIds[0], null), CancellationToken.None);

        Assert.False(Assert.Single(_sessions.Sessions).IsRevoked);
    }

    [Fact]
    public async Task Logout_ByRefreshCookieOnly_RevokesThatSession_F1_1_AC5()
    {
        var laptop = await SignInAsync();
        await SignInAsync();

        // The access token has expired, so only the refresh cookie identifies the session.
        await CreateLogout().HandleAsync(new LogoutUserCommand(null, null, laptop.RefreshToken.Value), CancellationToken.None);

        Assert.Equal(SessionRevokedReason.SignedOut, _sessions.Sessions[0].RevokedReason);
        Assert.False(_sessions.Sessions[1].IsRevoked);
        AssertSessionExpired(await RefreshAsync(laptop.RefreshToken.Value));
    }

    [Fact]
    public async Task Logout_WithAnAlreadyUsedToken_EndsThatSessionOnlyAndIsNotReuse_F1_1_AC5()
    {
        var laptop = await SignInAsync();
        var phone = await SignInAsync();
        var rotated = (await RefreshAsync(laptop.RefreshToken.Value)).Value!;

        await CreateLogout().HandleAsync(new LogoutUserCommand(null, null, laptop.RefreshToken.Value), CancellationToken.None);

        Assert.Equal(SessionRevokedReason.SignedOut, _sessions.Sessions[0].RevokedReason);
        AssertSessionExpired(await RefreshAsync(rotated.RefreshToken.Value));
        Assert.True((await RefreshAsync(phone.RefreshToken.Value)).IsSuccess);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown-token")]
    public async Task Logout_NoOrUnknownToken_RevokesNothing_F1_1_AC5(string? token)
    {
        await SignInAsync();

        await CreateLogout().HandleAsync(new LogoutUserCommand(null, null, token), CancellationToken.None);

        Assert.False(Assert.Single(_sessions.Sessions).IsRevoked);
    }

    [Fact]
    public void Logout_Command_ToStringNeverContainsTheRefreshToken_F1_1_BR2()
    {
        Assert.DoesNotContain("secret-token", new LogoutUserCommand(null, null, "secret-token").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handle_SavingTheNextTokenFails_OldTokenIsNotConsumedAndStillWorks_F1_1_AC4()
    {
        var signedIn = await SignInAsync();
        _unitOfWork.FailNextSave = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => RefreshAsync(signedIn.RefreshToken.Value));

        // Rolled back with the failed save: a retry is a normal refresh, not a reuse that ends every device.
        Assert.Empty(_sessions.ConsumedAt);
        Assert.True((await RefreshAsync(signedIn.RefreshToken.Value)).IsSuccess);
        Assert.False(Assert.Single(_sessions.Sessions).IsRevoked);
    }

    [Fact]
    public async Task Handle_ConsumeAndIssue_RunInOneTransaction_F1_1_AC4()
    {
        var signedIn = await SignInAsync();

        await RefreshAsync(signedIn.RefreshToken.Value);

        Assert.Equal(1, _unitOfWork.Transactions);
    }

    [Fact]
    public async Task IsSessionActive_ActiveRevokedOrForeign_F1_1_AC5()
    {
        await SignInAsync();
        var sessionId = _tokens.SessionIds[0];
        var handler = new IsSessionActiveHandler(_sessions);

        Assert.True(await handler.HandleAsync(sessionId, Ada.Id, CancellationToken.None));
        Assert.False(await handler.HandleAsync(sessionId, Guid.NewGuid(), CancellationToken.None));
        Assert.False(await handler.HandleAsync(Guid.Empty, Ada.Id, CancellationToken.None));

        _sessions.Sessions[0].Revoke(_time.Now, SessionRevokedReason.SignedOut);
        Assert.False(await handler.HandleAsync(sessionId, Ada.Id, CancellationToken.None));
    }

    [Fact]
    public void Secrets_NewToken_Is256BitBase64UrlAndHashIsSha256Hex_F1_1_BR2()
    {
        var a = RefreshTokenSecret.NewToken();
        var b = RefreshTokenSecret.NewToken();

        Assert.NotEqual(a, b);
        Assert.Equal(43, a.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", a);
        Assert.Matches("^[0-9a-f]{64}$", RefreshTokenSecret.Hash(a));
        Assert.Equal(RefreshTokenSecret.Hash(a), RefreshTokenSecret.Hash(a));
        Assert.NotEqual(RefreshTokenSecret.Hash(a), RefreshTokenSecret.Hash(b));
    }

    [Fact]
    public async Task Secrets_StoredHashIsNotTheToken_F1_1_BR2()
    {
        var signedIn = await SignInAsync();

        var stored = Assert.Single(_sessions.Tokens);
        Assert.Equal(RefreshTokenSecret.Hash(signedIn.RefreshToken.Value), stored.TokenHash);
        Assert.NotEqual(signedIn.RefreshToken.Value, stored.TokenHash);
    }

    [Fact]
    public void Commands_ToString_NeverContainTheRefreshToken_F1_1_BR2()
    {
        Assert.DoesNotContain("secret-token", new RefreshSessionCommand("secret-token").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", new IssuedRefreshToken("secret-token", Start).ToString(), StringComparison.Ordinal);
    }
}
