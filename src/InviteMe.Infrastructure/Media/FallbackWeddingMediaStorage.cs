using InviteMe.Application.Features.Weddings.Setup;
using Microsoft.Extensions.Logging;

namespace InviteMe.Infrastructure.Media;

/// <summary>
/// Development-only resilience when the configured S3 identity cannot read or write media.
/// Successful S3 operations remain the source of truth; failed operations use the machine's
/// persistent local media directory so local wedding setup can still be tested.
/// </summary>
public sealed class FallbackWeddingMediaStorage(
    S3WeddingMediaStorage s3,
    LocalWeddingMediaStorage local,
    ILogger<FallbackWeddingMediaStorage> logger) : IWeddingMediaStorage
{
    public async Task<StoredWeddingImage> SaveAsync(Guid weddingId, Stream content, string extension, CancellationToken ct)
    {
        try
        {
            return await s3.SaveAsync(weddingId, content, extension, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Wedding media could not be saved in S3; using local development storage for wedding {WeddingId}.", weddingId);
            if (content.CanSeek) content.Position = 0;
            return await local.SaveAsync(weddingId, content, extension, ct);
        }
    }

    public async Task<Stream?> OpenReadAsync(Guid weddingId, string fileName, CancellationToken ct)
    {
        try
        {
            var remote = await s3.OpenReadAsync(weddingId, fileName, ct);
            if (remote is not null) return remote;
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Wedding media could not be read from S3; checking local development storage for wedding {WeddingId}.", weddingId);
        }

        return await local.OpenReadAsync(weddingId, fileName, ct);
    }

    public async Task DeleteAsync(Guid weddingId, string fileName, CancellationToken ct)
    {
        try
        {
            await s3.DeleteAsync(weddingId, fileName, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Wedding media could not be deleted from S3 for wedding {WeddingId}; deleting a local copy if present.", weddingId);
        }

        await local.DeleteAsync(weddingId, fileName, ct);
    }

    public async Task DeleteWeddingAsync(Guid weddingId, CancellationToken ct)
    {
        try
        {
            await s3.DeleteWeddingAsync(weddingId, ct);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Wedding media could not be deleted from S3 for wedding {WeddingId}; deleting local copies.", weddingId);
        }

        await local.DeleteWeddingAsync(weddingId, ct);
    }

    public bool TryGetOwnedFileName(Guid weddingId, string? reference, out string fileName) =>
        s3.TryGetOwnedFileName(weddingId, reference, out fileName) ||
        local.TryGetOwnedFileName(weddingId, reference, out fileName);
}
