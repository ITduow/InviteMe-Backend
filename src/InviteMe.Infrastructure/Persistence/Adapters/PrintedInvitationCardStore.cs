using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Authentication;
using InviteMe.Infrastructure.Persistence.Adapters.Gifts;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class PrintedInvitationCardStore(
    InviteMeDbContext db,
    IQrCodeRenderer qrCodeRenderer,
    GuestLinkOptions linkOptions,
    TimeProvider clock,
    InviteMe.Application.Features.Billing.IWeddingEntitlements plans,
    InviteMe.Application.Ports.Gifts.IBankDirectory bankDirectory,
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

        var resolved = await ResolvePublishedSnapshotAsync(db, weddingId, receptionId, wedding.OwnerUserId, ct);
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
        var resolvedSnapshot = await ResolvePublishedSnapshotAsync(db, weddingId, receptionId, wedding.OwnerUserId, ct)
            ?? throw new ApplicationProblemException(
                ProblemKind.BusinessRule,
                "INVITATION_NOT_PUBLISHED",
                "Publish the invitation before exporting printed QR cards.");

        // Checked before any token or gift code is created, so a refused export changes nothing.
        var print = input.UsePrintDesign
            ? await PrintDesignStore.RequirePrintableAsync(db, plans, bankDirectory, reception, resolvedSnapshot.Document, ct)
            : default((ReceptionPrintDesign Row, PrintCardDocument Document, PrintDesignStore.PrintFacts Facts, IReadOnlyList<PrintDesignStore.GiftSource> Gifts)?);
        var printGifts = print is { } p
            ? p.Document.GiftRoles.Select(role => p.Gifts.First(gift => gift.Role == role)).ToArray() : [];

        var baseQuery = db.Set<ReceptionInvitation>()
            .Include(x => x.Party).ThenInclude(p => p!.Members)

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
            "NOT_SENT_ANY" => candidates.Where(g => !IsOnlineSent(g) && g.LinkSharedAt == null && g.HandDeliveredAt == null).ToList(),
            "NOT_EXPORTED" => candidates.Where(g => g.PrintedExportedAt == null).ToList(),
            "EXPORTED_NOT_DELIVERED" => candidates.Where(g => g.PrintedExportedAt != null && g.HandDeliveredAt == null).ToList(),
            "PREFER_PRINTED" => candidates.Where(g => g.DeliveryPreference is InvitationDeliveryPreference.Printed or InvitationDeliveryPreference.Both).ToList(),
            "PREFER_ONLINE" => candidates.Where(g => g.DeliveryPreference is InvitationDeliveryPreference.Online or InvitationDeliveryPreference.Both).ToList(),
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

        var rawExportNow = clock.GetUtcNow().ToUniversalTime();
        var exportNow = new DateTimeOffset(rawExportNow.UtcTicks - rawExportNow.UtcTicks % 10, TimeSpan.Zero);

        if (printGifts.Any(gift => gift.Mode == "LINKED"))
            await GiftTransferCodes.EnsureAsync(db, ordered, ct);
        var orderedIds = ordered.Select(g => g.Id).ToArray();
        var printedRecords = print is not null && input.MarkAsExported
            ? await db.Set<PrintedCardRecord>().Where(x => orderedIds.Contains(x.ReceptionInvitationId)).ToDictionaryAsync(x => x.ReceptionInvitationId, ct)
            : [];

        PrintedGiftQrDto GiftQr(PrintDesignStore.GiftSource gift, ReceptionInvitation g)
        {
            var code = gift.Mode == "LINKED" ? g.GiftTransferCode : null;
            return new(gift.Role, gift.Mode, gift.BankName, gift.AccountNumber, gift.AccountName, gift.ImageUrl,
                gift.BankBin is null ? null : qrCodeRenderer.RenderSvg(VietQrPayload.Build(gift.BankBin, gift.AccountNumber!, code)), code);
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

            if (input.MarkAsExported)
            {
                g.PrintedExportedAt = exportNow;
                g.PrintedExportedBy = actorId;
                g.Version++;
            }

            if (print is { } printable && input.MarkAsExported)
            {
                if (!printedRecords.TryGetValue(g.Id, out var record))
                    db.Add(record = new PrintedCardRecord { ReceptionInvitationId = g.Id, WeddingId = weddingId, ReceptionId = receptionId });
                (record.DesignId, record.DesignVersion) = (printable.Row.Id, printable.Row.FinalizedVersion);
                (record.RecipientName, record.Honorific) = (party.RecipientName, party.Honorific);
                (record.TokenDigest, record.ExportedAt) = (PublicTokenPersistence.Digest(g.InvitationToken!), exportNow);
            }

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
                ExpectedPeople: g.Members.Count(p => p.ArchivedAt == null),
                OnlineSent: IsOnlineSent(g),
                HandDeliveredAt: g.HandDeliveredAt,
                InvitationUrl: invitationUrl,
                QrSvg: qrSvg,
                WordingContent: renderedWording.Content,
                RecipientLabel: renderedWording.RecipientLabel,
                DeliveryPreference: g.DeliveryPreference,
                PrintedExportedAt: g.PrintedExportedAt,
                LinkSharedAt: g.LinkSharedAt,
                GiftQrs: print is null ? null : printGifts.Select(gift => GiftQr(gift, g)).ToArray()));
        }

        db.AuditLogs.Add(AuditLog.ForEntity(
            weddingId,
            "wedding_receptions",
            receptionId,
            "INVITATION_PRINT_CARDS_EXPORTED",
            actorId,
            metadata: JsonSerializer.Serialize(new { count = cards.Count, markAsExported = input.MarkAsExported })));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (input.MarkAsExported && cards.Count > 0 && publisher is not null)
            await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);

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
            MapUrl: reception.MapUrl,
            PrintDesign: print is { } used
                ? new(used.Row.Id, used.Row.FinalizedVersion, JsonSerializer.Deserialize<JsonElement>(used.Row.FinalizedJson!), used.Facts.CoupleNames)
                : null);
    }

    internal static async Task<(JsonElement Document, IReadOnlyList<WordingPreset> WordingPresets)?> ResolvePublishedSnapshotAsync(
        InviteMeDbContext db,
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
                x.SettingsJson,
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
        var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(weddingTitle, weddingSettings?.WebsiteJson, settingsJson: weddingSettings?.SettingsJson);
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

    public async Task<InvitationDeliverySummaryDto> GetDeliverySummaryAsync(
        Guid weddingId,
        Guid receptionId,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct)
    {
        using var enteredScope = db.ReceptionContext is { Enabled: true } rc && rc.ReceptionId != receptionId
            ? rc.EnterReadScope(weddingId, receptionId)
            : null;

        if (!await db.Set<WeddingReception>().AsNoTracking()
            .AnyAsync(r => r.WeddingId == weddingId && r.Id == receptionId && r.Status != WeddingReceptionStatus.DELETING, ct))
            throw Missing("RECEPTION_NOT_FOUND");

        var baseQuery = db.Set<ReceptionInvitation>().AsNoTracking()
            .Include(x => x.Party).ThenInclude(p => p!.Members)
            .Where(x => x.WeddingId == weddingId &&
                        x.ArchivedAt == null &&
                        x.Party!.ArchivedAt == null &&
                        EF.Property<Guid?>(x, "ReceptionId") == receptionId);

        List<ReceptionInvitation> items;
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) items = [];
            else
            {
                var allowed = groupScope.ToArray();
                items = await baseQuery.Where(x => x.Party!.Members.All(person => person.ArchivedAt != null || allowed.Contains(person.Group))).ToListAsync(ct);
            }
        }
        else
        {
            items = await baseQuery.ToListAsync(ct);
        }

        var sentPgIds = new HashSet<Guid>();
        var sentPartyIds = new HashSet<Guid>();
        if (items.Count > 0)
        {
            var pgIds = items.Select(g => g.Id).ToArray();
            var partyIds = items.Select(g => g.PartyId).Distinct().ToArray();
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

        int onlineSent = 0, linkShared = 0, onlineTotal = 0, printedExported = 0, handDelivered = 0, bothDelivered = 0, notSentAny = 0;
        int preferOnline = 0, preferPrinted = 0, preferBoth = 0, unassigned = 0;

        foreach (var item in items)
        {
            var isOnlineJob = sentPgIds.Contains(item.Id) || sentPartyIds.Contains(item.PartyId);
            var isLink = item.LinkSharedAt != null;
            var isOnline = isOnlineJob || isLink;
            var isExported = item.PrintedExportedAt != null;
            var isHand = item.HandDeliveredAt != null;

            if (isOnlineJob) onlineSent++;
            if (isLink) linkShared++;
            if (isOnline) onlineTotal++;
            if (isExported) printedExported++;
            if (isHand) handDelivered++;
            if (isOnline && isHand) bothDelivered++;
            if (!isOnline && !isHand) notSentAny++;

            switch (item.DeliveryPreference)
            {
                case InvitationDeliveryPreference.Online: preferOnline++; break;
                case InvitationDeliveryPreference.Printed: preferPrinted++; break;
                case InvitationDeliveryPreference.Both: preferBoth++; break;
                default: unassigned++; break;
            }
        }

        return new InvitationDeliverySummaryDto(
            weddingId, receptionId, items.Count,
            onlineSent, linkShared, onlineTotal,
            printedExported, handDelivered, bothDelivered, notSentAny,
            preferOnline, preferPrinted, preferBoth, unassigned);
    }

    public async Task<InvitationDeliveryPreferenceResultDto> SetDeliveryPreferenceAsync(
        Guid weddingId,
        Guid receptionId,
        SetInvitationDeliveryPreference input,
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

        var normalized = InvitationDeliveryPreference.Normalize(input.Preference);
        foreach (var inv in loaded)
        {
            inv.DeliveryPreference = normalized;
            inv.Version++;
        }

        db.AuditLogs.Add(AuditLog.ForEntity(
            weddingId,
            "wedding_receptions",
            receptionId,
            "INVITATION_DELIVERY_PREFERENCE_UPDATED",
            actorId,
            metadata: JsonSerializer.Serialize(new { preference = normalized, count = loaded.Count })));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (publisher is not null)
            await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);

        return new InvitationDeliveryPreferenceResultDto(loaded.Count, normalized);
    }

    public async Task<InvitationLinkSharedResultDto> SetLinkSharedAsync(
        Guid weddingId,
        Guid receptionId,
        SetInvitationLinkShared input,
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

        var rawNow = clock.GetUtcNow().ToUniversalTime();
        var now = new DateTimeOffset(rawNow.UtcTicks - rawNow.UtcTicks % 10, TimeSpan.Zero);

        foreach (var inv in loaded)
        {
            if (input.Shared)
            {
                inv.LinkSharedAt ??= now;
                inv.LinkSharedBy = actorId;
                inv.Version++;
            }
            else
            {
                inv.LinkSharedAt = null;
                inv.LinkSharedBy = null;
                inv.Version++;
            }
        }

        db.AuditLogs.Add(AuditLog.ForEntity(
            weddingId,
            "wedding_receptions",
            receptionId,
            "INVITATION_LINK_SHARED_UPDATED",
            actorId,
            metadata: JsonSerializer.Serialize(new { shared = input.Shared, count = loaded.Count })));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (publisher is not null)
            await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);

        DateTimeOffset? firstTimestamp = input.Shared
            ? (loaded.OrderBy(x => Array.IndexOf(ids, x.Id)).Select(x => x.LinkSharedAt).FirstOrDefault() ?? now)
            : null;
        return new InvitationLinkSharedResultDto(loaded.Count, input.Shared, firstTimestamp);
    }
}
