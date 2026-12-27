using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.UnitTests;

public sealed class MobileAuthTests
{
    private static AccountHandler CreateHandler(
        FakeAccountStore store,
        FakeRefreshStore refresh,
        FakeGoogleValidator? google = null) =>
        new(
            store,
            refresh,
            new FakeTokenIssuer(),
            new TestUser(store.Account.Id),
            new RequestValidation<RegisterAccount>([new RegisterAccountValidator()]),
            new RequestValidation<LoginAccount>([new LoginAccountValidator()]),
            new RequestValidation<RefreshSession>([new RefreshSessionValidator()]),
            new NoopEmailSender(),
            new RequestValidation<ForgotPassword>([new ForgotPasswordValidator()]),
            new RequestValidation<ResetPassword>([new ResetPasswordValidator()]),
            new RequestValidation<ConfirmEmail>([new ConfirmEmailValidator()]),
            new RequestValidation<ResendConfirmation>([new ResendConfirmationValidator()]),
            new RequestValidation<ChangePassword>([new ChangePasswordValidator()]),
            google ?? new FakeGoogleValidator(null),
            new RequestValidation<GoogleLogin>([new GoogleLoginValidator()]),
            new RequestValidation<DeleteAccount>([new DeleteAccountValidator()]),
            new RequestValidation<UpdateProfile>([new UpdateProfileValidator()]));

    [Fact]
    public async Task LoginMobileAsyncReturnsAccessRefreshTokensAndUserProfile()
    {
        var store = new FakeAccountStore();
        var refresh = new FakeRefreshStore();
        var handler = CreateHandler(store, refresh);

        var session = await handler.LoginMobileAsync(
            new LoginAccount("host@inviteme.vn", "ValidPassword123!"),
            CancellationToken.None);

        Assert.Equal("access-jwt-token", session.AccessToken);
        Assert.Equal(900, session.ExpiresIn);
        Assert.Equal("refresh-opaque-token", session.RefreshToken);
        Assert.Equal(2592000, session.RefreshExpiresIn);
        Assert.Equal(store.Account.Id, session.User.Id);
        Assert.Equal("Cô Dâu Chú Rể", session.User.DisplayName);
        Assert.Equal("host@inviteme.vn", session.User.Email);
    }

    [Fact]
    public async Task LoginMobileAsyncRejectsInvalidEmailInput()
    {
        var handler = CreateHandler(new FakeAccountStore(), new FakeRefreshStore());

        await Assert.ThrowsAsync<FluentValidation.ValidationException>(() =>
            handler.LoginMobileAsync(new LoginAccount("not-an-email", "ValidPassword123!"), CancellationToken.None));
    }

    [Fact]
    public async Task LoginWithGoogleMobileAsyncRejectsInvalidOrUnverifiedTokenAndSucceedsForVerified()
    {
        var store = new FakeAccountStore();
        var refresh = new FakeRefreshStore();

        var invalidHandler = CreateHandler(store, refresh, new FakeGoogleValidator(null));
        var invalidEx = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            invalidHandler.LoginWithGoogleMobileAsync(new GoogleLogin("bad-token"), CancellationToken.None));
        Assert.Equal("INVALID_GOOGLE_TOKEN", invalidEx.Code);

        var unverifiedHandler = CreateHandler(
            store,
            refresh,
            new FakeGoogleValidator(new GoogleUserPayload("sub-1", "host@inviteme.vn", false, "Host", null)));
        var unverifiedEx = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            unverifiedHandler.LoginWithGoogleMobileAsync(new GoogleLogin("unverified-token"), CancellationToken.None));
        Assert.Equal("UNVERIFIED_GOOGLE_EMAIL", unverifiedEx.Code);

        var validHandler = CreateHandler(
            store,
            refresh,
            new FakeGoogleValidator(new GoogleUserPayload("sub-1", "host@inviteme.vn", true, "Cô Dâu Chú Rể", null)));
        var session = await validHandler.LoginWithGoogleMobileAsync(new GoogleLogin("good-token"), CancellationToken.None);
        Assert.Equal("refresh-opaque-token", session.RefreshToken);
        Assert.Equal("host@inviteme.vn", session.User.Email);
    }

    private sealed class FakeAccountStore : IAccountStore
    {
        public AccountIdentity Account { get; } = new(
            Guid.NewGuid(),
            "Cô Dâu Chú Rể",
            "host@inviteme.vn",
            "USER",
            "stamp-1",
            EmailConfirmed: true);

        public Task<AccountIdentity> LoginAsync(LoginAccount input, CancellationToken ct) => Task.FromResult(Account);
        public Task<AccountIdentity> LoginAdminAsync(LoginAccount input, CancellationToken ct) => Task.FromResult(Account);
        public Task<AccountIdentity> LoginWithGoogleAsync(GoogleUserPayload payload, CancellationToken ct) => Task.FromResult(Account);
        public Task<AccountIdentity?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult<AccountIdentity?>(Account);
        public Task<AccountIdentity> RegisterAsync(RegisterAccount input, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity> UpdateProfileAsync(Guid userId, UpdateProfile input, CancellationToken ct) => throw new NotImplementedException();
        public Task<AvatarUpdateResult> UpdateAvatarUrlAsync(Guid userId, string? avatarUrl, CancellationToken ct) => throw new NotImplementedException();
        public Task RevokeSessionsAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
        public Task<PasswordResetRequest?> CreatePasswordResetAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task<Guid> ResetPasswordAsync(ResetPassword input, CancellationToken ct) => throw new NotImplementedException();
        public Task ChangePasswordAsync(Guid userId, ChangePassword input, CancellationToken ct) => throw new NotImplementedException();
        public Task<EmailConfirmationRequest?> CreateEmailConfirmationAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task QueueEmailConfirmationAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task ConfirmEmailAsync(ConfirmEmail input, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAccountAsync(Guid userId, DeleteAccount input, GoogleUserPayload? googlePayload, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class FakeRefreshStore : IRefreshTokenStore
    {
        public Task<IssuedRefreshToken> IssueAsync(Guid userId, TimeSpan lifetime, CancellationToken ct) =>
            Task.FromResult(new IssuedRefreshToken("refresh-opaque-token", (int)lifetime.TotalSeconds));
        public Task<RefreshRotation?> RotateAsync(string refreshToken, TimeSpan lifetime, CancellationToken ct) =>
            Task.FromResult<RefreshRotation?>(null);
        public Task<Guid?> FindUserIdByActiveTokenAsync(string refreshToken, CancellationToken ct) =>
            Task.FromResult<Guid?>(null);
        public Task RevokeAllAsync(Guid userId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeTokenIssuer : IAccessTokenIssuer
    {
        public TimeSpan RefreshLifetime => TimeSpan.FromDays(30);
        public AccessToken Issue(AccountIdentity account) => new("access-jwt-token", 900);
        public AccessTokenPrincipal? ValidateIgnoringLifetime(string token) => null;
    }

    private sealed class FakeGoogleValidator(GoogleUserPayload? payload) : IGoogleTokenValidator
    {
        public Task<GoogleUserPayload?> ValidateAsync(string idToken, CancellationToken ct) => Task.FromResult(payload);
    }

    private sealed class NoopEmailSender : IAccountEmailSender
    {
        public Task SendPasswordResetAsync(PasswordResetRequest request, CancellationToken ct) => Task.CompletedTask;
        public Task SendEmailConfirmationAsync(EmailConfirmationRequest request, CancellationToken ct) => Task.CompletedTask;
    }
}
