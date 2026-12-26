using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionDeletionStore(InviteMeDbContext db, IWeddingEntitlements entitlements,
    ReceptionDeletionOptions options, IReceptionLifecyclePublisher lifecycle, TimeProvider clock, ILogger<ReceptionDeletionStore> logger) : IReceptionDeletionStore
{
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private IQueryable<T> Owned<T>(Guid wedding, Guid reception) where T : class => db.Set<T>().IgnoreQueryFilters()
        .Where(x => EF.Property<Guid>(x, "WeddingId") == wedding && EF.Property<Guid?>(x, "ReceptionId") == reception);
    private static ReceptionDeletionStatus Dto(ReceptionDeletionOperation op) => new(op.Id, op.WeddingId, op.ReceptionId, op.Stage,
        op.Version, op.AttemptCount, op.LastErrorCode, op.NextAttemptAt, op.CompletedAt);
    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound, "RECEPTION_DELETION_NOT_FOUND", "Reception or deletion operation is unavailable.");
    private async Task<Wedding> LockWedding(Guid wedding, Guid? owner, CancellationToken ct)
    {
        var row = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={wedding} FOR UPDATE").SingleOrDefaultAsync(ct) ?? throw Missing();
        if (owner.HasValue && row.OwnerUserId != owner) throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the wedding owner can delete a reception.");
        return row;
    }
    private async Task<ReceptionDeletionOperation> Operation(Guid wedding, Guid id, CancellationToken ct)
    {
        var row = await db.Set<ReceptionDeletionOperation>().SingleOrDefaultAsync(o => o.WeddingId == wedding && o.Id == id, ct) ?? throw Missing();
        await db.Entry(row).ReloadAsync(ct); return row;
    }

    public async Task<ReceptionDeletionStatus?> LatestAsync(Guid w, Guid r, CancellationToken ct)
    {
        var id = await db.Set<ReceptionDeletionOperation>().AsNoTracking().Where(o => o.WeddingId == w && o.ReceptionId == r)
            .OrderByDescending(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        return id.HasValue ? await GetAsync(w, id.Value, ct) : null;
    }
    public async Task<ReceptionDeletionImpact> PreviewAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, null, ct);
        var impact = await Impact(weddingId, receptionId, ct); await tx.CommitAsync(ct); return impact;
    }
    private async Task<ReceptionDeletionImpact> Impact(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var reception = await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct) ?? throw Missing();
        var guests = await Owned<ReceptionInvitation>(weddingId, receptionId).AsNoTracking().OrderBy(g => g.Id)
            .Select(g => new { g.Id, g.Version, ExpectedPeople = g.Members.Count(p => p.ArchivedAt == null), g.ArchivedAt, RecipientName = g.PartyName ?? g.Members.Where(m => m.ArchivedAt == null).OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.FullName).FirstOrDefault() ?? "" }).ToListAsync(ct);
        var ids = guests.Select(g => g.Id).ToArray();
        var tables = await Owned<SeatingTable>(weddingId, receptionId).AsNoTracking().OrderBy(t => t.Id).ToListAsync(ct);
        var rsvps = await Owned<RsvpResponse>(weddingId, receptionId).AsNoTracking().OrderBy(r => r.Id).ToListAsync(ct);
        var jobs = await Owned<InvitationSendJob>(weddingId, receptionId).AsNoTracking().OrderBy(j => j.Id).ToListAsync(ct);
        var thanks = await db.ThankYouSendJobs.AsNoTracking().Where(j => j.WeddingId == weddingId && j.GuestId.HasValue && ids.Contains(j.GuestId.Value)).OrderBy(j => j.Id).ToListAsync(ct);
        var gifts = await db.Set<InviteMe.Domain.Gifts.Gift>().AsNoTracking().Where(g => g.WeddingId == weddingId && (g.ReceptionId == receptionId || (g.GuestId.HasValue && ids.Contains(g.GuestId.Value)))).OrderBy(g => g.Id).ToListAsync(ct);
        var invitation = await db.Set<ReceptionInvitationDesign>().AsNoTracking().SingleOrDefaultAsync(i => i.WeddingId == weddingId && i.ReceptionId == receptionId, ct);
        var places = await db.Set<Guest>().AsNoTracking().Where(p => ids.Contains(p.ReceptionInvitationId)).OrderBy(p => p.Id).ToListAsync(ct);
        var checkIns = await Owned<InviteMe.Domain.CheckIn.GuestCheckIn>(weddingId, receptionId).AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        var reminders = await Owned<RsvpReminder>(weddingId, receptionId).AsNoTracking().OrderBy(r => r.Id).ToListAsync(ct);
        var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.WeddingId == weddingId && p.ReceptionId == receptionId, ct);
        var requests = await Owned<RsvpChangeRequest>(weddingId, receptionId).AsNoTracking().OrderBy(r => r.Id).ToListAsync(ct);
        var seating = await Owned<SeatingPlan>(weddingId, receptionId).AsNoTracking().ToListAsync(ct);
        var receipts = await Owned<IdempotencyReceipt>(weddingId, receptionId).AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
        var tasks = await Owned<GuestImportTask>(weddingId, receptionId).AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
        var participants = await db.Set<Guest>().AsNoTracking().Where(p => ids.Contains(p.ReceptionInvitationId)).OrderBy(p => p.Id).ToListAsync(ct);
        var assignments = await db.Set<SeatAssignment>().AsNoTracking().Where(a => places.Select(p => p.Id).Contains(a.PlaceId)).OrderBy(a => a.PlaceId).ToListAsync(ct);
        var plan = await entitlements.GetAsync(weddingId, ct);
        var arrivals = await Owned<InviteMe.Domain.CheckIn.ReceptionArrivalRecord>(weddingId, receptionId).AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
        var hash = Hash(JsonSerializer.Serialize(new { reception, arrivals, guests, tables, rsvps, jobs, thanks, gifts, invitation, places, checkIns, reminders, policy, requests, seating, receipts, tasks, participants, assignments,
            plan.Usage.GuestPlaces, plan.Usage.SeatingTables }));
        var allocations = await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true);
        var invited = guests.Sum(g => allocations.GetValueOrDefault(g.Id));
        return new(receptionId, reception.Name, reception.Version, hash, guests.Count, invited, tables.Count,
            plan.Usage.GuestPlaces, plan.Usage.GuestPlaces - invited, plan.Usage.SeatingTables, plan.Usage.SeatingTables - tables.Count,
            jobs.Count, thanks.Count, gifts.Count, options.Enabled && options.CompatibilityValidated && db.ReceptionContext is { Enabled: true });
    }
    public async Task<ReceptionDeletionStatus> RequestAsync(Guid weddingId, Guid receptionId, Guid owner, string key, DeleteReception input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, owner, ct);
        var keyHash = Hash(key); var requestHash = Hash(JsonSerializer.Serialize(new { receptionId, input }));
        var prior = await db.Set<ReceptionDeletionOperation>().SingleOrDefaultAsync(o => o.WeddingId == weddingId && o.IdempotencyKey == keyHash, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != requestHash) throw PlanningPersistence.Conflict("IDEMPOTENCY_KEY_REUSED");
            await tx.CommitAsync(ct); return Dto(prior);
        }
        if (!options.Enabled || !options.CompatibilityValidated || db.ReceptionContext is not { Enabled: true })
            throw new ApplicationProblemException(ProblemKind.Unavailable, "RECEPTION_DELETION_DISABLED", "Permanent deletion is disabled until cleanup, provider compatibility and regression validation are complete.");
        if (!wedding.CanEdit) throw PlanningPersistence.Rule("WEDDING_CLOSED", "Wedding is closed.");
        var reception = await db.Set<WeddingReception>().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct) ?? throw Missing();
        if (reception.Status != WeddingReceptionStatus.ACTIVE) throw PlanningPersistence.Conflict("RECEPTION_DELETING");
        var impact = await Impact(weddingId, receptionId, ct);
        if (!input.Acknowledged || !string.Equals(input.ConfirmationType?.Trim(), reception.Name, StringComparison.Ordinal))
            throw PlanningPersistence.Rule("RECEPTION_CONFIRMATION_REQUIRED", "Acknowledge the exact reception name and irreversible impact.");
        if (input.ExpectedVersion != reception.Version || input.PreviewHash != impact.PreviewHash)
            throw PlanningPersistence.Conflict("RECEPTION_IMPACT_CHANGED");
        var now = clock.GetUtcNow(); reception.BeginDeletion(now);
        var operation = new ReceptionDeletionOperation { Id = Guid.NewGuid(), WeddingId = weddingId, ReceptionId = receptionId,
            RequestedBy = owner, IdempotencyKey = keyHash, RequestHash = requestHash, CreatedAt = now, NextAttemptAt = now };
        db.Add(operation);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", receptionId, "RECEPTION_DELETION_REQUESTED", owner,
            metadata: JsonSerializer.Serialize(new { operation.Id, impact.Guests, impact.InvitedPlaces, impact.Tables })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); await tx.DisposeAsync();
        try { await lifecycle.FencedAsync(weddingId, receptionId, operation.Id, ct); }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            operation.LastErrorCode = "RECEPTION_FENCE_NOTIFICATION_FAILED"; operation.Version++;
            await db.SaveChangesAsync(ct);
        }
        return Dto(operation);
    }
    public async Task<ReceptionDeletionStatus> GetAsync(Guid w, Guid id, CancellationToken ct)
    {
        var op = await Operation(w, id, ct);
        var dispatches = await db.Set<ReceptionDispatch>().AsNoTracking().Where(d => d.WeddingId == w && d.ReceptionId == op.ReceptionId)
            .Select(d => new ReceptionDispatchIssue(d.JobId, d.Kind, d.AttemptId, d.LeaseId, d.AdmittedAt, d.Resolution)).ToListAsync(ct);
        return Dto(op) with { Dispatches = dispatches };
    }
    public async Task<ReceptionDeletionStatus> RetryAsync(Guid w, Guid id, Guid owner, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(w, owner, ct);
        var op = await Operation(w, id, ct);
        if (op.Stage != "COMPLETED") { op.NextAttemptAt = clock.GetUtcNow(); op.Version++; }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return Dto(op);
    }
    public async Task<IReadOnlyList<Guid>> PendingAsync(int limit, CancellationToken ct) => await db.Set<ReceptionDeletionOperation>().AsNoTracking()
        .Where(o => o.Stage != "COMPLETED" && o.NextAttemptAt != null && o.NextAttemptAt <= clock.GetUtcNow())
        .OrderBy(o => o.NextAttemptAt).Take(limit).Select(o => o.Id).ToListAsync(ct);
}
