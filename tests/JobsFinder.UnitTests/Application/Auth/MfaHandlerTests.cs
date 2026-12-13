using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.UnitTests.Application.Cv;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Auth;

/// <summary>F1.1-AC6: with MFA on, a session starts only after a valid TOTP code for a live challenge.</summary>
public class MfaHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    private static readonly AuthUserDto User = new(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");

    private readonly FakeMfaService _mfa = new();
    private readonly FakeMfaChallengeTokens _challenges = new(new FixedTimeProvider(Now));
    private readonly FakeTokenIssuer _tokens = new(new FixedTimeProvider(Now));
    private readonly FakeAuthSessionRepository _sessions = new();

    private VerifyMfaSignInHandler CreateVerify() => new(
        _mfa,
        _challenges,
        new AuthSessionIssuer(_sessions, _tokens, new FakeAuthUnitOfWork(_sessions), new AuthSessionSettings(), new FixedTimeProvider(Now)),
        new VerifyMfaSignInValidator(),
        NullLogger<VerifyMfaSignInHandler>.Instance);

    private string IssueChallenge() => _challenges.Issue(User.Id, "stamp-1").MfaToken;

    [Fact]
    public async Task VerifyMfa_ValidCode_StartsSession_F1_1_AC6()
    {
        var token = IssueChallenge();
        _mfa.NextSignInCheck = CredentialCheck.Success(User);

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(User, result.Value!.Body.User);
        Assert.Equal((User.Id, "stamp-1", "123456"), Assert.Single(_mfa.SignInChecks));
        var session = Assert.Single(_sessions.Sessions);
        Assert.Equal(User.Id, session.UserId);
        Assert.Single(_sessions.Tokens);
    }

    [Fact]
    public async Task VerifyMfa_WrongCode_ReturnsInvalidCodeAndNoSession_F1_1_AC6()
    {
        var token = IssueChallenge();
        _mfa.NextSignInCheck = CredentialCheck.WrongPassword(User.Id, 1);

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.Equal(ErrorType.Unauthorized, result.Error!.Type);
        Assert.Equal("auth_mfa_invalid_code", result.Error.Code);
        Assert.Empty(_sessions.Sessions);
        Assert.Equal(0, _tokens.IssuedCount);
    }

    [Fact]
    public async Task VerifyMfa_LockedAccount_ReturnsLockedOut_F1_1_AC6()
    {
        var token = IssueChallenge();
        _mfa.NextSignInCheck = CredentialCheck.LockedNow(User.Id, Now.AddMinutes(AuthLimits.LockoutMinutes));

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.Equal("auth_locked_out", result.Error!.Code);
        Assert.Empty(_sessions.Sessions);
    }

    [Fact]
    public async Task VerifyMfa_StaleChallenge_ReturnsChallengeExpired_F1_1_AC6()
    {
        var token = IssueChallenge();
        _mfa.NextSignInCheck = CredentialCheck.ChallengeExpired();

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.Equal("auth_mfa_challenge_expired", result.Error!.Code);
        Assert.Empty(_sessions.Sessions);
    }

    [Theory]
    [InlineData("unknown-token")]
    [InlineData("")]
    public async Task VerifyMfa_UnknownOrMissingChallenge_ReturnsChallengeExpiredWithoutCheckingCode_F1_1_AC6(string token)
    {
        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.Equal("auth_mfa_challenge_expired", result.Error!.Code);
        Assert.Empty(_mfa.SignInChecks);
    }

    [Fact]
    public async Task VerifyMfa_ExpiredChallenge_ReturnsChallengeExpired_F1_1_AC6()
    {
        var token = IssueChallenge();
        _challenges.Expired.Add(token);

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, "123456"), CancellationToken.None);

        Assert.Equal("auth_mfa_challenge_expired", result.Error!.Code);
        Assert.Empty(_mfa.SignInChecks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("12 456")]
    public async Task VerifyMfa_MalformedCode_ReturnsInvalidCodeWithoutCheckingIt_F1_1_AC6(string code)
    {
        var token = IssueChallenge();

        var result = await CreateVerify().HandleAsync(new VerifyMfaSignInCommand(token, code), CancellationToken.None);

        Assert.Equal("auth_mfa_invalid_code", result.Error!.Code);
        Assert.Empty(_mfa.SignInChecks);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("abcdef")]
    public async Task EnableMfa_MalformedCode_ReturnsValidationError_F1_1_AC6(string code)
    {
        var handler = new EnableMfaHandler(_mfa, new MfaCodeValidator(), NullLogger<EnableMfaHandler>.Instance);

        var result = await handler.HandleAsync(User.Id, new MfaCodeCommand(code), CancellationToken.None);

        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Contains(nameof(MfaCodeCommand.Code), result.Error.Details!.Keys);
        Assert.Empty(_mfa.Enabled);
    }

    [Fact]
    public async Task DisableMfa_ValidCode_IsPassedToTheService_F1_1_AC6()
    {
        var handler = new DisableMfaHandler(_mfa, new MfaCodeValidator(), NullLogger<DisableMfaHandler>.Instance);

        var result = await handler.HandleAsync(User.Id, new MfaCodeCommand("654321"), CancellationToken.None);

        Assert.False(result.Value!.Enabled);
        Assert.Equal((User.Id, "654321"), Assert.Single(_mfa.Disabled));
    }

    [Fact]
    public void MfaSecrets_ToString_NeverContainTheSecret_F1_1_AC6()
    {
        Assert.DoesNotContain("SECRETKEY", new MfaSetupDto("SECRETKEY", "otpauth://totp/x?secret=SECRETKEY").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("tok-123", new MfaChallengeDto("tok-123", Now).ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("tok-123", new VerifyMfaSignInCommand("tok-123", "987654").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("987654", new VerifyMfaSignInCommand("tok-123", "987654").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("987654", new MfaCodeCommand("987654").ToString(), StringComparison.Ordinal);
    }
}
