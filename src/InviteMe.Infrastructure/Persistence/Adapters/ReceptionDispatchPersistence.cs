using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionDispatchPersistence
{
    public static async Task Start(InviteMeDbContext db, Guid weddingId, Guid? receptionId, Guid jobId, string kind,
        Guid leaseId, DateTimeOffset now, CancellationToken ct, string recipient = "", string? providerName = null)
    {
        if (receptionId is not { } id) return;
        var row = await db.Set<ReceptionDispatch>().FindAsync([jobId, kind], ct);
        if (row is null)
        {
            row = new() { JobId = jobId, Kind = kind, WeddingId = weddingId, ReceptionId = id };
            db.Add(row);
        }
        if (row.LeaseId == leaseId) return;
        row.LeaseId = leaseId; row.AttemptId = Guid.NewGuid(); row.ClaimedAt = now; row.AdmittedAt = null;
        row.Resolution = null; row.ProofDigest = null; row.ResolvedAt = null; row.ResolvedBy = null;
        db.Add(new ReceptionDispatchReceipt { AttemptId = row.AttemptId, JobId = jobId, Kind = kind, WeddingId = weddingId,
            ReceptionId = id, LeaseId = leaseId, RecipientCorrelation = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(recipient))),
            ProviderName = providerName, CreatedAt = now });
    }

    // The Wedding lock is the linearization point shared with deletion admission.
    public static async Task<bool> Admit(InviteMeDbContext db, Guid weddingId, Guid? receptionId, Guid jobId, string kind,
        Guid leaseId, DateTimeOffset now, Func<Task<bool>> validLease, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit) return false;
        if (receptionId is { } rid)
        {
            var allowFinalized = string.Equals(kind, "THANK_YOU", StringComparison.Ordinal);
            if (db.ReceptionContext is not { Enabled: true } || !await db.Set<WeddingReception>().AnyAsync(r =>
                r.Id == rid && r.WeddingId == weddingId &&
                (r.Status == WeddingReceptionStatus.ACTIVE || (allowFinalized && r.Status == WeddingReceptionStatus.FINALIZED)), ct)) return false;
            var row = await db.Set<ReceptionDispatch>().FromSqlInterpolated($"""
                SELECT * FROM inviteme.reception_dispatches WHERE "JobId"={jobId} AND "Kind"={kind} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
            if (row is not null) await db.Entry(row).ReloadAsync(ct);
            if (row is null || row.LeaseId != leaseId || row.AdmittedAt.HasValue || row.Resolution is not null || !await validLease()) return false;
            row.AdmittedAt = now;
            var receipt = await db.Set<ReceptionDispatchReceipt>().FindAsync([row.AttemptId], ct);
            if (receipt is not null) receipt.Status = "ADMITTED";
            await db.SaveChangesAsync(ct);
        }
        else if (!await validLease()) return false;
        await tx.CommitAsync(ct); return true;
    }

    public static async Task Result(InviteMeDbContext db, Guid jobId, string kind, Guid? lease, string status, string? provider,
        string? providerMessageId, DateTimeOffset? updatedAt, string? error, CancellationToken ct)
    {
        var current = await db.Set<ReceptionDispatch>().FindAsync([jobId, kind], ct);
        var receipt = lease.HasValue
            ? await db.Set<ReceptionDispatchReceipt>().SingleOrDefaultAsync(x => x.JobId == jobId && x.Kind == kind && x.LeaseId == lease, ct)
            : current is null ? null : await db.Set<ReceptionDispatchReceipt>().FindAsync([current.AttemptId], ct);
        if (receipt is not null && (receipt.Status == "DELIVERED" ||
            receipt.Status == "SENT" && status is not ("DELIVERED" or "FAILED") ||
            current?.ResolvedBy is not null && (status is "UNKNOWN" or "REVIEW_REQUIRED" or "PENDING" || error is "DELIVERY_UNEXPECTED_ERROR" or "DELIVERY_OUTCOME_UNKNOWN" or "SMS_SEND_OUTCOME_UNKNOWN"))) return;
        if (receipt is not null)
        {
            receipt.Status = status; receipt.ProviderName = provider ?? receipt.ProviderName;
            receipt.ProviderMessageId = providerMessageId ?? receipt.ProviderMessageId; receipt.StatusUpdatedAt = updatedAt;
        }
        if (current is null || receipt is not null && receipt.AttemptId != current.AttemptId) return;
        if (status is "UNKNOWN" or "REVIEW_REQUIRED" || error is "DELIVERY_UNEXPECTED_ERROR" or "DELIVERY_OUTCOME_UNKNOWN" or "SMS_SEND_OUTCOME_UNKNOWN")
        { current.Resolution = "UNCERTAIN"; current.ResolvedAt = null; }
        else if ((status is "SENT" or "DELIVERED") || (status is "ACCEPTED" or "FAILED") && !string.IsNullOrWhiteSpace(providerMessageId))
        { current.Resolution = status; current.ResolvedAt = DateTimeOffset.UtcNow; }
    }
}
