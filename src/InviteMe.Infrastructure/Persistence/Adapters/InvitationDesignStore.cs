using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class InvitationDesignStore(
    InviteMeDbContext db,
    IWeddingMediaStorage mediaStorage,
    IWeddingMediaCatalog mediaCatalog,
    InviteMe.Application.Ports.Gifts.IBankDirectory banks,
    GuestLinkOptions? linkOptions = null) : IInvitationDesignStore
{
    public async Task<InvitationDesignDto> GetAsync(Guid id, CancellationToken ct)
    {
        if (db.CurrentReceptionId.HasValue) return await GetReceptionAsync(id, ct);
        var weddingRow = await (
            from w in db.Weddings.AsNoTracking()
            join u in db.Users.AsNoTracking() on w.OwnerUserId equals u.Id
            join ws in db.WeddingSettings.AsNoTracking() on w.Id equals ws.WeddingId into wss
            from s in wss.DefaultIfEmpty()
            where w.Id == id
            select new
            {
                w.Title,
                OwnerActive = u.Status == "ACTIVE",
                Settings = s == null ? null : new
                {
                    s.InvitationDesignVersion,
                    s.InvitationDraftDocumentJson,
                    s.InvitationDesignStatus,
                    HasPublishedSnapshot = s.InvitationPublishedSnapshotJson != null,
                    s.WebsiteDraftJson,
                    s.WebsitePublishedJson,
                    s.RsvpDeadline
                }
            }).SingleOrDefaultAsync(ct);

        var wordingVersion = await WordingVersion(id, ct);
        var firstActiveReception = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == id && r.Status == WeddingReceptionStatus.ACTIVE)
            .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .FirstOrDefaultAsync(ct);

        var bindingContext = BuildOwnerBindingContext(
            weddingRow?.Title,
            weddingRow?.Settings?.WebsiteDraftJson ?? weddingRow?.Settings?.WebsitePublishedJson,
            weddingRow?.Settings?.RsvpDeadline,
            firstActiveReception,
            wordingPresets: null,
            party: null,
            invitationToken: null);

        if (weddingRow?.Settings is not { } row)
        {
            return new(
                0,
                null,
                WordingVersion: wordingVersion,
                Warnings: [],
                EffectivePublished: false,
                DesignMode: ReceptionInvitationDesign.ModeShared,
                LatestSharedVersion: 0,
                BindingContext: bindingContext);
        }

        var effectivePublished = weddingRow.OwnerActive &&
            row.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
            row.HasPublishedSnapshot;
        JsonElement? document = row.InvitationDraftDocumentJson is null
            ? null
            : JsonSerializer.Deserialize<JsonElement>(row.InvitationDraftDocumentJson);

        return new(
            row.InvitationDesignVersion,
            document,
            row.InvitationDesignStatus.ToString(),
            await PublicationJson.InvitationChanged(db, id, ct),
            wordingVersion,
            document is { } doc && InvitationDesignHandler.UsesTemporaryMedia(doc)
                ? ["Thiết kế có ảnh tạm từ Studio dev. Tải lại ảnh vào thư viện wedding trước khi publish."]
                : [],
            document is { } musicDocument ? await InvitationMusicPersistence.Resolve(db, musicDocument, ct) : null,
            EffectivePublished: effectivePublished,
            DesignMode: ReceptionInvitationDesign.ModeShared,
            LatestSharedVersion: row.InvitationDesignVersion,
            BindingContext: bindingContext);
    }

    public async Task<WeddingInvitationDesignOverviewDto> GetOverviewAsync(Guid id, CancellationToken ct)
    {
        var weddingState = await (
            from w in db.Weddings.AsNoTracking()
            join owner in db.Users.AsNoTracking() on w.OwnerUserId equals owner.Id
            join ws in db.WeddingSettings.AsNoTracking() on w.Id equals ws.WeddingId into wss
            from s in wss.DefaultIfEmpty()
            where w.Id == id
            select new
            {
                OwnerActive = owner.Status == "ACTIVE",
                SharedVersion = s == null ? 0 : s.InvitationDesignVersion,
                SharedStatus = s == null ? InvitationPublicationStatus.DRAFT : s.InvitationDesignStatus,
                SharedPublishedSnapshotJson = s == null ? null : s.InvitationPublishedSnapshotJson
            }).SingleOrDefaultAsync(ct);

        if (weddingState is null)
            return new WeddingInvitationDesignOverviewDto(0, "DRAFT", false, []);

        var hasUnpublishedSharedChanges = await PublicationJson.InvitationChanged(db, id, ct);
        var receptions = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == id && r.Status != WeddingReceptionStatus.DELETING)
            .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);
        var recDesigns = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
            .Where(d => d.WeddingId == id)
            .ToDictionaryAsync(d => d.ReceptionId, ct);

        var items = receptions.Select(rec =>
        {
            recDesigns.TryGetValue(rec.Id, out var design);
            var mode = design?.DesignMode ?? ReceptionInvitationDesign.ModeShared;
            var effectiveSnapshot = EffectiveReceptionSnapshotJson(
                mode,
                design?.Status,
                design?.PublishedSnapshotJson,
                design?.SharedPublishedSnapshotJson,
                design?.PinnedSharedVersion,
                weddingState.SharedStatus == InvitationPublicationStatus.PUBLISHED
                    ? weddingState.SharedPublishedSnapshotJson
                    : null);
            var effectiveVersion = mode == ReceptionInvitationDesign.ModeShared
                ? (design?.PinnedSharedVersion ?? (weddingState.SharedStatus == InvitationPublicationStatus.PUBLISHED && weddingState.SharedPublishedSnapshotJson is not null
                    ? weddingState.SharedVersion
                    : null))
                : design?.PinnedSharedVersion;

            return new ReceptionDesignStatusDto(
                ReceptionId: rec.Id,
                Name: rec.Name,
                InvitationTitle: rec.EffectiveInvitationTitle,
                StartsAt: rec.StartsAt,
                VenueName: rec.VenueName,
                DesignMode: mode,
                EffectivePublished: weddingState.OwnerActive && !string.IsNullOrWhiteSpace(effectiveSnapshot),
                HasSavedCustomDraft: design?.DraftDocumentJson is not null,
                PinnedSharedVersion: effectiveVersion,
                LatestSharedVersion: weddingState.SharedVersion,
                ReadyForPublish: rec.IsLegacy || (rec.StartsAt.HasValue && !string.IsNullOrWhiteSpace(rec.VenueName)));
        }).ToArray();

        return new WeddingInvitationDesignOverviewDto(
            weddingState.SharedVersion,
            weddingState.SharedStatus.ToString(),
            hasUnpublishedSharedChanges,
            items);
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

        var previousSnapshotJson = settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
            ? settings.InvitationPublishedSnapshotJson
            : null;
        var previousVersion = previousSnapshotJson is not null ? (int?)settings.InvitationDesignVersion : null;

        var changed = settings.InvitationDesignStatus != InvitationPublicationStatus.PUBLISHED ||
                      await PublicationJson.InvitationChanged(db, id, ct);
        if (!changed && input.TargetReceptionIds is null)
        {
            await tx.CommitAsync(ct);
            return await GetAsync(id, ct);
        }

        string newSnapshotJson;
        if (changed)
        {
            var snapshot = new JsonObject
            {
                ["document"] = JsonNode.Parse(settings.InvitationDraftDocumentJson),
                ["wording"] = JsonSerializer.SerializeToNode(presets),
                ["music"] = JsonSerializer.SerializeToNode(music, PublicationJson.Web)
            };
            newSnapshotJson = snapshot.ToJsonString();
            settings.PublishInvitation(newSnapshotJson);
        }
        else
        {
            newSnapshotJson = settings.InvitationPublishedSnapshotJson!;
        }

        var newSharedVersion = settings.InvitationDesignVersion;
        await ApplySharedPublishToReceptionsAsync(
            id,
            newSnapshotJson,
            newSharedVersion,
            previousSnapshotJson,
            previousVersion,
            input.TargetReceptionIds,
            ct);

        db.AuditLogs.Add(AuditLog.ForEntity(id, "invitation_design", id, "INVITATION_PUBLISHED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task ApplySharedPublishToReceptionsAsync(
        Guid weddingId,
        string newSnapshotJson,
        int newSharedVersion,
        string? previousSnapshotJson,
        int? previousVersion,
        IReadOnlyList<Guid>? targetReceptionIds,
        CancellationToken ct)
    {
        var activeReceptionIds = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status != WeddingReceptionStatus.DELETING)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (activeReceptionIds.Count == 0) return;

        HashSet<Guid>? selectedSet = null;
        if (targetReceptionIds is not null)
        {
            selectedSet = targetReceptionIds.Distinct().ToHashSet();
            if (selectedSet.Any(rid => !activeReceptionIds.Contains(rid)))
                throw Rule("RECEPTION_NOT_FOUND", "Một hoặc nhiều buổi tiệc được chọn không thuộc đám cưới này.");
        }

        var existingDesigns = await db.Set<ReceptionInvitationDesign>()
            .Where(d => d.WeddingId == weddingId && activeReceptionIds.Contains(d.ReceptionId))
            .ToDictionaryAsync(d => d.ReceptionId, ct);

        foreach (var recId in activeReceptionIds)
        {
            existingDesigns.TryGetValue(recId, out var recDesign);
            var mode = recDesign?.DesignMode ?? ReceptionInvitationDesign.ModeShared;
            if (mode != ReceptionInvitationDesign.ModeShared) continue;

            var receiveNewVersion = selectedSet is null || selectedSet.Contains(recId);
            if (receiveNewVersion)
            {
                if (recDesign is null)
                {
                    recDesign = new ReceptionInvitationDesign { WeddingId = weddingId, ReceptionId = recId };
                    db.Add(recDesign);
                }
                recDesign.PinSharedSnapshot(newSnapshotJson, newSharedVersion);
            }
            else
            {
                // Preserve unselected SHARED reception on its prior version (or keep unpublished if never published).
                if (recDesign is null)
                {
                    recDesign = new ReceptionInvitationDesign { WeddingId = weddingId, ReceptionId = recId };
                    db.Add(recDesign);
                }
                if (recDesign.SharedPublishedSnapshotJson is null && recDesign.PinnedSharedVersion != 0)
                {
                    if (previousSnapshotJson is not null)
                        recDesign.PinSharedSnapshot(previousSnapshotJson, previousVersion);
                    else
                        recDesign.SwitchToShared(null, 0); // PinnedSharedVersion = 0 via helper below
                }
            }
        }

        // Ensure excluded initial-publish rows explicitly record PinnedSharedVersion = 0 when previousSnapshotJson is null.
        if (selectedSet is not null && previousSnapshotJson is null)
        {
            foreach (var entry in db.ChangeTracker.Entries<ReceptionInvitationDesign>())
            {
                var row = entry.Entity;
                if (row.WeddingId == weddingId &&
                    row.DesignMode == ReceptionInvitationDesign.ModeShared &&
                    !selectedSet.Contains(row.ReceptionId) &&
                    row.SharedPublishedSnapshotJson is null)
                {
                    entry.Property(nameof(ReceptionInvitationDesign.PinnedSharedVersion)).CurrentValue = 0;
                }
            }
        }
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

        var sharedReceptionDesigns = await db.Set<ReceptionInvitationDesign>()
            .Where(d => d.WeddingId == id && d.DesignMode == ReceptionInvitationDesign.ModeShared)
            .ToListAsync(ct);
        foreach (var d in sharedReceptionDesigns)
            d.PinSharedSnapshot(null, null);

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
        var weddingSnapshot = await db.WeddingSettings.AsNoTracking()
            .Where(x => x.WeddingId == id && x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
            .Select(x => x.InvitationPublishedSnapshotJson)
            .SingleOrDefaultAsync(ct);

        if (db.CurrentReceptionId.HasValue)
        {
            var recDesign = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                .Where(x => x.WeddingId == id && x.ReceptionId == db.CurrentReceptionId)
                .Select(x => new { x.DesignMode, x.Status, x.PublishedSnapshotJson, x.SharedPublishedSnapshotJson, x.PinnedSharedVersion })
                .SingleOrDefaultAsync(ct);
            return !string.IsNullOrWhiteSpace(EffectiveReceptionSnapshotJson(
                recDesign?.DesignMode,
                recDesign?.Status,
                recDesign?.PublishedSnapshotJson,
                recDesign?.SharedPublishedSnapshotJson,
                recDesign?.PinnedSharedVersion,
                weddingSnapshot));
        }

        if (!string.IsNullOrWhiteSpace(weddingSnapshot))
            return true;

        return await (from r in db.Set<WeddingReception>().AsNoTracking()
                      join d in db.Set<ReceptionInvitationDesign>().AsNoTracking() on r.Id equals d.ReceptionId
                      where r.WeddingId == id && d.WeddingId == id &&
                            r.Status == WeddingReceptionStatus.ACTIVE &&
                            ((d.Status == InvitationPublicationStatus.PUBLISHED && d.PublishedSnapshotJson != null) ||
                             d.SharedPublishedSnapshotJson != null)
                      select d.ReceptionId).AnyAsync(ct);
    }

    public async Task<PublicInvitationDto?> FindPublicAsync(string token, CancellationToken ct)
    {
        if (await PublicTokenPersistence.Retired(db, token, ct)) return null;
        if (await FindReceptionPublicAsync(token, ct) is { } scoped) return scoped;

        var frontendBase = (linkOptions?.FrontendUrl ?? "http://localhost:3000").TrimEnd('/');
        var rsvpUrl = $"{frontendBase}/invite/{token}/rsvp";

        // Support unified wedding-level Party.InvitationToken:
        var wgRow = await (from wg in db.Set<Party>().AsNoTracking()
            join wedding in db.Weddings on wg.WeddingId equals wedding.Id
            join owner in db.Users on wedding.OwnerUserId equals owner.Id
            join settings in db.WeddingSettings on wedding.Id equals settings.WeddingId
            where wg.InvitationToken == token && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
            select new
            {
                wg.Id,
                wg.WeddingId,
                wg.RecipientName,
                wg.Honorific,
                wedding.Title,
                settings.WebsitePublishedJson,
                settings.WebsiteDraftJson,
                settings.RsvpDeadline,
                settings.MainEventAt,
                settings.VenueName,
                settings.VenueAddress,
                settings.Timezone,
                settings.InvitationDesignStatus,
                settings.InvitationPublishedSnapshotJson
            }).SingleOrDefaultAsync(ct);

        if (wgRow is not null)
        {
            string? snapshotJson = wgRow.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                ? wgRow.InvitationPublishedSnapshotJson
                : null;
            WeddingReception? primaryRec = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(pg, "ReceptionId") equals r.Id
                where pg.PartyId == wgRow.Id && pg.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
                orderby r.StartsAt == null, r.StartsAt, r.CreatedAt, r.Id
                select r).FirstOrDefaultAsync(ct);

            if (snapshotJson is null && primaryRec is not null)
            {
                var inv = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.WeddingId == wgRow.WeddingId && x.ReceptionId == primaryRec.Id, ct);
                snapshotJson = EffectiveReceptionSnapshotJson(
                    inv?.DesignMode,
                    inv?.Status,
                    inv?.PublishedSnapshotJson,
                    inv?.SharedPublishedSnapshotJson,
                    inv?.PinnedSharedVersion,
                    null);
            }
            if (snapshotJson is not null)
            {
                var wgSnapshot = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
                var wgPresets = wgSnapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
                var wgWording = InvitationWording.Render(wgPresets, new(wgRow.Id, wgRow.RecipientName, wgRow.Honorific));
                var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(
                    wgRow.Title, wgRow.WebsitePublishedJson ?? wgRow.WebsiteDraftJson);
                var ctx = new InvitationBindingContext(
                    IsIllustrativeSample: false,
                    BrideName: bride,
                    GroomName: groom,
                    CoupleNames: couple,
                    ReceptionId: primaryRec?.Id,
                    ReceptionName: primaryRec?.Name,
                    InvitationTitle: primaryRec?.EffectiveInvitationTitle,
                    StartsAt: primaryRec?.StartsAt ?? wgRow.MainEventAt,
                    WelcomeAt: primaryRec?.WelcomeAt,
                    Timezone: primaryRec?.Timezone ?? wgRow.Timezone ?? "Asia/Ho_Chi_Minh",
                    VenueName: primaryRec?.VenueName ?? wgRow.VenueName,
                    VenueAddress: primaryRec?.VenueAddress ?? wgRow.VenueAddress,
                    MapUrl: primaryRec?.MapUrl,
                    RsvpDeadline: primaryRec?.RsvpDeadline ?? wgRow.RsvpDeadline,
                    Honorific: wgRow.Honorific,
                    RecipientName: wgRow.RecipientName,
                    RecipientLabel: wgWording.RecipientLabel,
                    WordingContent: wgWording.Content,
                    RsvpUrl: rsvpUrl);
                var resolvedDoc = InvitationDynamicResolver.ResolveDocument(wgSnapshot.GetProperty("document"), ctx);
                return new(resolvedDoc, wgWording.Content,
                    Music: InvitationMusicPersistence.Published(wgSnapshot),
                    RecipientLabel: wgWording.RecipientLabel,
                    BindingContext: ctx);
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
                select new
                {
                    wg.Id,
                    wg.WeddingId,
                    wg.RecipientName,
                    wg.Honorific,
                    wedding.Title,
                    settings.WebsitePublishedJson,
                    settings.WebsiteDraftJson,
                    settings.RsvpDeadline,
                    settings.InvitationDesignStatus,
                    settings.InvitationPublishedSnapshotJson
                }).FirstOrDefaultAsync(ct);

            if (legacyHeader is not null)
            {
                var primaryRec = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(pg, "ReceptionId") equals r.Id
                    where linkedInvIds.Contains(pg.Id) && pg.ArchivedAt == null && pg.Party!.ArchivedAt == null &&
                        r.Status == WeddingReceptionStatus.ACTIVE
                    orderby r.StartsAt == null, r.StartsAt, r.CreatedAt, r.Id
                    select r).FirstOrDefaultAsync(ct);

                string? legacySnapshotJson = legacyHeader.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                    ? legacyHeader.InvitationPublishedSnapshotJson
                    : null;
                if (legacySnapshotJson is null && primaryRec is not null)
                {
                    var inv = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                        .SingleOrDefaultAsync(x => x.WeddingId == legacyHeader.WeddingId && x.ReceptionId == primaryRec.Id, ct);
                    legacySnapshotJson = EffectiveReceptionSnapshotJson(
                        inv?.DesignMode,
                        inv?.Status,
                        inv?.PublishedSnapshotJson,
                        inv?.SharedPublishedSnapshotJson,
                        inv?.PinnedSharedVersion,
                        null);
                }
                if (legacySnapshotJson is not null)
                {
                    var legacySnapshot = JsonSerializer.Deserialize<JsonElement>(legacySnapshotJson);
                    var legacyPresets = legacySnapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
                    var legacyWording = InvitationWording.Render(legacyPresets, new(legacyLinks[0].OriginalPartyId, legacyHeader.RecipientName, legacyHeader.Honorific));
                    var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(
                        legacyHeader.Title, legacyHeader.WebsitePublishedJson ?? legacyHeader.WebsiteDraftJson);
                    var ctx = new InvitationBindingContext(
                        IsIllustrativeSample: false,
                        BrideName: bride,
                        GroomName: groom,
                        CoupleNames: couple,
                        ReceptionId: primaryRec?.Id,
                        ReceptionName: primaryRec?.Name,
                        InvitationTitle: primaryRec?.EffectiveInvitationTitle,
                        StartsAt: primaryRec?.StartsAt,
                        WelcomeAt: primaryRec?.WelcomeAt,
                        Timezone: primaryRec?.Timezone ?? "Asia/Ho_Chi_Minh",
                        VenueName: primaryRec?.VenueName,
                        VenueAddress: primaryRec?.VenueAddress,
                        MapUrl: primaryRec?.MapUrl,
                        RsvpDeadline: primaryRec?.RsvpDeadline ?? legacyHeader.RsvpDeadline,
                        Honorific: legacyHeader.Honorific,
                        RecipientName: legacyHeader.RecipientName,
                        RecipientLabel: legacyWording.RecipientLabel,
                        WordingContent: legacyWording.Content,
                        RsvpUrl: rsvpUrl);
                    var resolvedDoc = InvitationDynamicResolver.ResolveDocument(legacySnapshot.GetProperty("document"), ctx);
                    return new(resolvedDoc, legacyWording.Content,
                        Music: InvitationMusicPersistence.Published(legacySnapshot),
                        RecipientLabel: legacyWording.RecipientLabel,
                        BindingContext: ctx);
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
            select new
            {
                guest.Id,
                wg.RecipientName,
                wg.Honorific,
                wedding.Title,
                settings.WebsitePublishedJson,
                settings.WebsiteDraftJson,
                settings.MainEventAt,
                settings.VenueName,
                settings.VenueAddress,
                settings.Timezone,
                settings.RsvpDeadline,
                settings.InvitationPublishedSnapshotJson
            }).SingleOrDefaultAsync(ct);

        if (row?.InvitationPublishedSnapshotJson is null) return null;
        var snapshot = JsonSerializer.Deserialize<JsonElement>(row.InvitationPublishedSnapshotJson);
        var presets = snapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!;
        var wording = InvitationWording.Render(presets, new(row.Id, row.RecipientName, row.Honorific));
        var (legacyGroom, legacyBride, legacyCouple) = InvitationDynamicResolver.ExtractCoupleNames(
            row.Title, row.WebsitePublishedJson ?? row.WebsiteDraftJson);
        var legacyCtx = new InvitationBindingContext(
            IsIllustrativeSample: false,
            BrideName: legacyBride,
            GroomName: legacyGroom,
            CoupleNames: legacyCouple,
            StartsAt: row.MainEventAt,
            Timezone: string.IsNullOrWhiteSpace(row.Timezone) ? "Asia/Ho_Chi_Minh" : row.Timezone,
            VenueName: row.VenueName,
            VenueAddress: row.VenueAddress,
            RsvpDeadline: row.RsvpDeadline,
            Honorific: row.Honorific,
            RecipientName: row.RecipientName,
            RecipientLabel: wording.RecipientLabel,
            WordingContent: wording.Content,
            RsvpUrl: rsvpUrl);
        return new(
            InvitationDynamicResolver.ResolveDocument(snapshot.GetProperty("document"), legacyCtx),
            wording.Content,
            Music: InvitationMusicPersistence.Published(snapshot),
            RecipientLabel: wording.RecipientLabel,
            BindingContext: legacyCtx);
    }
}
