using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class InvitationDesignStore
{
    internal static string? EffectiveReceptionSnapshotJson(
        string? designMode,
        InvitationPublicationStatus? customStatus,
        string? customPublishedSnapshotJson,
        string? sharedPublishedSnapshotJson,
        int? pinnedSharedVersion,
        string? weddingPublishedSnapshotJson)
    {
        var mode = string.IsNullOrWhiteSpace(designMode)
            ? ReceptionInvitationDesign.ModeShared
            : designMode;
        if (mode == ReceptionInvitationDesign.ModeCustom)
        {
            return customStatus == InvitationPublicationStatus.PUBLISHED && !string.IsNullOrWhiteSpace(customPublishedSnapshotJson)
                ? customPublishedSnapshotJson
                : null;
        }

        if (!string.IsNullOrWhiteSpace(sharedPublishedSnapshotJson))
            return sharedPublishedSnapshotJson;
        if (pinnedSharedVersion == 0)
            return null;
        return weddingPublishedSnapshotJson;
    }

    internal static JsonElement? ExtractDocumentFromSnapshot(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return null;
        var parsed = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
        return parsed.TryGetProperty("document", out var doc) ? doc.Clone() : null;
    }

    public async Task<InvitationDesignDto> CopyAsync(Guid id, CopyReceptionInvitation input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (db.CurrentReceptionId is not { } target || target == input.SourceReceptionId)
            throw Rule("INVITATION_COPY_SOURCE_INVALID", "Choose another active reception in this wedding.");
        var sourceReceptionExists = await db.Set<WeddingReception>().AsNoTracking().AnyAsync(r =>
            r.Id == input.SourceReceptionId && r.WeddingId == id && r.Status == WeddingReceptionStatus.ACTIVE, ct);
        if (!sourceReceptionExists)
            throw Missing("INVITATION_COPY_SOURCE_NOT_FOUND");

        var source = await db.Set<ReceptionInvitationDesign>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.WeddingId == id && x.ReceptionId == input.SourceReceptionId, ct);

        string? sourceDocJson = source?.DraftDocumentJson;
        if (sourceDocJson is null && source?.SharedPublishedSnapshotJson is not null)
            sourceDocJson = ExtractDocumentFromSnapshot(source.SharedPublishedSnapshotJson)?.GetRawText();
        if (sourceDocJson is null && source is not { DesignMode: ReceptionInvitationDesign.ModeCustom })
        {
            sourceDocJson = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == id)
                .Select(s => s.InvitationDraftDocumentJson)
                .SingleOrDefaultAsync(ct);
        }
        if (sourceDocJson is null)
            throw Missing("INVITATION_COPY_SOURCE_NOT_FOUND");

        await SaveReceptionAsync(id, new(input.ExpectedVersion, JsonSerializer.Deserialize<JsonElement>(sourceDocJson)), ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<InvitationDesignDto> SetModeAsync(Guid id, SetReceptionDesignMode input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (!db.CurrentReceptionId.HasValue)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Chọn một buổi tiệc trước khi đổi chế độ thiết kế thiệp.");

        var row = await ReceptionInvitationPersistence.GetOrCreate(db, id, ct);
        Version(row.Version, input.ExpectedVersion);

        var settings = await db.WeddingSettings.AsNoTracking()
            .Where(s => s.WeddingId == id)
            .Select(s => new
            {
                s.InvitationDesignVersion,
                s.InvitationDesignStatus,
                s.InvitationDraftDocumentJson,
                s.InvitationPublishedSnapshotJson
            })
            .SingleOrDefaultAsync(ct);

        var weddingPublishedSnapshot = settings is { InvitationDesignStatus: InvitationPublicationStatus.PUBLISHED }
            ? settings.InvitationPublishedSnapshotJson
            : null;
        var weddingPublishedVersion = weddingPublishedSnapshot is not null ? settings?.InvitationDesignVersion : null;
        var reception = await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == row.ReceptionId && r.WeddingId == id, ct);

        if (input.Mode == ReceptionInvitationDesign.ModeShared)
        {
            var hasCustomWork = row.DesignMode == ReceptionInvitationDesign.ModeCustom &&
                (row.DraftDocumentJson is not null || row.PublishedSnapshotJson is not null);
            if (hasCustomWork && !input.ConfirmSwitch)
            {
                throw new ApplicationProblemException(
                    ProblemKind.Conflict,
                    "INVITATION_SWITCH_CONFIRMATION_REQUIRED",
                    "Buổi tiệc này đang có thiết kế riêng. Xác nhận chuyển về dùng mẫu thiệp chung (bản nháp riêng vẫn được giữ lại để bạn có thể bật lại sau).");
            }
            row.SwitchToShared(ReceptionInvitationWidgets.SeedSnapshot(weddingPublishedSnapshot, reception), weddingPublishedVersion);
            db.AuditLogs.Add(AuditLog.ForEntity(id, "reception_invitation", row.ReceptionId, "INVITATION_MODE_SHARED", actorId));
        }
        else
        {
            // Preserve currently live shared snapshot so public links remain active while editing custom draft (S6.2).
            if (row.DesignMode == ReceptionInvitationDesign.ModeShared && row.SharedPublishedSnapshotJson is null && row.PinnedSharedVersion != 0)
            {
                row.PinSharedSnapshot(weddingPublishedSnapshot, weddingPublishedVersion);
            }
            var seedDraft = row.DraftDocumentJson
                ?? ExtractDocumentFromSnapshot(row.SharedPublishedSnapshotJson)?.GetRawText()
                ?? ReceptionInvitationWidgets.SeedDocument(settings?.InvitationDraftDocumentJson
                    ?? ExtractDocumentFromSnapshot(weddingPublishedSnapshot)?.GetRawText(), reception);
            row.SwitchToCustom(seedDraft);
            db.AuditLogs.Add(AuditLog.ForEntity(id, "reception_invitation", row.ReceptionId, "INVITATION_MODE_CUSTOM", actorId));
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task<InvitationDesignDto> GetReceptionAsync(Guid id, CancellationToken ct)
    {
        var recId = db.CurrentReceptionId!.Value;
        var row = await ReceptionInvitationPersistence.Find(db, id, ct);
        var reception = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.WeddingId == id && r.Id == recId, ct);
        var weddingState = await (
            from w in db.Weddings.AsNoTracking()
            join owner in db.Users.AsNoTracking() on w.OwnerUserId equals owner.Id
            join ws in db.WeddingSettings.AsNoTracking() on w.Id equals ws.WeddingId into wss
            from settings in wss.DefaultIfEmpty()
            where w.Id == id
            select new
            {
                w.Title,
                OwnerActive = owner.Status == "ACTIVE",
                SharedVersion = settings == null ? 0 : settings.InvitationDesignVersion,
                SharedStatus = settings == null ? InvitationPublicationStatus.DRAFT : settings.InvitationDesignStatus,
                SharedDraftJson = settings == null ? null : settings.InvitationDraftDocumentJson,
                SharedPublishedSnapshotJson = settings == null ? null : settings.InvitationPublishedSnapshotJson,
                WebsiteJson = settings == null ? null : (settings.WebsiteDraftJson ?? settings.WebsitePublishedJson),
            }).SingleOrDefaultAsync(ct);

        var ownerActive = weddingState?.OwnerActive == true;
        var weddingPublishedSnapshot = weddingState is { SharedStatus: InvitationPublicationStatus.PUBLISHED }
            ? weddingState.SharedPublishedSnapshotJson
            : null;
        var mode = row?.DesignMode ?? ReceptionInvitationDesign.ModeShared;
        var effectiveSnapshot = EffectiveReceptionSnapshotJson(
            mode,
            row?.Status,
            row?.PublishedSnapshotJson,
            row?.SharedPublishedSnapshotJson,
            row?.PinnedSharedVersion,
            weddingPublishedSnapshot);
        var effectivePublished = ownerActive && !string.IsNullOrWhiteSpace(effectiveSnapshot);
        var latestSharedVersion = weddingState?.SharedVersion ?? 0;
        var pinnedVersion = mode == ReceptionInvitationDesign.ModeShared
            ? (row?.PinnedSharedVersion ?? (weddingPublishedSnapshot is not null ? latestSharedVersion : null))
            : row?.PinnedSharedVersion;

        var presets = row is not null ? Presets(row) : InvitationWording.Defaults().ToArray();
        var bindingContext = BuildOwnerBindingContext(
            weddingState?.Title,
            weddingState?.WebsiteJson,
            reception,
            presets,
            party: null,
            invitationToken: null);

        if (mode == ReceptionInvitationDesign.ModeShared)
        {
            var sharedDoc = ExtractDocumentFromSnapshot(effectiveSnapshot)
                ?? (weddingState?.SharedDraftJson is not null
                    ? JsonSerializer.Deserialize<JsonElement>(weddingState.SharedDraftJson)
                    : null);
            var status = (row?.Status ?? InvitationPublicationStatus.DRAFT).ToString();
            var warnings = new List<string>();
            if (sharedDoc is { } sdoc && InvitationDesignHandler.UsesTemporaryMedia(sdoc))
                warnings.Add("Thiết kế có ảnh tạm từ Studio dev. Tải lại ảnh vào thư viện wedding trước khi publish.");
            if (pinnedVersion is > 0 && latestSharedVersion > pinnedVersion && weddingPublishedSnapshot is not null)
                warnings.Add($"Buổi tiệc này đang giữ phiên bản mẫu chung v{pinnedVersion} (đã có phiên bản mới v{latestSharedVersion}).");

            return new(
                row?.Version ?? 0,
                Document: null,
                status,
                HasUnpublishedChanges: false,
                WordingVersion: row?.WordingVersion ?? 0,
                Warnings: warnings,
                Music: sharedDoc is { } musicDoc ? await InvitationMusicPersistence.Resolve(db, musicDoc, ct) : null,
                EffectivePublished: effectivePublished,
                DesignMode: ReceptionInvitationDesign.ModeShared,
                PinnedSharedVersion: pinnedVersion,
                LatestSharedVersion: latestSharedVersion,
                HasSavedCustomDraft: row?.DraftDocumentJson is not null,
                BindingContext: bindingContext,
                SharedDocument: sharedDoc);
        }

        if (row is null)
        {
            return new(
                0,
                null,
                Warnings: [],
                EffectivePublished: effectivePublished,
                DesignMode: mode,
                PinnedSharedVersion: pinnedVersion,
                LatestSharedVersion: latestSharedVersion,
                HasSavedCustomDraft: false,
                BindingContext: bindingContext);
        }

        var document = row.DraftDocumentJson is null
            ? ExtractDocumentFromSnapshot(effectiveSnapshot)
            : JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson);
        return new(
            row.Version,
            document,
            row.Status.ToString(),
            await ReceptionChanged(row, ct),
            row.WordingVersion,
            document is { } doc && InvitationDesignHandler.UsesTemporaryMedia(doc)
                ? ["Upload temporary images before publishing."]
                : [],
            document is { } musicDocument ? await InvitationMusicPersistence.Resolve(db, musicDocument, ct) : null,
            EffectivePublished: effectivePublished,
            DesignMode: ReceptionInvitationDesign.ModeCustom,
            PinnedSharedVersion: pinnedVersion,
            LatestSharedVersion: latestSharedVersion,
            HasSavedCustomDraft: row.DraftDocumentJson is not null,
            BindingContext: bindingContext);
    }

    public async Task<ResolvedInvitationPreviewDto> GetResolvedPreviewAsync(
        Guid weddingId,
        Guid? receptionId,
        Guid? guestId,
        IReadOnlySet<GuestGroupKind>? guestGroupScope,
        CancellationToken ct)
    {
        var effectiveRecId = receptionId ?? db.CurrentReceptionId;
        var weddingState = await (
            from w in db.Weddings.AsNoTracking()
            join ws in db.WeddingSettings.AsNoTracking() on w.Id equals ws.WeddingId into wss
            from s in wss.DefaultIfEmpty()
            where w.Id == weddingId
            select new
            {
                w.Title,
                WebsiteJson = s == null ? null : (s.WebsiteDraftJson ?? s.WebsitePublishedJson),
                SettingsJson = s == null ? null : s.SettingsJson,
                SharedStatus = s == null ? InvitationPublicationStatus.DRAFT : s.InvitationDesignStatus,
                SharedDraftJson = s == null ? null : s.InvitationDraftDocumentJson,
                SharedPublishedJson = s == null ? null : s.InvitationPublishedSnapshotJson
            }).SingleOrDefaultAsync(ct) ?? throw Missing("WEDDING_NOT_FOUND");

        WeddingReception? reception = null;
        ReceptionInvitationDesign? recDesign = null;
        if (effectiveRecId is { } rid)
        {
            reception = await db.Set<WeddingReception>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == rid && r.Status != WeddingReceptionStatus.DELETING, ct)
                ?? throw Missing("RECEPTION_NOT_FOUND");
            recDesign = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                .SingleOrDefaultAsync(d => d.WeddingId == weddingId && d.ReceptionId == rid, ct);
        }

        ReceptionInvitation? invitation = null;
        string? invitationToken = null;
        if (guestId is { } gid)
        {
            var invQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Include(i => i.Members)
                .Where(i => i.WeddingId == weddingId && i.Id == gid && i.ArchivedAt == null);
            if (effectiveRecId.HasValue)
                invQuery = invQuery.Where(i => EF.Property<Guid?>(i, "ReceptionId") == effectiveRecId.Value);
            var inv = await invQuery.SingleOrDefaultAsync(ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            if (guestGroupScope is not null && !inv.Members.All(person => person.ArchivedAt != null || guestGroupScope.Contains(person.Group)))
                throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Không có quyền xem nhóm khách này.");
            invitation = inv;
            invitationToken = inv.InvitationToken;
        }

        WordingPreset[] presets;
        if (recDesign?.WordingPresetsJson is not null)
        {
            presets = Presets(recDesign);
        }
        else
        {
            var weddingWording = await db.Set<InvitationWordingSettings>().AsNoTracking()
                .Where(w => w.WeddingId == weddingId)
                .Select(w => w.PresetsJson)
                .SingleOrDefaultAsync(ct);
            presets = weddingWording is null
                ? InvitationWording.Defaults().ToArray()
                : JsonSerializer.Deserialize<WordingPreset[]>(weddingWording)!;
        }

        var context = BuildOwnerBindingContext(
            weddingState.Title,
            weddingState.WebsiteJson,
            reception,
            presets,
            invitation,
            invitationToken,
            weddingState.SettingsJson);

        JsonElement? sourceDoc = null;
        if (effectiveRecId.HasValue)
        {
            var mode = recDesign?.DesignMode ?? ReceptionInvitationDesign.ModeShared;
            var weddingPub = weddingState.SharedStatus == InvitationPublicationStatus.PUBLISHED
                ? weddingState.SharedPublishedJson
                : null;
            var effectiveSnap = EffectiveReceptionSnapshotJson(
                mode,
                recDesign?.Status,
                recDesign?.PublishedSnapshotJson,
                recDesign?.SharedPublishedSnapshotJson,
                recDesign?.PinnedSharedVersion,
                weddingPub);
            if (mode == ReceptionInvitationDesign.ModeCustom && recDesign?.DraftDocumentJson is not null)
                sourceDoc = JsonSerializer.Deserialize<JsonElement>(recDesign.DraftDocumentJson);
            else
                sourceDoc = ExtractDocumentFromSnapshot(effectiveSnap)
                    ?? (weddingState.SharedDraftJson is not null
                        ? JsonSerializer.Deserialize<JsonElement>(weddingState.SharedDraftJson)
                        : null);
        }
        else
        {
            sourceDoc = weddingState.SharedDraftJson is not null
                ? JsonSerializer.Deserialize<JsonElement>(weddingState.SharedDraftJson)
                : ExtractDocumentFromSnapshot(weddingState.SharedPublishedJson);
        }

        var resolvedDoc = sourceDoc is { } d ? InvitationDynamicResolver.ResolveDocument(d, context) : (JsonElement?)null;
        var music = resolvedDoc is { } mdoc ? await InvitationMusicPersistence.Resolve(db, mdoc, ct) : null;
        return new ResolvedInvitationPreviewDto(
            resolvedDoc,
            context.WordingContent ?? InvitationWording.Render(presets, new(Guid.Empty, "Quý khách", "Anh/Chị")).Content,
            context.RecipientLabel,
            context,
            music);
    }

    private InvitationBindingContext BuildOwnerBindingContext(
        string? weddingTitle,
        string? websiteJson,
        WeddingReception? reception,
        IReadOnlyList<WordingPreset>? wordingPresets,
        ReceptionInvitation? party,
        string? invitationToken,
        string? settingsJson = null)
    {
        if (reception is null)
            return InvitationDynamicResolver.CreateIllustrativeSample(weddingTitle, websiteJson, settingsJson);

        var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(weddingTitle, websiteJson, settingsJson: settingsJson);
        var presets = wordingPresets ?? InvitationWording.Defaults();
        var recipientName = party?.RecipientName ?? "Quý khách";
        var honorific = party?.Honorific;
        var rendered = InvitationWording.Render(presets, new(party?.Id ?? Guid.Empty, recipientName, honorific));
        var frontendBase = (linkOptions?.FrontendUrl ?? "http://localhost:3000").TrimEnd('/');
        var rsvpUrl = !string.IsNullOrWhiteSpace(invitationToken)
            ? $"{frontendBase}/invite/{invitationToken}/rsvp"
            : null;

        return new InvitationBindingContext(
            IsIllustrativeSample: false,
            SampleNotice: null,
            BrideName: bride,
            GroomName: groom,
            CoupleNames: couple,
            ReceptionId: reception.Id,
            ReceptionName: reception.Name,
            InvitationTitle: reception.EffectiveInvitationTitle,
            StartsAt: reception.StartsAt,
            WelcomeAt: reception.WelcomeAt,
            Timezone: string.IsNullOrWhiteSpace(reception.Timezone) ? "Asia/Ho_Chi_Minh" : reception.Timezone,
            VenueName: reception.VenueName,
            VenueAddress: reception.VenueAddress,
            MapUrl: reception.MapUrl,
            RsvpDeadline: reception.RsvpDeadline,
            Honorific: honorific,
            RecipientName: party?.RecipientName,
            RecipientLabel: party is not null ? rendered.RecipientLabel : "Quý khách",
            WordingContent: rendered.Content,
            RsvpUrl: rsvpUrl,
            MissingSetupFields: InvitationDynamicResolver.GetMissingReceptionFields(reception));
    }

    private async Task SaveReceptionAsync(Guid id, SaveInvitationDesign input, CancellationToken ct)
    {
        if (!await WeddingMediaPersistenceGuard.DocumentMediaExistsAsync(id, input.Document, mediaStorage, mediaCatalog, ct))
            throw Rule("INVITATION_MEDIA_MISSING", "A wedding image was removed while saving. Choose another image and retry.");
        var row = await ReceptionInvitationPersistence.GetOrCreate(db, id, ct);
        Version(row.Version, input.ExpectedVersion);

        // Pin currently effective shared snapshot before switching to CUSTOM draft so live links remain uninterrupted (S6.2).
        if (row.DesignMode == ReceptionInvitationDesign.ModeShared && row.SharedPublishedSnapshotJson is null && row.PinnedSharedVersion != 0)
        {
            var weddingPublished = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == id && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                .Select(s => new { s.InvitationPublishedSnapshotJson, s.InvitationDesignVersion })
                .SingleOrDefaultAsync(ct);
            if (weddingPublished?.InvitationPublishedSnapshotJson is not null)
                row.PinSharedSnapshot(weddingPublished.InvitationPublishedSnapshotJson, weddingPublished.InvitationDesignVersion);
        }

        await InvitationMusicPersistence.Resolve(db, input.Document, ct, lockTrack: true,
            retainedTrack: InvitationMusicPersistence.TrackId(row.DraftDocumentJson));
        await ValidateGiftAsync(id, input.Document, ct);
        row.SaveDraft(input.Document.GetRawText());
        await db.SaveChangesAsync(ct);
    }

    private async Task PublishReceptionAsync(Guid id, PublishInvitationDesign input, Guid actorId, CancellationToken ct)
    {
        var row = await ReceptionInvitationPersistence.Find(db, id, ct, tracking: true);
        if (row is null || row.DesignMode == ReceptionInvitationDesign.ModeShared)
        {
            // Publishing from a reception currently in SHARED mode upgrades/pins this reception to the latest published shared snapshot!
            var settings = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == id && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                .Select(s => new { s.InvitationPublishedSnapshotJson, s.InvitationDesignVersion })
                .SingleOrDefaultAsync(ct);
            if (settings?.InvitationPublishedSnapshotJson is null)
                throw Rule("INVITATION_DRAFT_REQUIRED", "Hãy xuất bản mẫu thiệp chung hoặc tạo thiết kế riêng cho buổi tiệc này trước.");
            row ??= await ReceptionInvitationPersistence.GetOrCreate(db, id, ct);
            Version(row.Version, input.ExpectedVersion);
            var reception = await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == row.ReceptionId && r.WeddingId == id, ct);
            row.PinSharedSnapshot(ReceptionInvitationWidgets.SeedSnapshot(settings.InvitationPublishedSnapshotJson, reception), settings.InvitationDesignVersion);
            db.AuditLogs.Add(AuditLog.ForEntity(id, "reception_invitation", row.ReceptionId, "INVITATION_SHARED_APPLIED", actorId));
            await db.SaveChangesAsync(ct);
            return;
        }

        Version(row.Version, input.ExpectedVersion);
        Version(row.WordingVersion, input.ExpectedWordingVersion);
        if (row.DraftDocumentJson is null || !InvitationDesignHandler.ValidDocument(JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson)))
            throw Rule("INVITATION_DRAFT_REQUIRED", "Save a valid invitation before publishing.");
        var doc = JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson);
        await ValidateGiftAsync(id, doc, ct);
        var presets = Presets(row);
        if (InvitationWording.ConfigurationError(presets.Cast<WordingPreset?>().ToArray()) is { } error)
            throw Rule("INVITATION_WORDING_INVALID", error);
        var music = await InvitationMusicPersistence.Resolve(db, doc, ct, lockTrack: true,
            retainedTrack: InvitationMusicPersistence.PublishedTrackId(row.PublishedSnapshotJson));
        if (row.Status == InvitationPublicationStatus.PUBLISHED && !await ReceptionChanged(row, ct)) return;
        row.Publish(new JsonObject
        {
            ["document"] = JsonNode.Parse(row.DraftDocumentJson),
            ["wording"] = JsonSerializer.SerializeToNode(presets),
            ["music"] = JsonSerializer.SerializeToNode(music, PublicationJson.Web)
        }.ToJsonString(), actorId, DateTimeOffset.UtcNow);
        db.AuditLogs.Add(AuditLog.ForEntity(id, "reception_invitation", row.ReceptionId, "INVITATION_PUBLISHED", actorId));
        await db.SaveChangesAsync(ct);
    }

    private async Task UnpublishReceptionAsync(Guid id, UnpublishInvitationDesign input, Guid actorId, CancellationToken ct)
    {
        var row = await ReceptionInvitationPersistence.Find(db, id, ct, tracking: true);
        Version(row?.Version ?? 0, input.ExpectedVersion);
        if (row is null || (row.Status != InvitationPublicationStatus.PUBLISHED && row.SharedPublishedSnapshotJson is null))
            throw Rule("INVITATION_NOT_PUBLISHED", "Thiệp hiện chưa được xuất bản.");
        if (row.Status == InvitationPublicationStatus.PUBLISHED)
            row.Unpublish();
        row.PinSharedSnapshot(null, 0);
        db.AuditLogs.Add(AuditLog.ForEntity(id, "reception_invitation", row.ReceptionId, "INVITATION_UNPUBLISHED", actorId));
        await db.SaveChangesAsync(ct);
    }

    private static WordingPreset[] Presets(ReceptionInvitationDesign row) => row.WordingPresetsJson is null
        ? InvitationWording.Defaults().ToArray() : JsonSerializer.Deserialize<WordingPreset[]>(row.WordingPresetsJson)!;

    private async Task<bool> ReceptionChanged(ReceptionInvitationDesign row, CancellationToken ct)
    {
        if (row.DraftDocumentJson is null) return false;
        if (row.PublishedSnapshotJson is null) return true;
        var snapshot = JsonSerializer.Deserialize<JsonElement>(row.PublishedSnapshotJson);
        return !JsonNode.DeepEquals(JsonNode.Parse(row.DraftDocumentJson), JsonNode.Parse(snapshot.GetProperty("document").GetRawText())) ||
            !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(Presets(row)), JsonNode.Parse(snapshot.GetProperty("wording").GetRawText())) ||
            await InvitationMusicPersistence.Resolve(db, JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson), ct) != InvitationMusicPersistence.Published(snapshot);
    }

    private async Task<PublicInvitationDto?> FindReceptionPublicAsync(string token, CancellationToken ct)
    {
        if (db.ReceptionContext is not { Enabled: true }) return null;
        var row = await (from guest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join reception in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(guest, "ReceptionId") equals reception.Id
            join wedding in db.Weddings.AsNoTracking() on guest.WeddingId equals wedding.Id
            join owner in db.Users.AsNoTracking() on wedding.OwnerUserId equals owner.Id
            join inv in db.Set<ReceptionInvitationDesign>().AsNoTracking() on reception.Id equals inv.ReceptionId into invs
            from invitation in invs.DefaultIfEmpty()
            join ws in db.WeddingSettings.AsNoTracking() on wedding.Id equals ws.WeddingId into wss
            from settings in wss.DefaultIfEmpty()
            where guest.InvitationToken == token && guest.ArchivedAt == null &&
                reception.WeddingId == wedding.Id && reception.Status == WeddingReceptionStatus.ACTIVE &&
                owner.Status == "ACTIVE" && (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
            select new
            {
                guest.Id,
                RecipientName = guest.PartyName ?? guest.Members.Where(m => m.ArchivedAt == null).OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.FullName).FirstOrDefault() ?? "",
                Honorific = guest.Members.Where(m => m.ArchivedAt == null && m.Honorific != null && m.Honorific != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Honorific).FirstOrDefault(),
                wedding.Title,
                WebsiteJson = settings == null ? null : (settings.WebsitePublishedJson ?? settings.WebsiteDraftJson),
                SettingsJson = settings == null ? null : settings.SettingsJson,
                Reception = reception,
                DesignMode = invitation == null ? null : invitation.DesignMode,
                CustomStatus = invitation == null ? (InvitationPublicationStatus?)null : invitation.Status,
                CustomPublished = invitation == null ? null : invitation.PublishedSnapshotJson,
                SharedPinned = invitation == null ? null : invitation.SharedPublishedSnapshotJson,
                PinnedSharedVersion = invitation == null ? null : invitation.PinnedSharedVersion,
                WeddingPublished = settings != null && settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                    ? settings.InvitationPublishedSnapshotJson
                    : null
            }).SingleOrDefaultAsync(ct);

        if (row is null) return null;

        var snapshotJson = EffectiveReceptionSnapshotJson(
            row.DesignMode,
            row.CustomStatus,
            row.CustomPublished,
            row.SharedPinned,
            row.PinnedSharedVersion,
            row.WeddingPublished);
        if (string.IsNullOrWhiteSpace(snapshotJson)) return null;

        var snapshot = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
        var wording = InvitationWording.Render(
            snapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!,
            new(row.Id, row.RecipientName, row.Honorific));

        var frontendBase = (linkOptions?.FrontendUrl ?? "http://localhost:3000").TrimEnd('/');
        var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(row.Title, row.WebsiteJson, settingsJson: row.SettingsJson);
        var bindingContext = new InvitationBindingContext(
            IsIllustrativeSample: false,
            SampleNotice: null,
            BrideName: bride,
            GroomName: groom,
            CoupleNames: couple,
            ReceptionId: row.Reception.Id,
            ReceptionName: row.Reception.Name,
            InvitationTitle: row.Reception.EffectiveInvitationTitle,
            StartsAt: row.Reception.StartsAt,
            WelcomeAt: row.Reception.WelcomeAt,
            Timezone: string.IsNullOrWhiteSpace(row.Reception.Timezone) ? "Asia/Ho_Chi_Minh" : row.Reception.Timezone,
            VenueName: row.Reception.VenueName,
            VenueAddress: row.Reception.VenueAddress,
            MapUrl: row.Reception.MapUrl,
            RsvpDeadline: row.Reception.RsvpDeadline,
            Honorific: row.Honorific,
            RecipientName: row.RecipientName,
            RecipientLabel: wording.RecipientLabel,
            WordingContent: wording.Content,
            RsvpUrl: $"{frontendBase}/invite/{token}/rsvp");

        var resolvedDoc = InvitationDynamicResolver.ResolveDocument(snapshot.GetProperty("document"), bindingContext);
        return new(
            resolvedDoc,
            wording.Content,
            Music: InvitationMusicPersistence.Published(snapshot),
            RecipientLabel: wording.RecipientLabel,
            BindingContext: bindingContext);
    }
}
