using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Application.Features.Identity.Accounts;

/// <summary>
/// Handles uploading, removing, and serving user profile avatar images.
/// </summary>
public sealed class AccountAvatarHandler(
    IAccountStore store,
    IAvatarStorage avatarStorage,
    ICurrentUser current)
{
    public async Task<AccountDto> UploadAsync(
        Stream content,
        long length,
        long maxFileSizeBytes,
        string[] allowedFormats,
        CancellationToken ct)
    {
        var userId = RequireUserId();
        if (length <= 0)
        {
            throw new ApplicationProblemException(
                ProblemKind.BadRequest,
                "AVATAR_IMAGE_EMPTY",
                "The image file is empty.");
        }

        if (length > Math.Min(WeddingCoverImage.MaxBytes, maxFileSizeBytes))
        {
            throw new ApplicationProblemException(
                ProblemKind.PayloadTooLarge,
                "AVATAR_IMAGE_TOO_LARGE",
                "The image must be 5 MB or smaller.");
        }

        var image = await WeddingCoverImage.DetectAsync(
            content,
            "AVATAR_IMAGE_INVALID",
            "AVATAR_IMAGE_UNSUPPORTED",
            ct);

        var format = image.Extension == ".jpg" ? "jpeg" : image.Extension.TrimStart('.');
        if (!allowedFormats.Contains(format, StringComparer.OrdinalIgnoreCase) &&
            !(format == "jpeg" && allowedFormats.Contains("jpg", StringComparer.OrdinalIgnoreCase)))
        {
            throw new ApplicationProblemException(
                ProblemKind.BadRequest,
                "AVATAR_IMAGE_UNSUPPORTED",
                "This image format is not enabled.");
        }

        var stored = await avatarStorage.SaveAsync(userId, image.Content, image.Extension, ct);
        AvatarUpdateResult update;
        try
        {
            update = await store.UpdateAvatarUrlAsync(userId, stored.PublicUrl, ct);
        }
        catch
        {
            try
            {
                await avatarStorage.DeleteAsync(userId, stored.Key, CancellationToken.None);
            }
            catch
            {
                // Preserve the original failure when storage cleanup fails.
            }

            throw;
        }

        await TryDeleteOwnedAsync(userId, update.PreviousAvatarUrl, exceptKey: stored.Key);
        return AccountHandler.MapToDto(update.Account);
    }

    public async Task<AccountDto> RemoveAsync(CancellationToken ct)
    {
        var userId = RequireUserId();
        var update = await store.UpdateAvatarUrlAsync(userId, null, ct);
        await TryDeleteOwnedAsync(userId, update.PreviousAvatarUrl, exceptKey: null);
        return AccountHandler.MapToDto(update.Account);
    }

    public async Task<Stream?> OpenAsync(Guid userId, string fileName, CancellationToken ct)
    {
        if (userId == Guid.Empty)
        {
            return null;
        }

        var account = await store.GetAsync(userId, ct);
        if (account is null)
        {
            return null;
        }

        return await avatarStorage.OpenReadAsync(userId, fileName, ct);
    }

    private Guid RequireUserId() =>
        current.UserId ?? throw new ApplicationProblemException(
            ProblemKind.Unauthenticated,
            "AUTHENTICATION_REQUIRED",
            "Sign in first.");

    private async Task TryDeleteOwnedAsync(Guid userId, string? previousUrl, string? exceptKey)
    {
        if (!avatarStorage.TryGetOwnedFileName(userId, previousUrl, out var oldKey) ||
            string.Equals(oldKey, exceptKey, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await avatarStorage.DeleteAsync(userId, oldKey, CancellationToken.None);
        }
        catch
        {
            // Keep profile update successful even if old avatar cleanup fails.
        }
    }
}
