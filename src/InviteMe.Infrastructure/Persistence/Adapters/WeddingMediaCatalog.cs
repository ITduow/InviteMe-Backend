using InviteMe.Application.Features.Weddings.Setup;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class WeddingMediaCatalog(InviteMeDbContext db,
    InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IWeddingMediaCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<bool> ContainsAsync(Guid weddingId, string storageKey, CancellationToken ct)
    {
        var json = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => x.MediaCatalogJson).SingleOrDefaultAsync(ct);
        return Read(json).Any(x => x.StorageKey == storageKey && x.MediaType == "IMAGE");
    }

    public async Task<bool> EnsureTrackedAsync(Guid weddingId, StoredWeddingImage image, CancellationToken ct)
    {
        // The caller holds the wedding lock and transaction so a concurrent media deletion
        // cannot pass its reference check while this legacy media reference is repaired.
        var settings = await db.WeddingSettings.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if (settings is null) return false;

        var items = Read(settings.MediaCatalogJson);
        if (items.Any(x => x.StorageKey == image.Key && x.MediaType == "IMAGE")) return true;

        items.Insert(0, new MediaItem(Guid.NewGuid(), image.PublicUrl, image.Key, "IMAGE", DateTimeOffset.UtcNow));
        settings.SetMediaCatalogJson(JsonSerializer.Serialize(items, Json));
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<UploadedWeddingMedia> AddAsync(Guid weddingId, StoredWeddingImage image, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PlanningPersistence.LockWedding(db, weddingId, ct);
        var settings = await db.WeddingSettings.FromSqlInterpolated($"SELECT * FROM inviteme.wedding_settings WHERE wedding_id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (settings is null) throw new InvalidOperationException("Wedding settings are missing for media catalog update.");
        var items = Read(settings.MediaCatalogJson);
        var existing = items.FirstOrDefault(x => x.StorageKey == image.Key);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return new(existing.Id, existing.Url);
        }
        // Re-check under the wedding_settings row lock so parallel gallery uploads cannot pass the plan limit together.
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.MediaImages, 1, ct);
        var row = new MediaItem(Guid.NewGuid(), image.PublicUrl, image.Key, "IMAGE", DateTimeOffset.UtcNow);
        items.Insert(0, row);
        settings.SetMediaCatalogJson(JsonSerializer.Serialize(items, Json));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(row.Id, row.Url);
    }

    public async Task<IReadOnlyList<UploadedWeddingMedia>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var json = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => x.MediaCatalogJson).SingleOrDefaultAsync(ct);
        return Read(json).Where(x => x.MediaType == "IMAGE").OrderByDescending(x => x.CreatedAt)
            .Take(150).Select(x => new UploadedWeddingMedia(x.Id, x.Url)).ToArray();
    }

    public async Task<WeddingMediaDeleteResult> DeleteAsync(Guid weddingId, Guid mediaId,
        Func<string, CancellationToken, Task> deleteStorage, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PlanningPersistence.LockWedding(db, weddingId, ct);
        var settings = await db.WeddingSettings.FromSqlInterpolated(
                $"SELECT * FROM inviteme.wedding_settings WHERE wedding_id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (settings is null)
        {
            await tx.CommitAsync(ct);
            return new(mediaId, WeddingMediaDeleteStatus.NotFound);
        }

        var items = Read(settings.MediaCatalogJson);
        var item = items.FirstOrDefault(x => x.Id == mediaId && x.MediaType == "IMAGE");
        if (item is null)
        {
            await tx.CommitAsync(ct);
            return new(mediaId, WeddingMediaDeleteStatus.NotFound);
        }

        var weddingCover = await db.Weddings.AsNoTracking().Where(x => x.Id == weddingId)
            .Select(x => x.CoverImageUrl).SingleAsync(ct);
        var referencedDocuments = new[]
        {
            weddingCover, settings.SettingsJson, settings.WebsiteDraftJson, settings.WebsitePublishedJson,
            settings.InvitationDraftDocumentJson, settings.InvitationPublishedSnapshotJson
        };
        var receptionDocuments = await db.Set<InviteMe.Domain.Invitations.ReceptionInvitationDesign>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId).Select(x => new { x.DraftDocumentJson, x.PublishedSnapshotJson }).ToListAsync(ct);
        var printDocuments = await db.Set<InviteMe.Domain.Invitations.ReceptionPrintDesign>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId).Select(x => new { x.DraftJson, x.FinalizedJson }).ToListAsync(ct);
        if (printDocuments.Any(x => ReferencesMedia(x.DraftJson, item.StorageKey) || ReferencesMedia(x.FinalizedJson, item.StorageKey)) ||
            referencedDocuments.Any(value => ReferencesMedia(value, item.StorageKey)) ||
            receptionDocuments.Any(x => ReferencesMedia(x.DraftDocumentJson, item.StorageKey) || ReferencesMedia(x.PublishedSnapshotJson, item.StorageKey)))
        {
            await tx.CommitAsync(ct);
            return new(mediaId, WeddingMediaDeleteStatus.InUse);
        }

        // Keep the wedding row lock through both the reference check and object deletion.
        await deleteStorage(item.StorageKey, ct);
        items.Remove(item);
        settings.SetMediaCatalogJson(JsonSerializer.Serialize(items, Json));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(mediaId, WeddingMediaDeleteStatus.Deleted);
    }

    private static bool ReferencesMedia(string? document, string storageKey) =>
        !string.IsNullOrWhiteSpace(document) && document.Contains(storageKey, StringComparison.OrdinalIgnoreCase);

    private static List<MediaItem> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<MediaItem>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed record MediaItem(Guid Id, string Url, string StorageKey, string MediaType, DateTimeOffset CreatedAt);
}
