using InviteMe.Application.Ports.Authentication;
using Microsoft.Extensions.Logging;

namespace InviteMe.Infrastructure.Media;

/// <summary>
/// Development-only resilience when the configured S3 identity cannot read or write avatar media.
/// </summary>
public sealed class FallbackAvatarStorage(
    S3AvatarStorage s3,
    LocalAvatarStorage local,
    ILogger<FallbackAvatarStorage> logger) : IAvatarStorage
{
    public async Task<StoredAvatar> SaveAsync(Guid userId, Stream content, string extension, CancellationToken ct)
    {
        try
        {
            return await s3.SaveAsync(userId, content, extension, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Avatar could not be saved in S3; using local development storage for user {UserId}.", userId);
            if (content.CanSeek) content.Position = 0;
            return await local.SaveAsync(userId, content, extension, ct);
        }
    }

    public async Task<Stream?> OpenReadAsync(Guid userId, string fileName, CancellationToken ct)
    {
        try
        {
            var remote = await s3.OpenReadAsync(userId, fileName, ct);
            if (remote is not null) return remote;
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Avatar could not be read from S3; checking local development storage for user {UserId}.", userId);
        }

        return await local.OpenReadAsync(userId, fileName, ct);
    }

    public async Task DeleteAsync(Guid userId, string fileName, CancellationToken ct)
    {
        try
        {
            await s3.DeleteAsync(userId, fileName, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Avatar could not be deleted from S3 for user {UserId}; deleting a local copy if present.", userId);
        }

        await local.DeleteAsync(userId, fileName, ct);
    }

    public bool TryGetOwnedFileName(Guid userId, string? reference, out string fileName) =>
        s3.TryGetOwnedFileName(userId, reference, out fileName) ||
        local.TryGetOwnedFileName(userId, reference, out fileName);
}
