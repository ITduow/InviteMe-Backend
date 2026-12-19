using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionDeletionStore
{
    private async Task Purge(ReceptionDeletionOperation op, CancellationToken ct)
    {
        var w = op.WeddingId; var r = op.ReceptionId;
        await Owned<ReceptionArrivalRecord>(w, r).ExecuteDeleteAsync(ct);
        var guests = await Owned<ReceptionInvitation>(w, r).Include(g => g.Party).AsNoTracking().ToListAsync(ct);
        var ids = guests.Select(g => g.Id).ToArray(); var names = guests.ToDictionary(g => g.Id, g => g.Party!.RecipientName);
        var participants = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.InvitationId)).ToListAsync(ct);
        var participantIds = participants.Select(p => p.Id).ToArray();
        var placeIds = await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(p => ids.Contains(p.InvitationId)).Select(p => p.Id).ToListAsync(ct);
        var tableIds = await Owned<SeatingTable>(w, r).Select(t => t.Id).ToListAsync(ct);
        var rsvpIds = await Owned<RsvpResponse>(w, r).Select(x => x.Id).ToListAsync(ct);
        var assignments = await db.Set<SeatAssignment>().AsNoTracking().Where(a => placeIds.Contains(a.PlaceId) || tableIds.Contains(a.TableId)).ToListAsync(ct);
        if (await db.Set<GuestImportTask>().IgnoreQueryFilters().AnyAsync(t => t.ReceptionInvitationId.HasValue && ids.Contains(t.ReceptionInvitationId.Value) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            await db.Set<RsvpResponseHistory>().AnyAsync(h => rsvpIds.Contains(h.RsvpId) && h.ActorGuestId.HasValue && !ids.Contains(h.ActorGuestId.Value), ct) ||
            await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(t => ids.Contains(t.GuestId) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            await db.Set<RsvpReminder>().IgnoreQueryFilters().AnyAsync(t => ids.Contains(t.GuestId) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            assignments.Any(a => !placeIds.Contains(a.PlaceId) || !tableIds.Contains(a.TableId)) ||
            await db.Set<RsvpResponseHistory>().AnyAsync(h => h.ActorGuestId.HasValue && ids.Contains(h.ActorGuestId.Value) && !rsvpIds.Contains(h.RsvpId), ct) ||
            await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(j => j.ReceptionInvitationId.HasValue && ids.Contains(j.ReceptionInvitationId.Value) &&
                (j.WeddingId != w || EF.Property<Guid?>(j, "ReceptionId") != r), ct) ||
            await db.Set<GuestCheckIn>().IgnoreQueryFilters().AnyAsync(c => ids.Contains(c.GuestId) && (c.WeddingId != w || EF.Property<Guid?>(c, "ReceptionId") != r), ct))
            throw PlanningPersistence.Conflict("RECEPTION_REFERENCE_CONFLICT");

        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({Gifts.GiftStore.GiftCodeReservationLock})", ct);
        foreach (var guest in guests)
        {
            if (guest.InvitationToken is { } token)
            {
                var digest = PublicTokenPersistence.Digest(token);
                if (!await db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                    db.Add(new RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = r, RevokedAt = clock.GetUtcNow() });
            }
            if (guest.GiftTransferCode is { } code)
            {
                var retired = await db.Set<RetiredGiftReference>().FindAsync([code], ct);
                if (retired is not null && (retired.WeddingId != w || retired.SourceGuestId != guest.Id)) throw PlanningPersistence.Conflict("GIFT_REFERENCE_CONFLICT");
                if (retired is null) db.Add(new RetiredGiftReference { Code = code, WeddingId = w, SourceGuestId = guest.Id,
                    GiverNameSnapshot = guest.Party!.RecipientName, RetiredAt = clock.GetUtcNow() });
            }
        }
        var gifts = await db.Set<Gift>().Where(g => g.WeddingId == w &&
            (g.ReceptionId == r || (g.GuestId.HasValue && ids.Contains(g.GuestId.Value)) || (g.ParticipantId.HasValue && participantIds.Contains(g.ParticipantId.Value)))).ToListAsync(ct);
        var candidateDemoGiftIds = gifts.Where(g => DemoMarkers.IsDemoGift(g.Message)).Select(g => g.Id).ToArray();
        HashSet<Guid> matchedGiftIds = candidateDemoGiftIds.Length == 0
            ? []
            : (await db.Set<GiftTransaction>().AsNoTracking()
                .Where(t => t.GiftId.HasValue && candidateDemoGiftIds.Contains(t.GiftId.Value))
                .Select(t => t.GiftId!.Value)
                .ToListAsync(ct)).ToHashSet();
        var demoGifts = gifts.Where(g => DemoMarkers.IsDemoGift(g.Message) && !matchedGiftIds.Contains(g.Id)).ToList();
        if (demoGifts.Count > 0)
            db.RemoveRange(demoGifts);
        var realGifts = demoGifts.Count == 0 ? gifts : gifts.Except(demoGifts).ToList();
        foreach (var gift in realGifts)
        {
            if (gift.ReceptionId == r)
                gift.RetireReception();
            if ((gift.GuestId.HasValue && ids.Contains(gift.GuestId.Value)) || (gift.ParticipantId.HasValue && participantIds.Contains(gift.ParticipantId.Value)))
            {
                var source = gift.GuestId is { } gid && ids.Contains(gid)
                    ? gid
                    : participants.Single(p => p.Id == gift.ParticipantId).InvitationId;
                gift.RetireRecipient(names[source]);
            }
        }
        var proofs = await db.Set<GiftProof>().Where(p => p.WeddingId == w && p.GuestId.HasValue && ids.Contains(p.GuestId.Value)).ToListAsync(ct);
        foreach (var proof in proofs) proof.RetireGuest(names[proof.GuestId!.Value]);
        var letters = await db.ThankYouMessages.Where(m => m.WeddingId == w && m.GuestId.HasValue && ids.Contains(m.GuestId.Value)).ToListAsync(ct);
        foreach (var letter in letters) letter.RetireRecipient(names[letter.GuestId!.Value]);
        var thanks = await db.ThankYouSendJobs.Where(j => j.WeddingId == w && j.GuestId.HasValue && ids.Contains(j.GuestId.Value)).ToListAsync(ct);
        foreach (var job in thanks) { job.CancelForReceptionDeletion(); job.RetireRecipient(names[job.GuestId!.Value]); }

        // If a party's only invitation(s) were already archived before purging this reception, archive the party itself
        // so removing the reception does not resurrect an archived guest as an active unallocated party.
        var archivedPartyIds = guests.Where(g => g.ArchivedAt != null).Select(g => g.PartyId).Distinct().ToArray();
        if (archivedPartyIds.Length > 0)
        {
            var otherInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == w && archivedPartyIds.Contains(g.PartyId) && !ids.Contains(g.Id))
                .Select(g => new { g.PartyId, g.ArchivedAt })
                .ToListAsync(ct);
            var partiesToArchive = archivedPartyIds
                .Where(pid => otherInvitations.Where(x => x.PartyId == pid).All(x => x.ArchivedAt != null))
                .ToArray();
            if (partiesToArchive.Length > 0)
            {
                var partyRows = await db.Set<Party>().Where(p => p.WeddingId == w && partiesToArchive.Contains(p.Id) && p.ArchivedAt == null).ToListAsync(ct);
                var now = clock.GetUtcNow();
                foreach (var party in partyRows)
                {
                    if (party.InvitationToken is { } pToken)
                    {
                        var digest = PublicTokenPersistence.Digest(pToken);
                        if (!await db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                            db.Add(new RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = r, RevokedAt = now });
                        party.InvitationToken = null;
                    }
                    party.ArchivedAt = now;
                    party.UpdatedAt = now;
                    party.Version++;
                }
            }
        }

        var membersWithGrants = await db.WeddingMembers.Where(m => m.WeddingId == w && m.ReceptionGrantsJson != null).ToListAsync(ct);
        foreach (var member in membersWithGrants)
            member.ReceptionGrantsJson = CoHostReceptionGrants.WithoutReception(member.ReceptionGrantsJson, r);
        var invitesWithGrants = await db.Set<CoHostInvitation>().Where(i => i.WeddingId == w && i.ReceptionGrantsJson != null && (i.Status == "PENDING" || i.Status == "SENT")).ToListAsync(ct);
        foreach (var invite in invitesWithGrants)
            invite.ReceptionGrantsJson = CoHostReceptionGrants.WithoutReception(invite.ReceptionGrantsJson, r);

        var receptionParties = await db.Set<Party>()
            .Where(p => p.WeddingId == w && p.ReceptionId == r)
            .Select(p => new { p.Id, p.InvitationToken })
            .ToListAsync(ct);
        var receptionPartyIds = receptionParties.Select(p => p.Id).ToArray();
        var legacyLinksToPurge = receptionPartyIds.Length == 0 && ids.Length == 0
            ? []
            : await db.Set<LegacyPartyInvitationLink>()
                .Where(l => l.WeddingId == w && (ids.Contains(l.ReceptionInvitationId) || receptionPartyIds.Contains(l.LocalPartyId)))
                .ToListAsync(ct);
        foreach (var p in receptionParties)
        {
            if (p.InvitationToken is { } pTok)
            {
                var digest = PublicTokenPersistence.Digest(pTok);
                if (!await db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                    db.Add(new RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = r, RevokedAt = clock.GetUtcNow() });
            }
        }
        foreach (var legacyToken in legacyLinksToPurge.Select(l => l.Token).Distinct())
        {
            var hasSurvivingSibling = await db.Set<LegacyPartyInvitationLink>().AsNoTracking()
                .AnyAsync(l => l.Token == legacyToken && !ids.Contains(l.ReceptionInvitationId) && !receptionPartyIds.Contains(l.LocalPartyId), ct);
            if (!hasSurvivingSibling)
            {
                var digest = PublicTokenPersistence.Digest(legacyToken);
                if (!await db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                    db.Add(new RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = r, RevokedAt = clock.GetUtcNow() });
            }
        }

        await db.SaveChangesAsync(ct);

        await db.Set<SeatAssignment>().Where(a => placeIds.Contains(a.PlaceId)).ExecuteDeleteAsync(ct);
        await Owned<GuestCheckIn>(w, r).ExecuteDeleteAsync(ct);
        await Owned<RsvpReminder>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationRsvpLock>(w, r).ExecuteDeleteAsync(ct);
        await Owned<RsvpChangeRequest>(w, r).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('inviteme.reception_purge_operation', {op.Id.ToString()}, true)", ct);
        await db.Set<RsvpResponseHistory>().Where(h => rsvpIds.Contains(h.RsvpId)).ExecuteDeleteAsync(ct);
        await Owned<RsvpResponse>(w, r).ExecuteDeleteAsync(ct);
        await Owned<WeddingRsvpSettings>(w, r).ExecuteDeleteAsync(ct);
        await db.Set<SlotDietaryNote>().Where(n => participantIds.Contains(n.ParticipantId)).ExecuteDeleteAsync(ct);
        await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(p => ids.Contains(p.InvitationId)).ExecuteDeleteAsync(ct);
        await Owned<InvitationSendJob>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationSendBatch>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationDraft>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationWordingSettings>(w, r).ExecuteDeleteAsync(ct);
        await Owned<GuestImportTask>(w, r).ExecuteDeleteAsync(ct);
        if (receptionPartyIds.Length > 0)
        {
            await db.InvitationSendJobs.IgnoreQueryFilters().Where(j => j.WeddingId == w && j.PartyId.HasValue && receptionPartyIds.Contains(j.PartyId.Value)).ExecuteDeleteAsync(ct);
            await db.Set<GuestImportTask>().IgnoreQueryFilters().Where(t => t.WeddingId == w && t.PartyId.HasValue && receptionPartyIds.Contains(t.PartyId.Value)).ExecuteDeleteAsync(ct);
        }
        if (ids.Length > 0 || receptionPartyIds.Length > 0)
        {
            await db.Set<LegacyPartyInvitationLink>()
                .Where(l => l.WeddingId == w && (ids.Contains(l.ReceptionInvitationId) || receptionPartyIds.Contains(l.LocalPartyId)))
                .ExecuteDeleteAsync(ct);
        }
        await Owned<ReceptionInvitation>(w, r).ExecuteDeleteAsync(ct);
        if (receptionPartyIds.Length > 0)
        {
            await db.Set<Guest>().Where(g => g.WeddingId == w && receptionPartyIds.Contains(g.PartyId)).ExecuteDeleteAsync(ct);
            await db.Set<Party>().Where(p => p.WeddingId == w && receptionPartyIds.Contains(p.Id)).ExecuteDeleteAsync(ct);
        }
        await Owned<IdempotencyReceipt>(w, r).ExecuteDeleteAsync(ct);
        await Owned<SeatingTable>(w, r).ExecuteDeleteAsync(ct);
        await Owned<SeatingPlan>(w, r).ExecuteDeleteAsync(ct);
        await db.Set<ReceptionRsvpPolicy>().Where(p => p.WeddingId == w && p.ReceptionId == r).ExecuteDeleteAsync(ct);
        await db.Set<ReceptionInvitationDesign>().Where(i => i.WeddingId == w && i.ReceptionId == r).ExecuteDeleteAsync(ct);
        db.AuditLogs.Add(AuditLog.ForEntity(w, "wedding_receptions", r, "RECEPTION_PURGED", op.RequestedBy,
            metadata: System.Text.Json.JsonSerializer.Serialize(new { operationId = op.Id, retainedFinancialRecords = realGifts.Count, retainedThankYouJobs = thanks.Count })));
        await db.Set<WeddingReception>().Where(x => x.WeddingId == w && x.Id == r).ExecuteDeleteAsync(ct);
    }
}
