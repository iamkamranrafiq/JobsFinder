using JobsFinder.Application.Auth;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Tenants;
using JobsFinder.UnitTests.Application.Cv;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Auth;

public class AuthHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeIdentityService _identity = new();
    private readonly FakeBreachedPasswordList _breached = new();
    private readonly FakeTokenIssuer _tokens = new(new FixedTimeProvider(Now));
    private readonly FakeAuthSessionRepository _sessions = new();
    private readonly FakeUnitOfWork _unitOfWork = new();

    private AuthSessionIssuer Issuer() =>
        new(_sessions, _tokens, _unitOfWork, new AuthSessionSettings(), new FixedTimeProvider(Now));

    private RegisterUserHandler CreateRegister() => new(
        _identity,
        _breached,
        Issuer(),
        new RegisterUserValidator(),
        new FixedTimeProvider(Now),
        NullLogger<RegisterUserHandler>.Instance);

    private readonly FakeMfaChallengeTokens _challenges = new(new FixedTimeProvider(Now));

    private LoginUserHandler CreateLogin() =>
        new(_identity, Issuer(), _challenges, new LoginUserValidator(), NullLogger<LoginUserHandler>.Instance);

    [Fact]
    public async Task Register_ValidDetails_CreatesTenantAndUserAndSignsIn_F1_1_AC1()
    {
        var result = await CreateRegister().HandleAsync(new RegisterUserCommand(" ada@example.com ", "correct horse battery"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        var created = Assert.Single(_identity.Created);
        Assert.Equal("ada@example.com", created.Email);
        Assert.Equal(Now, created.Tenant.CreatedAt);
        Assert.NotEqual(Guid.Empty, created.Tenant.Id);
        var body = result.Value!.Body;
        Assert.Equal(created.Tenant.Id, body.User.TenantId);
        Assert.Equal($"token-for-{body.User.Id}-1", body.AccessToken);
        Assert.Equal(Now.AddMinutes(15), body.ExpiresAt);

        // Signed in: a session with its first refresh token (F1.1-AC4 needs one to refresh).
        var session = Assert.Single(_sessions.Sessions);
        Assert.Equal(body.User.Id, session.UserId);
        Assert.Equal([session.Id], _tokens.SessionIds);
        Assert.Single(_sessions.Tokens, t => t.SessionId == session.Id);
    }

    [Fact]
    public async Task Register_EmailTaken_ReturnsConflictAndNoToken_F1_1_AC1()
    {
        _identity.FailWith = AuthErrors.EmailTaken;

        var result = await CreateRegister().HandleAsync(new RegisterUserCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        Assert.Equal(ErrorType.Conflict, result.Error!.Type);
        Assert.Equal("auth_email_taken", result.Error.Code);
        Assert.Equal(0, _tokens.IssuedCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("123456789")]
    public async Task Register_PasswordUnder10Characters_RefusedWithReason_F1_1_AC2(string password)
    {
        var result = await CreateRegister().HandleAsync(new RegisterUserCommand("ada@example.com", password), CancellationToken.None);

        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Contains(nameof(RegisterUserCommand.Password), result.Error.Details!.Keys);
        Assert.Empty(_identity.Created);
    }

    [Fact]
    public void Validator_PasswordOf9Characters_HasLengthReason_F1_1_AC2()
    {
        var result = new RegisterUserValidator().Validate(new RegisterUserCommand("ada@example.com", "123456789"));

        Assert.Contains(result.Errors, e => e.ErrorMessage == AuthErrors.PasswordTooShortMessage);
    }

    [Fact]
    public void Validator_PasswordOfExactly10Characters_IsAccepted_F1_1_BR1()
    {
        var result = new RegisterUserValidator().Validate(new RegisterUserCommand("ada@example.com", "1234567890"));

        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task Register_BreachedPassword_RefusedWithReasonAndNothingCreated_F1_1_AC2()
    {
        _breached.Passwords.Add("qwertyuiop123");

        var result = await CreateRegister().HandleAsync(new RegisterUserCommand("ada@example.com", "qwertyuiop123"), CancellationToken.None);

        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal([AuthErrors.PasswordBreachedMessage], result.Error.Details![nameof(RegisterUserCommand.Password)]);
        Assert.Empty(_identity.Created);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    public async Task Register_InvalidEmail_ReturnsValidationError_F1_1_AC1(string email)
    {
        var result = await CreateRegister().HandleAsync(new RegisterUserCommand(email, "correct horse battery"), CancellationToken.None);

        Assert.Contains(nameof(RegisterUserCommand.Email), result.Error!.Details!.Keys);
        Assert.Empty(_identity.Created);
    }

    [Fact]
    public void Commands_ToString_NeverContainThePassword_F1_1_BR1()
    {
        Assert.DoesNotContain("secret-password", new RegisterUserCommand("a@b.c", "secret-password").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-password", new LoginUserCommand("a@b.c", "secret-password").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_ValidCredentials_SignsIn_F1_1_AC1()
    {
        var user = new AuthUserDto(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");
        _identity.Accounts[("ada@example.com", "correct horse battery")] = user;

        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        Assert.Null(result.Value!.Challenge);
        Assert.Equal(user, result.Value.Session!.Body.User);
        Assert.Equal($"token-for-{user.Id}-1", result.Value.Session.Body.AccessToken);
        Assert.Single(_sessions.Sessions);
    }

    [Fact]
    public async Task Login_MfaEnabled_IssuesChallengeAndStartsNoSession_F1_1_AC6()
    {
        var user = new AuthUserDto(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");
        _identity.Next = CredentialCheck.NeedsMfa(user, "stamp-1");

        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value!.Session);
        var challenge = result.Value.Challenge!;
        Assert.Equal(Now.AddMinutes(AuthLimits.MfaChallengeMinutes), challenge.ExpiresAt);
        Assert.Equal(new MfaChallengeClaims(user.Id, "stamp-1"), _challenges.Issued[challenge.MfaToken]);
        Assert.Equal(0, _tokens.IssuedCount);
        Assert.Empty(_sessions.Sessions);
        Assert.Empty(_sessions.Tokens);
    }

    [Fact]
    public async Task Login_WrongCredentials_ReturnsUnauthorized_F1_1_AC1()
    {
        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "wrong password!"), CancellationToken.None);

        Assert.Equal(ErrorType.Unauthorized, result.Error!.Type);
        Assert.Equal("auth_invalid_credentials", result.Error.Code);
        Assert.Equal(0, _tokens.IssuedCount);
        Assert.Empty(_sessions.Sessions);
    }

    [Fact]
    public async Task Login_AttemptThatLocksTheAccount_ReturnsLockedOut_F1_1_AC3()
    {
        _identity.Next = CredentialCheck.LockedNow(Guid.NewGuid(), Now.AddMinutes(AuthLimits.LockoutMinutes));

        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "wrong password!"), CancellationToken.None);

        Assert.Equal(ErrorType.Unauthorized, result.Error!.Type);
        Assert.Equal("auth_locked_out", result.Error.Code);
        Assert.Contains("15 minutes", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_LockedAccountWithRightPassword_IsRefusedAndStartsNoSession_F1_1_AC3()
    {
        var user = new AuthUserDto(Guid.NewGuid(), Guid.NewGuid(), "ada@example.com");
        _identity.Accounts[("ada@example.com", "correct horse battery")] = user;
        _identity.Next = CredentialCheck.StillLocked(user.Id);

        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "correct horse battery"), CancellationToken.None);

        Assert.Equal("auth_locked_out", result.Error!.Code);
        Assert.Equal(0, _tokens.IssuedCount);
        Assert.Empty(_sessions.Sessions);
    }

    [Fact]
    public async Task Login_WrongPasswordOnKnownAccount_ReturnsInvalidCredentialsNotLockout_F1_1_BR3()
    {
        _identity.Next = CredentialCheck.WrongPassword(Guid.NewGuid(), AuthLimits.MaxFailedSignInAttempts - 1);

        var result = await CreateLogin().HandleAsync(new LoginUserCommand("ada@example.com", "wrong password!"), CancellationToken.None);

        Assert.Equal("auth_invalid_credentials", result.Error!.Code);
        Assert.Empty(_sessions.Sessions);
    }

    [Fact]
    public void AuthLimits_Lockout_Is5AttemptsFor15Minutes_F1_1_BR3()
    {
        Assert.Equal(5, AuthLimits.MaxFailedSignInAttempts);
        Assert.Equal(15, AuthLimits.LockoutMinutes);
    }

    [Fact]
    public void Tenant_Create_SetsIdAndCreatedAt_F1_1_BR6()
    {
        var a = Tenant.Create(Now);
        var b = Tenant.Create(Now);

        Assert.NotEqual(Guid.Empty, a.Id);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(Now, a.CreatedAt);
    }

    private sealed class FakeIdentityService : IIdentityService
    {
        public List<(string Email, Tenant Tenant)> Created { get; } = [];
        public Dictionary<(string Email, string Password), AuthUserDto> Accounts { get; } = [];
        public Error? FailWith { get; set; }

        /// <summary>When set, the next credential check returns this instead of looking up <see cref="Accounts"/>.</summary>
        public CredentialCheck? Next { get; set; }

        public Task<Result<AuthUserDto>> CreateUserAsync(string email, string password, Tenant tenant, CancellationToken cancellationToken)
        {
            if (FailWith is not null)
            {
                return Task.FromResult<Result<AuthUserDto>>(FailWith);
            }

            Created.Add((email, tenant));
            return Task.FromResult<Result<AuthUserDto>>(new AuthUserDto(Guid.NewGuid(), tenant.Id, email));
        }

        public Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken)
        {
            if (Next is { } next)
            {
                return Task.FromResult(next);
            }

            return Task.FromResult(Accounts.TryGetValue((email, password), out var user)
                ? CredentialCheck.Success(user)
                : CredentialCheck.UnknownAccount());
        }
    }

    private sealed class FakeBreachedPasswordList : IBreachedPasswordList
    {
        public HashSet<string> Passwords { get; } = [];

        public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken) =>
            Task.FromResult(Passwords.Contains(password));
    }
}
