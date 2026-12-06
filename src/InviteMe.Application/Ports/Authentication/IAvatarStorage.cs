namespace InviteMe.Application.Ports.Authentication;

public sealed record StoredAvatar(string Key, string PublicUrl);

/// <summary>
/// Persists and serves uploaded user profile avatar images.
/// </summary>
public interface IAvatarStorage
{
    Task<StoredAvatar> SaveAsync(Guid userId, Stream content, string extension, CancellationToken ct);
    Task<Stream?> OpenReadAsync(Guid userId, string fileName, CancellationToken ct);
    Task DeleteAsync(Guid userId, string fileName, CancellationToken ct);
    bool TryGetOwnedFileName(Guid userId, string? reference, out string fileName);
}
