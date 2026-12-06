using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Rsvps;

/// <summary>
/// RSVP module persistence (Guest03 + Guest04 + Couple06 rules) on Guest Planning v2 data:
/// party = planning_guests row, people = planning_participants (AttendanceStatus = the RSVP answer read by the guest list
/// and seating), reserved places = planning_places. Place usage (PENDING / USED / UNUSED, "RSVP DOC") is derived, not stored.
/// Invited places are confirmed immediately; extra people are a separate pending change request.
/// A host approval allocates the extra places after checking reception capacity and wedding quota.
/// Legacy confirmed/check-in attendance is preserved. MAYBE does not create attending people.
/// Deadline/explicit locks continue to queue the whole change until a host approves it.
/// Lock order for every write: wedding row → planning guest row (FOR UPDATE).
/// </summary>
public sealed class RsvpStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Infrastructure.Notifications.WeddingNotifier notifier, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IRsvpStore
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);
    private const string Primary = "PRIMARY", Companion = "COMPANION", Attending = "ATTENDING", Declined = "DECLINED", Pending = "PENDING";

    // ---------- reads ----------

    public async Task<RsvpDto> PublicGetAsync(string token, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, guest) = await LockToken(token, ct);
        var result = await State(guest, ct);
        await tx.CommitAsync(ct); return GuestView(result);
    }

    public async Task<RsvpHubDto> PublicHubGetAsync(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var wg = await db.Set<WeddingGuest>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        if (wg is null)
        {
            var legacyPg = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => (Guid?)x.WeddingGuestId)
                .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
            wg = await db.Set<WeddingGuest>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == legacyPg && x.ArchivedAt == null, ct) ?? throw InvitationUnavailable();
        }
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == wg.WeddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();

        var pgs = await (from g in db.Set<PlanningGuest>().IgnoreQueryFilters().Include(x => x.WeddingGuest).AsNoTracking()
                         join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
                         where g.WeddingId == wg.WeddingId && g.WeddingGuestId == wg.Id && g.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
                         orderby r.Type, r.CreatedAt
                         select new { Guest = g, Reception = r }).ToListAsync(ct);

        var receptionDtos = new List<RsvpHubReceptionDto>();
        var previousScope = db.CurrentReceptionId;
        foreach (var item in pgs)
        {
            if (db.ReceptionContext is { Enabled: true } scope)
                scope.Bind(wedding.Id, item.Reception.Id);
            var dto = GuestView(await State(item.Guest, ct));
            receptionDtos.Add(new RsvpHubReceptionDto(item.Guest.Id, item.Reception.Id, item.Reception.Type.ToString(),
                item.Reception.VenueName, item.Reception.StartsAt, dto));
        }
        if (db.ReceptionContext is { Enabled: true } restoreScope && previousScope is { } prevId)
            restoreScope.Bind(wedding.Id, prevId);

        var pgIds = pgs.Select(x => x.Guest.Id).ToArray();
        var recTypeByPg = pgs.ToDictionary(x => x.Guest.Id, x => x.Reception.Type.ToString());
        var companions = await db.Set<PlanningParticipant>().AsNoTracking()
            .Where(p => pgIds.Contains(p.GuestId) && p.Role == Companion)
            .OrderBy(p => p.Id)
            .ToListAsync(ct);
        var knownCompanions = companions
            .GroupBy(c => c.MemberIdentityId ?? c.Id)
            .Select(grp =>
            {
                var first = grp.First();
                return new RsvpHubCompanionDto(first.MemberIdentityId ?? first.Id, first.FullName, recTypeByPg[first.GuestId]);
            })
            .ToList();

        return new RsvpHubDto(wg.Id, wedding.Title, wg.RecipientName, wg.Honorific, receptionDtos, knownCompanions);
    }

    public async Task<RsvpWriteResult> PublicHubSubmitAsync(string token, Guid planningGuestId, SubmitRsvp input,
        RsvpWriteMode mode, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var wg = await db.Set<WeddingGuest>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        Guid? wgId = wg?.Id;
        if (wgId is null)
        {
            wgId = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => (Guid?)x.WeddingGuestId)
                .SingleOrDefaultAsync(ct);
        }
        if (wgId is null) throw InvitationUnavailable();

        var candidate = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == planningGuestId && x.WeddingGuestId == wgId.Value && x.ArchivedAt == null)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
            .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();

        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={candidate.WeddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();
        if (candidate.ReceptionId is { } receptionId)
        {
            if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(x =>
                x.WeddingId == wedding.Id && x.Id == receptionId && x.Status == WeddingReceptionStatus.ACTIVE, ct)) throw InvitationUnavailable();
            scope.Bind(wedding.Id, receptionId);
        }
        var guest = await LockGuest(wedding.Id, candidate.Id, ct) ?? throw InvitationUnavailable();

        // Validate any incoming MemberIdentityId belongs to this WeddingGuest
        if (input.Attendees is { Count: > 0 })
        {
            var requestedIds = input.Attendees.Where(a => a.MemberIdentityId.HasValue).Select(a => a.MemberIdentityId!.Value).Distinct().ToArray();
            if (requestedIds.Length > 0)
            {
                var siblingPgIds = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
                    .Where(g => g.WeddingGuestId == wgId.Value && g.ArchivedAt == null).Select(g => g.Id).ToArrayAsync(ct);
                var validCount = await db.Set<PlanningParticipant>().AsNoTracking()
                    .Where(p => siblingPgIds.Contains(p.GuestId) && p.Role == Companion &&
                        ((p.MemberIdentityId != null && requestedIds.Contains(p.MemberIdentityId.Value)) || requestedIds.Contains(p.Id)))
                    .Select(p => p.MemberIdentityId ?? p.Id)
                    .Distinct()
                    .CountAsync(ct);
                if (validCount != requestedIds.Length)
                    throw Rule("RSVP_INVALID_PARTICIPANT", "Thành viên liên kết không thuộc nhóm khách mời này.");
            }
        }

        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        if (InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Decision, input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.WeddingGuest!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<PlanningGuest>().Include(x => x.WeddingGuest).AsNoTracking().SingleOrDefaultAsync(x => x.Id == guestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        return await State(guest, ct);
    }

    public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string status, PageRequest page, CancellationToken ct)
    {
        var query = from r in db.Set<PlanningRsvpRequest>().AsNoTracking()
                    join g in db.Set<PlanningGuest>() on r.GuestId equals g.Id
                    where r.WeddingId == weddingId && r.Status == status
                    select new { Request = r, g.WeddingGuest!.RecipientName };
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Request.RequestedAt).ThenBy(x => x.Request.Id)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize).ToListAsync(ct);
        return new(rows.Select(x => ToDto(x.Request, x.RecipientName)).ToList(), page.Page, page.PageSize, count);
    }

    public async Task<RsvpSettingsDto> SettingsAsync(Guid weddingId, CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct)) throw Missing("WEDDING_NOT_FOUND");
        if (db.CurrentReceptionId is { } receptionId)
        {
            var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            return new(weddingId, policy?.PlusOneLimit ?? 0, policy?.Version ?? 0, await Deadline(weddingId, ct),
                policy?.RsvpCheckInPolicy ?? PlanningRsvpSettings.CheckInRequired, policy?.AllowWalkIns ?? false, receptionId);
        }
        var settings = await db.Set<PlanningRsvpSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        return new(weddingId, settings?.PlusOneLimit ?? 0, settings?.Version ?? 0, await Deadline(weddingId, ct),
            settings?.RsvpCheckInPolicy ?? PlanningRsvpSettings.CheckInRequired, settings?.AllowWalkIns ?? false);
    }

    public async Task<RsvpDashboardData> DashboardAsync(Guid weddingId, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope, CancellationToken ct)
    {
        // One consistent snapshot of the wedding (a host may be editing while the dashboard reads).
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        var scopedIds = groupScope?.ToArray();
        var guests = await (from g in db.Set<PlanningGuest>().AsNoTracking()
                            join wg in db.Set<WeddingGuest>().AsNoTracking() on g.WeddingGuestId equals wg.Id
                            where g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || scopedIds.Contains(wg.Group))
                            select new { g.Id, wg.RecipientName, wg.Side, Group = (PlanningGroupKind?)wg.Group, wg.Phone, wg.Email, g.ExpectedPeople }).ToListAsync(ct);
        var rsvps = await db.Set<PlanningRsvp>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToDictionaryAsync(x => x.GuestId, ct);
        var people = (await (from p in db.Set<PlanningParticipant>().AsNoTracking()
                             join g in db.Set<PlanningGuest>() on p.GuestId equals g.Id
                             join wg in db.Set<WeddingGuest>() on g.WeddingGuestId equals wg.Id
                             join n in db.Set<PlanningDietaryNote>() on p.Id equals n.ParticipantId into notes
                             from n in notes.DefaultIfEmpty()
                             where g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || scopedIds.Contains(wg.Group))
                             select new RsvpDashboardPerson(p.GuestId, p.Role, p.AttendanceStatus, n == null ? null : n.Note)).ToListAsync(ct))
            .ToLookup(x => x.GuestId);
        var locked = (await db.Set<PlanningRsvpLock>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var pending = (await db.Set<PlanningRsvpRequest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == PlanningRsvpRequest.Pending)
            .Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var reminders = (await db.Set<PlanningRsvpReminder>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.GuestId, x.Status, x.SentAt, x.CreatedAt }).ToListAsync(ct)).ToLookup(x => x.GuestId);
        var deadline = await Deadline(weddingId, ct);
        var lateForAll = deadline <= clock.GetUtcNow();
        var occupied = await Occupied(weddingId, ct, scopedIds);
        var capacity = db.CurrentReceptionId is { } selectedReception
            ? await db.Set<WeddingReception>().Where(x => x.Id == selectedReception && x.WeddingId == weddingId).Select(x => x.MaxCapacity).SingleAsync(ct)
            : wedding.MaxCapacity;
        var allocations = await GuestCapacity.Allocations(db, weddingId, ct);
        var allocated = guests.Sum(g => allocations.GetValueOrDefault(g.Id));
        await tx.CommitAsync(ct);
        return new(weddingId, scopedIds is null ? capacity : null, occupied, deadline, guests.Select(g =>
        {
            var rsvp = rsvps.GetValueOrDefault(g.Id);
            var threshold = g.ExpectedPeople;
            return new RsvpDashboardGuest(g.Id, g.RecipientName, g.Side, g.Group, g.Group?.Vietnamese(), g.Phone, g.Email,
                rsvp?.Status, rsvp?.ConfirmedPartySize ?? 0, rsvp?.MaybePartySize ?? 0, threshold, rsvp?.OverThreshold(threshold) ?? false,
                rsvp?.Note, rsvp?.SubmittedAt, rsvp?.UpdatedAt,
                lateForAll || locked.Contains(g.Id), pending.Contains(g.Id), people[g.Id].ToList(),
                reminders[g.Id].Count(r => r.Status == PlanningRsvpReminder.Sent), reminders[g.Id].Max(r => r.SentAt),
                reminders[g.Id].OrderByDescending(r => r.CreatedAt).Select(r => r.Status).FirstOrDefault());
        }).ToList(), allocated);
    }

    // ---------- writes ----------

    public async Task<RsvpWriteResult> PublicSubmitAsync(string token, SubmitRsvp input, RsvpWriteMode mode, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (wedding, guest) = await LockToken(token, ct);
        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        // Tell the couple (and co-hosts who see this guest) in the same transaction as the answer.
        if (InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Decision, input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.WeddingGuest!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct); return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpWriteResult> SubmitAsync(Guid weddingId, Guid guestId, Guid actor, SubmitRsvp input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var result = await Submit(wedding, guest, actor, input, RsvpWriteMode.Upsert, null, ct);
        await tx.CommitAsync(ct); return result;
    }

    // Caller owns the transaction and holds the wedding + guest row locks, so the RSVP, participants, places, notes,
    // request, history and audit rows commit or roll back together.
    // actor = null → the guest (token link); otherwise the couple / a co-host. approved = a guest change request being applied.
    private async Task<RsvpWriteResult> Submit(Wedding wedding, PlanningGuest guest, Guid? actor, SubmitRsvp input, RsvpWriteMode mode,
        PlanningRsvpRequest? approved, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        input = Canonical(input);

        // 1. Create vs replace, and the version the client last read (0 = never answered).
        var rsvp = await db.Set<PlanningRsvp>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (mode == RsvpWriteMode.Create && rsvp is not null)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RSVP_ALREADY_EXISTS", "An RSVP already exists for this invitation. Use PUT to update it.");
        if (mode == RsvpWriteMode.Replace && rsvp is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "RSVP_NOT_FOUND", "No RSVP has been submitted for this invitation yet.");
        if (approved is null && (rsvp?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");

        if (input.Attendees is { } detail)
        {
            var ids = detail.Where(p => p.ParticipantId is not null).Select(p => p.ParticipantId!.Value).ToArray();
            var owned = await db.Set<PlanningParticipant>().Where(p => p.GuestId == guest.Id && ids.Contains(p.Id)).CountAsync(ct);
            if (owned != ids.Length) throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
            var primaryId = await db.Set<PlanningParticipant>().Where(p => p.GuestId == guest.Id && p.Role == Primary).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(ct);
            if (detail[0].ParticipantId is { } first && first != primaryId)
                throw Rule("RSVP_INVALID_PARTICIPANT", "Người nhận thiệp phải là người đầu tiên trong phản hồi.");
        }

        // 2. Locked (deadline passed or locked by the couple): a guest change is stored as a request for the couple.
        if (actor is null && await LockReason(wedding.Id, guest.Id, now, ct) is { } reason)
            return await Queue(wedding, guest, input, reason, now, ct);

        // Detailed responses reserve invitation slots, independently of yes/maybe/no counts.
        var requested = input.Decision == PlanningRsvp.Attending ? input.PartySize ?? 1 : 0;
        var requestedPlaces = input.Attendees?.Count ?? requested;
        var reserved = Math.Max(guest.ExpectedPeople, rsvp?.ConfirmedPartySize ?? 0);
        if (actor is null && requestedPlaces > reserved)
        {
            var baseChange = Canonical(input with { PartySize = reserved, People = input.People?.Take(reserved).ToArray(),
                Attendees = input.Attendees?.Take(reserved).ToArray() });
            var saved = await Submit(wedding, guest, null, baseChange, mode, null, ct);
            if (input.Attendees is { } full && saved.Rsvp.Response?.Attendees is { } savedPeople)
                input = input with { Attendees = full.Select((person, index) => index < savedPeople.Count
                    ? person with { ParticipantId = savedPeople[index].ParticipantId } : person).ToArray() };
            var queued = await Queue(wedding, guest, input, PlanningRsvpRequest.ExtraPeopleReason, now, ct);
            return queued with { SeatsNeedAttention = saved.SeatsNeedAttention, OverLimit = true };
        }
        var allocationChanged = actor is not null && requestedPlaces > guest.ExpectedPeople;
        if (allocationChanged)
        {
            var allocated = (await GuestCapacity.Allocations(db, wedding.Id, ct))[guest.Id];
            var delta = Math.Max(0, requestedPlaces - allocated);
            await GuestCapacity.Require(db, wedding.Id, delta, ct);
            await entitlements.RequireQuotaAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, delta, ct);
            guest.ExpectedPeople = requestedPlaces;
            guest.Version++;
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "planning_guests", guest.Id, "RSVP_EXTRA_PLACES_ALLOCATED", actor,
                metadata: JsonSerializer.Serialize(new { expectedPeople = requestedPlaces, additionalPlaces = delta }, SnapshotJson)));
        }

        // Only accepted people become ATTENDING participants and receive places.
        var participants = await db.Set<PlanningParticipant>().Where(x => x.GuestId == guest.Id).ToListAsync(ct);
        var places = await db.Set<PlanningPlace>().Where(x => x.GuestId == guest.Id).OrderBy(x => x.Position).ToListAsync(ct);
        var checkedInPlaceIds = await db.Set<InviteMe.Domain.CheckIn.PlanningCheckIn>().AsNoTracking()
            .Where(x => x.GuestId == guest.Id).Select(x => x.PlaceId).ToHashSetAsync(ct);
        var (confirm, maybe) = Headcount(input);
        var priorNames = participants.ToDictionary(p => p.Id, p => p.FullName);
        var plan = input.Attendees is { } attendees
            ? PlanDetailedPeople(guest, participants, places, attendees)
            : await PlanPeople(guest, participants, places, input.Decision, input.Decision == PlanningRsvp.Maybe && input.People is not null ? maybe : confirm, checkedInPlaceIds, ct);
        if (plan.Attendees is not null) input = input with { Attendees = plan.Attendees };
        if (checkedInPlaceIds.Count > 0)
        {
            var allPeople = participants.Concat(plan.NewPeople).ToDictionary(p => p.Id);
            var dropsCheckedIn = input.Decision != PlanningRsvp.Attending
                || confirm < checkedInPlaceIds.Count
                || places.Any(pl => checkedInPlaceIds.Contains(pl.Id) && pl.ParticipantId is { } pid
                    && allPeople.TryGetValue(pid, out var person) && plan.Targets[person] != Attending);
            if (dropsCheckedIn)
                throw Rule("RSVP_ALREADY_CHECKED_IN", actor is null
                    ? "Bạn đã check-in tại buổi tiệc nên không thể hủy hoặc giảm số người thấp hơn số người đã vào cổng. Vui lòng liên hệ cô dâu chú rể hoặc bàn lễ tân để được hỗ trợ."
                    : "Không thể hủy hoặc giảm số người thấp hơn số suất đã check-in. Hãy hủy check-in tại quầy lễ tân trước.");
        }
        // A host entering an ATTENDING answer has seen its number of people: no over-threshold warning for it.
        var hostAccepts = actor is not null && input.Decision == PlanningRsvp.Attending;

        // 5. Notes (optional; omitted = unchanged). The dietary note lives on the recipient. Never copied into RSVP history.
        var wantedNote = input.Note is null ? rsvp?.Note : Normalize(input.Note);
        var dietary = await db.Set<PlanningDietaryNote>().SingleOrDefaultAsync(x => x.ParticipantId == plan.Primary.Id, ct);
        var wantedDietary = input.DietaryNote is null ? dietary?.Note : Normalize(input.DietaryNote);
        // Names identify existing people by ID, never by the spelling of their name.
        var namesChanged = participants.Any(p => priorNames[p.Id] != p.FullName);
        if (input.People is { } names)
        {
            var allPeople = participants.Concat(plan.NewPeople).ToList();
            var namedIds = names.Where(n => n.ParticipantId is not null).Select(n => n.ParticipantId!.Value).ToHashSet();
            if (namedIds.Any(id => allPeople.All(p => p.Id != id)))
                throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
            var available = new Queue<PlanningParticipant>(plan.Targets.Keys.Where(p => !namedIds.Contains(p.Id)
                && (input.Decision == PlanningRsvp.Maybe || plan.Targets[p] == Attending)));
            foreach (var name in names)
            {
                var person = name.ParticipantId is { } id ? allPeople.Single(p => p.Id == id)
                    : available.Count > 0 ? available.Dequeue() : null;
                if (person is null || (input.Decision == PlanningRsvp.Attending && plan.Targets[person] != Attending))
                    throw Rule("RSVP_INVALID_PARTICIPANT", "Danh sách tên không khớp với số người tham dự. Vui lòng tải lại biểu mẫu.");
                var fullName = name.FullName.Trim();
                namesChanged |= person.FullName != fullName;
                person.FullName = fullName;
            }
        }
        var responseJson = input.Attendees is null ? null : JsonSerializer.Serialize(input with { ExpectedVersion = 0, Source = null }, SnapshotJson);
        var responseChanged = !SameResponse(rsvp?.ResponsePayload, responseJson);
        var notesChanged = responseChanged || namesChanged || wantedNote != rsvp?.Note || wantedDietary != dietary?.Note;

        var attendanceUnchanged = !allocationChanged && rsvp is not null && plan.NewPeople.Count == 0 && plan.Placements.Count == 0 && rsvp.Status == input.Decision
            && rsvp.ConfirmedPartySize == confirm && rsvp.MaybePartySize == maybe && participants.All(p => p.AttendanceStatus == plan.Targets[p])
            && (!hostAccepts || rsvp.AcceptedPartySize == confirm);
        if (attendanceUnchanged && !notesChanged)
        {
            if (await Settle(guest.Id, approved, actor, now, ct))
            {
                if (approved is not null) db.AuditLogs.Add(Audit(wedding.Id, rsvp!.Id, "RSVP_CHANGE_APPROVED", actor, guest.Id, input, approved));
                await db.SaveChangesAsync(ct);
            }
            return new(wedding.Id, await State(guest, ct)); // no-op: no write, no version bump
        }

        if (wantedDietary != dietary?.Note)
        {
            if (plan.NewPeople.Remove(plan.Primary)) { db.Add(plan.Primary); participants.Add(plan.Primary); }
            if (wantedDietary is null) db.Remove(dietary!);
            else if (dietary is null) db.Add(PlanningDietaryNote.Create(plan.Primary.Id, wantedDietary));
            else dietary.Rewrite(wantedDietary);
        }
        if (attendanceUnchanged)
        {
            rsvp!.SetNote(wantedNote, now); rsvp.SetResponse(responseJson); rsvp.Advance();
            await Settle(guest.Id, approved, actor, now, ct);
            db.AuditLogs.Add(Audit(wedding.Id, rsvp.Id, approved is null ? namesChanged ? "RSVP_PEOPLE_UPDATED" : "RSVP_NOTE_UPDATED" : "RSVP_CHANGE_APPROVED", actor, guest.Id, input, approved));
            await db.SaveChangesAsync(ct); return new(wedding.Id, await State(guest, ct));
        }

        var before = Before(rsvp, participants);
        var oldConfirmed = participants.Where(p => p.AttendanceStatus == Attending).Select(p => p.Id).ToHashSet();
        var oldPlaceStatus = PlaceStatuses(places, participants, rsvp?.Status, p => p.AttendanceStatus);

        // 6. New people and new reserved places (a place is never given a fake person).
        foreach (var person in plan.NewPeople) { db.Add(person); participants.Add(person); }
        var addedPlaces = new List<PlanningPlace>();
        foreach (var (person, place) in plan.Placements)
        {
            if (!places.Contains(place)) { db.Add(place); places.Add(place); addedPlaces.Add(place); }
            place.ParticipantId = person.Id;
        }
        var newPlaceStatus = PlaceStatuses(places, participants, input.Decision, p => plan.Targets[p]);
        var seatsFlagged = await FlagStoppedSeats(wedding.Id, actor, places, oldPlaceStatus, newPlaceStatus, ct);
        foreach (var p in participants) p.AttendanceStatus = plan.Targets[p];
        var grew = await FlagUnseatedGrowth(wedding.Id, guest.Id, addedPlaces, actor, ct);

        // 7. RSVP + immutable history. Only the couple accepting the number again writes an audit row without a history row.
        var threshold = await Threshold(guest, ct);
        var wasOver = rsvp?.OverThreshold(threshold) ?? false;
        var created = rsvp is null;
        if (rsvp is null) { rsvp = PlanningRsvp.Create(wedding.Id, guest.Id, now); db.Add(rsvp); }
        var confirmedChanged = created || before.Status != input.Decision || before.Size != confirm || rsvp.MaybePartySize != maybe
            || !oldConfirmed.SetEquals(participants.Where(p => plan.Targets[p] == Attending).Select(p => p.Id))
            || before.Snapshot != Snapshot(input.Decision, confirm, participants);
        rsvp.Submit(input.Decision, confirm, maybe, now); rsvp.SetNote(wantedNote, now); rsvp.SetResponse(responseJson);
        if (hostAccepts) rsvp.Accept(now);
        var historyReason = approved is not null ? "RSVP_CHANGE_APPROVED" : created ? "RSVP_SUBMITTED" : "RSVP_UPDATED";
        if (confirmedChanged) AddHistory(rsvp, before, participants, actor, guest.Id, historyReason, now);
        rsvp.Advance();
        await Settle(guest.Id, approved, actor, now, ct);
        db.AuditLogs.Add(Audit(wedding.Id, rsvp.Id, confirmedChanged ? historyReason : "RSVP_OVER_LIMIT_ACCEPTED", actor, guest.Id, input, approved));
        await db.SaveChangesAsync(ct);
        // The couple is told when the answer goes over the threshold, or grows further while still over it.
        var overLimit = rsvp.OverThreshold(threshold) && (!wasOver || confirm > before.Size);
        return new(wedding.Id, await State(guest, ct), seatsFlagged || grew, OverLimit: overLimit);
    }

    // Accepted attendance, after the allocation/request gate above; MAYBE is tracked separately.
    private static (int Confirm, int Maybe) Headcount(SubmitRsvp input) => input.Attendees is { } attendees
        ? (attendees.Count(p => p.Decision == Attending), attendees.Count(p => p.Decision == PlanningRsvp.Maybe))
        : input.Decision switch
    {
        PlanningRsvp.Attending => (input.PartySize ?? 1, 0),
        PlanningRsvp.Maybe => (0, input.PartySize ?? 1),
        _ => (0, 0)
    };

    private sealed record PeoplePlan(PlanningParticipant Primary, List<PlanningParticipant> NewPeople,
        Dictionary<PlanningParticipant, string> Targets, List<(PlanningParticipant Person, PlanningPlace Place)> Placements,
        IReadOnlyList<RsvpAttendee>? Attendees = null);

    private static bool SameResponse(string? left, string? right)
    {
        if (left is null || right is null) return left == right;
        using var a = JsonDocument.Parse(left);
        using var b = JsonDocument.Parse(right);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    private static SubmitRsvp Canonical(SubmitRsvp input)
    {
        if (input.Attendees is not { } people) return input;
        var yes = people.Count(p => p.Decision == Attending);
        var maybe = people.Count(p => p.Decision == PlanningRsvp.Maybe);
        return input with { Decision = yes > 0 ? Attending : maybe > 0 ? PlanningRsvp.Maybe : Declined,
            PartySize = yes > 0 ? yes : maybe > 0 ? maybe : null };
    }

    private static PeoplePlan PlanDetailedPeople(PlanningGuest guest, List<PlanningParticipant> participants,
        List<PlanningPlace> places, IReadOnlyList<RsvpAttendee> attendees)
    {
        var newPeople = new List<PlanningParticipant>();
        var targets = participants.ToDictionary(p => p, _ => Declined);
        var primary = participants.SingleOrDefault(p => p.Role == Primary);
        var response = new List<RsvpAttendee>();
        var claimed = new HashSet<Guid>();
        for (var i = 0; i < attendees.Count; i++)
        {
            var entry = attendees[i];
            var person = entry.ParticipantId is { } id ? participants.Single(p => p.Id == id) : i == 0 ? primary : null;
            if (person is null)
            {
                person = new PlanningParticipant { Id = Guid.NewGuid(), GuestId = guest.Id,
                    MemberIdentityId = i == 0 ? null : (entry.MemberIdentityId ?? Guid.NewGuid()),
                    Role = i == 0 ? Primary : Companion, FullName = i == 0 ? guest.WeddingGuest!.RecipientName : CompanionName(i, guest.WeddingGuest!.RecipientName) };
                newPeople.Add(person);
            }
            else if (i > 0)
            {
                if (entry.MemberIdentityId.HasValue)
                    person.MemberIdentityId = entry.MemberIdentityId.Value;
                else
                    person.MemberIdentityId ??= person.Id;
            }
            if (!claimed.Add(person.Id)) throw Rule("RSVP_INVALID_PARTICIPANT", "Một người chỉ được xuất hiện một lần trong phản hồi.");
            if (!string.IsNullOrWhiteSpace(entry.FullName)) person.FullName = entry.FullName.Trim();
            targets[person] = entry.Decision == PlanningRsvp.Maybe ? Pending : entry.Decision;
            response.Add(entry with { ParticipantId = person.Id });
            if (i == 0) primary = person;
        }
        var occupied = places.Where(p => p.ParticipantId is not null).Select(p => p.ParticipantId!.Value).ToHashSet();
        var open = new Queue<PlanningPlace>(places.Where(p => p.ParticipantId is null));
        var next = places.Count == 0 ? 1 : places.Max(p => p.Position) + 1;
        var placements = targets.Where(p => claimed.Contains(p.Key.Id) && !occupied.Contains(p.Key.Id))
            .Select(p => (p.Key, open.Count > 0 ? open.Dequeue() : new PlanningPlace { Id = Guid.NewGuid(), GuestId = guest.Id, Position = next++ })).ToList();
        return new(primary!, newPeople, targets, placements, response);
    }

    // Who is who: the recipient first, then people already confirmed (seated ones first), then companions in number order.
    // Missing companions are created with an automatic name; extra ones simply stop attending (never deleted).
    // Every confirmed person holds a reserved place: their own, else an empty one of the invitation, else a new one.
    private async Task<PeoplePlan> PlanPeople(PlanningGuest guest, List<PlanningParticipant> participants, List<PlanningPlace> places,
        string decision, int confirm, HashSet<Guid> checkedInPlaceIds, CancellationToken ct)
    {
        var seatedPlaces = await (from seat in db.Set<PlanningSeatAssignment>() join place in db.Set<PlanningPlace>() on seat.PlaceId equals place.Id
                                  where place.GuestId == guest.Id select place.Id).ToListAsync(ct);
        var placeOf = places.Where(x => x.ParticipantId is not null).ToDictionary(x => x.ParticipantId!.Value);
        var newPeople = new List<PlanningParticipant>();
        if (!participants.Any(p => p.Role == Primary))
            newPeople.Add(new PlanningParticipant { Id = Guid.NewGuid(), GuestId = guest.Id, Role = Primary, FullName = guest.WeddingGuest!.RecipientName });
        var companions = participants.Count(p => p.Role == Companion);
        while (participants.Count + newPeople.Count < confirm)
            newPeople.Add(new PlanningParticipant { Id = Guid.NewGuid(), GuestId = guest.Id, Role = Companion, FullName = CompanionName(++companions, guest.WeddingGuest!.RecipientName) });
        var ordered = participants.Concat(newPeople)
            .OrderBy(p => p.Role == Primary ? 0 : 1)
            .ThenBy(p => placeOf.TryGetValue(p.Id, out var place) && checkedInPlaceIds.Contains(place.Id) ? 0 : 1)
            .ThenBy(p => p.AttendanceStatus == Attending ? 0 : 1)
            .ThenBy(p => placeOf.TryGetValue(p.Id, out var place) && seatedPlaces.Contains(place.Id) ? 0 : 1)
            .ThenBy(p => placeOf.TryGetValue(p.Id, out var place) ? place.Position : int.MaxValue)
            .ThenBy(p => CompanionNumber(p.FullName)).ThenBy(p => p.Id).ToList();
        var targets = ordered.Select((p, i) => (p, Status: decision == PlanningRsvp.Maybe ? Pending
            : i < confirm ? Attending : Declined)).ToDictionary(x => x.p, x => x.Status);

        var open = new Queue<PlanningPlace>(places.Where(x => x.ParticipantId is null));
        var nextPosition = places.Count == 0 ? 1 : places.Max(x => x.Position) + 1;
        var placements = ordered.Where(p => targets[p] == Attending && !placeOf.ContainsKey(p.Id))
            .Select(p => (p, open.Count > 0 ? open.Dequeue() : new PlanningPlace { Id = Guid.NewGuid(), GuestId = guest.Id, Position = nextPosition++ }))
            .ToList();
        return new(ordered.First(p => p.Role == Primary), newPeople, targets, placements);
    }

    // Usage of each place for an answer: USED when its person attends; PENDING without a firm answer (none / MAYBE); else UNUSED.
    private static Dictionary<Guid, string> PlaceStatuses(IEnumerable<PlanningPlace> places, List<PlanningParticipant> people, string? answer,
        Func<PlanningParticipant, string> attendance) =>
        places.ToDictionary(x => x.Id, x =>
        {
            var person = people.FirstOrDefault(p => p.Id == x.ParticipantId);
            return RsvpPlaceStatus.Of(answer is not null && answer != PlanningRsvp.Maybe && (person is null || attendance(person) != Pending),
                person is not null && attendance(person) == Attending,
                person is not null && attendance(person) == Declined);
        });

    // Seated places that stop being used KEEP their seat: RSVP never moves or removes guests from tables (committee Q8 / F3-E2).
    // They are flagged for the couple (red in seating), who may clear the seat themselves.
    // "Stops" = a place that was (or could still be) used and now is not: PENDING/USED → UNUSED, or USED → PENDING (MAYBE).
    private async Task<bool> FlagStoppedSeats(Guid weddingId, Guid? actor, List<PlanningPlace> places, Dictionary<Guid, string> before,
        Dictionary<Guid, string> after, CancellationToken ct)
    {
        var stopped = places.Where(x => before.TryGetValue(x.Id, out var old) && old != RsvpPlaceStatus.Unused
            && after[x.Id] != RsvpPlaceStatus.Used && after[x.Id] != old).Select(x => x.Id).ToList();
        var seats = await db.Set<PlanningSeatAssignment>().AsNoTracking().Where(x => stopped.Contains(x.PlaceId)).ToListAsync(ct);
        foreach (var seat in seats)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_seat_assignments", seat.PlaceId, "SEAT_NEEDS_ATTENTION", actor, null,
                JsonSerializer.Serialize(new { placeId = seat.PlaceId, participantId = places.Single(x => x.Id == seat.PlaceId).ParticipantId,
                    seat.TableId, seat.SeatNumber, placeStatus = after[seat.PlaceId] }, SnapshotJson)));
        return seats.Count > 0;
    }

    // Closes the guest's change request once a host has decided: an approved request is marked APPROVED; a host entering
    // the answer directly (phone, chat...) supersedes a still-pending request so it no longer waits on the dashboard.
    private async Task<bool> Settle(Guid guestId, PlanningRsvpRequest? approved, Guid? actor, DateTimeOffset now, CancellationToken ct)
    {
        if (approved is not null) { approved.Resolve(PlanningRsvpRequest.Approved, actor, now); return true; }
        var pending = await db.Set<PlanningRsvpRequest>().Where(x => x.GuestId == guestId && x.Status == PlanningRsvpRequest.Pending).ToListAsync(ct);
        foreach (var request in pending) request.Resolve(PlanningRsvpRequest.Superseded, actor, now);
        return pending.Count > 0;
    }

    // The latest change wins: an older pending request of the same guest is superseded.
    private async Task<RsvpWriteResult> Queue(Wedding wedding, PlanningGuest guest, SubmitRsvp input, string reason, DateTimeOffset now, CancellationToken ct)
    {
        now = clock.GetUtcNow();
        var pending = await db.Set<PlanningRsvpRequest>().Where(x => x.GuestId == guest.Id && x.Status == PlanningRsvpRequest.Pending).ToListAsync(ct);
        foreach (var old in pending) old.Resolve(PlanningRsvpRequest.Superseded, null, now);
        if (pending.Count > 0) await db.SaveChangesAsync(ct); // release uq_planning_rsvp_requests_pending_guest
        var request = PlanningRsvpRequest.Create(wedding.Id, guest.Id, JsonSerializer.Serialize(input, SnapshotJson), reason, now);
        db.Add(request);
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "planning_rsvp_requests", request.Id, "RSVP_CHANGE_REQUESTED", null, null,
            JsonSerializer.Serialize(new { source = RsvpSource.GuestLink, guestId = guest.Id, reason }, SnapshotJson)));
        await db.SaveChangesAsync(ct);
        return new(wedding.Id, await State(guest, ct), Queued: true);
    }

    public async Task<RsvpWriteResult> ResolveRequestAsync(Guid weddingId, Guid requestId, Guid actor, bool approve, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var request = await db.Set<PlanningRsvpRequest>().SingleOrDefaultAsync(x => x.Id == requestId && x.WeddingId == weddingId, ct)
            ?? throw Missing("REQUEST_NOT_FOUND");
        var guest = await LockGuest(weddingId, request.GuestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(request).ReloadAsync(ct); // re-read under the guest lock: a concurrent decision now sees it resolved
        if (request.Status != PlanningRsvpRequest.Pending) throw Rule("REQUEST_NOT_PENDING", "This change request was already handled.");
        RsvpWriteResult result;
        if (approve)
        {
            var change = ReadChange(request.Payload);
            result = await Submit(wedding, guest, actor, change with { Source = null }, RsvpWriteMode.Upsert, request, ct);
        }
        else
        {
            request.Resolve(PlanningRsvpRequest.Rejected, actor, clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_rsvp_requests", request.Id, "RSVP_CHANGE_REJECTED", actor));
            await db.SaveChangesAsync(ct);
            result = new(weddingId, await State(guest, ct));
        }
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<RsvpWriteResult> AcknowledgeAsync(Guid weddingId, Guid guestId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var rsvp = await db.Set<PlanningRsvp>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (rsvp?.Status != PlanningRsvp.Attending) throw Rule("RSVP_NOT_ATTENDING", "Chỉ thiệp đã xác nhận tham dự mới có thể đánh dấu đã xem.");
        if (rsvp.AcceptedPartySize != rsvp.ConfirmedPartySize)
        {
            // The guest's version is kept on purpose: the guest form must not get a conflict because the couple looked at it.
            rsvp.Accept(clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "planning_rsvps", rsvp.Id, "RSVP_OVER_LIMIT_ACCEPTED", actor, null,
                JsonSerializer.Serialize(new { guestId, acceptedPartySize = rsvp.AcceptedPartySize }, SnapshotJson)));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(wedding.Id, await State(guest, ct));
    }

    public async Task<LockRsvpsResult> LockAsync(Guid weddingId, Guid actor, LockRsvps input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var ids = (input.GuestIds ?? []).ToHashSet();
        if (ids.Count > 0 && await db.Set<PlanningGuest>().CountAsync(x => x.WeddingId == weddingId && ids.Contains(x.Id), ct) != ids.Count)
            throw Missing("GUEST_NOT_FOUND");
        if (input.Group is { } group)
        {
            ids.UnionWith(await db.Set<PlanningGuest>().Where(x => x.WeddingId == weddingId && x.WeddingGuest!.Group == group).Select(x => x.Id).ToListAsync(ct));
        }
        var existing = await db.Set<PlanningRsvpLock>().Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)).ToListAsync(ct);
        int affected;
        if (input.Locked)
        {
            var now = clock.GetUtcNow();
            var added = ids.Except(existing.Select(x => x.GuestId)).ToList();
            db.AddRange(added.Select(id => PlanningRsvpLock.Create(weddingId, id, actor, now)));
            affected = added.Count;
        }
        else { db.RemoveRange(existing); affected = existing.Count; }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_rsvp_locks", weddingId, input.Locked ? "RSVP_LOCKED" : "RSVP_UNLOCKED", actor, null,
            JsonSerializer.Serialize(new { guests = ids.Count, input.Group }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(affected, input.Locked);
    }

    public async Task<RsvpSettingsDto> SaveSettingsAsync(Guid weddingId, SaveRsvpSettings input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        if (db.CurrentReceptionId is { } receptionId)
        {
            var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            if ((policy?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
            if (policy is null) { policy = new ReceptionRsvpPolicy { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
            var scopedNextPolicy = input.RsvpCheckInPolicy ?? policy.RsvpCheckInPolicy;
            var scopedNextWalkIns = input.AllowWalkIns ?? policy.AllowWalkIns;
            if ((policy.RsvpCheckInPolicy != scopedNextPolicy || policy.AllowWalkIns != scopedNextWalkIns) &&
                (policy.CheckInPolicyLocked || await db.Set<PlanningCheckIn>().AnyAsync(x => x.WeddingId == weddingId, ct)))
                throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
            policy.Update(input.PlusOneLimit, scopedNextPolicy, scopedNextWalkIns);
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_rsvp_policies", receptionId, "RSVP_POLICY_CHANGED", actor));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return await SettingsAsync(weddingId, ct);
        }
        var settings = await db.Set<PlanningRsvpSettings>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if ((settings?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
        if (settings is null) { settings = PlanningRsvpSettings.Create(weddingId); db.Add(settings); }
        var oldPolicy = settings.RsvpCheckInPolicy;
        var oldWalkIns = settings.AllowWalkIns;
        var nextPolicy = input.RsvpCheckInPolicy ?? oldPolicy;
        var nextWalkIns = input.AllowWalkIns ?? oldWalkIns;
        if ((oldPolicy != nextPolicy || oldWalkIns != nextWalkIns) &&
            (await db.Set<PlanningCheckIn>().AnyAsync(x => x.WeddingId == weddingId, ct) ||
             await db.AuditLogs.AnyAsync(x => x.WeddingId == weddingId &&
                 ((x.EntityType == "planning_check_ins" && x.Action == "GUEST_CHECKED_IN") ||
                  (x.EntityType == "planning_guests" && (x.Action == "GUEST_WALK_IN" || x.Action == "INVITED_COMPANIONS_ADDED"))), ct)))
            throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
        settings.Update(input.PlusOneLimit, nextPolicy, nextWalkIns);
        if (oldPolicy != nextPolicy || oldWalkIns != nextWalkIns)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_rsvp_settings", weddingId, "CHECKIN_POLICY_CHANGED", actor, null,
                JsonSerializer.Serialize(new { oldPolicy, newPolicy = nextPolicy, oldWalkIns, newWalkIns = nextWalkIns }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(weddingId, settings.PlusOneLimit, settings.Version, await Deadline(weddingId, ct), settings.RsvpCheckInPolicy, settings.AllowWalkIns);
    }

    // ---------- helpers ----------

    // Main-sheet edge case: a party already seated at a table now has more confirmed people. Their new places have no seat;
    // RSVP does not seat them (hosts decide) but flags them so seating shows "needs a seat" and the dashboard warns.
    private async Task<bool> FlagUnseatedGrowth(Guid weddingId, Guid guestId, IReadOnlyCollection<PlanningPlace> addedPlaces, Guid? actor, CancellationToken ct)
    {
        if (addedPlaces.Count == 0) return false;
        var seated = await (from seat in db.Set<PlanningSeatAssignment>() join place in db.Set<PlanningPlace>() on seat.PlaceId equals place.Id
                            where place.GuestId == guestId select seat.TableId).Distinct().ToListAsync(ct);
        if (seated.Count == 0) return false;
        foreach (var place in addedPlaces)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_places", place.Id, "SEAT_NEEDS_ATTENTION", actor, null,
                JsonSerializer.Serialize(new { placeId = place.Id, participantId = place.ParticipantId, reason = "PARTY_GREW", partyTableIds = seated }, SnapshotJson)));
        return true;
    }

    private async Task<RsvpDto> State(PlanningGuest guest, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rsvp = await db.Set<PlanningRsvp>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        var places = await db.Set<PlanningPlace>().AsNoTracking().Where(x => x.GuestId == guest.Id).OrderBy(x => x.Position).ToListAsync(ct);
        var position = places.Where(x => x.ParticipantId is not null).ToDictionary(x => x.ParticipantId!.Value, x => x.Position);
        var people = await db.Set<PlanningParticipant>().AsNoTracking().Where(p => p.GuestId == guest.Id).ToListAsync(ct);
        var ordered = people.OrderBy(p => p.Role == Primary ? 0 : 1).ThenBy(p => position.GetValueOrDefault(p.Id, int.MaxValue))
            .ThenBy(p => CompanionNumber(p.FullName)).ThenBy(p => p.Id).ToList();
        var primaryIds = people.Where(p => p.Role == Primary).Select(p => p.Id).ToList();
        var dietary = await db.Set<PlanningDietaryNote>().AsNoTracking().Where(x => primaryIds.Contains(x.ParticipantId)).Select(x => x.Note).FirstOrDefaultAsync(ct);
        var deadline = await Deadline(guest.WeddingId, ct);
        var locked = deadline <= now || await db.Set<PlanningRsvpLock>().AnyAsync(x => x.GuestId == guest.Id, ct);
        var pending = await db.Set<PlanningRsvpRequest>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id && x.Status == PlanningRsvpRequest.Pending, ct);
        var latest = await db.Set<PlanningRsvpRequest>().AsNoTracking()
            .Where(x => x.GuestId == guest.Id && x.Status != PlanningRsvpRequest.Superseded)
            .OrderByDescending(x => x.RequestedAt).FirstOrDefaultAsync(ct);
        var useRequest = latest is not null && (latest.Status == PlanningRsvpRequest.Pending || rsvp is null || latest.RequestedAt > rsvp.UpdatedAt);
        var response = useRequest ? ReadChange(latest!.Payload) : rsvp?.ResponsePayload is { } payload ? ReadChange(payload) : null;
        var receipt = useRequest ? latest!.Reason switch
        {
            PlanningRsvpRequest.LateReason => "Phản hồi của bạn đã được gửi sau hạn xác nhận. Gia đình đã nhận thông tin và sẽ liên hệ nếu cần điều chỉnh.",
            PlanningRsvpRequest.ExtraPeopleReason => "Đã nhận thông tin người đi cùng bổ sung. Gia đình sẽ liên hệ để thống nhất việc đón tiếp.",
            _ => "Gia đình đã nhận thay đổi của bạn và sẽ liên hệ nếu cần điều chỉnh."
        } : null;
        var status = rsvp?.Status ?? Pending;
        var threshold = await Threshold(guest, ct);
        var over = rsvp?.OverThreshold(threshold) ?? false;
        var answered = rsvp is not null && status != PlanningRsvp.Maybe;
        return new(guest.Id, guest.WeddingGuest!.RecipientName, rsvp?.Version ?? 0, rsvp?.Id, status,
            status == PlanningRsvp.Maybe ? rsvp!.MaybePartySize : rsvp?.ConfirmedPartySize ?? 0, threshold, over,
            rsvp is null ? null : RsvpMessages.ThankYou(status, deadline),
            pending?.Reason == PlanningRsvpRequest.ExtraPeopleReason
                ? $"Đã xác nhận {rsvp?.ConfirmedPartySize ?? 0} người. Phản hồi bổ sung đang chờ chủ tiệc xử lý."
                : pending is not null ? RsvpMessages.Locked : over ? RsvpMessages.OverLimit(threshold) : null, rsvp?.Note, dietary,
            places.Select(x => new RsvpPlaceDto(x.Id, x.Position, RsvpPlaceStatus.Of(answered && !people.Any(p => p.Id == x.ParticipantId && p.AttendanceStatus == Pending),
                people.Any(p => p.Id == x.ParticipantId && p.AttendanceStatus == Attending),
                people.Any(p => p.Id == x.ParticipantId && p.AttendanceStatus == Declined)), x.ParticipantId)).ToList(),
            ordered.Select(p => new RsvpParticipantDto(p.Id, p.FullName, p.Role, p.AttendanceStatus, p.MemberIdentityId ?? (p.Role == Companion ? p.Id : null))).ToList(),
            locked, deadline, pending is null ? null : ToDto(pending, guest.WeddingGuest!.RecipientName), rsvp?.SubmittedAt, rsvp?.UpdatedAt, db.CurrentReceptionId, response,
            useRequest ? latest!.RequestedAt : rsvp?.UpdatedAt, receipt, rsvp?.MaybePartySize ?? 0);
    }

    // Public receipts describe what was received, never the couple's approval workflow.
    private static RsvpDto GuestView(RsvpDto value) => value with
    { Message = value.ReceiptNotice };

    // Threshold of the invitation: people invited on it + the wedding plus-one limit.
    private async Task<int> Threshold(PlanningGuest guest, CancellationToken ct)
    {
        await Task.CompletedTask;
        return guest.ExpectedPeople;
    }

    // "Khách đi kèm 2 của Nguyễn Văn An" (planning_participants.full_name is at most 150 characters).
    private static string CompanionName(int number, string recipientName)
    {
        var name = $"Khách đi kèm {number} của {recipientName}";
        return name.Length <= 150 ? name : name[..150];
    }

    private static int CompanionNumber(string fullName) =>
        fullName.StartsWith("Khách đi kèm ", StringComparison.Ordinal) && int.TryParse(fullName.AsSpan(13).ToString().Split(' ')[0], out var n) ? n : int.MaxValue;

    private static RsvpRequestDto ToDto(PlanningRsvpRequest request, string recipientName) =>
        new(request.Id, request.GuestId, recipientName, request.Reason, request.Status,
            ReadChange(request.Payload), request.RequestedAt, request.ResolvedAt);

    // Requests stored before 27/10/2026 hold participantIds / plusOnes instead of partySize: read them as a number of people.
    private static SubmitRsvp ReadChange(string payload)
    {
        try { return JsonSerializer.Deserialize<SubmitRsvp>(payload, SnapshotJson)!; }
        catch (JsonException)
        {
            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            int Count(string name) => r.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
            string? Text(string name) => r.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var decision = Text("decision") ?? PlanningRsvp.Declined;
            return new(r.TryGetProperty("expectedVersion", out var v) && v.TryGetInt32(out var version) ? version : 0, decision,
                decision == PlanningRsvp.Declined ? null : Math.Max(1, Count("participantIds") + Count("plusOnes")), Text("note"));
        }
    }

    private Task<DateTimeOffset?> Deadline(Guid weddingId, CancellationToken ct) => db.CurrentReceptionId is { } receptionId
        ? db.Set<WeddingReception>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == receptionId).Select(x => x.RsvpDeadline).SingleOrDefaultAsync(ct)
        : db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.RsvpDeadline).SingleOrDefaultAsync(ct);

    private async Task<string?> LockReason(Guid weddingId, Guid guestId, DateTimeOffset now, CancellationToken ct) =>
        await Deadline(weddingId, ct) <= now ? PlanningRsvpRequest.LateReason
        : await db.Set<PlanningRsvpLock>().AnyAsync(x => x.GuestId == guestId, ct) ? PlanningRsvpRequest.LockedReason : null;

    // Where the answer came from (committee Q6): the guest link, a host entering an answer received by phone/chat/in person,
    // or a guest request approved by a host. audit_logs.actor_guest_id points at the legacy guests table, so a guest-link
    // change is logged as SYSTEM with the planning guest id.
    private static AuditLog Audit(Guid weddingId, Guid rsvpId, string action, Guid? actor, Guid guestId, SubmitRsvp input, PlanningRsvpRequest? approved) =>
        AuditLog.ForEntity(weddingId, "planning_rsvps", rsvpId, action, actor, null, JsonSerializer.Serialize(new
        {
            source = approved is not null ? "GUEST_REQUEST" : actor is null ? RsvpSource.GuestLink : input.Source ?? RsvpSource.Other,
            guestId, requestId = approved?.Id
        }, SnapshotJson));

    private static string? Normalize(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    // State before a change, for the immutable history row written after it.
    private readonly record struct RsvpBefore(string? Status, int? Size, string? Snapshot);
    private static RsvpBefore Before(PlanningRsvp? rsvp, IEnumerable<PlanningParticipant> people) =>
        rsvp is null ? default : new(rsvp.Status, rsvp.ConfirmedPartySize, Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, people));
    private void AddHistory(PlanningRsvp rsvp, RsvpBefore before, IEnumerable<PlanningParticipant> people, Guid? actor, Guid? guestId,
        string reason, DateTimeOffset now) =>
        db.Add(PlanningRsvpHistory.Record(rsvp.Id, before.Status, before.Size, rsvp.Status, rsvp.ConfirmedPartySize, before.Snapshot,
            Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, people), actor, guestId, reason, now));

    // RSVP history snapshot: RSVP state + participant attendance. Never contains names, notes, tokens or contact data.
    private static string Snapshot(string status, int confirmedPartySize, IEnumerable<PlanningParticipant> participants) =>
        JsonSerializer.Serialize(new
        {
            status, confirmedPartySize,
            participants = participants.OrderBy(p => p.Id).Select(p => new { id = p.Id, role = p.Role, attendanceStatus = p.AttendanceStatus })
        }, SnapshotJson);

    // People coming (ATTENDING) plus any un-RSVPed/MAYBE places already checked in under OPTIONAL, optionally scoped by group.
    private Task<long> Occupied(Guid weddingId, CancellationToken ct, PlanningGroupKind[]? groups = null) =>
        ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct, groups);

    private async Task<Wedding> LockWedding(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await db.RequireActiveReceptionAsync(weddingId, ct);
        return wedding;
    }

    private async Task<PlanningGuest?> LockGuest(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<PlanningGuest>().FromSqlInterpolated($"SELECT * FROM inviteme.planning_guests WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (guest is not null)
            await db.Entry(guest).Reference(x => x.WeddingGuest).LoadAsync(ct);
        return guest;
    }

    // Unknown, malformed, closed-wedding or inactive-owner tokens all give the same 404, so nothing leaks.
    // Same validity rule as GET /api/guest-invitations/{token} (InvitationDesignStore.FindPublicAsync).
    private async Task<(Wedding Wedding, PlanningGuest Guest)> LockToken(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var candidate = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking().Where(x => x.InvitationToken == token)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") }).SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={candidate.WeddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();
        if (candidate.ReceptionId is { } receptionId)
        {
            if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(x =>
                x.WeddingId == wedding.Id && x.Id == receptionId && x.Status == WeddingReceptionStatus.ACTIVE, ct)) throw InvitationUnavailable();
            scope.Bind(wedding.Id, receptionId);
        }
        var guest = await LockGuest(wedding.Id, candidate.Id, ct);
        if (guest is null || guest.InvitationToken != token) throw InvitationUnavailable();
        return (wedding, guest);
    }

    // Same code and text as the invitation page and Guest06/07 (GuestAccess, InvitationDesign) so the FE shows one
    // "link unavailable" message for every API opened from /invite/{token}.
    private static ApplicationProblemException InvitationUnavailable() => new(ProblemKind.NotFound,
        "INVITATION_UNAVAILABLE", "Thiệp chưa được lưu hoặc liên kết không còn khả dụng.");
    private static ApplicationProblemException Missing(string code) => new(ProblemKind.NotFound, code, "Record is unavailable in this wedding.");
    private static ApplicationProblemException Rule(string code, string message) => new(ProblemKind.BusinessRule, code, message);
    private static ApplicationProblemException Conflict(string code) => new(ProblemKind.Conflict, code, "Data changed or the request conflicts. Refresh and retry.");
}
