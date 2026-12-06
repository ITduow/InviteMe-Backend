using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.UnitTests;

public sealed class AccountAvatarUploadHandlerTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0];
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10];

    [Fact]
    public async Task UnauthenticatedUploadThrows401()
    {
        var handler = new AccountAvatarHandler(new FakeStore(), new FakeAvatarStorage(), new FakeCurrentUser(null));
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.UploadAsync(
            new MemoryStream(Jpeg), Jpeg.Length, 5 * 1024 * 1024, ["jpeg"], default));
        Assert.Equal(ProblemKind.Unauthenticated, error.Kind);
        Assert.Equal("AUTHENTICATION_REQUIRED", error.Code);
    }

    [Fact]
    public async Task EmptyFileIsRejectedBeforeStorage()
    {
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(new FakeStore(), storage, new FakeCurrentUser(UserId));
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.UploadAsync(
            Stream.Null, 0, 5 * 1024 * 1024, ["jpeg", "png", "webp"], default));
        Assert.Equal("AVATAR_IMAGE_EMPTY", error.Code);
        Assert.Equal(0, storage.SaveCalls);
    }

    [Fact]
    public async Task OversizedFileIsRejectedWithPayloadTooLarge()
    {
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(new FakeStore(), storage, new FakeCurrentUser(UserId));
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.UploadAsync(
            new MemoryStream(Jpeg), 5 * 1024 * 1024 + 1, 5 * 1024 * 1024, ["jpeg", "png", "webp"], default));
        Assert.Equal(ProblemKind.PayloadTooLarge, error.Kind);
        Assert.Equal("AVATAR_IMAGE_TOO_LARGE", error.Code);
        Assert.Equal(0, storage.SaveCalls);
    }

    [Fact]
    public async Task InvalidContentIsRejectedBeforeStorage()
    {
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(new FakeStore(), storage, new FakeCurrentUser(UserId));
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.UploadAsync(
            new MemoryStream("<svg/>"u8.ToArray()), 6, 5 * 1024 * 1024, ["jpeg", "png", "webp"], default));
        Assert.Equal("AVATAR_IMAGE_UNSUPPORTED", error.Code);
        Assert.Equal(0, storage.SaveCalls);
    }

    [Fact]
    public async Task DisallowedFormatIsRejectedBeforeStorage()
    {
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(new FakeStore(), storage, new FakeCurrentUser(UserId));
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.UploadAsync(
            new MemoryStream(Png), Png.Length, 5 * 1024 * 1024, ["jpeg"], default));
        Assert.Equal("AVATAR_IMAGE_UNSUPPORTED", error.Code);
        Assert.Equal(0, storage.SaveCalls);
    }

    [Fact]
    public async Task StorageFailureDoesNotUpdateDatabase()
    {
        var store = new FakeStore();
        var storage = new FakeAvatarStorage { SaveError = new IOException("simulated storage failure") };
        var handler = new AccountAvatarHandler(store, storage, new FakeCurrentUser(UserId));
        await Assert.ThrowsAsync<IOException>(() => handler.UploadAsync(
            new MemoryStream(Jpeg), Jpeg.Length, 5 * 1024 * 1024, ["jpeg"], default));
        Assert.Equal(0, store.UpdateAvatarCalls);
    }

    [Fact]
    public async Task DatabaseFailureCleansUpNewlyUploadedAvatar()
    {
        var store = new FakeStore { UpdateAvatarError = new InvalidOperationException("simulated db failure") };
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(store, storage, new FakeCurrentUser(UserId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.UploadAsync(
            new MemoryStream(Jpeg), Jpeg.Length, 5 * 1024 * 1024, ["jpeg"], default));
        Assert.Equal(["new-avatar.jpg"], storage.DeletedKeys);
    }

    [Fact]
    public async Task ReplacingOwnedAvatarDeletesOldFile()
    {
        var store = new FakeStore { PreviousAvatarUrl = $"/media/user-avatars/{UserId:N}/old-avatar.jpg" };
        var storage = new FakeAvatarStorage { OwnedKey = "old-avatar.jpg" };
        var handler = new AccountAvatarHandler(store, storage, new FakeCurrentUser(UserId));

        var result = await handler.UploadAsync(new MemoryStream(Jpeg), Jpeg.Length, 5 * 1024 * 1024, ["jpeg"], default);

        Assert.Equal($"/media/user-avatars/{UserId:N}/new-avatar.jpg", result.AvatarUrl);
        Assert.Equal(["old-avatar.jpg"], storage.DeletedKeys);
    }

    [Fact]
    public async Task ReplacingExternalAvatarDoesNotDeleteFromStorage()
    {
        var store = new FakeStore { PreviousAvatarUrl = "https://lh3.googleusercontent.com/a/photo" };
        var storage = new FakeAvatarStorage();
        var handler = new AccountAvatarHandler(store, storage, new FakeCurrentUser(UserId));

        var result = await handler.UploadAsync(new MemoryStream(Jpeg), Jpeg.Length, 5 * 1024 * 1024, ["jpeg"], default);

        Assert.Equal($"/media/user-avatars/{UserId:N}/new-avatar.jpg", result.AvatarUrl);
        Assert.Empty(storage.DeletedKeys);
    }

    [Fact]
    public async Task RemoveClearsAvatarAndDeletesOwnedFile()
    {
        var store = new FakeStore { PreviousAvatarUrl = $"/media/user-avatars/{UserId:N}/old-avatar.jpg" };
        var storage = new FakeAvatarStorage { OwnedKey = "old-avatar.jpg" };
        var handler = new AccountAvatarHandler(store, storage, new FakeCurrentUser(UserId));

        var result = await handler.RemoveAsync(default);

        Assert.Null(result.AvatarUrl);
        Assert.Equal(["old-avatar.jpg"], storage.DeletedKeys);
    }

    private sealed class FakeCurrentUser(Guid? userId) : ICurrentUser
    {
        public Guid? UserId => userId;
    }

    private sealed class FakeStore : IAccountStore
    {
        public string? PreviousAvatarUrl { get; set; }
        public Exception? UpdateAvatarError { get; init; }
        public int UpdateAvatarCalls { get; private set; }

        public Task<AvatarUpdateResult> UpdateAvatarUrlAsync(Guid userId, string? avatarUrl, CancellationToken ct)
        {
            UpdateAvatarCalls++;
            if (UpdateAvatarError is not null) throw UpdateAvatarError;
            var prev = PreviousAvatarUrl;
            PreviousAvatarUrl = avatarUrl;
            return Task.FromResult(new AvatarUpdateResult(
                new AccountIdentity(userId, "User", "user@example.test", "USER", "stamp", true, null, avatarUrl),
                prev));
        }

        public Task<AccountIdentity> RegisterAsync(RegisterAccount input, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity> LoginAsync(LoginAccount input, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity> LoginAdminAsync(LoginAccount input, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity> LoginWithGoogleAsync(GoogleUserPayload payload, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity?> GetAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountIdentity> UpdateProfileAsync(Guid userId, UpdateProfile input, CancellationToken ct) => throw new NotImplementedException();
        public Task RevokeSessionsAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
        public Task<PasswordResetRequest?> CreatePasswordResetAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task<Guid> ResetPasswordAsync(ResetPassword input, CancellationToken ct) => throw new NotImplementedException();
        public Task ChangePasswordAsync(Guid userId, ChangePassword input, CancellationToken ct) => throw new NotImplementedException();
        public Task<EmailConfirmationRequest?> CreateEmailConfirmationAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task QueueEmailConfirmationAsync(string email, CancellationToken ct) => throw new NotImplementedException();
        public Task ConfirmEmailAsync(ConfirmEmail input, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAccountAsync(Guid userId, DeleteAccount input, GoogleUserPayload? googlePayload, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class FakeAvatarStorage : IAvatarStorage
    {
        public Exception? SaveError { get; init; }
        public int SaveCalls { get; private set; }
        public string? OwnedKey { get; init; }
        public List<string> DeletedKeys { get; } = [];

        public Task<StoredAvatar> SaveAsync(Guid userId, Stream content, string extension, CancellationToken ct)
        {
            SaveCalls++;
            if (SaveError is not null) throw SaveError;
            var key = $"new-avatar{extension}";
            return Task.FromResult(new StoredAvatar(key, $"/media/user-avatars/{userId:N}/{key}"));
        }

        public Task<Stream?> OpenReadAsync(Guid userId, string fileName, CancellationToken ct) => Task.FromResult<Stream?>(null);

        public Task DeleteAsync(Guid userId, string fileName, CancellationToken ct)
        {
            DeletedKeys.Add(fileName);
            return Task.CompletedTask;
        }

        public bool TryGetOwnedFileName(Guid userId, string? reference, out string fileName)
        {
            if (OwnedKey is not null && reference?.EndsWith("/" + OwnedKey, StringComparison.Ordinal) == true)
            {
                fileName = OwnedKey;
                return true;
            }

            fileName = "";
            return false;
        }
    }
}
