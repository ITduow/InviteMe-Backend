using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Rsvps;

/// <summary>
/// Guest05 reminder persistence. "Invitation already e-mailed" is read from the invitation messaging jobs
/// (invitation_send_jobs, channel EMAIL, status SENT); that table is only read here, never changed.
/// </summary>
public sealed class RsvpReminderStore(InviteMeDbContext db,
    InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IRsvpReminderStore
{
    private const string DefaultTimezone = "Asia/Ho_Chi_Minh";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task<RsvpReminderContext> ContextAsync(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        var settings = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.RsvpDeadline, x.Timezone }).SingleOrDefaultAsync(ct);
        var auto = await db.Set<WeddingRsvpSettings>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => (bool?)x.AutoRemindersEnabled).SingleOrDefaultAsync(ct) ?? true;
        var commonDeadline = settings?.RsvpDeadline;
        if (db.CurrentReceptionId is { } receptionId)
        {
            var reception = await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == receptionId && r.WeddingId == weddingId, ct);
            settings = new { RsvpDeadline = reception.RsvpDeadline ?? commonDeadline, reception.Timezone };
            auto = await db.Set<ReceptionRsvpPolicy>().Where(p => p.WeddingId == weddingId && p.ReceptionId == receptionId).Select(p => (bool?)p.AutoRemindersEnabled).SingleOrDefaultAsync(ct) ?? true;
        }
        var guests = await db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
            .Select(x => new { x.Id, x.PartyId, x.Party!.RecipientName, x.Party.Email, Token = x.InvitationToken ?? x.Party.InvitationToken, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") }).ToListAsync(ct);
        var answers = await db.Set<RsvpResponse>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToDictionaryAsync(x => x.GuestId, x => x.MaybePartySize > 0 ? RsvpResponse.Maybe : x.Status, ct);
        var windows = await db.Set<WeddingReception>().AsNoTracking().Where(r => r.WeddingId == weddingId).ToDictionaryAsync(r => r.Id, ct);
        var locked = (await db.Set<InvitationRsvpLock>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var emailJobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Channel == RsvpReminder.Email && (x.Status == "SENT" || x.Status == "DELIVERED")
                && (x.ReceptionInvitationId != null || x.PartyId != null))
            .Select(x => new { x.ReceptionInvitationId, x.PartyId })
            .ToListAsync(ct);
        var invitedInvitationIds = emailJobs.Where(x => x.ReceptionInvitationId.HasValue).Select(x => x.ReceptionInvitationId!.Value).ToHashSet();
        var invitedPartyIds = emailJobs.Where(x => x.PartyId.HasValue).Select(x => x.PartyId!.Value).ToHashSet();
        var reminders = (await db.Set<RsvpReminder>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.GuestId, x.Kind, x.Status, x.SentAt, x.NextAttemptAt, x.CreatedAt }).ToListAsync(ct)).ToLookup(x => x.GuestId);
        return new(weddingId, wedding.Title, wedding.CanEdit, settings?.RsvpDeadline, settings?.Timezone ?? DefaultTimezone, auto,
            guests.Select(g => new RsvpReminderGuest(g.Id, g.RecipientName, g.Email, g.Token, Firm(answers.GetValueOrDefault(g.Id)),
                locked.Contains(g.Id) || g.ReceptionId is { } rid && windows.TryGetValue(rid, out var window) && window.RsvpPhase(DateTimeOffset.UtcNow, commonDeadline) != "OPEN",
                invitedInvitationIds.Contains(g.Id) || invitedPartyIds.Contains(g.PartyId), reminders[g.Id].OrderBy(r => r.CreatedAt)
                    .Select(r => new RsvpReminderMark(r.Kind, r.Status, r.SentAt ?? r.NextAttemptAt)).ToList(),
                answers.GetValueOrDefault(g.Id) == RsvpResponse.Maybe)).ToList());
    }

    public async Task SetAutoAsync(Guid weddingId, bool enabled, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PlanningPersistence.LockWedding(db, weddingId, ct);
        if (db.CurrentReceptionId is { } receptionId)
        {
            var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(p => p.WeddingId == weddingId && p.ReceptionId == receptionId, ct);
            if (policy is null) { policy = new() { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
            policy.AutoRemindersEnabled = enabled;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return;
        }
        var settings = await db.Set<WeddingRsvpSettings>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if (settings is null) { settings = WeddingRsvpSettings.Create(weddingId); db.Add(settings); }
        settings.SetAutoReminders(enabled);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> AutoWeddingsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var until = now.AddDays(3);
        var fromWeddingDeadline = await (from s in db.WeddingSettings.AsNoTracking()
                      join w in db.Weddings on s.WeddingId equals w.Id
                      where s.RsvpDeadline > now && s.RsvpDeadline <= until && (w.Status == "DRAFT" || w.Status == "PUBLISHED")
                            && !db.Set<WeddingRsvpSettings>().Any(p => p.WeddingId == w.Id && !p.AutoRemindersEnabled)
                      orderby s.RsvpDeadline
                      select new { w.Id, Deadline = s.RsvpDeadline }).ToListAsync(ct);
        var fromReceptionDeadline = await (from r in db.Set<WeddingReception>().AsNoTracking()
                      join w in db.Weddings on r.WeddingId equals w.Id
                      join s in db.WeddingSettings.AsNoTracking() on w.Id equals s.WeddingId into ws
                      from s in ws.DefaultIfEmpty()
                      let effectiveDeadline = r.RsvpDeadline ?? (s == null ? null : s.RsvpDeadline)
                      where r.Status == WeddingReceptionStatus.ACTIVE
                            && (w.Status == "DRAFT" || w.Status == "PUBLISHED")
                            && effectiveDeadline > now && effectiveDeadline <= until
                            && !db.Set<ReceptionRsvpPolicy>().Any(p => p.WeddingId == w.Id && p.ReceptionId == r.Id && !p.AutoRemindersEnabled)
                      select new { w.Id, Deadline = effectiveDeadline }).ToListAsync(ct);
        return fromWeddingDeadline.Concat(fromReceptionDeadline)
            .GroupBy(x => x.Id)
            .OrderBy(g => g.Min(x => x.Deadline))
            .Select(g => g.Key)
            .ToList();
    }

    public async Task<IReadOnlyList<Guid>> EnqueueAsync(Guid weddingId, IReadOnlyList<RsvpReminderEnqueue> items, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id = {weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit)
        {
            await tx.RollbackAsync(ct);
            return [];
        }
        await db.RequireActiveReceptionAsync(weddingId, ct);
        // Re-check under the wedding lock so two concurrent manual reminder rounds cannot both pass the plan quota.
        var manualGuests = items.Where(x => x.Kind == RsvpReminder.Manual).Select(x => x.GuestId).Distinct().ToArray();
        if (manualGuests.Length > 0)
        {
            var alreadyManual = await db.Set<RsvpReminder>().IgnoreQueryFilters()
                .Where(x => x.WeddingId == weddingId && x.Kind == RsvpReminder.Manual && manualGuests.Contains(x.GuestId))
                .Select(x => x.GuestId).ToListAsync(ct);
            if (manualGuests.Length > alreadyManual.Count)
                await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.ReminderRounds, 1, ct);
        }
        var queued = new List<Guid>();
        foreach (var item in items)
        {
            var r = RsvpReminder.Create(weddingId, item.GuestId, item.Kind, item.Recipient, item.SendAt, item.RequestedBy, now);
            // The unique (guest_id, kind) index decides: a second click or a second worker inserts nothing.
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.rsvp_reminders
                    (id, wedding_id, guest_id, kind, channel, recipient, status, attempt_count, next_attempt_at, requested_by, created_at, reception_id)
                SELECT {r.Id}, {r.WeddingId}, g."Id", {r.Kind}, {r.Channel}, {r.Recipient}, {r.Status}, 0, {r.NextAttemptAt}, {r.RequestedBy}, {r.CreatedAt}, {db.CurrentReceptionId}
                FROM inviteme.reception_invitations g WHERE g."Id" = {r.GuestId} AND g."WeddingId" = {r.WeddingId} AND g."ArchivedAt" IS NULL AND g.reception_id IS NOT DISTINCT FROM {db.CurrentReceptionId}
                ON CONFLICT (guest_id, kind) DO NOTHING
                """, ct);
            if (inserted == 1) queued.Add(item.GuestId);
        }
        await tx.CommitAsync(ct);
        return queued;
    }

    public async Task<RsvpReminderRetryResult> RetryAsync(Guid weddingId, Guid reminderId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id = {weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, RsvpReminderRules.WeddingClosed, "Wedding is closed.");
        await db.RequireActiveReceptionAsync(weddingId, ct);

        var reminder = await db.Set<RsvpReminder>().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == reminderId, ct)
            ?? throw Missing(RsvpReminderRules.ReminderNotFound);
        if (reminder.Status != RsvpReminder.Failed)
            throw new ApplicationProblemException(ProblemKind.Conflict, RsvpReminderRules.ReminderNotFailed,
                "Only failed RSVP reminders can be retried.");

        var context = await ContextAsync(weddingId, ct);
        var guest = context.Guests.FirstOrDefault(g => g.Id == reminder.GuestId);
        var sendAt = RsvpReminderRules.NextSendingTime(now, RsvpReminderRules.Zone(context.Timezone));
        var blocker = RsvpReminderRules.RetryBlocker(context, guest, reminder.Kind, sendAt);
        if (blocker is not null)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, RsvpReminderRules.ReminderNotEligible,
                "This guest is no longer eligible for an RSVP reminder email.");

        reminder.Retry(sendAt, guest!.Email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(reminder.Id, reminder.Status, reminder.NextAttemptAt);
    }

    public async Task<IReadOnlyList<RsvpReminderJob>> ClaimDueAsync(Guid leaseId, DateTimeOffset now, Guid? weddingId, int limit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = weddingId is { } w
            ? await db.Set<RsvpReminder>().FromSqlInterpolated($"""
                SELECT reminder.* FROM inviteme.rsvp_reminders reminder
                JOIN inviteme.weddings wedding ON wedding.id = reminder.wedding_id
                WHERE wedding.status <> 'ARCHIVED'
                  AND reminder.reception_id IS NOT DISTINCT FROM {db.CurrentReceptionId}
                  AND NOT EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=reminder.id AND d."Kind"='REMINDER' AND d."Resolution"='UNCERTAIN' AND d."ResolvedAt" IS NULL)
                  AND (reminder.status <> 'SENDING' OR reminder.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=reminder.id AND d."Kind"='REMINDER' AND d."LeaseId"=reminder.lease_id AND d."AdmittedAt" IS NULL))
                  AND (reminder.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.wedding_receptions r WHERE r."Id" = reminder.reception_id AND r."Status" = 'ACTIVE')) AND reminder.wedding_id = {w}
                  AND ((reminder.status = 'PENDING' AND reminder.next_attempt_at <= {now}) OR (reminder.status = 'SENDING' AND reminder.lease_until < {now}))
                ORDER BY reminder.next_attempt_at, reminder.id LIMIT {limit} FOR UPDATE OF reminder SKIP LOCKED
                """).ToListAsync(ct)
            : await db.Set<RsvpReminder>().FromSqlInterpolated($"""
                SELECT reminder.* FROM inviteme.rsvp_reminders reminder
                JOIN inviteme.weddings wedding ON wedding.id = reminder.wedding_id
                WHERE wedding.status <> 'ARCHIVED'
                  AND reminder.reception_id IS NOT DISTINCT FROM {db.CurrentReceptionId}
                  AND NOT EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=reminder.id AND d."Kind"='REMINDER' AND d."Resolution"='UNCERTAIN' AND d."ResolvedAt" IS NULL)
                  AND (reminder.status <> 'SENDING' OR reminder.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=reminder.id AND d."Kind"='REMINDER' AND d."LeaseId"=reminder.lease_id AND d."AdmittedAt" IS NULL))
                  AND (reminder.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.wedding_receptions r WHERE r."Id" = reminder.reception_id AND r."Status" = 'ACTIVE'))
                  AND ((reminder.status = 'PENDING' AND reminder.next_attempt_at <= {now}) OR (reminder.status = 'SENDING' AND reminder.lease_until < {now}))
                ORDER BY reminder.next_attempt_at, reminder.id LIMIT {limit} FOR UPDATE OF reminder SKIP LOCKED
                """).ToListAsync(ct);
        var claimed = new List<RsvpReminder>();
        foreach (var row in rows)
        {
            // A worker stopped while sending: never try more than MaxAttempts times.
            if (row.AttemptCount >= RsvpReminder.MaxAttempts) { row.MarkFailed("DELIVERY_INTERRUPTED", transient: false, now); continue; }
            row.Claim(leaseId, now + Lease); claimed.Add(row);
            await ReceptionDispatchPersistence.Start(db, row.WeddingId, db.CurrentReceptionId, row.Id, "REMINDER", leaseId, now, ct, row.Recipient, "SMTP");
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        if (claimed.Count == 0) return rows.Count == 0 ? [] : await ClaimDueAsync(leaseId, now, weddingId, limit, ct);

        var guestIds = claimed.Select(x => x.GuestId).Distinct().ToList();
        var weddingIds = claimed.Select(x => x.WeddingId).Distinct().ToList();
        var guests = await db.Set<ReceptionInvitation>().AsNoTracking().Where(x => guestIds.Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                x.Party!.RecipientName,
                Email = x.ArchivedAt != null || x.Party.ArchivedAt != null ? null : x.Party.Email,
                Token = x.ArchivedAt != null || x.Party.ArchivedAt != null ? null : (x.InvitationToken ?? x.Party.InvitationToken),
                ReceptionId = EF.Property<Guid?>(x, "ReceptionId")
            }).ToDictionaryAsync(x => x.Id, ct);
        var weddings = await db.Weddings.AsNoTracking().Where(x => weddingIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var settings = await db.WeddingSettings.AsNoTracking().Where(x => weddingIds.Contains(x.WeddingId))
            .Select(x => new { x.WeddingId, x.RsvpDeadline, x.Timezone }).ToDictionaryAsync(x => x.WeddingId, ct);
        var commonDeadlines = settings.ToDictionary(pair => pair.Key, pair => pair.Value.RsvpDeadline);
        var autoOff = (await db.Set<WeddingRsvpSettings>().AsNoTracking().Where(x => weddingIds.Contains(x.WeddingId) && !x.AutoRemindersEnabled)
            .Select(x => x.WeddingId).ToListAsync(ct)).ToHashSet();
        var answers = await db.Set<RsvpResponse>().AsNoTracking().Where(x => guestIds.Contains(x.GuestId)).ToDictionaryAsync(x => x.GuestId, x => x.MaybePartySize > 0 ? RsvpResponse.Maybe : x.Status, ct);
        var windows = await db.Set<WeddingReception>().AsNoTracking().Where(r => weddingIds.Contains(r.WeddingId)).ToDictionaryAsync(r => r.Id, ct);
        var locked = (await db.Set<InvitationRsvpLock>().AsNoTracking().Where(x => guestIds.Contains(x.GuestId)).Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        if (db.CurrentReceptionId is { } scopedReception)
        {
            var reception = await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == scopedReception, ct);
            settings[reception.WeddingId] = new { reception.WeddingId, RsvpDeadline = reception.RsvpDeadline ?? commonDeadlines.GetValueOrDefault(reception.WeddingId), reception.Timezone };
            var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.ReceptionId == scopedReception, ct);
            autoOff.Remove(reception.WeddingId);
            if (policy?.AutoRemindersEnabled == false) autoOff.Add(reception.WeddingId);
        }
        return claimed.Select(r =>
        {
            var g = guests[r.GuestId];
            var wedding = weddings[r.WeddingId];
            var s = settings.GetValueOrDefault(r.WeddingId);
            return new RsvpReminderJob(r.Id, r.WeddingId, r.GuestId, r.Kind, wedding.Title, wedding.CanEdit, s?.RsvpDeadline, s?.Timezone ?? DefaultTimezone,
                !autoOff.Contains(r.WeddingId), g.RecipientName, g.Email, g.Token, Firm(answers.GetValueOrDefault(r.GuestId)), locked.Contains(r.GuestId) || g.ReceptionId is { } rid && windows.TryGetValue(rid, out var window) && window.RsvpPhase(DateTimeOffset.UtcNow, commonDeadlines.GetValueOrDefault(window.WeddingId)) != "OPEN",
                answers.GetValueOrDefault(r.GuestId) == RsvpResponse.Maybe);
        }).ToList();
    }

    public async Task<bool> CanDispatchAsync(Guid reminderId, Guid leaseId, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.Set<RsvpReminder>().AsNoTracking().Where(r => r.Id == reminderId)
            .Select(r => new { r.WeddingId, ReceptionId = EF.Property<Guid?>(r, "ReceptionId") }).SingleOrDefaultAsync(ct);
        return row is not null && await ReceptionDispatchPersistence.Admit(db, row.WeddingId, row.ReceptionId, reminderId, "REMINDER", leaseId,
            now, () => db.Set<RsvpReminder>().AsNoTracking().AnyAsync(r => r.Id == reminderId && r.LeaseId == leaseId && r.Status == "SENDING" && r.LeaseUntil > now &&
                db.Set<ReceptionInvitation>().Any(g => g.Id == r.GuestId && g.ArchivedAt == null && g.Party!.ArchivedAt == null) &&
                !db.Set<RsvpResponse>().Any(answer => answer.GuestId == r.GuestId && (answer.Status == RsvpResponse.Attending || answer.Status == RsvpResponse.Declined) && answer.MaybePartySize == 0) &&
                !db.Set<InvitationRsvpLock>().Any(locked => locked.GuestId == r.GuestId) &&
                (row.ReceptionId == null || db.Set<WeddingReception>().Any(window => window.Id == row.ReceptionId && window.Status == WeddingReceptionStatus.ACTIVE && !window.RsvpLocked && window.RsvpOpensAt <= now && ((window.RsvpDeadline ?? db.WeddingSettings.Where(s => s.WeddingId == window.WeddingId).Select(s => s.RsvpDeadline).SingleOrDefault()) == null || (window.RsvpDeadline ?? db.WeddingSettings.Where(s => s.WeddingId == window.WeddingId).Select(s => s.RsvpDeadline).SingleOrDefault()) > now) && (window.EndsAt == null || window.EndsAt > now))), ct), ct);
    }

    public Task MarkSentAsync(Guid reminderId, Guid leaseId, DateTimeOffset now, CancellationToken ct) =>
        Leased(reminderId, leaseId, r => r.MarkSent(now), ct);

    public Task MarkFailedAsync(Guid reminderId, Guid leaseId, string code, bool transient, DateTimeOffset now, CancellationToken ct) =>
        Leased(reminderId, leaseId, r => r.MarkFailed(code.Length > 80 ? code[..80] : code, transient, now), ct);

    public Task PostponeAsync(Guid reminderId, Guid leaseId, DateTimeOffset until, CancellationToken ct) =>
        Leased(reminderId, leaseId, r => r.Postpone(until), ct);

    public Task CancelAsync(Guid reminderId, Guid leaseId, string reason, CancellationToken ct) =>
        Leased(reminderId, leaseId, r => r.Cancel(reason), ct);

    public async Task<PagedResult<RsvpReminderDto>> HistoryAsync(Guid weddingId, RsvpReminderHistoryFilter filter, PageRequest page, bool contacts,
        CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct)) throw Missing("WEDDING_NOT_FOUND");
        var query = from r in db.Set<RsvpReminder>().AsNoTracking()
                    join g in db.Set<ReceptionInvitation>() on r.GuestId equals g.Id
                    where r.WeddingId == weddingId
                    select new { Reminder = r, g.Party!.RecipientName };
        if (filter.GuestId is { } guestId) query = query.Where(x => x.Reminder.GuestId == guestId);
        if (filter.Status is { } status) query = query.Where(x => x.Reminder.Status == status);
        if (filter.Kind is { } kind) query = query.Where(x => x.Reminder.Kind == kind);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.Reminder.CreatedAt).ThenBy(x => x.Reminder.Id)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize).ToListAsync(ct);
        return new(rows.Select(x => new RsvpReminderDto(x.Reminder.Id, x.Reminder.GuestId, x.RecipientName, x.Reminder.Kind, x.Reminder.Channel,
            contacts ? x.Reminder.Recipient : null, x.Reminder.Status, x.Reminder.AttemptCount, x.Reminder.NextAttemptAt, x.Reminder.SentAt,
            x.Reminder.LastErrorCode, x.Reminder.RequestedBy, x.Reminder.CreatedAt)).ToList(), page.Page, page.PageSize, count);
    }

    // Only the worker holding the lease may finish a reminder (a stale worker's late answer is ignored).
    private async Task Leased(Guid reminderId, Guid leaseId, Action<RsvpReminder> change, CancellationToken ct)
    {
        var reminder = await db.Set<RsvpReminder>()
            .SingleOrDefaultAsync(x => x.Id == reminderId && x.LeaseId == leaseId && x.Status == RsvpReminder.Sending, ct);
        if (reminder is null) return;
        change(reminder);
        await ReceptionDispatchPersistence.Result(db, reminder.Id, "REMINDER", leaseId, reminder.Status, "SMTP", null, reminder.SentAt, reminder.LastErrorCode, ct);
        await db.SaveChangesAsync(ct);
    }

    private static ApplicationProblemException Missing(string code) => new(ProblemKind.NotFound, code, "Record is unavailable in this wedding.");

    // A firm answer stops the reminders; MAYBE (Phân vân) keeps getting them (meeting 26/10).
    private static bool Firm(string? status) => status is RsvpResponse.Attending or RsvpResponse.Declined;
}
