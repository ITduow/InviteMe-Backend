using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Authentication;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class PrintedInvitationCardStore(
    InviteMeDbContext db,
    IQrCodeRenderer qrCodeRenderer,
    GuestLinkOptions linkOptions,
    TimeProvider clock,
    IPlanningChangePublisher? publisher = null) : IPrintedInvitationCardStore
{
    public async Task<PrintedInvitationDesignPreviewDto> GetDesignPreviewAsync(
        Guid weddingId,
        Guid receptionId,
        CancellationToken ct)
    {
        using var enteredScope = db.ReceptionContext is { Enabled: true } rc && rc.ReceptionId != receptionId
            ? rc.EnterReadScope(weddingId, receptionId)
            : null;

        var wedding = await db.Weddings.AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == weddingId, ct)
            ?? throw Missing("WEDDING_NOT_FOUND");

        var receptionExists = await db.Set<WeddingReception>().AsNoTracking()
            .AnyAsync(r => r.WeddingId == weddingId && r.Id == receptionId && r.Status == WeddingReceptionStatus.ACTIVE, ct);
        if (!receptionExists)
            throw Missing("RECEPTION_NOT_FOUND");

        if (wedding.Status is not ("DRAFT" or "PUBLISHED"))
            return new PrintedInvitationDesignPreviewDto(weddingId, receptionId, false, null, []);

        var resolved = await ResolvePublishedSnapshotAsync(weddingId, receptionId, wedding.OwnerUserId, ct);
        if (resolved is null)
            return new PrintedInvitationDesignPreviewDto(weddingId, receptionId, false, null, []);

        return new PrintedInvitationDesignPreviewDto(
            weddingId,
            receptionId,
            true,
            resolved.Value.Document,
            resolved.Value.WordingPresets);
    }

    public async Task<PrintedInvitationCardBatchDto> ExportAsync(
        Guid weddingId,
        Guid receptionId,
        ExportPrintedInvitationCards input,
        Guid actorId,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct)
    {
        using var enteredScope = db.ReceptionContext is { Enabled: true } rc && rc.ReceptionId != receptionId
            ? rc.EnterReadScope(weddingId, receptionId)
            : null;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings
            .FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit)
            throw Rule("WEDDING_CLOSED", "Wedding is closed.");

        var reception = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId && r.Status == WeddingReceptionStatus.ACTIVE, ct)
            ?? throw Missing("RECEPTION_NOT_FOUND");

        // Match GuestAccessStore / InvitationDesignStore.FindReceptionPublicAsync publication predicate
        // so every exported /invite/{token} QR link is guaranteed to resolve 200 OK on scan.
        var resolvedSnapshot = await ResolvePublishedSnapshotAsync(weddingId, receptionId, wedding.OwnerUserId, ct)
            ?? throw new ApplicationProblemException(
                ProblemKind.BusinessRule,
                "INVITATION_NOT_PUBLISHED",
                "Publish the invitation before exporting printed QR cards.");

        var baseQuery = db.Set<ReceptionInvitation>()
            .Include(x => x.Party).ThenInclude(p => p!.Members)
            .Include(x => x.Slots)
            .Where(x => x.WeddingId == weddingId &&
                        x.ArchivedAt == null &&
                        x.Party!.ArchivedAt == null &&
                        EF.Property<Guid?>(x, "ReceptionId") == receptionId);

        List<ReceptionInvitation> candidates;
        if (input.GuestIds is { Count: > 0 })
        {
            var requestedIds = input.GuestIds.Distinct().ToArray();
            candidates = await baseQuery.Where(x => requestedIds.Contains(x.Id)).ToListAsync(ct);
            if (candidates.Count != requestedIds.Length)
                throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this reception.");
            if (groupScope is not null && candidates.Any(x => !x.Party!.Members.All(person => person.ArchivedAt != null || groupScope.Contains(person.Group))))
                throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required for this guest group.");
        }
        else if (groupScope is not null)
        {
            if (groupScope.Count == 0)
            {
                candidates = [];
            }
            else
            {
                var allowedGroups = groupScope.ToArray();
                candidates = await baseQuery.Where(x => x.Party!.Members.All(person => person.ArchivedAt != null || allowedGroups.Contains(person.Group))).ToListAsync(ct);
            }
        }
        else
        {
            candidates = await baseQuery.ToListAsync(ct);
        }

        if (input.Group is { } groupFilter)
            candidates = candidates.Where(x => x.Party!.Group == groupFilter).ToList();

        var sentPgIds = new HashSet<Guid>();
        var sentPartyIds = new HashSet<Guid>();
        if (candidates.Count > 0)
        {
            var pgIds = candidates.Select(g => g.Id).ToArray();
            var partyIds = candidates.Select(g => g.PartyId).Distinct().ToArray();
            var sentJobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
                .Where(j => j.WeddingId == weddingId &&
                    ((j.ReceptionInvitationId != null && pgIds.Contains(j.ReceptionInvitationId.Value)) ||
                     (j.PartyId != null && partyIds.Contains(j.PartyId.Value))) &&
                    (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
                .Select(j => new { j.ReceptionInvitationId, j.PartyId })
                .ToListAsync(ct);
            sentPgIds = sentJobs.Where(j => j.ReceptionInvitationId.HasValue).Select(j => j.ReceptionInvitationId!.Value).ToHashSet();
            sentPartyIds = sentJobs.Where(j => j.PartyId.HasValue).Select(j => j.PartyId!.Value).ToHashSet();
        }

        bool IsOnlineSent(ReceptionInvitation g) => sentPgIds.Contains(g.Id) || sentPartyIds.Contains(g.PartyId);

        candidates = input.DeliveryFilter switch
        {
            "NOT_DELIVERED" => candidates.Where(g => g.HandDeliveredAt == null).ToList(),
            "HAND_DELIVERED" => candidates.Where(g => g.HandDeliveredAt != null).ToList(),
            "NOT_SENT_ANY" => candidates.Where(g => !IsOnlineSent(g) && g.HandDeliveredAt == null).ToList(),
            null or "" or "ALL" => candidates,
            _ => throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_DELIVERY_FILTER", "Unsupported delivery filter.")
        };

        var ordered = candidates
            .OrderBy(g => g.Party!.RecipientName)
            .ThenBy(g => g.Id)
            .ToList();

        if (ordered.Count > PrintedInvitationCardLimits.MaxCards)
        {
            throw new ApplicationProblemException(
                ProblemKind.BusinessRule,
                "TOO_MANY_PRINT_CARDS",
                $"Cannot export more than {PrintedInvitationCardLimits.MaxCards} printed QR cards in a single batch.");
        }

        var existingDigests = ordered
            .SelectMany(g => new[] { g.InvitationToken, g.Party!.InvitationToken })
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => PublicTokenPersistence.Digest(t!))
            .Distinct()
            .ToArray();
        var retiredDigests = existingDigests.Length == 0
            ? []
            : (await db.Set<RevokedInvitationToken>().AsNoTracking()
                .Where(t => existingDigests.Contains(t.TokenDigest))
                .Select(t => t.TokenDigest)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

        bool IsMissingOrRetired(string? token) =>
            string.IsNullOrWhiteSpace(token) || token.Length != 64 || retiredDigests.Contains(PublicTokenPersistence.Digest(token));

        var allocatedTokens = new HashSet<string>(StringComparer.Ordinal);
        async Task<string> AllocateFreshTokenAsync()
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var candidate = InvitationToken.Generate();
                if (allocatedTokens.Add(candidate) && !await PublicTokenPersistence.Retired(db, candidate, ct))
                    return candidate;
            }
            throw new ApplicationProblemException(ProblemKind.Conflict, "INVITATION_TOKEN_RETIRED", "Could not allocate a fresh invitation token.");
        }

        var frontendBase = linkOptions.FrontendUrl.TrimEnd('/');
        var cards = new List<PrintedInvitationCardDto>(ordered.Count);
        foreach (var g in ordered)
        {
            var party = g.Party!;
            if (IsMissingOrRetired(g.InvitationToken))
                g.InvitationToken = await AllocateFreshTokenAsync();
            if (db.ReceptionContext?.Enabled != true && IsMissingOrRetired(party.InvitationToken))
                party.InvitationToken = await AllocateFreshTokenAsync();

            var invitationUrl = $"{frontendBase}{GuestAccessHandler.InvitationPath}{g.InvitationToken}";
            var qrSvg = qrCodeRenderer.RenderSvg(invitationUrl);
            var renderedWording = InvitationWording.Render(
                resolvedSnapshot.WordingPresets,
                new WordingRecipient(g.Id, party.RecipientName, party.Honorific));
            cards.Add(new PrintedInvitationCardDto(
                GuestId: g.Id,
                Honorific: party.Honorific,
                RecipientName: party.RecipientName,
                Group: party.Group,
                ExpectedPeople: g.Slots.Count(s => s.ArchivedAt == null),
                OnlineSent: IsOnlineSent(g),
                HandDeliveredAt: g.HandDeliveredAt,
                InvitationUrl: invitationUrl,
                QrSvg: qrSvg,
                WordingContent: renderedWording.Content,
                RecipientLabel: renderedWording.RecipientLabel));
        }

        db.AuditLogs.Add(AuditLog.ForEntity(
            weddingId,
            "wedding_receptions",
            receptionId,
            "INVITATION_PRINT_CARDS_EXPORTED",
            actorId,
            metadata: JsonSerializer.Serialize(new { count = cards.Count })));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new PrintedInvitationCardBatchDto(
            WeddingId: wedding.Id,
            WeddingTitle: wedding.Title,
            ReceptionId: reception.Id,
            ReceptionType: reception.EffectiveInvitationTitle,
            StartsAt: reception.StartsAt,
            EndsAt: reception.EndsAt,
            Timezone: string.IsNullOrWhiteSpace(reception.Timezone) ? "Asia/Ho_Chi_Minh" : reception.Timezone,
            VenueName: reception.VenueName,
            VenueAddress: reception.VenueAddress,
            Document: resolvedSnapshot.Document,
            Cards: cards,
            ReceptionName: reception.Name,
            InvitationTitle: reception.EffectiveInvitationTitle,
            WelcomeAt: reception.WelcomeAt,
            MapUrl: reception.MapUrl);
    }

    private async Task<(JsonElement Document, IReadOnlyList<WordingPreset> WordingPresets)?> ResolvePublishedSnapshotAsync(
        Guid weddingId,
        Guid receptionId,
        Guid ownerUserId,
        CancellationToken ct)
    {
        var ownerActive = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == ownerUserId && u.Status == "ACTIVE", ct);
        if (!ownerActive)
            return null;

        var recDesign = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
            .Where(i => i.WeddingId == weddingId && i.ReceptionId == receptionId)
            .Select(i => new
            {
                i.DesignMode,
                i.Status,
                i.PublishedSnapshotJson,
                i.SharedPublishedSnapshotJson,
                i.PinnedSharedVersion
            })
            .SingleOrDefaultAsync(ct);

        var weddingSettings = await db.WeddingSettings.AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => new
            {
                WeddingPublished = x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED
                    ? x.InvitationPublishedSnapshotJson
                    : null,
                WebsiteJson = x.WebsitePublishedJson ?? x.WebsiteDraftJson,
                x.RsvpDeadline
            })
            .SingleOrDefaultAsync(ct);

        var snapshotJson = InvitationDesignStore.EffectiveReceptionSnapshotJson(
            recDesign?.DesignMode,
            recDesign?.Status,
            recDesign?.PublishedSnapshotJson,
            recDesign?.SharedPublishedSnapshotJson,
            recDesign?.PinnedSharedVersion,
            weddingSettings?.WeddingPublished);

        if (string.IsNullOrWhiteSpace(snapshotJson))
            return null;

        var snapshot = JsonSerializer.Deserialize<JsonElement>(snapshotJson);
        var rawDocument = snapshot.GetProperty("document").Clone();
        var weddingTitle = await db.Weddings.AsNoTracking()
            .Where(w => w.Id == weddingId)
            .Select(w => w.Title)
            .SingleOrDefaultAsync(ct);
        var reception = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct);
        var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(weddingTitle, weddingSettings?.WebsiteJson);
        var baseContext = new InvitationBindingContext(
            IsIllustrativeSample: false,
            BrideName: bride,
            GroomName: groom,
            CoupleNames: couple,
            ReceptionId: reception?.Id,
            ReceptionName: reception?.Name,
            InvitationTitle: reception?.EffectiveInvitationTitle,
            StartsAt: reception?.StartsAt,
            WelcomeAt: reception?.WelcomeAt,
            Timezone: string.IsNullOrWhiteSpace(reception?.Timezone) ? "Asia/Ho_Chi_Minh" : reception!.Timezone,
            VenueName: reception?.VenueName,
            VenueAddress: reception?.VenueAddress,
            MapUrl: reception?.MapUrl,
            RsvpDeadline: reception is null ? weddingSettings?.RsvpDeadline : reception.RsvpDeadline);
        var document = InvitationDynamicResolver.ResolveDocument(rawDocument, baseContext);

        IReadOnlyList<WordingPreset> wordingPresets = InvitationWording.Defaults();
        if (snapshot.TryGetProperty("wording", out var wordingEl) && wordingEl.ValueKind == JsonValueKind.Array)
        {
            try
            {
                var parsed = wordingEl.Deserialize<WordingPreset[]>(PublicationJson.Web);
                if (parsed is not null && InvitationWording.ConfigurationError(parsed.Cast<WordingPreset?>().ToArray()) is null)
                {
                    wordingPresets = parsed;
                }
            }
            catch (JsonException)
            {
                // Keep default wording presets when snapshot wording cannot be deserialized.
            }
        }

        return (document, wordingPresets);
    }

    public async Task<InvitationHandDeliveryResultDto> SetHandDeliveryAsync(
        Guid weddingId,
        Guid receptionId,
        SetInvitationHandDelivery input,
        Guid actorId,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct)
    {
        using var enteredScope = db.ReceptionContext is { Enabled: true } rc && rc.ReceptionId != receptionId
            ? rc.EnterReadScope(weddingId, receptionId)
            : null;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        if (!await db.Set<WeddingReception>().AsNoTracking()
            .AnyAsync(r => r.WeddingId == weddingId && r.Id == receptionId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
            throw Missing("RECEPTION_NOT_FOUND");

        var ids = input.GuestIds.Distinct().ToArray();
        var loaded = await db.Set<ReceptionInvitation>()
            .Include(x => x.Party).ThenInclude(p => p!.Members)
            .Where(x => x.WeddingId == weddingId &&
                        x.ArchivedAt == null &&
                        x.Party!.ArchivedAt == null &&
                        EF.Property<Guid?>(x, "ReceptionId") == receptionId &&
                        ids.Contains(x.Id))
            .ToListAsync(ct);

        if (loaded.Count != ids.Length)
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this reception.");
        if (groupScope is not null && loaded.Any(x => !x.Party!.Members.All(person => person.ArchivedAt != null || groupScope.Contains(person.Group))))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required for this guest group.");

        // PostgreSQL timestamps preserve microsecond resolution; normalize ticks so API round trips compare equal.
        var rawNow = clock.GetUtcNow().ToUniversalTime();
        var now = new DateTimeOffset(rawNow.UtcTicks - rawNow.UtcTicks % 10, TimeSpan.Zero);

        foreach (var inv in loaded)
        {
            if (input.Delivered)
            {
                inv.HandDeliveredAt ??= now;
                inv.HandDeliveredBy = actorId;
                inv.Version++;
            }
            else
            {
                inv.HandDeliveredAt = null;
                inv.HandDeliveredBy = null;
                inv.Version++;
            }
        }

        db.AuditLogs.Add(AuditLog.ForEntity(
            weddingId,
            "wedding_receptions",
            receptionId,
            "INVITATION_HAND_DELIVERY_UPDATED",
            actorId,
            metadata: JsonSerializer.Serialize(new { delivered = input.Delivered, count = loaded.Count })));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (publisher is not null)
            await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);

        DateTimeOffset? firstTimestamp = input.Delivered
            ? (loaded.OrderBy(x => Array.IndexOf(ids, x.Id)).Select(x => x.HandDeliveredAt).FirstOrDefault() ?? now)
            : null;
        return new InvitationHandDeliveryResultDto(loaded.Count, input.Delivered, firstTimestamp);
    }
}
