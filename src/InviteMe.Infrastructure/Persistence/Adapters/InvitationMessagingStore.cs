using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Domain.AI;
using InviteMe.Application.Features.AI;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class InvitationMessagingStore(InviteMeDbContext db, TimeProvider clock, IWeddingEntitlements entitlements) : IInvitationMessagingStore
{
    public async Task<InvitationDraftDto?> GetDraftAsync(Guid weddingId, CancellationToken ct)
    {
        var row = await ReadDraft(weddingId, ct);
        return row is null ? null : Dto(row);
    }

    public async Task<InvitationWeddingContext?> WeddingContextAsync(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.AsNoTracking().Where(x => x.Id == weddingId)
            .Select(x => new
            {
                x.Title,
                x.CoverImageUrl,
                WebsiteJson = db.WeddingSettings.Where(s => s.WeddingId == weddingId)
                    .Select(s => s.WebsiteDraftJson).SingleOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (wedding is null) return null;

        var eventInfo = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.MainEventAt, x.VenueName, x.VenueAddress, x.Timezone }).SingleOrDefaultAsync(ct);
        if (db.CurrentReceptionId is { } receptionId)
        {
            var reception = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking().SingleAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct);
            var receptionName = reception.EffectiveInvitationTitle;
            return new(CoupleNames(wedding.Title, wedding.WebsiteJson), reception.StartsAt, reception.VenueName,
                reception.VenueAddress, reception.Timezone, wedding.CoverImageUrl, wedding.Title, receptionName);
        }
        var coupleNames = CoupleNames(wedding.Title, wedding.WebsiteJson);
        var mainEventAt = eventInfo?.MainEventAt;
        var venueName = eventInfo?.VenueName;
        var venueAddress = eventInfo?.VenueAddress;
        var timezone = string.IsNullOrWhiteSpace(eventInfo?.Timezone) ? "Asia/Ho_Chi_Minh" : eventInfo.Timezone;
        if (mainEventAt is null || string.IsNullOrWhiteSpace(venueName))
        {
            var firstRec = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
                .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt)
                .Select(r => new { r.StartsAt, r.VenueName, r.VenueAddress, r.Timezone })
                .FirstOrDefaultAsync(ct);
            if (firstRec is not null)
            {
                mainEventAt ??= firstRec.StartsAt;
                if (string.IsNullOrWhiteSpace(venueName)) venueName = firstRec.VenueName;
                if (string.IsNullOrWhiteSpace(venueAddress)) venueAddress = firstRec.VenueAddress;
                if (string.IsNullOrWhiteSpace(eventInfo?.Timezone) && !string.IsNullOrWhiteSpace(firstRec.Timezone))
                    timezone = firstRec.Timezone;
            }
        }
        return new(coupleNames, mainEventAt, venueName, venueAddress, timezone, wedding.CoverImageUrl, wedding.Title);
    }

    public async Task<InvitationDraftDto> SaveDraftAsync(Guid weddingId, Guid actorId, SaveInvitationDraft input,
        bool usedFallback, bool smsUsedFallback, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var draft = await ReadDraft(weddingId, ct);
        var version = draft?.Version ?? 0;
        if (version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Invitation draft changed. Reload it before saving.");
        var isNew = draft is null;
        if (draft is null)
        {
            draft = new InvitationDraft { WeddingId = weddingId, Version = 0, SmsContent = InvitationMessageTemplate.DefaultSms(), SmsUsedFallback = false };
            if (!db.CurrentReceptionId.HasValue) db.InvitationDrafts.Add(draft);
        }
        draft.Subject = input.Subject.Trim();
        draft.Content = input.Content.Trim();
        if (input.SmsContent is not null)
        {
            draft.SmsContent = input.SmsContent.Trim();
            draft.SmsUsedFallback = smsUsedFallback;
        }
        else if (isNew)
        {
            draft.SmsContent = InvitationMessageTemplate.DefaultSms();
            draft.SmsUsedFallback = false;
        }
        draft.Version++;
        draft.UsedFallback = usedFallback;
        draft.UpdatedBy = actorId;
        draft.UpdatedAt = clock.GetUtcNow();
        if (db.CurrentReceptionId.HasValue)
            (await ReceptionInvitationPersistence.GetOrCreate(db, weddingId, ct)).MessageDraftJson = JsonSerializer.Serialize(draft);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_drafts", weddingId, "INVITATION_DRAFT_SAVED", actorId,
            metadata: JsonSerializer.Serialize(new { draft.Version, draft.UsedFallback, draft.SmsUsedFallback })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(draft);
    }

    public async Task<InvitationDraftDto> SaveSmsDraftAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string smsContent, bool smsUsedFallback, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var draft = await ReadDraft(weddingId, ct);
        var version = draft?.Version ?? 0;
        if (version != expectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Invitation draft changed. Reload it before saving the SMS suggestion.");

        if (draft is null)
        {
            draft = new InvitationDraft
            {
                WeddingId = weddingId,
                Subject = "Lời mời ngày vui",
                Content = InvitationMessageTemplate.Default(),
                SmsContent = smsContent.Trim(),
                Tone = "WARM",
                Version = 0,
                UsedFallback = true,
                SmsUsedFallback = smsUsedFallback
            };
            if (!db.CurrentReceptionId.HasValue) db.InvitationDrafts.Add(draft);
        }
        else
        {
            draft.SmsContent = smsContent.Trim();
            draft.SmsUsedFallback = smsUsedFallback;
        }

        draft.Version++;
        draft.UpdatedBy = actorId;
        draft.UpdatedAt = clock.GetUtcNow();
        if (db.CurrentReceptionId.HasValue)
            (await ReceptionInvitationPersistence.GetOrCreate(db, weddingId, ct)).MessageDraftJson = JsonSerializer.Serialize(draft);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_drafts", weddingId, "INVITATION_SMS_DRAFT_GENERATED", actorId,
            metadata: JsonSerializer.Serialize(new { draft.Version, draft.SmsUsedFallback })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(draft);
    }

    private async Task<string> EnsureInvitationTokenAsync(Guid weddingId, Guid invitationId, string? currentToken, CancellationToken ct)
    {
        if (currentToken is { Length: 64 }) return currentToken;
        var generated = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
        var updated = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .Where(x => x.Id == invitationId && x.WeddingId == weddingId && x.InvitationToken == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, generated), ct);
        if (updated > 0) return generated;
        return await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == invitationId && x.WeddingId == weddingId)
            .Select(x => x.InvitationToken)
            .SingleOrDefaultAsync(ct) ?? generated;
    }

    private async Task<string> EnsurePartyTokenAsync(Guid weddingId, Guid partyId, string? currentToken, CancellationToken ct)
    {
        if (currentToken is { Length: 64 }) return currentToken;
        var generated = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
        var updated = await db.Set<Party>()
            .Where(x => x.Id == partyId && x.WeddingId == weddingId && x.InvitationToken == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, generated), ct);
        if (updated > 0) return generated;
        return await db.Set<Party>().AsNoTracking()
            .Where(x => x.Id == partyId && x.WeddingId == weddingId)
            .Select(x => x.InvitationToken)
            .SingleOrDefaultAsync(ct) ?? generated;
    }

    private sealed class MemberTarget
    {
        public Guid MemberId, InvitationId, PartyId;
        public required string Name;
        public string? Honorific, PartyHonorific, Email, Phone, Token;
        public GuestGroupKind Group;
        public GuestGroupKind[] Groups = [];
        public Guid? ReceptionId;
    }

    // The same wording table as the invitation page and the thank-you letters.
    private async Task<Func<Guid?, string, string?, ThankYouVoice>> VoicesAsync(Guid weddingId, CancellationToken ct)
    {
        var presets = await ThankYouVoicePersistence.PresetsAsync(db, weddingId, ct);
        return (receptionId, name, honorific) => ThankYouVoices.For(presets(receptionId), name, honorific);
    }

    private IQueryable<MemberTarget> MemberTargets(Guid weddingId) =>
        from i in db.Set<ReceptionInvitation>().AsNoTracking()
        join m in db.Set<Guest>().AsNoTracking() on (Guid?)i.Id equals m.ReceptionInvitationId
        where i.WeddingId == weddingId && i.ArchivedAt == null && i.Party!.ArchivedAt == null
           && m.WeddingId == weddingId && m.PartyId == i.PartyId && m.ArchivedAt == null
        select new MemberTarget { MemberId = m.Id, InvitationId = i.Id, PartyId = i.PartyId, ReceptionId = EF.Property<Guid?>(i, "ReceptionId"), Name = m.FullName,
            Honorific = m.Honorific, PartyHonorific = i.Party!.Honorific, Email = m.Email, Phone = m.Phone, Token = i.InvitationToken, Group = m.Group, Groups = i.Party!.Members.Where(p => p.ArchivedAt == null).Select(p => p.Group).ToArray() };

    public async Task<InvitationRecipient?> FindRecipientAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var voices = await VoicesAsync(weddingId, ct);
        var member = await MemberTargets(weddingId).FirstOrDefaultAsync(x => x.MemberId == guestId, ct);
        if (member is not null)
        {
            var voice = voices(member.ReceptionId, member.Name, ThankYouVoices.ResolveHonorific(member.Honorific, member.PartyHonorific));
            return new(member.MemberId, voice.Name, member.Email, member.Phone,
                await EnsureInvitationTokenAsync(weddingId, member.InvitationId, member.Token, ct), "", member.Group, member.Groups) { Voice = voice };
        }
        var aPlusEnabled = db.ReceptionContext?.Enabled == true;
        var guestMatch = await db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.Party!.ArchivedAt == null)
            .Select(x => new
            {
                x.Id,
                x.ArchivedAt,
                x.InvitationToken,
                PartyToken = x.Party!.InvitationToken,
                x.Party.RecipientName, x.Party.Honorific, ReceptionId = EF.Property<Guid?>(x, "ReceptionId"),
                Email = x.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                Phone = x.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                x.Party.Group, Groups = x.Party.Members.Where(p => p.ArchivedAt == null).Select(p => p.Group).ToArray()
            })
            .SingleOrDefaultAsync(ct);
        if (guestMatch is not null)
        {
            if (guestMatch.ArchivedAt is not null) return null;
            var resolvedToken = aPlusEnabled
                ? await EnsureInvitationTokenAsync(weddingId, guestMatch.Id, guestMatch.InvitationToken, ct)
                : guestMatch.InvitationToken ?? guestMatch.PartyToken;
            var voice = voices(guestMatch.ReceptionId, guestMatch.RecipientName, guestMatch.Honorific);
            return new InvitationRecipient(guestMatch.Id, voice.Name, guestMatch.Email, guestMatch.Phone, resolvedToken, "", guestMatch.Group, guestMatch.Groups) { Voice = voice };
        }
        if (!db.CurrentReceptionId.HasValue && !aPlusEnabled)
        {
            var party = await db.Set<Party>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.ArchivedAt == null
                    && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(ri => ri.PartyId == x.Id && ri.ArchivedAt == null
                        && (EF.Property<Guid?>(ri, "ReceptionId") == null
                            || db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r =>
                                r.Id == EF.Property<Guid?>(ri, "ReceptionId") && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE))))
                .Select(x => new { x.Id, x.RecipientName, x.Honorific,
                    Email = x.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                    Phone = x.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                    x.InvitationToken, x.Group, Groups = x.Members.Where(p => p.ArchivedAt == null).Select(p => p.Group).ToArray() })
                .SingleOrDefaultAsync(ct);
            if (party is null) return null;
            var token = await EnsurePartyTokenAsync(weddingId, party.Id, party.InvitationToken, ct);
            var voice = voices(null, party.RecipientName, party.Honorific);
            return new InvitationRecipient(party.Id, voice.Name, party.Email, party.Phone, token, "", party.Group, party.Groups) { Voice = voice };
        }
        return null;
    }

    public async Task<IReadOnlyList<InvitationRecipient>> FindRecipientsAsync(Guid weddingId,
        IReadOnlyList<Guid> guestIds, CancellationToken ct)
    {
        var aPlusEnabled = db.ReceptionContext?.Enabled == true;
        var voices = await VoicesAsync(weddingId, ct);
        var people = await MemberTargets(weddingId).Where(m => guestIds.Contains(m.MemberId)).ToListAsync(ct);
        var individual = new List<InvitationRecipient>();
        foreach (var m in people.DistinctBy(m => m.MemberId))
        {
            var voice = voices(m.ReceptionId, m.Name, ThankYouVoices.ResolveHonorific(m.Honorific, m.PartyHonorific));
            individual.Add(new(m.MemberId, voice.Name, m.Email, m.Phone,
                await EnsureInvitationTokenAsync(weddingId, m.InvitationId, m.Token, ct), "", m.Group, m.Groups) { Voice = voice });
        }
        var ids = guestIds.Except(individual.Select(m => m.Id)).ToArray();
        if (ids.Length == 0) return individual;
        var guestRows = await db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null && ids.Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                x.InvitationToken,
                PartyToken = x.Party!.InvitationToken,
                x.Party.RecipientName, x.Party.Honorific, ReceptionId = EF.Property<Guid?>(x, "ReceptionId"),
                Email = x.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                Phone = x.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                x.Party.Group, Groups = x.Party.Members.Where(p => p.ArchivedAt == null).Select(p => p.Group).ToArray()
            })
            .ToListAsync(ct);
        var guests = new List<InvitationRecipient>(guestRows.Count);
        foreach (var row in guestRows)
        {
            var tok = aPlusEnabled
                ? await EnsureInvitationTokenAsync(weddingId, row.Id, row.InvitationToken, ct)
                : row.InvitationToken ?? row.PartyToken;
            var voice = voices(row.ReceptionId, row.RecipientName, row.Honorific);
            guests.Add(new InvitationRecipient(row.Id, voice.Name, row.Email, row.Phone, tok, "", row.Group, row.Groups) { Voice = voice });
        }
        if (!db.CurrentReceptionId.HasValue && !aPlusEnabled)
        {
            var matchedIds = guests.Select(g => g.Id).ToHashSet();
            var missingIds = ids.Where(id => !matchedIds.Contains(id)
                && !db.Set<ReceptionInvitation>().Any(ri => ri.WeddingId == weddingId && ri.Id == id)).ToArray();
            if (missingIds.Length > 0)
            {
                var parties = await db.Set<Party>().AsNoTracking()
                    .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && missingIds.Contains(x.Id)
                        && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(ri => ri.PartyId == x.Id && ri.ArchivedAt == null
                            && (EF.Property<Guid?>(ri, "ReceptionId") == null
                                || db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r =>
                                    r.Id == EF.Property<Guid?>(ri, "ReceptionId") && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE))))
                    .Select(x => new { x.Id, x.RecipientName, x.Honorific,
                        Email = x.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                        Phone = x.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                        x.InvitationToken, x.Group, Groups = x.Members.Where(p => p.ArchivedAt == null).Select(p => p.Group).ToArray() })
                    .ToListAsync(ct);
                foreach (var party in parties)
                {
                    var token = await EnsurePartyTokenAsync(weddingId, party.Id, party.InvitationToken, ct);
                    var voice = voices(null, party.RecipientName, party.Honorific);
                    guests.Add(new InvitationRecipient(party.Id, voice.Name, party.Email, party.Phone, token, "", party.Group, party.Groups) { Voice = voice });
                }
            }
        }
        return guests.Concat(individual).ToArray();
    }

    public Task<InvitationBatchWriteResult> QueueAsync(Guid weddingId, Guid actorId, string idempotencyKey,
        QueueInvitationBatch input, InvitationDraftDto draft, string frontendUrl, string publicApiUrl, CancellationToken ct) =>
        QueueAsync(weddingId, actorId, idempotencyKey, input, draft, frontendUrl, publicApiUrl, ct, null);

    public async Task<InvitationBatchWriteResult> QueueAsync(Guid weddingId, Guid actorId, string idempotencyKey,
        QueueInvitationBatch input, InvitationDraftDto draft, string frontendUrl, string publicApiUrl, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope)
    {
        if (!Uri.TryCreate(frontendUrl, UriKind.Absolute, out var front) || front.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(front.UserInfo) || !string.IsNullOrEmpty(front.Query) || !string.IsNullOrEmpty(front.Fragment) ||
            !Uri.TryCreate(publicApiUrl, UriKind.Absolute, out var api) || api.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(api.UserInfo) || !string.IsNullOrEmpty(api.Query) || !string.IsNullOrEmpty(api.Fragment))
            throw new ApplicationProblemException(ProblemKind.Unavailable, "INVITATION_LINKS_NOT_CONFIGURED", "Public frontend and API URLs must be configured before queuing invitations.");

        if (db.CurrentReceptionId is { } receptionId)
            idempotencyKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{receptionId}:{idempotencyKey}")));
        var channels = input.Channels.Order(StringComparer.Ordinal).ToArray();
        var subject = string.IsNullOrWhiteSpace(input.Subject) ? draft.Subject : input.Subject.Trim();
        var emailContent = InvitationMessageTemplate.CleanLegacyCopy(input.Content ?? draft.Content);
        var smsContent = input.SmsContent ?? (channels.Contains("EMAIL", StringComparer.Ordinal)
            ? draft.SmsContent
            : input.Content ?? draft.SmsContent);
        if (channels.Contains("EMAIL", StringComparer.Ordinal) && !InvitationEmailRenderer.IsSafeGeneratedCopy(emailContent) ||
            channels.Contains("SMS", StringComparer.Ordinal) && !InvitationMessageTemplate.IsSafeSmsCopy(smsContent))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_INVITATION_TEMPLATE", "The invitation template is invalid for the selected channel.");
        var storedContent = channels.Contains("EMAIL", StringComparer.Ordinal) ? emailContent : smsContent;
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            { input.GuestIds, input.Group, Channels = channels, Subject = subject, EmailContent = emailContent,
                SmsContent = smsContent, draft.Version }))));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var prior = await db.InvitationSendBatches.AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.IdempotencyKey == idempotencyKey, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != requestHash)
                throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "Idempotency-Key was already used with a different request.");
            return new(prior.Id, true);
        }

        var scopedGroups = groupScope?.ToArray();
        var voices = await VoicesAsync(weddingId, ct);
        var targets = new List<(Guid? ReceptionInvitationId, Guid? PartyId, Guid TargetId, ThankYouVoice Voice, string? Email, string? Phone, string? InvitationToken)>();
        var requestedIds = input.GuestIds?.Distinct().ToArray() ?? [];
        var query = MemberTargets(weddingId);
        if (scopedGroups != null) query = query.Where(m => scopedGroups.Contains(m.Group) && !db.Set<Guest>().Any(person => person.PartyId == m.PartyId && person.ArchivedAt == null && !scopedGroups.Contains(person.Group)));
        if (input.Group is { } group) query = query.Where(m => m.Group == group);
        else query = query.Where(m => requestedIds.Contains(m.MemberId) || requestedIds.Contains(m.InvitationId));
        var members = await query.OrderBy(m => m.MemberId).Take(MessageRecipientLimits.Maximum + 1).ToListAsync(ct);
        var coveredPartyIds = members.Select(m => m.PartyId).ToHashSet();
        var matchedTargetIds = members.SelectMany(m => new[] { m.InvitationId, m.MemberId }).ToHashSet();
        var aPlusEnabled = db.ReceptionContext?.Enabled == true;
        var tokens = new Dictionary<Guid, string?>();
        foreach (var member in members)
        {
            if (!tokens.TryGetValue(member.InvitationId, out var token))
                tokens[member.InvitationId] = token = aPlusEnabled
                    ? await EnsureInvitationTokenAsync(weddingId, member.InvitationId, member.Token, ct)
                    : member.Token;
            targets.Add((member.InvitationId, null, member.MemberId, voices(member.ReceptionId, member.Name, ThankYouVoices.ResolveHonorific(member.Honorific, member.PartyHonorific)), member.Email, member.Phone, token));
        }

        if (!db.CurrentReceptionId.HasValue && !aPlusEnabled)
        {
            var weddingDesignPublished = await db.WeddingSettings.AsNoTracking().AnyAsync(s =>
                s.WeddingId == weddingId && s.InvitationDesignStatus == InviteMe.Domain.Weddings.InvitationPublicationStatus.PUBLISHED &&
                s.InvitationPublishedSnapshotJson != null, ct);
            var partyQuery = db.Set<Party>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null
                && !coveredPartyIds.Contains(x.Id)
                && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(ri => ri.PartyId == x.Id && ri.ArchivedAt == null
                    && (EF.Property<Guid?>(ri, "ReceptionId") == null
                        || db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r =>
                            r.Id == EF.Property<Guid?>(ri, "ReceptionId") && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE
                            && (weddingDesignPublished || db.Set<ReceptionInvitationDesign>().Any(d =>
                                d.WeddingId == weddingId && d.ReceptionId == r.Id &&
                                d.Status == InviteMe.Domain.Weddings.InvitationPublicationStatus.PUBLISHED &&
                                d.PublishedSnapshotJson != null))))));
            if (scopedGroups is not null)
                partyQuery = partyQuery.Where(x => x.Members.All(person => person.ArchivedAt != null || scopedGroups.Contains(person.Group)));
            if (input.Group is { } pGroup)
            {
                partyQuery = partyQuery.Where(x => x.Group == pGroup);
                var parties = await partyQuery.Include(x => x.Members).OrderBy(x => x.Id).Take(MessageRecipientLimits.Maximum + 1).ToListAsync(ct);
                foreach (var p in parties)
                {
                    var token = await EnsurePartyTokenAsync(weddingId, p.Id, p.InvitationToken, ct);
                    targets.Add(((Guid?)null, (Guid?)p.Id, p.Id, voices(null, p.RecipientName, p.Honorific), PartyContacts.FirstEmail(p.Members), PartyContacts.FirstPhone(p.Members), token));
                }
            }
            else
            {
                var remainingIds = input.GuestIds!.Distinct().Where(id => !matchedTargetIds.Contains(id)).ToArray();
                if (remainingIds.Length > 0)
                {
                    partyQuery = partyQuery.Where(x => remainingIds.Contains(x.Id));
                    var parties = await partyQuery.Include(x => x.Members).OrderBy(x => x.Id).Take(MessageRecipientLimits.Maximum + 1).ToListAsync(ct);
                    foreach (var p in parties)
                    {
                        var token = await EnsurePartyTokenAsync(weddingId, p.Id, p.InvitationToken, ct);
                        targets.Add(((Guid?)null, (Guid?)p.Id, p.Id, voices(null, p.RecipientName, p.Honorific), PartyContacts.FirstEmail(p.Members), PartyContacts.FirstPhone(p.Members), token));
                    }
                }
            }
        }

        if (targets.Count == 0)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "NO_INVITATION_RECIPIENTS", "No guests matched the selection.");
        if (targets.Count > MessageRecipientLimits.Maximum)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_BATCH_TOO_LARGE", $"A batch can contain at most {MessageRecipientLimits.Maximum} guests.");
        if (requestedIds.Except(matchedTargetIds).Except(targets.Select(t => t.TargetId)).Any())
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more guests are unavailable in this wedding.");
        if (targets.Any(x => x.InvitationToken is not { Length: 64 }))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_INVITATION_TOKEN_REQUIRED", "Every selected guest must have an invitation link before sending.");

        var weddingContext = await WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");

        var deliveries = targets.SelectMany(t => channels.Select(channel => new {
            Target = t, Channel = channel,
            Address = channel == "EMAIL" ? t.Email?.Trim() : string.IsNullOrWhiteSpace(t.Phone) ? null : NormalizeSmsPhone(t.Phone)
        })).Where(d => !string.IsNullOrWhiteSpace(d.Address))
          .DistinctBy(d => (d.Target.ReceptionInvitationId, d.Target.PartyId, d.Channel, d.Address!.ToUpperInvariant())).ToArray();
        if (deliveries.Length == 0 || targets.Any(t => requestedIds.Contains(t.TargetId) &&
            channels.All(c => string.IsNullOrWhiteSpace(c == "EMAIL" ? t.Email : t.Phone))))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_CONTACT_REQUIRED", "Missing contact for the requested channel.");
        foreach (var channel in channels)
            await entitlements.RequireQuotaAsync(weddingId, channel == "EMAIL" ? PlanQuota.EmailInvites : PlanQuota.SmsInvites,
                deliveries.Count(d => d.Channel == channel), ct);

        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, RequestedBy = actorId, IdempotencyKey = idempotencyKey,
            RequestHash = requestHash, Subject = subject, ContentTemplate = storedContent, Channels = string.Join(',', channels), CreatedAt = clock.GetUtcNow()
        };
        db.InvitationSendBatches.Add(batch);
        var apiBase = api.ToString().TrimEnd('/');
        var frontBase = front.ToString().TrimEnd('/');
        foreach (var delivery in deliveries)
        {
            var guest = delivery.Target;
            var channel = delivery.Channel;
            var rsvp = $"{frontBase}/invite/{guest.InvitationToken}";
            var qr = $"{apiBase}/api/guest-invitations/{guest.InvitationToken}/qr?format=png";
                var channelContent = channel == "EMAIL" ? emailContent : InvitationMessageTemplate.AddressSms(smsContent, guest.Voice);
                var email = channel == "EMAIL"
                    ? InvitationEmailRenderer.Render(weddingId, weddingContext.CoupleNames, guest.Voice.Name, emailContent,
                        weddingContext.EventDateTime, weddingContext.VenueName, weddingContext.VenueAddress, weddingContext.TimeZoneId,
                        weddingContext.CoverImageUrl, publicApiUrl, rsvp, qr, weddingContext.ReceptionName, guest.Voice)
                    : null;
                if (channel == "SMS")
                {
                    if (!InvitationMessageTemplate.HasSmsTemplateTokens(channelContent))
                    {
                        var availableCopyUnits = InvitationMessageTemplate.MaxSmsCopyUnitsForRecipient(
                            guest.Voice.Name, weddingContext.CoupleNames, weddingContext.EventDateTime,
                            weddingContext.TimeZoneId, rsvp, weddingContext.WeddingTitle, weddingContext.ReceptionName,
                            weddingContext.VenueName, weddingContext.VenueAddress);
                        if (availableCopyUnits < 0)
                            throw new ApplicationProblemException(ProblemKind.BusinessRule, "SMS_RECIPIENT_DETAILS_TOO_LONG",
                                "A selected guest's name, wedding, reception, and venue details plus RSVP link exceed the six-part SMS limit.");

                        var effectiveCopy = InvitationMessageTemplate.EffectiveSmsCopy(channelContent);
                        if (effectiveCopy.Length > availableCopyUnits)
                            throw new ApplicationProblemException(ProblemKind.BusinessRule, "SMS_COPY_WILL_BE_SHORTENED",
                                "The invitation copy does not fit every selected recipient. Shorten or regenerate the SMS before sending.");
                    }
                }
                var rendered = channel == "EMAIL"
                    ? ThankYouPronouns.Address(emailContent, guest.Voice)
                    : InvitationMessageTemplate.RenderSms(channelContent, guest.Voice.Name, weddingContext.CoupleNames,
                        weddingContext.EventDateTime, weddingContext.TimeZoneId, rsvp, weddingContext.WeddingTitle,
                        weddingContext.ReceptionName, weddingContext.VenueName, weddingContext.VenueAddress);
                if (channel == "SMS" && SmsSegmentCounter.CountSegments(rendered) > InvitationMessageTemplate.MaxSmsSegments)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "SMS_CONTENT_TOO_LONG",
                        "The personalized SMS exceeds the six-part GSM-7/UCS-2 limit. Shorten the invitation copy; the personal link cannot be shortened automatically.");
                var jobId = Guid.NewGuid();
                var recipientValue = delivery.Address!;
                var createdAt = clock.GetUtcNow();
                db.InvitationSendJobs.Add(new InvitationSendJob
                {
                    Id = jobId, BatchId = batch.Id, WeddingId = weddingId,
                    ReceptionInvitationId = guest.ReceptionInvitationId, PartyId = guest.PartyId,
                MemberId = guest.ReceptionInvitationId.HasValue ? guest.TargetId : null,
                    Channel = channel, Recipient = recipientValue,
                    Subject = InvitationMessageTemplate.PersonalizeSubject(ThankYouPronouns.Address(subject, guest.Voice), guest.Voice.Name, weddingContext.CoupleNames),
                    Content = rendered, RsvpLink = rsvp, QrLink = channel == "EMAIL" ? qr : "",
                    EmailHtmlContent = email?.Html, EmailPlainTextContent = email?.PlainText,
                    Status = "PENDING", NextAttemptAt = createdAt, CreatedAt = createdAt
                });
                if (!db.CurrentReceptionId.HasValue && guest.PartyId.HasValue)
                {
                    db.Set<InviteMe.Domain.Weddings.InvitationDeliveryConsumption>().Add(new()
                    {
                        JobId = jobId, WeddingId = weddingId, ReceptionId = Guid.Empty,
                        Channel = channel, CreatedAt = createdAt, ProviderStatus = "PENDING",
                        RecipientCorrelation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipientValue)))
                    });
                }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_send_batches", batch.Id, "INVITATIONS_QUEUED", actorId,
            metadata: JsonSerializer.Serialize(new { guestCount = targets.Count, channelCount = channels.Length, channels })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(batch.Id, false);
    }

    public Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct) =>
        BatchAsync(weddingId, batchId, ct, null);

    public async Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope)
    {
        var batch = await db.InvitationSendBatches.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == batchId && x.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_BATCH_NOT_FOUND", "Invitation batch not found.");
        var scopedIds = groupScope?.ToArray();
        var jobsQuery = db.InvitationSendJobs.AsNoTracking().Where(x => x.BatchId == batchId);
        if (scopedIds is not null)
        {
            jobsQuery = jobsQuery.Where(x =>
                (x.ReceptionInvitationId != null && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(g => g.Id == x.ReceptionInvitationId && g.Party!.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group))))
                || (x.PartyId != null && db.Set<Party>().Any(p => p.Id == x.PartyId && p.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))));
        }
        var jobs = await jobsQuery.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new InvitationSendJobDto(x.Id, (x.MemberId ?? x.ReceptionInvitationId ?? x.PartyId)!.Value, x.Channel, x.Recipient, x.Status,
                x.AttemptCount, x.SentAt, x.LastErrorCode, x.ProviderAcceptedAt, x.DeliveredAt)).ToListAsync(ct);
        var sent = jobs.Count(x => x.Status is "SENT" or "DELIVERED");
        var accepted = jobs.Count(x => x.Status == "ACCEPTED");
        var delivered = jobs.Count(x => x.Status == "DELIVERED");
        var simulated = jobs.Count(x => x.Status == "SIMULATED");
        var unknown = jobs.Count(x => x.Status is "UNKNOWN" or "REVIEW_REQUIRED");
        var failed = jobs.Count(x => x.Status == "FAILED");
        var pending = jobs.Count(x => x.Status is "PENDING" or "SENDING");
        // ACCEPTED means the provider accepted the SMS request, but there is no carrier
        // delivery result yet. Keep it distinct from jobs still waiting in our own queue.
        var status = jobs.Count == 0 ? "SENT" : pending > 0 ? "PENDING" : unknown > 0 ? "NEEDS_REVIEW" :
            failed == jobs.Count ? "FAILED" : failed > 0 ? "PARTIAL_FAILED" : accepted > 0 ? "ACCEPTED" :
            simulated == jobs.Count ? "SIMULATED" : simulated > 0 ? "COMPLETED" :
            delivered == jobs.Count ? "DELIVERED" : "SENT";
        return new(batch.Id, status, jobs.Count, sent, failed, pending, batch.CreatedAt, jobs,
            accepted, delivered, unknown, simulated);
    }

    public async Task<IReadOnlyList<InvitationSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        var batches = await db.InvitationSendBatches.AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .Select(x => new { x.Id, x.Channels, x.CreatedAt })
            .ToListAsync(ct);
        if (batches.Count == 0) return [];
        var batchIds = batches.Select(b => b.Id).ToArray();
        var scopedIds = groupScope?.ToArray();
        var jobsQuery = db.InvitationSendJobs.AsNoTracking().Where(x => batchIds.Contains(x.BatchId));
        if (scopedIds is not null)
        {
            jobsQuery = jobsQuery.Where(x =>
                (x.ReceptionInvitationId != null && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(g => g.Id == x.ReceptionInvitationId && g.Party!.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group))))
                || (x.PartyId != null && db.Set<Party>().Any(p => p.Id == x.PartyId && p.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))));
        }
        var jobsByBatch = (await jobsQuery
            .Select(x => new { x.BatchId, x.Status })
            .ToListAsync(ct))
            .ToLookup(x => x.BatchId);
        var summaries = new List<InvitationSendBatchSummaryDto>(batches.Count);
        foreach (var batch in batches)
        {
            var jobs = jobsByBatch[batch.Id].ToList();
            if (scopedIds is not null && jobs.Count == 0) continue;
            var sent = jobs.Count(x => x.Status is "SENT" or "DELIVERED");
            var accepted = jobs.Count(x => x.Status == "ACCEPTED");
            var delivered = jobs.Count(x => x.Status == "DELIVERED");
            var simulated = jobs.Count(x => x.Status == "SIMULATED");
            var unknown = jobs.Count(x => x.Status is "UNKNOWN" or "REVIEW_REQUIRED");
            var failed = jobs.Count(x => x.Status == "FAILED");
            var pending = jobs.Count(x => x.Status is "PENDING" or "SENDING");
            var status = jobs.Count == 0 ? "SENT" : pending > 0 ? "PENDING" : unknown > 0 ? "NEEDS_REVIEW" :
                failed == jobs.Count ? "FAILED" : failed > 0 ? "PARTIAL_FAILED" : accepted > 0 ? "ACCEPTED" :
                simulated == jobs.Count ? "SIMULATED" : simulated > 0 ? "COMPLETED" :
                delivered == jobs.Count ? "DELIVERED" : "SENT";
            summaries.Add(new InvitationSendBatchSummaryDto(batch.Id, status, batch.Channels, jobs.Count, sent, failed,
                pending, batch.CreatedAt, accepted, delivered, unknown, simulated));
        }
        return summaries;
    }

    public Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, Guid actorId, CancellationToken ct) =>
        RetryFailedAsync(weddingId, batchId, actorId, ct, null);

    public async Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var batch = await db.InvitationSendBatches.AsNoTracking().SingleOrDefaultAsync(x => x.Id == batchId && x.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_BATCH_NOT_FOUND", "Invitation batch not found.");
        var scopedIds = groupScope?.ToArray();
        var rows = await (from job in db.InvitationSendJobs
                          where job.BatchId == batch.Id && job.Status == "FAILED" && (
                              (job.ReceptionInvitationId != null && db.Set<ReceptionInvitation>().Any(g =>
                                  g.Id == job.ReceptionInvitationId && g.ArchivedAt == null && g.Party!.ArchivedAt == null
                                  && (scopedIds == null || g.Party.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group))))) ||
                              (job.PartyId != null && db.Set<Party>().Any(p =>
                                  p.Id == job.PartyId && p.ArchivedAt == null
                                  && (scopedIds == null || p.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))
                                  && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(ri =>
                                      ri.PartyId == p.Id && ri.ArchivedAt == null
                                      && (EF.Property<Guid?>(ri, "ReceptionId") == null
                                          || db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r =>
                                              r.Id == EF.Property<Guid?>(ri, "ReceptionId") && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE))))))
                          select job).ToListAsync(ct);
        var invIds = rows.Where(r => r.ReceptionInvitationId.HasValue).Select(r => r.ReceptionInvitationId!.Value).Distinct().ToArray();
        var partyIds = rows.Where(r => r.PartyId.HasValue).Select(r => r.PartyId!.Value).Distinct().ToArray();
        var invContacts = invIds.Length == 0
            ? []
            : await db.Set<ReceptionInvitation>().AsNoTracking().Where(g => invIds.Contains(g.Id))
                .Select(g => new { g.Id,
                    Email = g.Party!.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                    Phone = g.Party!.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault() }).ToDictionaryAsync(x => x.Id, ct);
        var partyContacts = partyIds.Length == 0
            ? []
            : await db.Set<Party>().AsNoTracking().Where(p => partyIds.Contains(p.Id))
                .Select(p => new { p.Id,
                    Email = p.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                    Phone = p.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault() }).ToDictionaryAsync(x => x.Id, ct);
        var memberIds = rows.Where(x => x.MemberId.HasValue).Select(x => x.MemberId!.Value).ToArray();
        var memberContacts = await MemberTargets(weddingId).Where(m => memberIds.Contains(m.MemberId))
            .ToDictionaryAsync(m => (m.MemberId, m.InvitationId), ct);
        var retriedCount = 0;
        foreach (var row in rows)
        {
            var (email, phone) = row.ReceptionInvitationId is { } rid && invContacts.TryGetValue(rid, out var ic)
                ? (ic.Email, ic.Phone)
                : row.PartyId is { } pid && partyContacts.TryGetValue(pid, out var pc)
                    ? (pc.Email, pc.Phone)
                    : (null, null);
            if (row.MemberId is { } memberId)
            {
                if (row.ReceptionInvitationId is not { } invitationId ||
                    !memberContacts.TryGetValue((memberId, invitationId), out var current)) continue;
                (email, phone) = (current.Email, current.Phone);
            }
            var latestRecipient = row.Channel == "EMAIL"
                ? (string.IsNullOrWhiteSpace(email) ? null : email.Trim())
                : (string.IsNullOrWhiteSpace(phone) ? null : NormalizeSmsPhone(phone));
            if (string.IsNullOrWhiteSpace(latestRecipient)) continue;
            if (row.MemberId.HasValue && !string.Equals(row.Recipient, latestRecipient, StringComparison.OrdinalIgnoreCase)) continue;
            row.Recipient = latestRecipient;
            row.Status = "PENDING";
            row.NextAttemptAt = clock.GetUtcNow();
            row.LastErrorCode = null;
            row.LeaseId = null;
            row.LeaseUntil = null;
            row.AttemptCount = 0;
            row.ProviderMessageId = null; row.ProviderName = null; row.ProviderAcceptedAt = null;
            row.ProviderStatusUpdatedAt = null; row.DeliveredAt = null;
            retriedCount++;
        }
        if (retriedCount > 0)
        {
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_send_batches", batchId, "INVITATIONS_RETRY_REQUESTED", actorId,
                metadata: JsonSerializer.Serialize(new { count = retriedCount })));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return retriedCount;
    }

    public async Task RecordTestSendAsync(Guid weddingId, Guid guestId, Guid actorId, CancellationToken ct)
    {
        var entityType = !db.CurrentReceptionId.HasValue && await db.Set<Party>().AnyAsync(p => p.Id == guestId && p.WeddingId == weddingId, ct)
            ? "parties" : "reception_invitations";
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, entityType, guestId, "INVITATION_TEST_SENT", actorId,
            metadata: JsonSerializer.Serialize(new { channel = "EMAIL" })));
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<InvitationOutboundMessage>> ClaimDueAsync(Guid leaseId, int limit, CancellationToken ct,
        bool smsEnabled = true, string? smsProviderName = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE inviteme.invitation_send_jobs AS job
            SET status = 'REVIEW_REQUIRED', last_error_code = 'SMS_SEND_OUTCOME_UNKNOWN', lease_id = NULL, lease_until = NULL
            FROM inviteme.weddings AS wedding
            WHERE job.wedding_id = wedding.id AND wedding.status <> 'ARCHIVED'
              AND job.status = 'SENDING' AND job.channel = 'SMS' AND job.provider_name = 'TEXTBEE' AND job.lease_until <= {now}
            """, ct);
        var jobs = await db.InvitationSendJobs.FromSqlInterpolated($"""
            SELECT job.* FROM inviteme.invitation_send_jobs AS job
            JOIN inviteme.weddings AS wedding ON wedding.id = job.wedding_id
            WHERE wedding.status <> 'ARCHIVED'
              AND (job.reception_invitation_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.reception_invitations ri JOIN inviteme.parties rp ON rp."Id" = ri."WeddingGuestId" WHERE ri."Id" = job.reception_invitation_id AND ri."ArchivedAt" IS NULL AND rp."ArchivedAt" IS NULL))
              AND (job.party_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.parties p WHERE p."Id" = job.party_id AND p."ArchivedAt" IS NULL AND EXISTS (SELECT 1 FROM inviteme.reception_invitations ri WHERE ri."WeddingGuestId" = p."Id" AND ri."ArchivedAt" IS NULL AND (ri.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.wedding_receptions r WHERE r."Id" = ri.reception_id AND r."WeddingId" = job.wedding_id AND r."Status" = 'ACTIVE')))))
              AND (job.reception_id IS NULL OR ({db.ReceptionContext != null && db.ReceptionContext.Enabled} AND EXISTS (SELECT 1 FROM inviteme.wedding_receptions r WHERE r."Id" = job.reception_id AND r."WeddingId" = job.wedding_id AND r."Status" = 'ACTIVE')))
              AND (job.reception_id IS NULL OR (NOT EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=job.id AND d."Kind"='INVITATION' AND d."Resolution"='UNCERTAIN' AND d."ResolvedAt" IS NULL)
                  AND (job.status <> 'SENDING' OR EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=job.id AND d."Kind"='INVITATION' AND d."LeaseId"=job.lease_id AND d."AdmittedAt" IS NULL))))
              AND ((job.status = 'PENDING' AND job.next_attempt_at <= {now}) OR
                   (job.status = 'SENDING' AND job.lease_until <= {now} AND (job.channel = 'EMAIL' OR job.provider_name = 'MOCK')))
              AND (job.channel = 'EMAIL' OR (job.channel = 'SMS' AND {smsEnabled}))
            ORDER BY job.next_attempt_at, job.created_at, job.id
            LIMIT {limit} FOR UPDATE OF job SKIP LOCKED
            """).IgnoreQueryFilters().ToListAsync(ct);
        foreach (var job in jobs)
        {
            job.Status = "SENDING";
            job.ProviderName = job.Channel == "SMS" ? (smsProviderName ?? "UNKNOWN").ToUpperInvariant() : "SMTP";
            job.LeaseId = leaseId;
            job.LeaseUntil = now.AddMinutes(2);
            job.AttemptCount++;
        }
        if (jobs.Count > 0) await db.SaveInvitationDeliveryAsync(ct);
        await tx.CommitAsync(ct);
        return jobs.Select(x => new InvitationOutboundMessage(x.Id, x.WeddingId, x.Channel, x.Recipient,
            x.Subject, x.Content, x.RsvpLink, x.QrLink, EmailHtmlContent: x.EmailHtmlContent,
            EmailPlainTextContent: x.EmailPlainTextContent)).ToArray();
    }

    public async Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct)
    {
        var candidate = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking().Where(j => j.Id == jobId)
            .Select(j => new { j.WeddingId, j.MemberId, j.ReceptionInvitationId, j.Channel, j.Recipient, j.RsvpLink, ReceptionId = EF.Property<Guid?>(j, "ReceptionId") }).SingleOrDefaultAsync(ct);
        if (candidate?.MemberId is { } id)
        {
            var current = await (from m in db.Set<Guest>()
                join i in db.Set<ReceptionInvitation>().IgnoreQueryFilters() on m.ReceptionInvitationId equals (Guid?)i.Id
                where i.WeddingId == candidate.WeddingId && i.Id == candidate.ReceptionInvitationId
                    && i.ArchivedAt == null && i.Party!.ArchivedAt == null && m.PartyId == i.PartyId && m.Id == id && m.ArchivedAt == null
                select new { m.Email, m.Phone, i.InvitationToken }).SingleOrDefaultAsync(ct);
            if (current?.InvitationToken is not { } token || !candidate.RsvpLink.EndsWith("/" + token, StringComparison.Ordinal)) return false;
            var destination = candidate.Channel == "EMAIL" ? current.Email?.Trim() : string.IsNullOrWhiteSpace(current.Phone) ? null : NormalizeSmsPhone(current.Phone);
            if (!string.Equals(destination, candidate.Recipient, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return candidate is not null && await ReceptionDispatchPersistence.Admit(db, candidate.WeddingId, candidate.ReceptionId,
            jobId, "INVITATION", leaseId, clock.GetUtcNow(), () => db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking().AnyAsync(j =>
                j.Id == jobId && j.LeaseId == leaseId && j.Status == "SENDING" && j.LeaseUntil > clock.GetUtcNow(), ct), ct);
    }

    public Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerMessageId, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, "ACCEPTED", providerName, providerMessageId, null, ct);

    public Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerMessageId, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, "SIMULATED", "MOCK", providerMessageId, null, ct);

    public Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, "UNKNOWN", null, null, code, ct);

    private async Task UpdateSmsLeaseAsync(Guid jobId, Guid leaseId, string status, string? providerName,
        string? providerMessageId, string? errorCode, CancellationToken ct)
    {
        var job = await db.InvitationSendJobs.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == "SENDING", ct);
        if (job is null) { await LateResult(jobId, leaseId, status, providerName, providerMessageId, errorCode, ct); return; }
        var now = clock.GetUtcNow();
        job.Status = status; job.ProviderName = providerName ?? job.ProviderName; job.ProviderMessageId = providerMessageId;
        job.LastErrorCode = errorCode;
        job.ProviderStatusUpdatedAt = status is "ACCEPTED" or "UNKNOWN" ? null : now;
        if (status == "ACCEPTED") job.ProviderAcceptedAt = now;
        job.LeaseId = null; job.LeaseUntil = null;
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "invitation_send_jobs", job.Id,
            status == "ACCEPTED" ? "INVITATION_SMS_ACCEPTED" : status == "SIMULATED" ? "INVITATION_SMS_SIMULATED" : "INVITATION_SMS_OUTCOME_UNKNOWN", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, status, provider = job.ProviderName })));
        await db.SaveInvitationDeliveryAsync(ct);
    }

    public async Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerMessageId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.InvitationSendJobs.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == "SENDING", ct);
        if (job is null) { await LateResult(jobId, leaseId, "SENT", "SMTP", providerMessageId, null, ct); await tx.CommitAsync(ct); return; }
        job.Status = "SENT";
        job.SentAt = clock.GetUtcNow();
        job.ProviderMessageId = providerMessageId;
        job.LeaseId = null;
        job.LeaseUntil = null;
        job.LastErrorCode = null;
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "invitation_send_jobs", job.Id, "INVITATION_SENT", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, job.AttemptCount })));
        await db.SaveInvitationDeliveryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.InvitationSendJobs.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == "SENDING", ct);
        if (job is null) { await LateResult(jobId, leaseId, "FAILED", null, null, code, ct); await tx.CommitAsync(ct); return; }
        var canRetry = retry && job.AttemptCount < 5;
        job.LastErrorCode = code;
        job.LeaseId = null;
        job.LeaseUntil = null;
        if (canRetry)
        {
            job.Status = "PENDING";
            job.NextAttemptAt = clock.GetUtcNow().AddSeconds(Math.Min(300, 15 * (1 << Math.Min(job.AttemptCount - 1, 4))));
        }
        else
        {
            job.Status = "FAILED";
        }
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "invitation_send_jobs", job.Id,
            canRetry ? "INVITATION_DELIVERY_RETRY_SCHEDULED" : "INVITATION_DELIVERY_FAILED", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, code, job.AttemptCount })));
        await db.SaveInvitationDeliveryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task LateResult(Guid jobId, Guid lease, string status, string? provider, string? providerId, string? error, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var liveJob = await db.InvitationSendJobs.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.Id == jobId, ct);
        var receipt = await db.Set<InviteMe.Domain.Weddings.ReceptionDispatchReceipt>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.JobId == jobId && r.Kind == "INVITATION" && r.LeaseId == lease, ct);
        if (receipt is null && liveJob is null) return;

        if (receipt is not null)
            await ReceptionDispatchPersistence.Result(db, jobId, "INVITATION", lease, status, provider, providerId, now, error, ct);

        if (liveJob is not null && liveJob.Status is "REVIEW_REQUIRED" or "UNKNOWN")
        {
            liveJob.ProviderName = provider ?? liveJob.ProviderName;
            liveJob.ProviderMessageId ??= providerId;
            if (status is "ACCEPTED" or "SENT" or "SIMULATED" or "FAILED")
            {
                liveJob.Status = status;
                liveJob.LastErrorCode = status == "FAILED" ? error : null;
                liveJob.LeaseId = null;
                liveJob.LeaseUntil = null;
                if (status == "ACCEPTED") liveJob.ProviderAcceptedAt ??= now;
                if (status == "SENT") { liveJob.SentAt ??= now; liveJob.ProviderStatusUpdatedAt = now; }
                if (status == "SIMULATED") liveJob.ProviderStatusUpdatedAt = now;
            }
        }

        if (await db.Set<InviteMe.Domain.Weddings.InvitationDeliveryConsumption>().FindAsync([jobId], ct) is { } evidence)
        {
            if (receipt is not null)
            {
                var finalReceipt = await db.Set<InviteMe.Domain.Weddings.ReceptionDispatchReceipt>().FindAsync([receipt.AttemptId], ct);
                var current = await db.Set<InviteMe.Domain.Weddings.ReceptionDispatch>().FindAsync([jobId, "INVITATION"], ct);
                if (current?.AttemptId == receipt.AttemptId && finalReceipt is not null)
                {
                    evidence.ProviderName = finalReceipt.ProviderName;
                    evidence.ProviderMessageId = finalReceipt.ProviderMessageId;
                    evidence.ProviderStatus = finalReceipt.Status;
                    evidence.ProviderStatusUpdatedAt = finalReceipt.StatusUpdatedAt;
                }
            }
            else if (liveJob is not null)
            {
                evidence.ProviderName = liveJob.ProviderName ?? provider ?? evidence.ProviderName;
                evidence.ProviderMessageId ??= liveJob.ProviderMessageId ?? providerId;
                evidence.ProviderStatus = liveJob.Status;
                evidence.ProviderStatusUpdatedAt = now;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<InvitationDraft?> ReadDraft(Guid weddingId, CancellationToken ct)
    {
        if (!db.CurrentReceptionId.HasValue)
            return await db.InvitationDrafts.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        var row = await ReceptionInvitationPersistence.Find(db, weddingId, ct);
        return row?.MessageDraftJson is { } json ? JsonSerializer.Deserialize<InvitationDraft>(json) : null;
    }

    private static InvitationDraftDto Dto(InvitationDraft x) => new(x.WeddingId, x.Subject,
        InvitationMessageTemplate.CleanLegacyCopy(x.Content), x.Version,
        x.UsedFallback, InvitationMessageTemplate.NormalizeSmsCopy(x.SmsContent),
        x.SmsUsedFallback && !InvitationMessageTemplate.IsSmsStarterCopy(x.SmsContent));

    private static string NormalizeSmsPhone(string? value)
    {
        try { return VietnamesePhoneNumber.ToE164(value ?? ""); }
        catch (ArgumentException) { throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_PHONE_INVALID", "A selected guest has an invalid SMS phone number."); }
    }

    private static string CoupleNames(string title, string? websiteJson)
    {
        if (websiteJson is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(websiteJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("partnerOne", out var p1) && root.TryGetProperty("partnerTwo", out var p2) &&
                    p1.ValueKind == JsonValueKind.String && p2.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(p1.GetString()) && !string.IsNullOrWhiteSpace(p2.GetString()))
                    return $"{p1.GetString()!.Trim()} & {p2.GetString()!.Trim()}";
                if (root.TryGetProperty("nodes", out var nodes) && nodes.TryGetProperty("ROOT", out var frame) &&
                    frame.TryGetProperty("props", out var props) && props.TryGetProperty("cover", out var cover) &&
                    cover.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(names.GetString()))
                    return names.GetString()!.Replace("\r", "").Replace("\n", " ").Trim();
            }
            catch (JsonException) { }
        }
        return title;
    }

    private async Task LockWedding(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        if (wedding is null || !wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding is closed.");
    }
}
