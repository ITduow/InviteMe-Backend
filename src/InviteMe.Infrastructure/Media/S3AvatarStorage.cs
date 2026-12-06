using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using Microsoft.Extensions.Options;

namespace InviteMe.Infrastructure.Media;

public sealed class S3AvatarStorage(HttpClient httpClient, IOptions<WeddingMediaOptions> options) : IAvatarStorage
{
    private readonly WeddingMediaOptions _options = options.Value;
    private readonly S3ObjectClient _s3 = new(httpClient, options.Value);

    public async Task<StoredAvatar> SaveAsync(Guid userId, Stream content, string extension, CancellationToken ct)
    {
        if (userId == Guid.Empty || !MediaStorageHelpers.IsSupportedExtension(extension))
        {
            throw new InvalidOperationException("Invalid avatar key.");
        }

        var fileName = MediaStorageHelpers.NewFileName(extension);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, 64 * 1024, ct);
        await _s3.PutAsync(ObjectKey(userId, fileName), buffer.ToArray(), MediaStorageHelpers.ContentType(extension), ct);

        return new StoredAvatar(fileName, MediaStorageHelpers.BuildPublicUrl(RelativeUrl(userId, fileName), _options.PublicBaseUrl));
    }

    public async Task<Stream?> OpenReadAsync(Guid userId, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (userId == Guid.Empty || !MediaStorageHelpers.IsGeneratedFileName(fileName))
        {
            return null;
        }

        return await _s3.GetAsync(ObjectKey(userId, fileName), ct);
    }

    public async Task DeleteAsync(Guid userId, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (userId == Guid.Empty || !MediaStorageHelpers.IsGeneratedFileName(fileName))
        {
            return;
        }

        await _s3.DeleteAsync(ObjectKey(userId, fileName), ct);
    }

    public bool TryGetOwnedFileName(Guid userId, string? reference, out string fileName)
    {
        if (userId == Guid.Empty)
        {
            fileName = "";
            return false;
        }

        return MediaStorageHelpers.TryGetOwnedFileName(RelativeUrl(userId, ""), _options.PublicBaseUrl, reference, out fileName);
    }

    private static string ObjectKey(Guid userId, string fileName) => $"user-avatars/{userId:N}/{fileName}";
    private static string RelativeUrl(Guid userId, string fileName) => $"/media/user-avatars/{userId:N}/{fileName}";
}
