using System.Text.Json;
using InviteMe.Application.Features.Weddings.Setup;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class WeddingMediaPersistenceGuard
{
    public static async Task<bool> DocumentMediaExistsAsync(Guid weddingId, JsonElement document,
        IWeddingMediaStorage storage, IWeddingMediaCatalog catalog, CancellationToken ct,
        IReadOnlySet<string>? previouslyAcceptedSources = null)
    {
        foreach (var source in StringValues(document).Distinct(StringComparer.Ordinal))
        {
            if (!storage.TryGetOwnedFileName(weddingId, source, out var fileName)) continue;
            if (previouslyAcceptedSources?.Contains(source) == true || await catalog.ContainsAsync(weddingId, fileName, ct)) continue;

            // Older wedding images may predate MediaCatalogJson. Adopt only a file that still
            // exists under this wedding's storage prefix; never resurrect a deleted object.
            await using var stream = await storage.OpenReadAsync(weddingId, fileName, ct);
            if (stream is null || !await catalog.EnsureTrackedAsync(weddingId, new(fileName, source), ct))
                return false;
        }
        return true;
    }

    public static IReadOnlySet<string> PreviouslyAcceptedSources(Guid weddingId, IEnumerable<string?> documents,
        IWeddingMediaStorage storage)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in documents.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            using var document = JsonDocument.Parse(json!);
            foreach (var source in StringValues(document.RootElement).Distinct(StringComparer.Ordinal))
                if (storage.TryGetOwnedFileName(weddingId, source, out _)) sources.Add(source);
        }
        return sources;
    }

    public static async Task<bool> CoverMediaExistsAsync(Guid weddingId, string? source,
        IWeddingMediaStorage storage, IWeddingMediaCatalog catalog, CancellationToken ct)
    {
        if (!storage.TryGetOwnedFileName(weddingId, source, out var fileName) ||
            await catalog.ContainsAsync(weddingId, fileName, ct)) return true;

        await using var stream = await storage.OpenReadAsync(weddingId, fileName, ct);
        return stream is not null && await catalog.EnsureTrackedAsync(weddingId, new(fileName, source!), ct);
    }

    private static IEnumerable<string> StringValues(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            if (element.GetString() is { } value) yield return value;
            yield break;
        }
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
                foreach (var value in StringValues(property.Value)) yield return value;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var value in StringValues(item)) yield return value;
        }
    }
}
