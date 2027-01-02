using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionDeletionStore
{
    // Explicit operator evidence, never lease expiry alone, resolves provider uncertainty. Nothing is resent.
    public async Task<ReceptionDeletionStatus> ResolveAsync(Guid w, Guid operationId, Guid owner, ResolveReceptionDispatch input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(w, owner, ct);
        var op = await Operation(w, operationId, ct);
        if (op.Stage is not ("NEEDS_REVIEW" or "AWAITING_RECONCILIATION")) throw PlanningPersistence.Conflict("RECEPTION_NOT_AWAITING_RECONCILIATION");
        var record = await db.Set<ReceptionDispatch>().SingleOrDefaultAsync(d => d.JobId == input.JobId && d.Kind == input.Kind && d.WeddingId == w && d.ReceptionId == op.ReceptionId, ct);
        if (record is null || record.AttemptId != input.ExpectedAttemptId) throw PlanningPersistence.Conflict("DISPATCH_ATTEMPT_CHANGED");
        string? status; DateTimeOffset? leaseUntil; Guid? lease;
        if (input.Kind == "INVITATION")
        {
            var row = await Owned<InvitationSendJob>(w, op.ReceptionId).AsNoTracking().SingleOrDefaultAsync(j => j.Id == input.JobId, ct) ?? throw Missing();
            (status, leaseUntil, lease) = (row.Status, row.LeaseUntil, row.LeaseId);
        }
        else if (input.Kind == "REMINDER")
        {
            var row = await Owned<RsvpReminder>(w, op.ReceptionId).AsNoTracking().SingleOrDefaultAsync(j => j.Id == input.JobId, ct) ?? throw Missing();
            (status, leaseUntil, lease) = (row.Status, row.LeaseUntil, row.LeaseId);
            if (input.Outcome == "ACCEPTED") throw PlanningPersistence.Conflict("REMINDER_FINAL_OUTCOME_REQUIRED");
        }
        else if (input.Kind == "THANK_YOU")
        {
            var ids = await Owned<InviteMe.Domain.Guests.ReceptionInvitation>(w, op.ReceptionId).Select(g => g.Id).ToListAsync(ct);
            var row = await db.ThankYouSendJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == input.JobId && j.WeddingId == w && j.ReceptionInvitationId.HasValue && ids.Contains(j.ReceptionInvitationId.Value), ct) ?? throw Missing();
            (status, leaseUntil, lease) = (row.Status, row.LeaseExpiresAt, row.LeaseId);
        }
        else throw Missing();
        if ((status is not ("SENDING" or "UNKNOWN" or "REVIEW_REQUIRED" or "ACCEPTED") && record.Resolution != "UNCERTAIN") || status == "SENDING" && leaseUntil > clock.GetUtcNow())
            throw PlanningPersistence.Conflict("DISPATCH_STILL_ACTIVE");
        if (!input.ProviderReconciled || string.IsNullOrWhiteSpace(input.ProofReference)) throw PlanningPersistence.Conflict("PROVIDER_PROOF_REQUIRED");
        record.Resolution = input.Outcome; record.ProofDigest = Hash(input.ProofReference); record.ResolvedBy = owner; record.ResolvedAt = clock.GetUtcNow();
        var resultStatus = input.Outcome == "NOT_SENT" ? "FAILED" : input.Outcome;
        if (input.Kind == "INVITATION")
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE inviteme.invitation_send_jobs SET status={resultStatus},lease_id=NULL,lease_until=NULL,
                    provider_message_id=COALESCE({input.ProviderMessageId},provider_message_id),provider_status_updated_at={clock.GetUtcNow()}
                WHERE id={input.JobId} AND wedding_id={w} AND reception_id={op.ReceptionId}
                """, ct);
        else if (input.Kind == "THANK_YOU")
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE inviteme.thank_you_send_jobs SET status={resultStatus},lease_id=NULL,lease_expires_at=NULL,
                    provider_message_id=COALESCE({input.ProviderMessageId},provider_message_id),provider_status_updated_at={clock.GetUtcNow()}
                WHERE id={input.JobId} AND wedding_id={w}
                """, ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE inviteme.rsvp_reminders SET status={(input.Outcome == "SENT" ? "SENT" : "CANCELLED")},lease_id=NULL,lease_until=NULL WHERE id={input.JobId} AND wedding_id={w} AND reception_id={op.ReceptionId}
                """, ct);
        var receipt = await db.Set<ReceptionDispatchReceipt>().FindAsync([record.AttemptId], ct);
        if (receipt is not null) { receipt.Status = resultStatus; receipt.ProviderMessageId = input.ProviderMessageId ?? receipt.ProviderMessageId; receipt.StatusUpdatedAt = input.Outcome == "ACCEPTED" ? null : clock.GetUtcNow(); }
        db.AuditLogs.Add(AuditLog.ForEntity(w, "reception_dispatches", input.JobId, "RECEPTION_PROVIDER_RECONCILED", owner,
            metadata: System.Text.Json.JsonSerializer.Serialize(new { op.Id, record.AttemptId, input.Kind, input.Outcome, record.ProofDigest })));
        op.NextAttemptAt = clock.GetUtcNow(); op.Version++;
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return Dto(op);
    }
}
