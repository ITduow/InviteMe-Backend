using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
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
        var guests = await Owned<PlanningGuest>(w, r).Include(g => g.WeddingGuest).AsNoTracking().ToListAsync(ct);
        var ids = guests.Select(g => g.Id).ToArray(); var names = guests.ToDictionary(g => g.Id, g => g.WeddingGuest!.RecipientName);
        var participants = await db.Set<PlanningParticipant>().AsNoTracking().Where(p => ids.Contains(p.GuestId)).ToListAsync(ct);
        var participantIds = participants.Select(p => p.Id).ToArray();
        var placeIds = await db.Set<PlanningPlace>().Where(p => ids.Contains(p.GuestId)).Select(p => p.Id).ToListAsync(ct);
        var tableIds = await Owned<PlanningTable>(w, r).Select(t => t.Id).ToListAsync(ct);
        var rsvpIds = await Owned<PlanningRsvp>(w, r).Select(x => x.Id).ToListAsync(ct);
        var assignments = await db.Set<PlanningSeatAssignment>().AsNoTracking().Where(a => placeIds.Contains(a.PlaceId) || tableIds.Contains(a.TableId)).ToListAsync(ct);
        if (await db.Set<PlanningImportTask>().IgnoreQueryFilters().AnyAsync(t => t.GuestId.HasValue && ids.Contains(t.GuestId.Value) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            await db.Set<PlanningRsvpHistory>().AnyAsync(h => rsvpIds.Contains(h.RsvpId) && h.ActorGuestId.HasValue && !ids.Contains(h.ActorGuestId.Value), ct) ||
            await db.Set<PlanningRsvp>().IgnoreQueryFilters().AnyAsync(t => ids.Contains(t.GuestId) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            await db.Set<PlanningRsvpReminder>().IgnoreQueryFilters().AnyAsync(t => ids.Contains(t.GuestId) && (t.WeddingId != w || EF.Property<Guid?>(t, "ReceptionId") != r), ct) ||
            assignments.Any(a => !placeIds.Contains(a.PlaceId) || !tableIds.Contains(a.TableId)) ||
            await db.Set<PlanningRsvpHistory>().AnyAsync(h => h.ActorGuestId.HasValue && ids.Contains(h.ActorGuestId.Value) && !rsvpIds.Contains(h.RsvpId), ct) ||
            await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(j => j.PlanningGuestId.HasValue && ids.Contains(j.PlanningGuestId.Value) &&
                (j.WeddingId != w || EF.Property<Guid?>(j, "ReceptionId") != r), ct) ||
            await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(c => ids.Contains(c.GuestId) && (c.WeddingId != w || EF.Property<Guid?>(c, "ReceptionId") != r), ct))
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
                    GiverNameSnapshot = guest.WeddingGuest!.RecipientName, RetiredAt = clock.GetUtcNow() });
            }
        }
        var gifts = await db.Set<PlanningGift>().Where(g => g.WeddingId == w &&
            (g.GuestId.HasValue && ids.Contains(g.GuestId.Value) || g.ParticipantId.HasValue && participantIds.Contains(g.ParticipantId.Value))).ToListAsync(ct);
        foreach (var gift in gifts)
        {
            var source = gift.GuestId ?? participants.Single(p => p.Id == gift.ParticipantId).GuestId;
            gift.RetireRecipient(names[source]);
        }
        var proofs = await db.Set<PlanningGiftProof>().Where(p => p.WeddingId == w && p.GuestId.HasValue && ids.Contains(p.GuestId.Value)).ToListAsync(ct);
        foreach (var proof in proofs) proof.RetireGuest(names[proof.GuestId!.Value]);
        var letters = await db.ThankYouMessages.Where(m => m.WeddingId == w && m.GuestId.HasValue && ids.Contains(m.GuestId.Value)).ToListAsync(ct);
        foreach (var letter in letters) letter.RetireRecipient(names[letter.GuestId!.Value]);
        var thanks = await db.ThankYouSendJobs.Where(j => j.WeddingId == w && j.GuestId.HasValue && ids.Contains(j.GuestId.Value)).ToListAsync(ct);
        foreach (var job in thanks) { job.CancelForReceptionDeletion(); job.RetireRecipient(names[job.GuestId!.Value]); }
        await db.SaveChangesAsync(ct);

        await db.Set<PlanningSeatAssignment>().Where(a => placeIds.Contains(a.PlaceId)).ExecuteDeleteAsync(ct);
        await Owned<PlanningCheckIn>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningRsvpReminder>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningRsvpLock>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningRsvpRequest>(w, r).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('inviteme.reception_purge_operation', {op.Id.ToString()}, true)", ct);
        await db.Set<PlanningRsvpHistory>().Where(h => rsvpIds.Contains(h.RsvpId)).ExecuteDeleteAsync(ct);
        await Owned<PlanningRsvp>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningRsvpSettings>(w, r).ExecuteDeleteAsync(ct);
        await db.Set<PlanningDietaryNote>().Where(n => participantIds.Contains(n.ParticipantId)).ExecuteDeleteAsync(ct);
        await db.Set<PlanningPlace>().Where(p => ids.Contains(p.GuestId)).ExecuteDeleteAsync(ct);
        await db.Set<PlanningParticipant>().Where(p => ids.Contains(p.GuestId)).ExecuteDeleteAsync(ct);
        await Owned<InvitationSendJob>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationSendBatch>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationDraft>(w, r).ExecuteDeleteAsync(ct);
        await Owned<InvitationWordingSettings>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningImportTask>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningGuest>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningRequestReceipt>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningTable>(w, r).ExecuteDeleteAsync(ct);
        await Owned<PlanningSeatingPlan>(w, r).ExecuteDeleteAsync(ct);
        await db.Set<ReceptionRsvpPolicy>().Where(p => p.WeddingId == w && p.ReceptionId == r).ExecuteDeleteAsync(ct);
        await db.Set<WeddingReceptionInvitation>().Where(i => i.WeddingId == w && i.ReceptionId == r).ExecuteDeleteAsync(ct);
        db.AuditLogs.Add(AuditLog.ForEntity(w, "wedding_receptions", r, "RECEPTION_PURGED", op.RequestedBy,
            metadata: System.Text.Json.JsonSerializer.Serialize(new { operationId = op.Id, retainedFinancialRecords = gifts.Count, retainedThankYouJobs = thanks.Count })));
        await db.Set<WeddingReception>().Where(x => x.WeddingId == w && x.Id == r).ExecuteDeleteAsync(ct);
    }
}
