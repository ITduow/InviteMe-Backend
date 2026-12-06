using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionDeletionStore
{
    public async Task ProcessAsync(Guid operationId, CancellationToken ct)
    {
        var hint = await db.Set<ReceptionDeletionOperation>().AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationId, ct);
        if (hint is null || hint.Stage == "COMPLETED") return;
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var wedding = await LockWedding(hint.WeddingId, hint.RequestedBy, ct);
                var op = await Operation(hint.WeddingId, operationId, ct);
                if (op.Stage == "COMPLETED") return;
                if (op.Stage != "CLEANUP_PENDING")
                {
                    var reception = await db.Set<WeddingReception>().SingleOrDefaultAsync(r => r.Id == op.ReceptionId && r.WeddingId == op.WeddingId, ct) ?? throw Missing();
                    if (reception.Status != WeddingReceptionStatus.DELETING) throw PlanningPersistence.Conflict("RECEPTION_NOT_CLOSED");
                    op.AttemptCount++; op.Version++; op.Stage = "DRAINING"; op.LastProgressAt = clock.GetUtcNow();
                    var blocked = await Drain(op, ct);
                    if (blocked)
                    {
                        op.Stage = "NEEDS_REVIEW"; op.LastErrorCode = "PROVIDER_RECONCILIATION_REQUIRED"; op.NextAttemptAt = null;
                        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return;
                    }
                    await db.SaveChangesAsync(ct);
                    await Purge(op, ct);
                    op.Stage = "CLEANUP_PENDING"; op.LastErrorCode = null; op.NextAttemptAt = clock.GetUtcNow(); op.Version++;
                    db.Add(new ReceptionDeletionOutboxMessage { Id = Guid.NewGuid(), OperationId = op.Id, Kind = "RECEPTION_DELETED",
                        PayloadJson = JsonSerializer.Serialize(new { op.WeddingId, op.ReceptionId }), CreatedAt = clock.GetUtcNow() });
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            // Purge has committed. Broadcast/lease cleanup can be retried without executing the purge again.
            var outbox = await db.Set<ReceptionDeletionOutboxMessage>().SingleAsync(m => m.OperationId == operationId, ct);
            if (outbox.ProcessedAt is null) await lifecycle.DeletedAsync(hint.WeddingId, hint.ReceptionId, operationId, ct);
            await using var finish = await db.Database.BeginTransactionAsync(ct);
            await LockWedding(hint.WeddingId, null, ct);
            var completed = await Operation(hint.WeddingId, operationId, ct);
            if (await db.Set<WeddingReception>().AnyAsync(r => r.Id == hint.ReceptionId, ct))
                throw PlanningPersistence.Conflict("RECEPTION_PURGE_INCOMPLETE");
            outbox.ProcessedAt ??= clock.GetUtcNow(); completed.Stage = "COMPLETED"; completed.CompletedAt ??= clock.GetUtcNow();
            completed.LastErrorCode = null; completed.NextAttemptAt = null; completed.Version++;
            await db.SaveChangesAsync(ct); await finish.CommitAsync(ct);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Reception deletion operation {OperationId} remains pending after {ErrorType}.", operationId, error.GetType().Name);
            db.ChangeTracker.Clear();
            await using var failure = await db.Database.BeginTransactionAsync(ct);
            await LockWedding(hint.WeddingId, null, ct);
            var op = await Operation(hint.WeddingId, operationId, ct);
            if (op.Stage == "COMPLETED") return;
            op.AttemptCount++; op.Version++;
            op.LastErrorCode = error is ApplicationProblemException problem ? problem.Code : "RECEPTION_DELETION_STEP_FAILED";
            if (op.Stage != "CLEANUP_PENDING") op.Stage = error is ApplicationProblemException || op.AttemptCount >= 5 ? "NEEDS_REVIEW" : "PURGE_RETRY";
            op.NextAttemptAt = op.AttemptCount >= 5 || op.Stage == "NEEDS_REVIEW" ? null : clock.GetUtcNow().AddSeconds(Math.Min(300, 15 * op.AttemptCount));
            await db.SaveChangesAsync(ct); await failure.CommitAsync(ct);
        }
    }

    private async Task<bool> Drain(ReceptionDeletionOperation op, CancellationToken ct)
    {
        var w = op.WeddingId; var r = op.ReceptionId;
        var guestIds = await Owned<InviteMe.Domain.Guests.ReceptionInvitation>(w, r).Select(g => g.Id).ToListAsync(ct);
        var invitations = await db.InvitationSendJobs.FromSqlInterpolated($"""
            SELECT * FROM inviteme.invitation_send_jobs WHERE wedding_id={w} AND reception_id={r} ORDER BY id FOR UPDATE
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        var thanks = await db.ThankYouSendJobs.FromSqlInterpolated($"""
            SELECT job.* FROM inviteme.thank_you_send_jobs job JOIN inviteme.reception_invitations g ON g."Id"=job.guest_id
            WHERE job.wedding_id={w} AND g.reception_id={r} ORDER BY job.id FOR UPDATE OF job
            """).ToListAsync(ct);
        var reminders = await db.Set<PlanningRsvpReminder>().FromSqlInterpolated($"""
            SELECT * FROM inviteme.planning_rsvp_reminders WHERE wedding_id={w} AND reception_id={r} ORDER BY id FOR UPDATE
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        var dispatches = await db.Set<ReceptionDispatch>().Where(d => d.WeddingId == w && d.ReceptionId == r).ToListAsync(ct);
        void RetainUntrackedAttempt(Guid id, string kind, string status, Guid? lease, string recipient, string? provider, string? providerId)
        {
            if (status is not ("SENDING" or "UNKNOWN" or "REVIEW_REQUIRED" or "ACCEPTED") || dispatches.Any(d => d.JobId == id && d.Kind == kind)) return;
            // Older workers did not persist admission. Absence is uncertainty, never proof of no send.
            var record = new ReceptionDispatch { JobId = id, Kind = kind, WeddingId = w, ReceptionId = r,
                AttemptId = Guid.NewGuid(), LeaseId = lease ?? Guid.NewGuid(), ClaimedAt = clock.GetUtcNow(), AdmittedAt = clock.GetUtcNow() };
            dispatches.Add(record); db.Add(record);
            db.Add(new ReceptionDispatchReceipt { AttemptId = record.AttemptId, JobId = id, Kind = kind, WeddingId = w, ReceptionId = r,
                LeaseId = record.LeaseId, CreatedAt = clock.GetUtcNow(), Status = status, ProviderName = provider,
                ProviderMessageId = providerId, RecipientCorrelation = Hash(recipient) });
        }
        bool Uncertain(Guid id, string kind, string status, Guid? lease, string? providerId)
        {
            var dispatch = dispatches.SingleOrDefault(d => d.JobId == id && d.Kind == kind);
            if (dispatch?.ResolvedAt is not null) return false;
            if (dispatch?.Resolution == "UNCERTAIN") return true;
            if (status is not ("SENDING" or "UNKNOWN" or "REVIEW_REQUIRED" or "ACCEPTED")) return false;
            if (status == "ACCEPTED") return string.IsNullOrWhiteSpace(providerId);
            // Only a matching durable claim with NO admission proves that no provider request was started.
            if (status == "SENDING" && dispatch is not null && dispatch.LeaseId == lease && dispatch.AdmittedAt is null) return false;
            return true;
        }
        var blocked = false;
        foreach (var job in invitations)
        {
            RetainUntrackedAttempt(job.Id, "INVITATION", job.Status, job.LeaseId, job.Recipient, job.ProviderName, job.ProviderMessageId);
            var evidence = await db.Set<InvitationDeliveryConsumption>().FindAsync([job.Id], ct);
            if (evidence is null)
            {
                evidence = new() { JobId = job.Id, WeddingId = w, ReceptionId = r, Channel = job.Channel, CreatedAt = job.CreatedAt,
                    RecipientCorrelation = Hash(job.Recipient) }; db.Add(evidence);
            }
            evidence.ProviderName = job.ProviderName; evidence.ProviderMessageId = job.ProviderMessageId;
            evidence.ProviderStatus = job.Status; evidence.ProviderStatusUpdatedAt = job.ProviderStatusUpdatedAt;
            var uncertain = Uncertain(job.Id, "INVITATION", job.Status, job.LeaseId, job.ProviderMessageId); blocked |= uncertain;
            if (!uncertain && job.Status is "PENDING" or "SENDING")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE inviteme.invitation_send_jobs SET status='FAILED',last_error_code='RECEPTION_DELETION_PENDING',lease_id=NULL,lease_until=NULL WHERE id={job.Id}
                    """, ct);
        }
        foreach (var job in thanks)
        {
            RetainUntrackedAttempt(job.Id, "THANK_YOU", job.Status, job.LeaseId, job.Recipient, job.ProviderName, job.ProviderMessageId);
            var uncertain = Uncertain(job.Id, "THANK_YOU", job.Status, job.LeaseId, job.ProviderMessageId); blocked |= uncertain;
            if (job.Status == ThankYouSendJob.Pending) job.CancelForReceptionDeletion();
            if (!uncertain && job.Status == ThankYouSendJob.Sending && job.LeaseId is { } lease)
                job.MarkFailed(lease, "RECEPTION_DELETION_PENDING", false, clock.GetUtcNow());
        }
        foreach (var reminder in reminders)
        {
            if (reminder.Kind == PlanningRsvpReminder.Manual && !await db.Set<RetainedReminderRound>().AnyAsync(x => x.WeddingId == w && x.CreatedAt == reminder.CreatedAt, ct) &&
                !db.Set<RetainedReminderRound>().Local.Any(x => x.WeddingId == w && x.CreatedAt == reminder.CreatedAt))
                db.Add(new RetainedReminderRound { WeddingId = w, CreatedAt = reminder.CreatedAt });
            RetainUntrackedAttempt(reminder.Id, "REMINDER", reminder.Status, reminder.LeaseId, reminder.Recipient, "SMTP", null);
            var uncertain = Uncertain(reminder.Id, "REMINDER", reminder.Status, reminder.LeaseId, null); blocked |= uncertain;
            if (!uncertain && reminder.Status is "PENDING" or "SENDING")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE inviteme.planning_rsvp_reminders SET status='CANCELLED',last_error_code='RECEPTION_DELETION_PENDING',lease_id=NULL,lease_until=NULL WHERE id={reminder.Id}
                    """, ct);
        }
        return blocked;
    }
}
