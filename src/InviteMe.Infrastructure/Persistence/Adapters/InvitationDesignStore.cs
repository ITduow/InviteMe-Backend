using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class InvitationDesignStore(InviteMeDbContext db, IWeddingMediaStorage mediaStorage, IWeddingMediaCatalog mediaCatalog, InviteMe.Application.Ports.Gifts.IBankDirectory banks) : IInvitationDesignStore
{
    public async Task<InvitationDesignDto> GetAsync(Guid id, CancellationToken ct)
    {
        if (db.CurrentReceptionId.HasValue) return await GetReceptionAsync(id, ct);
        var row = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == id)
            .Select(x => new
            {
                x.InvitationDesignVersion,
                x.InvitationDraftDocumentJson,
                x.InvitationDesignStatus,
                HasPublishedSnapshot = x.InvitationPublishedSnapshotJson != null
            }).SingleOrDefaultAsync(ct);
        var ownerActive = await (
            from w in db.Weddings.AsNoTracking()
            join u in db.Users.AsNoTracking() on w.OwnerUserId equals u.Id
            where w.Id == id && u.Status == "ACTIVE"
            select u.Id).AnyAsync(ct);
        var wordingVersion = await WordingVersion(id, ct);
        if (row is null) return new(0, null, WordingVersion: wordingVersion, Warnings: [], EffectivePublished: false);
        var effectivePublished = ownerActive &&
            row.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
            row.HasPublishedSnapshot;
        JsonElement? document = row.InvitationDraftDocumentJson is null ? null : JsonSerializer.Deserialize<JsonElement>(row.InvitationDraftDocumentJson);
        return new(row.InvitationDesignVersion, document, row.InvitationDesignStatus.ToString(),
            await PublicationJson.InvitationChanged(db, id, ct), wordingVersion,
            document is { } doc && InvitationDesignHandler.UsesTemporaryMedia(doc)
                ? ["Thiết kế có ảnh tạm từ Studio dev. Tải lại ảnh vào thư viện wedding trước khi publish."] : [],
            document is { } musicDocument ? await InvitationMusicPersistence.Resolve(db, musicDocument, ct) : null,
            EffectivePublished: effectivePublished);
    }
    public async Task<InvitationDesignDto> SaveAsync(Guid id, SaveInvitationDesign input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (db.CurrentReceptionId.HasValue)
        {
            await SaveReceptionAsync(id, input, ct);
            await tx.CommitAsync(ct);
            return await GetAsync(id, ct);
        }
        if (!await WeddingMediaPersistenceGuard.DocumentMediaExistsAsync(id, input.Document, mediaStorage, mediaCatalog, ct))
            throw Rule("INVITATION_MEDIA_MISSING", "A wedding image was removed while this invitation was being saved. Choose another image and retry.");
        var settings = await db.WeddingSettings.SingleOrDefaultAsync(x => x.WeddingId == id, ct);
        if (settings is null) { settings = WeddingSettings.Create(id); db.Add(settings); }
        Version(settings.InvitationDesignVersion, input.ExpectedVersion);
        await InvitationMusicPersistence.Resolve(db, input.Document, ct, lockTrack: true,
            retainedTrack: InvitationMusicPersistence.TrackId(settings.InvitationDraftDocumentJson));
        await ValidateGiftAsync(id, input.Document, ct);
        settings.SaveInvitationDraft(input.Document.GetRawText());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }
    private async Task<int> WordingVersion(Guid id, CancellationToken ct) =>
        db.CurrentReceptionId.HasValue ? (await ReceptionInvitationPersistence.Find(db, id, ct))?.WordingVersion ?? 0 :
        await db.Set<InvitationWordingSettings>().AsNoTracking().Where(x => x.WeddingId == id)
            .Select(x => (int?)x.Version).SingleOrDefaultAsync(ct) ?? 0;
    public async Task<InvitationDesignDto> PublishAsync(Guid id, PublishInvitationDesign input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (db.CurrentReceptionId.HasValue)
        {
            await PublishReceptionAsync(id, input, actorId, ct);
            await tx.CommitAsync(ct);
            return await GetAsync(id, ct);
        }
        var settings = await db.WeddingSettings.SingleOrDefaultAsync(x => x.WeddingId == id, ct);
        Version(settings?.InvitationDesignVersion ?? 0, input.ExpectedVersion);
        var wording = await db.Set<InvitationWordingSettings>().AsNoTracking().Where(x => x.WeddingId == id)
            .Select(x => new { x.PresetsJson, x.Version }).SingleOrDefaultAsync(ct);
        Version(wording?.Version ?? 0, input.ExpectedWordingVersion);
        if (settings?.InvitationDraftDocumentJson is null ||
            !InvitationDesignHandler.ValidDocument(JsonSerializer.Deserialize<JsonElement>(settings.InvitationDraftDocumentJson)))
            throw Rule("INVITATION_DRAFT_REQUIRED", "Save a valid invitation before publishing.");
        await ValidateGiftAsync(id, JsonSerializer.Deserialize<JsonElement>(settings.InvitationDraftDocumentJson), ct);
        var presets = wording is null ? InvitationWording.Defaults() : JsonSerializer.Deserialize<WordingPreset[]>(wording.PresetsJson)!;
        if (InvitationWording.ConfigurationError(presets.Cast<WordingPreset?>().ToArray()) is { } error)
            throw Rule("INVITATION_WORDING_INVALID", error);
        var music = await InvitationMusicPersistence.Resolve(db, JsonSerializer.Deserialize<JsonElement>(settings.InvitationDraftDocumentJson),
            ct, lockTrack: true, retainedTrack: InvitationMusicPersistence.PublishedTrackId(settings.InvitationPublishedSnapshotJson));
        if (settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
            !await PublicationJson.InvitationChanged(db, id, ct))
        { await tx.CommitAsync(ct); return await GetAsync(id, ct); }
        var snapshot = new JsonObject
        {
            ["document"] = JsonNode.Parse(settings.InvitationDraftDocumentJson),
            ["wording"] = JsonSerializer.SerializeToNode(presets),
            ["music"] = JsonSerializer.SerializeToNode(music, PublicationJson.Web)
        };
        settings.PublishInvitation(snapshot.ToJsonString());
        db.AuditLogs.Add(AuditLog.ForEntity(id, "invitation_design", id, "INVITATION_PUBLISHED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }
    public async Task<InvitationDesignDto> UnpublishAsync(Guid id, UnpublishInvitationDesign input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (db.CurrentReceptionId.HasValue)
        {
            await UnpublishReceptionAsync(id, input, actorId, ct);
            await tx.CommitAsync(ct);
            return await GetAsync(id, ct);
        }
        var settings = await db.WeddingSettings.SingleOrDefaultAsync(x => x.WeddingId == id, ct);
        Version(settings?.InvitationDesignVersion ?? 0, input.ExpectedVersion);
        if (settings is null || settings.InvitationDesignStatus != InvitationPublicationStatus.PUBLISHED)
            throw Rule("INVITATION_NOT_PUBLISHED", "Thiệp hiện chưa được xuất bản.");
        settings.UnpublishInvitation();
        db.AuditLogs.Add(AuditLog.ForEntity(id, "invitation_design", id, "INVITATION_UNPUBLISHED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }
    private async Task ValidateGiftAsync(Guid weddingId, JsonElement document, CancellationToken ct)
    {
        if (InvitationGiftSettings.ConfigurationError(document) is { } error)
            throw Rule("INVITATION_GIFT_CONFIGURATION_REQUIRED", error);
        if (!InvitationGiftSettings.HasWidget(document)) return;
        var config = InvitationGiftSettings.Read(document);
        if (config is { Mode: "MANUAL" })
        {
            var directory = await banks.GetAsync(ct);
            if (config.Recipients.Any(r => r.Enabled && !directory.Any(bank => bank.Bin == r.BankBin)))
                throw Rule("INVITATION_GIFT_BANK_INVALID", "Ngân hàng đã chọn không có trong danh sách VietQR hiện tại. Vui lòng chọn lại ngân hàng.");
            return;
        }
        if (config is not { Mode: "LINKED" } gift) return;
        var ids = gift.Recipients.Where(r => r.Enabled).Select(r => r.AccountId!.Value).ToArray();
        var count = await db.Set<InviteMe.Domain.Gifts.GiftBankAccount>().CountAsync(a => a.WeddingId == weddingId && ids.Contains(a.Id) && a.BankHubAccountXid != null, ct);
        if (count != ids.Length) throw Rule("INVITATION_GIFT_ACCOUNT_NOT_LINKED", "Tài khoản nhận mừng phải thuộc đám cưới này và đã liên kết ngân hàng thành công. Vui lòng liên kết hoặc chọn QR có sẵn.");
    }

    public async Task<bool> IsPublishedAsync(Guid id, CancellationToken ct)
    {
        if (db.CurrentReceptionId.HasValue)
        {
            return await db.Set<ReceptionInvitationDesign>().AsNoTracking().AnyAsync(x =>
                x.WeddingId == id && x.ReceptionId == db.CurrentReceptionId &&
                x.Status == InvitationPublicationStatus.PUBLISHED && x.PublishedSnapshotJson != null, ct)
                || await db.WeddingSettings.AsNoTracking().AnyAsync(x =>
                    x.WeddingId == id && x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
                    x.InvitationPublishedSnapshotJson != null, ct);
        }

        if (await db.WeddingSettings.AsNoTracking().AnyAsync(x =>
            x.WeddingId == id && x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
            x.InvitationPublishedSnapshotJson != null, ct))
            return true;

        return await (from r in db.Set<WeddingReception>().AsNoTracking()
                      join d in db.Set<ReceptionInvitationDesign>().AsNoTracking() on r.Id equals d.ReceptionId
                      where r.WeddingId == id && d.WeddingId == id &&
                            r.Status == WeddingReceptionStatus.ACTIVE &&
                            d.Status == InvitationPublicationStatus.PUBLISHED &&
                            d.PublishedSnapshotJson != null
                      select d.ReceptionId).AnyAsync(ct);
    }
    public async Task<PublicInvitationDto?> FindPublicAsync(string token, CancellationToken ct)
    {
        if (await PublicTokenPersistence.Retired(db, token, ct)) return null;
        if (await FindReceptionPublicAsync(token, ct) is { } scoped) return scoped;
        // Support unified wedding-level Party.InvitationToken:
        var wgRow = await (from wg in db.Set<Party>().AsNoTracking()
            join wedding in db.Weddings on wg.WeddingId equals wedding.Id
            join owner in db.Users on wedding.OwnerUserId equals owner.Id
            join settings in db.WeddingSettings on wedding.Id equals settings.WeddingId
            where wg.InvitationToken == token && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
            select new { wg.Id, wg.WeddingId, wg.RecipientName, wg.Honorific, settings.InvitationDesignStatus, settings.InvitationPublishedSnapshotJson }).SingleOrDefaultAsync(ct);
        if (wgRow is not null)
        {
            string? snapshotJson = wgRow.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                ? wgRow.InvitationPublishedSnapshotJson
                : null;
            if (snapshotJson is null)
            {
                snapshotJson = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    join r in db.Set<WeddingReception>() on EF.Property<Guid?>(pg, "ReceptionId") equals r.Id
                    join inv in db.Set<ReceptionInvitationDesign>() on r.Id equals inv.ReceptionId
                    where pg.PartyId == wgRow.Id && pg.ArchivedAt == null &&
                        r.Status == WeddingReceptionStatus.ACTIVE && inv.Status == InvitationPublicationStatus.PUBLISHED
                    orderby r.StartsAt == null, r.StartsAt, r.CreatedAt, r.Id
                    select inv.PublishedSnapshotJson).FirstOrDefaultAsync(ct);
            }
            if (snapshotJson is not null)
            {
                var wgSnapshot = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
                var wgPresets = wgSnapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
                var wgWording = InvitationWording.Render(wgPresets, new(wgRow.Id, wgRow.RecipientName, wgRow.Honorific));
                return new(wgSnapshot.GetProperty("document").Clone(), wgWording.Content,
                    Music: InvitationMusicPersistence.Published(wgSnapshot), RecipientLabel: wgWording.RecipientLabel);
            }
        }
        var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct);
        if (legacyLinks.Count > 0)
        {
            var linkedInvIds = legacyLinks.Select(l => l.ReceptionInvitationId).ToArray();
            var legacyHeader = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                join wg in db.Set<Party>().AsNoTracking() on pg.PartyId equals wg.Id
                join wedding in db.Weddings on pg.WeddingId equals wedding.Id
                join owner in db.Users on wedding.OwnerUserId equals owner.Id
                join settings in db.WeddingSettings on wedding.Id equals settings.WeddingId
                where linkedInvIds.Contains(pg.Id) && pg.ArchivedAt == null && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                    (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
                orderby pg.PartyId == legacyLinks[0].OriginalPartyId ? 0 : 1, pg.Id
                select new { wg.Id, wg.WeddingId, wg.RecipientName, wg.Honorific, settings.InvitationDesignStatus, settings.InvitationPublishedSnapshotJson }).FirstOrDefaultAsync(ct);
            if (legacyHeader is not null)
            {
                string? legacySnapshotJson = legacyHeader.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                    ? legacyHeader.InvitationPublishedSnapshotJson
                    : null;
                if (legacySnapshotJson is null)
                {
                    legacySnapshotJson = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                        join r in db.Set<WeddingReception>() on EF.Property<Guid?>(pg, "ReceptionId") equals r.Id
                        join inv in db.Set<ReceptionInvitationDesign>() on r.Id equals inv.ReceptionId
                        where linkedInvIds.Contains(pg.Id) && pg.ArchivedAt == null && pg.Party!.ArchivedAt == null &&
                            r.Status == WeddingReceptionStatus.ACTIVE && inv.Status == InvitationPublicationStatus.PUBLISHED
                        orderby r.StartsAt == null, r.StartsAt, r.CreatedAt, r.Id
                        select inv.PublishedSnapshotJson).FirstOrDefaultAsync(ct);
                }
                if (legacySnapshotJson is not null)
                {
                    var legacySnapshot = JsonSerializer.Deserialize<JsonElement>(legacySnapshotJson);
                    var legacyPresets = legacySnapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
                    var legacyWording = InvitationWording.Render(legacyPresets, new(legacyLinks[0].OriginalPartyId, legacyHeader.RecipientName, legacyHeader.Honorific));
                    return new(legacySnapshot.GetProperty("document").Clone(), legacyWording.Content,
                        Music: InvitationMusicPersistence.Published(legacySnapshot), RecipientLabel: legacyWording.RecipientLabel);
                }
            }
            return null;
        }
        // Keep the legacy NULL-reception token path unchanged.
        var row = await (from guest in db.Set<ReceptionInvitation>().AsNoTracking()
            join wg in db.Set<Party>().AsNoTracking() on guest.PartyId equals wg.Id
            join wedding in db.Weddings on guest.WeddingId equals wedding.Id
            join owner in db.Users on wedding.OwnerUserId equals owner.Id
            join settings in db.WeddingSettings on wedding.Id equals settings.WeddingId
            where guest.InvitationToken == token && guest.ArchivedAt == null && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED") &&
                settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
            select new { guest.Id, wg.RecipientName, wg.Honorific, settings.InvitationPublishedSnapshotJson }).SingleOrDefaultAsync(ct);
        if (row?.InvitationPublishedSnapshotJson is null) return null;
        var snapshot = JsonSerializer.Deserialize<JsonElement>(row.InvitationPublishedSnapshotJson);
        var presets = snapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
        var wording = InvitationWording.Render(presets, new(row.Id, row.RecipientName, row.Honorific));
        return new(snapshot.GetProperty("document").Clone(), wording.Content, Music: InvitationMusicPersistence.Published(snapshot), RecipientLabel: wording.RecipientLabel);
    }
}
