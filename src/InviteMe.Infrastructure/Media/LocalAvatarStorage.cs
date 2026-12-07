using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using Microsoft.Extensions.Options;

namespace InviteMe.Infrastructure.Media;

public sealed class LocalAvatarStorage(IOptions<WeddingMediaOptions> options) : IAvatarStorage
{
    private readonly WeddingMediaOptions _options = options.Value;

    public async Task<StoredAvatar> SaveAsync(Guid userId, Stream content, string extension, CancellationToken ct)
    {
        if (userId == Guid.Empty || !MediaStorageHelpers.IsSupportedExtension(extension))
        {
            throw new InvalidOperationException("Invalid avatar key.");
        }

        var fileName = MediaStorageHelpers.NewFileName(extension);
        var directory = UserDirectory(userId);
        Directory.CreateDirectory(directory);
        var path = MediaStorageHelpers.SafePath(directory, fileName);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await content.CopyToAsync(output, 64 * 1024, ct);
        }

        return new StoredAvatar(fileName, MediaStorageHelpers.BuildPublicUrl(RelativeUrl(userId, fileName), _options.PublicBaseUrl));
    }

    public Task<Stream?> OpenReadAsync(Guid userId, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (userId == Guid.Empty || !MediaStorageHelpers.IsGeneratedFileName(fileName))
        {
            return Task.FromResult<Stream?>(null);
        }

        var path = MediaStorageHelpers.SafePath(UserDirectory(userId), fileName);
        if (!File.Exists(path))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<Stream?>(stream);
    }

    public Task DeleteAsync(Guid userId, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (userId == Guid.Empty || !MediaStorageHelpers.IsGeneratedFileName(fileName))
        {
            return Task.CompletedTask;
        }

        var path = MediaStorageHelpers.SafePath(UserDirectory(userId), fileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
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

    private string UserDirectory(Guid userId)
    {
        var baseDir = string.IsNullOrWhiteSpace(_options.LocalDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InviteMe", "UserAvatars")
            : MediaStorageHelpers.SafePath(Path.GetFullPath(_options.LocalDirectory), "user-avatars");
        return MediaStorageHelpers.SafePath(baseDir, userId.ToString("N"));
    }

    private static string RelativeUrl(Guid userId, string fileName) => $"/media/user-avatars/{userId:N}/{fileName}";
}
