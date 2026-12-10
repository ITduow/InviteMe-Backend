using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task<InvitationDesignDto> CopyAsync(Guid id, CopyReceptionInvitation input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, id, ct);
        if (db.CurrentReceptionId is not { } target || target == input.SourceReceptionId)
            throw Rule("INVITATION_COPY_SOURCE_INVALID", "Choose another active reception in this wedding.");
        var source = await db.Set<ReceptionInvitationDesign>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.WeddingId == id && x.ReceptionId == input.SourceReceptionId && db.Set<WeddingReception>().Any(r =>
                r.Id == x.ReceptionId && r.WeddingId == id && r.Status == WeddingReceptionStatus.ACTIVE), ct);
        if (source?.DraftDocumentJson is null)
            throw Missing("INVITATION_COPY_SOURCE_NOT_FOUND");
        await SaveReceptionAsync(id, new(input.ExpectedVersion, JsonSerializer.Deserialize<JsonElement>(source.DraftDocumentJson)), ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }
    private async Task<InvitationDesignDto> GetReceptionAsync(Guid id, CancellationToken ct)
    {
        var row = await ReceptionInvitationPersistence.Find(db, id, ct);
        var weddingState = await (
            from w in db.Weddings.AsNoTracking()
            join owner in db.Users.AsNoTracking() on w.OwnerUserId equals owner.Id
            join ws in db.WeddingSettings.AsNoTracking() on w.Id equals ws.WeddingId into wss
            from settings in wss.DefaultIfEmpty()
            where w.Id == id && owner.Status == "ACTIVE"
            select new
            {
                WeddingPublished = settings != null &&
                    settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
                    settings.InvitationPublishedSnapshotJson != null
            }).SingleOrDefaultAsync(ct);
        var ownerActive = weddingState is not null;
        var weddingPublished = weddingState?.WeddingPublished == true;
        var effectivePublished = ownerActive && (
            (row is { Status: InvitationPublicationStatus.PUBLISHED, PublishedSnapshotJson: not null }) ||
            ((row is null || row.DraftDocumentJson is null) && weddingPublished));
        if (row is null) return new(0, null, Warnings: [], EffectivePublished: effectivePublished);
        var document = row.DraftDocumentJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson);
        return new(row.Version, document, row.Status.ToString(), await ReceptionChanged(row, ct), row.WordingVersion,
            document is { } doc && InvitationDesignHandler.UsesTemporaryMedia(doc) ? ["Upload temporary images before publishing."] : [],
            document is { } musicDocument ? await InvitationMusicPersistence.Resolve(db, musicDocument, ct) : null,
            EffectivePublished: effectivePublished);
    }

    private async Task SaveReceptionAsync(Guid id, SaveInvitationDesign input, CancellationToken ct)
    {
        if (!await WeddingMediaPersistenceGuard.DocumentMediaExistsAsync(id, input.Document, mediaStorage, mediaCatalog, ct))
            throw Rule("INVITATION_MEDIA_MISSING", "A wedding image was removed while saving. Choose another image and retry.");
        var row = await ReceptionInvitationPersistence.GetOrCreate(db, id, ct);
        Version(row.Version, input.ExpectedVersion);
        await InvitationMusicPersistence.Resolve(db, input.Document, ct, lockTrack: true,
            retainedTrack: InvitationMusicPersistence.TrackId(row.DraftDocumentJson));
        await ValidateGiftAsync(id, input.Document, ct);
        row.SaveDraft(input.Document.GetRawText());
        await db.SaveChangesAsync(ct);
    }

    private async Task PublishReceptionAsync(Guid id, PublishInvitationDesign input, Guid actorId, CancellationToken ct)
    {
        var row = await ReceptionInvitationPersistence.Find(db, id, ct, tracking: true);
        Version(row?.Version ?? 0, input.ExpectedVersion);
        Version(row?.WordingVersion ?? 0, input.ExpectedWordingVersion);
        if (row?.DraftDocumentJson is null || !InvitationDesignHandler.ValidDocument(JsonSerializer.Deserialize<JsonElement>(row.DraftDocumentJson)))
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
        if (row is null || row.Status != InvitationPublicationStatus.PUBLISHED)
            throw Rule("INVITATION_NOT_PUBLISHED", "Thiệp hiện chưa được xuất bản.");
        row.Unpublish();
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
            join wg in db.Set<Party>().AsNoTracking() on guest.PartyId equals wg.Id
            join reception in db.Set<WeddingReception>() on EF.Property<Guid?>(guest, "ReceptionId") equals reception.Id
            join wedding in db.Weddings on guest.WeddingId equals wedding.Id
            join owner in db.Users on wedding.OwnerUserId equals owner.Id
            join inv in db.Set<ReceptionInvitationDesign>().AsNoTracking() on reception.Id equals inv.ReceptionId into invs
            from invitation in invs.DefaultIfEmpty()
            join ws in db.WeddingSettings.AsNoTracking() on wedding.Id equals ws.WeddingId into wss
            from settings in wss.DefaultIfEmpty()
            where guest.InvitationToken == token && guest.ArchivedAt == null && wg.ArchivedAt == null &&
                reception.WeddingId == wedding.Id && reception.Status == WeddingReceptionStatus.ACTIVE &&
                owner.Status == "ACTIVE" && (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
            select new
            {
                guest.Id, wg.RecipientName, wg.Honorific,
                ReceptionPublished = invitation != null && invitation.Status == InvitationPublicationStatus.PUBLISHED ? invitation.PublishedSnapshotJson : null,
                HasReceptionDraft = invitation != null && invitation.DraftDocumentJson != null,
                WeddingPublished = settings != null && settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED ? settings.InvitationPublishedSnapshotJson : null
            }).SingleOrDefaultAsync(ct);
        var snapshotJson = row?.ReceptionPublished ?? (row is { HasReceptionDraft: false } ? row.WeddingPublished : null);
        if (snapshotJson is null) return null;
        var snapshot = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
        var wording = InvitationWording.Render(snapshot.GetProperty("wording").Deserialize<WordingPreset[]>()!, new(row!.Id, row.RecipientName, row.Honorific));
        return new(snapshot.GetProperty("document").Clone(), wording.Content, Music: InvitationMusicPersistence.Published(snapshot), RecipientLabel: wording.RecipientLabel);
    }
}
