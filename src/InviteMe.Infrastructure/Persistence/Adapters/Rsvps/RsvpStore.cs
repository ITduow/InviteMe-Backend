using InviteMe.Domain.AI;
using InviteMe.Application.Features.AI;
using InviteMe.Application.Features.Guests.Planning;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Rsvps;

// The invitation owns the response and each Guest owns their attendance.
public sealed partial class RsvpStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Infrastructure.Notifications.WeddingNotifier notifier, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IRsvpStore
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);
    private const string Attending = "ATTENDING", Declined = "DECLINED", Pending = "PENDING";

    // ---------- reads ----------

    public async Task<RsvpMemberDto> PublicCreateMemberAsync(string token, CreateRsvpMember input, CancellationToken ct)
    {
        var created = (await PublicCreateMembersAsync(token, new([input]), ct)).Single();
        return new(created.Id, created.FullName);
    }

    public async Task<IReadOnlyList<CreatedRsvpMemberDto>> PublicCreateMembersAsync(string token, CreateRsvpMembers input, CancellationToken ct)
    {
        var hub = await PublicHubGetAsync(token, ct);
        if (hub.Receptions.Count == 0)
            throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == hub.WeddingGuestId && p.ArchivedAt == null, ct)
            ?? throw InvitationUnavailable();
        await PlanningPersistence.LockWedding(db, party.WeddingId, ct);
        var isPartyToken = await db.Set<Party>().AnyAsync(p => p.Id == party.Id && p.InvitationToken == token && p.ArchivedAt == null, ct);
        Guid? scopedReceptionId = null;
        if (!isPartyToken)
        {
            var scopedInvitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.PartyId == party.Id && g.InvitationToken == token && g.ArchivedAt == null)
                .Select(g => new { g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                .SingleOrDefaultAsync(ct);
            if (scopedInvitation is null)
                throw InvitationUnavailable();
            scopedReceptionId = scopedInvitation.ReceptionId;
        }
        if (await PublicTokenPersistence.Retired(db, token, ct)
            || !await ReceptionGuestPersistence.Active(db).AnyAsync(g => g.WeddingId == party.WeddingId && g.PartyId == party.Id, ct))
            throw InvitationUnavailable();
        var allowedReceptionIds = hub.Receptions.Where(r => r.ReceptionId != Guid.Empty).Select(r => r.ReceptionId).ToArray();
        var publicReceptions = await db.Set<WeddingReception>().Where(r => r.WeddingId == party.WeddingId && allowedReceptionIds.Contains(r.Id)
            && (scopedReceptionId == null || r.Id == scopedReceptionId.Value)).ToListAsync(ct);
        if (publicReceptions.Count > 0 && publicReceptions.All(r => r.RsvpPhase(clock.GetUtcNow()) is "NOT_OPEN" or "CLOSED"))
            throw Rule("RSVP_UNAVAILABLE", "Chưa có tiệc mở nhận phản hồi hoặc các tiệc đã kết thúc.");
        if (input.Members is null || input.Members.Count == 0 || input.Members.Count > WeddingRsvpSettings.MaxPartySize)
            throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một lần gửi tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
        foreach (var candidate in input.Members)
        {
            if (candidate is null || candidate.RequestId == Guid.Empty || !InviteMe.Application.Features.Guests.Planning.PlanningText.Valid(candidate.FullName, 150, required: true))
                throw new FluentValidation.ValidationException("Họ tên thành viên không hợp lệ (1–150 ký tự, không bắt đầu bằng ký tự công thức).");
        }
        var existingMemberCount = await db.Set<Guest>().CountAsync(g => g.WeddingId == party.WeddingId && g.PartyId == party.Id && g.ArchivedAt == null, ct);
        var created = new List<CreatedRsvpMemberDto>();
        foreach (var member in input.Members)
        {
            var cleanedName = InviteMe.Application.Features.Guests.Planning.PlanningText.Clean(member.FullName);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"RSVP_MEMBER:{party.Id}:{cleanedName}")));
            var receipt = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == party.WeddingId && r.Key == member.RequestId, ct);
            if (receipt is not null)
            {
                if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
                var prior = JsonSerializer.Deserialize<RsvpMemberDto>(receipt.ResultJson)!;
                created.Add(new(member.RequestId, prior.Id, prior.FullName)); continue;
            }
            if (existingMemberCount >= WeddingRsvpSettings.MaxPartySize)
                throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
            existingMemberCount++;
            var person = new Guest { Id = Guid.NewGuid(), WeddingId = party.WeddingId, PartyId = party.Id, Side = party.Side, Group = party.Group, FullName = cleanedName };
            var dto = new RsvpMemberDto(person.Id, person.FullName);
            db.Add(person); db.Add(new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = party.WeddingId,
                Key = member.RequestId, RequestHash = hash, ResultJson = JsonSerializer.Serialize(dto) });
            created.Add(new(member.RequestId, person.Id, person.FullName));
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return created;
    }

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
        var wg = await db.Set<Party>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        Guid? scopedInvitationId = null;
        if (wg is null)
        {
            var scopedRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => new { x.Id, x.PartyId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
                .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
            if (scopedRow.ReceptionId is { } tokenRecId &&
                !await db.Set<WeddingReception>().AsNoTracking().AnyAsync(r =>
                    r.Id == tokenRecId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
                throw InvitationUnavailable();
            scopedInvitationId = scopedRow.Id;
            wg = await db.Set<Party>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == scopedRow.PartyId && x.ArchivedAt == null, ct) ?? throw InvitationUnavailable();
        }
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == wg.WeddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();

        var pgs = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Party).AsNoTracking()
                         join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                         from r in recs.DefaultIfEmpty()
                         where g.WeddingId == wg.WeddingId && g.PartyId == wg.Id && g.ArchivedAt == null
                             && (scopedInvitationId == null || g.Id == scopedInvitationId.Value)
                             && (EF.Property<Guid?>(g, "ReceptionId") == null || r != null && r.Status == WeddingReceptionStatus.ACTIVE)
                         orderby r == null ? 1 : 0, r == null || r.StartsAt == null ? 1 : 0, r == null ? DateTimeOffset.MinValue : (r.StartsAt ?? DateTimeOffset.MinValue), r == null ? DateTimeOffset.MinValue : r.CreatedAt, g.Id
                         select new { Guest = g, Reception = r }).ToListAsync(ct);

        var settingsFallback = pgs.Any(x => x.Reception is null)
            ? await db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == wedding.Id)
                .Select(s => new { s.VenueName, s.MainEventAt }).SingleOrDefaultAsync(ct)
            : null;
        var receptionDtos = new List<RsvpHubReceptionDto>();
        var previousScope = db.CurrentReceptionId;
        foreach (var item in pgs)
        {
            using var readScope = item.Reception is not null && db.ReceptionContext is { Enabled: true } scope
                ? scope.EnterReadScope(wedding.Id, item.Reception.Id) : null;
            var dto = GuestView(await State(item.Guest, ct));
            receptionDtos.Add(item.Reception is not null
                ? new RsvpHubReceptionDto(item.Guest.Id, item.Reception.Id, item.Reception.EffectiveInvitationTitle,
                    item.Reception.VenueName, item.Reception.StartsAt, dto,
                    item.Reception.Name, item.Reception.EffectiveInvitationTitle, item.Reception.WelcomeAt, item.Reception.MapUrl)
                : new RsvpHubReceptionDto(item.Guest.Id, Guid.Empty, "Tiệc cưới",
                    settingsFallback?.VenueName, settingsFallback?.MainEventAt, dto,
                    "Tiệc cưới", "Tiệc cưới"));
        }
        if (db.ReceptionContext is { Enabled: true } restoreScope && previousScope is { } prevId)
            restoreScope.Bind(wedding.Id, prevId);

        var known = await db.Set<Guest>().AsNoTracking().Where(g => g.WeddingId == wedding.Id && g.PartyId == wg.Id
            && g.ArchivedAt == null).OrderBy(g => g.FullName).ToListAsync(ct);
        var knownCompanions = known.Select(g => new RsvpHubCompanionDto(g.Id, g.FullName, "")).ToList();

        return new RsvpHubDto(wg.Id, wedding.Title, wg.RecipientName, wg.Honorific, receptionDtos, knownCompanions);
    }

    public async Task<RsvpWriteResult> PublicHubSubmitAsync(string token, Guid planningGuestId, SubmitRsvp input,
        RsvpWriteMode mode, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var wg = await db.Set<Party>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        Guid? wgId = wg?.Id;
        Guid? scopedInvitationId = null;
        if (wgId is null)
        {
            var scopedRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => new { x.Id, x.PartyId })
                .SingleOrDefaultAsync(ct);
            if (scopedRow is not null &&
                await db.Set<Party>().AsNoTracking().AnyAsync(p => p.Id == scopedRow.PartyId && p.ArchivedAt == null, ct))
            {
                wgId = scopedRow.PartyId;
                scopedInvitationId = scopedRow.Id;
            }
        }
        if (wgId is null) throw InvitationUnavailable();
        if (scopedInvitationId.HasValue && planningGuestId != scopedInvitationId.Value)
            throw InvitationUnavailable();

        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == planningGuestId && x.PartyId == wgId.Value && x.ArchivedAt == null)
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

        if (input.Attendees is { Count: > 0 })
        {
            var ids = input.Attendees.Where(a => a.GuestId.HasValue).Select(a => a.GuestId!.Value).Distinct().ToArray();
            var owned = await db.Set<Guest>().CountAsync(p => ids.Contains(p.Id) && p.PartyId == wgId.Value
                && p.WeddingId == wedding.Id && p.ArchivedAt == null, ct);
            if (owned != ids.Length) throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
        }

        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        if (input.Note != DemoMarkers.Rsvp &&
            InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.Party!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().Include(x => x.Party).AsNoTracking().SingleOrDefaultAsync(x => x.Id == guestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        return await State(guest, ct);
    }

    public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string status, PageRequest page, CancellationToken ct)
    {
        var query = from r in db.Set<RsvpChangeRequest>().AsNoTracking()
                    join g in db.Set<ReceptionInvitation>() on r.GuestId equals g.Id
                    where r.WeddingId == weddingId && r.Status == status
                    select new { Request = r, g.Party!.RecipientName };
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
            var allowExtra = await AllowExtraSlotRequestsAsync(weddingId, ct);
            return new(weddingId, policy?.PlusOneLimit ?? 0, policy?.Version ?? 0, await Deadline(weddingId, ct),
                policy?.RsvpCheckInPolicy ?? WeddingRsvpSettings.CheckInRequired, policy?.AllowWalkIns ?? false, receptionId,
                policy?.AutoApproveExtraLimit ?? 0, allowExtra);
        }
        var settings = await db.Set<WeddingRsvpSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        return new(weddingId, settings?.PlusOneLimit ?? 0, settings?.Version ?? 0, await Deadline(weddingId, ct),
            settings?.RsvpCheckInPolicy ?? WeddingRsvpSettings.CheckInRequired, settings?.AllowWalkIns ?? false,
            AutoApproveExtraLimit: settings?.AutoApproveExtraLimit ?? 0, AllowExtraSlotRequests: true);
    }

    public async Task<RsvpDashboardData> DashboardAsync(Guid weddingId, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope, CancellationToken ct)
    {
        // One consistent snapshot of the wedding (a host may be editing while the dashboard reads).
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        var scopedIds = groupScope?.ToArray();
        var guests = await (from g in db.Set<ReceptionInvitation>().AsNoTracking()
                            join wg in db.Set<Party>().AsNoTracking() on g.PartyId equals wg.Id
                            where g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || wg.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))
                            select new { g.Id, wg.RecipientName, wg.Side, Group = (GuestGroupKind?)wg.Group,
                                Phone = wg.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                                Email = wg.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                                ExpectedPeople = g.Members.Count(p => p.ArchivedAt == null) }).ToListAsync(ct);
        var rsvps = await db.Set<RsvpResponse>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToDictionaryAsync(x => x.GuestId, ct);
        var people = (await (from p in db.Set<Guest>().AsNoTracking()
                     join g in db.Set<ReceptionInvitation>() on p.ReceptionInvitationId equals (Guid?)g.Id
                     where p.ArchivedAt == null && g.WeddingId == weddingId && g.ArchivedAt == null &&
                           (scopedIds == null || g.Party!.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))
                     select new RsvpDashboardPerson(g.Id, "MEMBER", p.AttendanceStatus,
                         p.DietaryNote,
                         db.Set<SeatAssignment>().Any(a => a.PersonGuestId == p.Id))).ToListAsync(ct))
            .ToLookup(x => x.GuestId);
        var locked = (await db.Set<InvitationRsvpLock>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var pending = (await db.Set<RsvpChangeRequest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == RsvpChangeRequest.Pending)
            .Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var reminders = (await db.Set<RsvpReminder>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.GuestId, x.Status, x.SentAt, x.CreatedAt }).ToListAsync(ct)).ToLookup(x => x.GuestId);
        var deadline = await Deadline(weddingId, ct);
        var receptionWindow = db.CurrentReceptionId is { } windowId ? await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == windowId && r.WeddingId == weddingId, ct) : null;
        var lateForAll = receptionWindow is not null ? receptionWindow.RsvpPhase(clock.GetUtcNow()) != "OPEN" : deadline <= clock.GetUtcNow();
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
                reminders[g.Id].Count(r => r.Status == RsvpReminder.Sent), reminders[g.Id].Max(r => r.SentAt),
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
        if (input.Note != DemoMarkers.Rsvp &&
            InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.Party!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct); return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpWriteResult> SubmitAsync(Guid weddingId, Guid guestId, Guid actor, SubmitRsvp input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var result = await Submit(wedding, guest, actor, input, RsvpWriteMode.Upsert, null, ct);
        await tx.CommitAsync(ct); return result;
    }

    // Caller owns the transaction and holds the wedding + guest row locks, so the RSVP, participants, places, notes,
    // request, history and audit rows commit or roll back together.
    // actor = null → the guest (token link); otherwise the couple / a co-host. approved = a guest change request being applied.
    private async Task<RsvpWriteResult> Submit(Wedding wedding, ReceptionInvitation guest, Guid? actor, SubmitRsvp input, RsvpWriteMode mode,
        RsvpChangeRequest? approved, CancellationToken ct)
    {
        if (actor is not null && approved is null) await GuestLifecyclePersistence.RequireMemberEdit(db, guest, ct, response: true);
        var phase = await GuestLifecyclePersistence.Phase(db, guest, ct);
        if (actor is null || approved is not null)
            await db.RequirePreparationAsync(wedding.Id, ct, db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue);
        if (actor is null && phase is "NOT_OPEN" or "CLOSED") throw Rule("RSVP_UNAVAILABLE", phase == "NOT_OPEN" ? "Tiệc chưa mở nhận phản hồi. Vui lòng quay lại khi RSVP mở." : "Tiệc đã kết thúc, không thể gửi phản hồi.");
        var now = clock.GetUtcNow();
        input = Canonical(input);
        var status = input.Attendees is { Count: 0 } ? Pending : input.Decision;
        var allowIdentityEdits = actor is not null && approved is null;

        // 1. Create vs replace, and the version the client last read (0 = never answered).
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (mode == RsvpWriteMode.Create && rsvp is not null)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RSVP_ALREADY_EXISTS", "An RSVP already exists for this invitation. Use PUT to update it.");
        if (mode == RsvpWriteMode.Replace && rsvp is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "RSVP_NOT_FOUND", "No RSVP has been submitted for this invitation yet.");
        if (approved is null && (rsvp?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");

        var members = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null)
            .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var memberIds = members.Select(p => p.Id).ToHashSet();
        bool AlreadyNamed(RsvpAttendee attendee) => (attendee.ParticipantId ?? attendee.GuestId) is { } id && memberIds.Contains(id);
        if (input.Attendees is { } detail && detail.Any(p => p.ParticipantId.HasValue &&
            (!AlreadyNamed(p) || p.GuestId.HasValue && p.ParticipantId != p.GuestId)))
            throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
        var additions = input.Attendees?.Count(a => a.Decision != Declined && !AlreadyNamed(a)) ?? 0;
        if (input.Attendees?.Any(a => a.Decision != Declined && !AlreadyNamed(a) && a.GuestId is null && string.IsNullOrWhiteSpace(a.FullName)) == true ||
            input.Attendees is null && input.Decision is Attending or RsvpResponse.Maybe && (input.PartySize ?? 1) > members.Count)
            throw Rule("RSVP_COMPANION_NAME_REQUIRED", "Vui lòng nhập tên người đi cùng.");
        var requestedPeople = members.Count + additions;

        // 2. Locked (deadline passed or locked by the couple): a guest change is stored as a request for the couple.
        if (actor is null && await LockReason(wedding.Id, guest.Id, now, ct) is { } reason)
        {
            if (await IsLockedNoOpAsync(guest, rsvp, input, status, ct) is { } unchangedResult)
                return unchangedResult;
            return await Queue(wedding, guest, input, reason, now, ct);
        }

        if (additions > 0)
        {
            await db.RequirePreparationAsync(wedding.Id, ct, db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue);
            var extraAllowed = await AllowExtraSlotRequestsAsync(wedding.Id, ct);
            var policyAutoApproveLimit = await PolicyAutoApproveExtraLimitAsync(wedding.Id, ct);
            var queue = actor is null && RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
                additions, guest.AdditionalGuestAllowance, policyAutoApproveLimit, guest.AutoApprovedExtraCount,
                requestedPeople, GuestPlanningLimits.MaxPartyPlacesPerReception, allowExtraSlotRequests: extraAllowed);
            if (requestedPeople > GuestPlanningLimits.MaxPartyPlacesPerReception && actor is not null)
                throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyPlacesLimitMessage);
            if (!queue)
            {
                try
                {
                    await GuestCapacity.Require(db, wedding.Id, additions, ct);
                    await entitlements.RequireQuotaAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, additions, ct);
                }
                catch (ApplicationProblemException ex) when (actor is null && ex.Code is "RECEPTION_CAPACITY_EXCEEDED" or "WEDDING_CAPACITY_EXCEEDED" or "CAPACITY_EXCEEDED" or "PLAN_LIMIT_REACHED")
                { queue = true; }
            }
            if (queue)
            {
                if (!extraAllowed) throw Rule("RSVP_EXTRA_PEOPLE", "Không còn chỗ hoặc lời mời đã hết giới hạn người đi cùng.");
                var baseChange = input with { People = null, Attendees = input.Attendees!.Where(AlreadyNamed).ToArray() };
                var saved = await Submit(wedding, guest, null, baseChange, mode, null, ct);
                var queued = await Queue(wedding, guest, input, RsvpChangeRequest.ExtraPeopleReason, now, ct);
                return queued with { SeatsNeedAttention = saved.SeatsNeedAttention, OverLimit = true };
            }
        }
        return await SaveNamedRsvp(wedding, guest, rsvp, members, actor, input, status, allowIdentityEdits, approved, now, ct);
    }

    // Accepted attendance, after the allocation/request gate above; MAYBE is tracked separately.
    private static (int Confirm, int Maybe) Headcount(SubmitRsvp input) => input.Attendees is { } attendees
        ? (attendees.Count(p => p.Decision == Attending), attendees.Count(p => p.Decision == RsvpResponse.Maybe))
        : input.Decision switch
    {
        RsvpResponse.Attending => (input.PartySize ?? 1, 0),
        RsvpResponse.Maybe => (0, input.PartySize ?? 1),
        _ => (0, 0)
    };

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
        var maybe = people.Count(p => p.Decision == RsvpResponse.Maybe);
        return input with { Decision = yes > 0 ? Attending : maybe > 0 ? RsvpResponse.Maybe : Declined,
            PartySize = yes > 0 ? yes : maybe > 0 ? maybe : null };
    }

    private async Task<bool> Settle(Guid guestId, RsvpChangeRequest? approved, Guid? actor, DateTimeOffset now, CancellationToken ct)
    {
        if (approved is not null) { approved.Resolve(RsvpChangeRequest.Approved, actor, now); return true; }
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.GuestId == guestId && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var request in pending) request.Resolve(RsvpChangeRequest.Superseded, actor, now);
        return pending.Count > 0;
    }

    // The latest change wins: an older pending request of the same guest is superseded.
    private async Task<RsvpWriteResult?> IsLockedNoOpAsync(ReceptionInvitation guest, RsvpResponse? rsvp, SubmitRsvp input, string status, CancellationToken ct)
    {
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
        if (pending is not null)
        {
            return SameLockedSubmission(ReadChange(pending.Payload), input)
                ? new(guest.WeddingId, await State(guest, ct), Queued: true)
                : null;
        }
        if (rsvp is null) return null;
        var (confirm, maybe) = Headcount(input);
        if (rsvp.Status != status || rsvp.ConfirmedPartySize != confirm || rsvp.MaybePartySize != maybe)
            return null;

        var current = await State(guest, ct);
        if ((input.Note is not null && Normalize(input.Note) != rsvp.Note) ||
            (input.DietaryNote is not null && Normalize(input.DietaryNote) != current.DietaryNote)) return null;
        if (input.Attendees is not null && (current.Response?.Attendees is not { } savedAttendees ||
            !SameAttendeeList(savedAttendees, input.Attendees))) return null;
        if (input.People is { Count: > 0 } names && names.Any(p => !current.Participants.Any(member =>
            (p.ParticipantId == null || p.ParticipantId == member.Id) && Normalize(p.FullName) == Normalize(member.FullName)))) return null;
        if (input.Attendees is null && current.Response?.Attendees is not null) return null;
        return new(guest.WeddingId, current, Queued: false);
    }

    private static bool SameLockedSubmission(SubmitRsvp saved, SubmitRsvp incoming)
    {
        saved = Canonical(saved);
        incoming = Canonical(incoming);
        if (saved.Decision != incoming.Decision || saved.PartySize != incoming.PartySize
            || Normalize(saved.Note) != Normalize(incoming.Note)
            || Normalize(saved.DietaryNote) != Normalize(incoming.DietaryNote))
            return false;
        if (saved.Attendees is not null || incoming.Attendees is not null)
            return saved.Attendees is not null && incoming.Attendees is not null && SameAttendeeList(saved.Attendees, incoming.Attendees);
        if (saved.People is not null || incoming.People is not null)
            return saved.People is not null && incoming.People is not null && saved.People.Count == incoming.People.Count
                && saved.People.Zip(incoming.People).All(pair => pair.First.ParticipantId == pair.Second.ParticipantId
                    && Normalize(pair.First.FullName) == Normalize(pair.Second.FullName));
        return true;
    }

    private static bool SameAttendeeList(IReadOnlyList<RsvpAttendee> saved, IReadOnlyList<RsvpAttendee> incoming)
    {
        if (saved.Count != incoming.Count) return false;
        for (var i = 0; i < saved.Count; i++)
        {
            var s = saved[i];
            var a = incoming[i];
            if (s.Decision != a.Decision || s.GuestId != a.GuestId || s.ParticipantId != a.ParticipantId)
                return false;
            if (a.GuestId is null && Normalize(a.FullName) != Normalize(s.FullName))
                return false;
        }
        return true;
    }

    private async Task<RsvpWriteResult> Queue(Wedding wedding, ReceptionInvitation guest, SubmitRsvp input, string reason, DateTimeOffset now, CancellationToken ct)
    {
        now = clock.GetUtcNow();
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var old in pending) old.Resolve(RsvpChangeRequest.Superseded, null, now);
        if (pending.Count > 0) await db.SaveChangesAsync(ct); // release uq_planning_rsvp_requests_pending_guest
        var request = RsvpChangeRequest.Create(wedding.Id, guest.Id, JsonSerializer.Serialize(input, SnapshotJson), reason, now);
        db.Add(request);
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_change_requests", request.Id, "RSVP_CHANGE_REQUESTED", null, null,
            JsonSerializer.Serialize(new { source = RsvpSource.GuestLink, guestId = guest.Id, reason }, SnapshotJson)));
        await db.SaveChangesAsync(ct);
        return new(wedding.Id, await State(guest, ct), Queued: true);
    }

    public async Task<RsvpWriteResult> ResolveRequestAsync(Guid weddingId, Guid requestId, Guid actor, bool approve, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var request = await db.Set<RsvpChangeRequest>().SingleOrDefaultAsync(x => x.Id == requestId && x.WeddingId == weddingId, ct)
            ?? throw Missing("REQUEST_NOT_FOUND");
        var guest = await LockGuest(weddingId, request.GuestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(request).ReloadAsync(ct); // re-read under the guest lock: a concurrent decision now sees it resolved
        if (request.Status != RsvpChangeRequest.Pending) throw Rule("REQUEST_NOT_PENDING", "This change request was already handled.");
        RsvpWriteResult result;
        if (approve)
        {
            var change = ReadChange(request.Payload);
            result = await Submit(wedding, guest, actor, change with { Source = null }, RsvpWriteMode.Upsert, request, ct);
        }
        else
        {
            request.Resolve(RsvpChangeRequest.Rejected, actor, clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "rsvp_change_requests", request.Id, "RSVP_CHANGE_REJECTED", actor));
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
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (rsvp?.Status != RsvpResponse.Attending) throw Rule("RSVP_NOT_ATTENDING", "Chỉ thiệp đã xác nhận tham dự mới có thể đánh dấu đã xem.");
        if (rsvp.AcceptedPartySize != rsvp.ConfirmedPartySize)
        {
            // The guest's version is kept on purpose: the guest form must not get a conflict because the couple looked at it.
            rsvp.Accept(clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_responses", rsvp.Id, "RSVP_OVER_LIMIT_ACCEPTED", actor, null,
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
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var ids = (input.GuestIds ?? []).ToHashSet();
        if (ids.Count > 0 && await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == weddingId && ids.Contains(x.Id), ct) != ids.Count)
            throw Missing("GUEST_NOT_FOUND");
        if (input.Group is { } group)
        {
            ids.UnionWith(await db.Set<ReceptionInvitation>().Where(x => x.WeddingId == weddingId && x.Party!.Group == group).Select(x => x.Id).ToListAsync(ct));
        }
        if (!input.Locked)
        {
            var rec = db.CurrentReceptionId is { } recId ? await db.Set<WeddingReception>().SingleAsync(r => r.Id == recId && r.WeddingId == weddingId, ct) : null;
            if (await Deadline(weddingId, ct) <= clock.GetUtcNow() || rec?.EndsAt <= clock.GetUtcNow() || rec is { Status: not WeddingReceptionStatus.ACTIVE })
                throw Rule("RSVP_REOPEN_BLOCKED", "Không thể mở lại RSVP sau hạn xác nhận hoặc khi tiệc đã kết thúc. Hãy kiểm tra deadline và trạng thái tiệc.");
        }
        var existing = await db.Set<InvitationRsvpLock>().Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)).ToListAsync(ct);
        int affected;
        if (input.Locked)
        {
            var now = clock.GetUtcNow();
            var added = ids.Except(existing.Select(x => x.GuestId)).ToList();
            db.AddRange(added.Select(id => InvitationRsvpLock.Create(weddingId, id, actor, now)));
            affected = added.Count;
        }
        else { db.RemoveRange(existing); affected = existing.Count; }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_rsvp_locks", weddingId, input.Locked ? "RSVP_LOCKED" : "RSVP_UNLOCKED", actor, null,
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
            await db.RequireActiveReceptionAsync(weddingId, ct);
            var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            if ((policy?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
            if (policy is null) { policy = new ReceptionRsvpPolicy { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
            var oldScopedPolicy = policy.RsvpCheckInPolicy;
            var scopedNextPolicy = input.RsvpCheckInPolicy ?? policy.RsvpCheckInPolicy;
            var scopedNextWalkIns = input.AllowWalkIns ?? policy.AllowWalkIns;
            // A trial check-in before the start does not decide the rule; the owner confirms it when the reception starts.
            if ((policy.RsvpCheckInPolicy != scopedNextPolicy || policy.AllowWalkIns && !scopedNextWalkIns) &&
                await db.ReceptionHasStartedAsync(weddingId, ct) &&
                (policy.CheckInPolicyLocked || await db.Set<GuestCheckIn>().AnyAsync(x => x.WeddingId == weddingId && x.ExceptionReason != DemoMarkers.CheckIn, ct)))
                throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
            policy.Update(input.PlusOneLimit, scopedNextPolicy, scopedNextWalkIns, input.AutoApproveExtraLimit);
            if (oldScopedPolicy == WeddingRsvpSettings.CheckInOptional && scopedNextPolicy == WeddingRsvpSettings.CheckInRequired)
            {
                await db.Set<GuestCheckIn>()
                    .Where(x => x.WeddingId == weddingId && x.ExceptionReason == DemoMarkers.CheckIn && x.OriginalRsvpStatus != RsvpResponse.Attending)
                    .ExecuteDeleteAsync(ct);
            }
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_rsvp_policies", receptionId, "RSVP_POLICY_CHANGED", actor));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return await SettingsAsync(weddingId, ct);
        }
        var settings = await db.Set<WeddingRsvpSettings>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if ((settings?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
        if (settings is null) { settings = WeddingRsvpSettings.Create(weddingId); db.Add(settings); }
        var oldPolicy = settings.RsvpCheckInPolicy;
        var oldWalkIns = settings.AllowWalkIns;
        var nextPolicy = input.RsvpCheckInPolicy ?? oldPolicy;
        var nextWalkIns = input.AllowWalkIns ?? oldWalkIns;
        if ((oldPolicy != nextPolicy || oldWalkIns && !nextWalkIns) &&
            (await db.Set<GuestCheckIn>().AnyAsync(x => x.WeddingId == weddingId && x.ExceptionReason != DemoMarkers.CheckIn, ct) ||
             await db.AuditLogs.AnyAsync(x => x.WeddingId == weddingId &&
                 (((x.EntityType == "guest_check_ins" || x.EntityType == "planning_check_ins") && x.Action == "GUEST_CHECKED_IN") ||
                  ((x.EntityType == "reception_invitations" || x.EntityType == "planning_guests") && (x.Action == "GUEST_WALK_IN" || x.Action == "INVITED_COMPANIONS_ADDED"))), ct)))
            throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
        settings.Update(input.PlusOneLimit, nextPolicy, nextWalkIns, input.AutoApproveExtraLimit);
        if (oldPolicy == WeddingRsvpSettings.CheckInOptional && nextPolicy == WeddingRsvpSettings.CheckInRequired)
        {
            await db.Set<GuestCheckIn>()
                .Where(x => x.WeddingId == weddingId && x.ExceptionReason == DemoMarkers.CheckIn && x.OriginalRsvpStatus != RsvpResponse.Attending)
                .ExecuteDeleteAsync(ct);
        }
        if (oldPolicy != nextPolicy || oldWalkIns != nextWalkIns)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_rsvp_settings", weddingId, "CHECKIN_POLICY_CHANGED", actor, null,
                JsonSerializer.Serialize(new { oldPolicy, newPolicy = nextPolicy, oldWalkIns, newWalkIns = nextWalkIns }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(weddingId, settings.PlusOneLimit, settings.Version, await Deadline(weddingId, ct), settings.RsvpCheckInPolicy, settings.AllowWalkIns,
            AutoApproveExtraLimit: settings.AutoApproveExtraLimit, AllowExtraSlotRequests: true);
    }

    // ---------- helpers ----------

    // Main-sheet edge case: a party already seated at a table now has more confirmed people. Their new places have no seat;
    // RSVP does not seat them (hosts decide) but flags them so seating shows "needs a seat" and the dashboard warns.
    private async Task<RsvpDto> State(ReceptionInvitation guest, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        var deadline = await Deadline(guest.WeddingId, ct);
        var phase = await GuestLifecyclePersistence.Phase(db, guest, ct);
        var locked = phase != "OPEN";
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
        var latest = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .Where(x => x.GuestId == guest.Id && x.Status != RsvpChangeRequest.Superseded)
            .OrderByDescending(x => x.RequestedAt).FirstOrDefaultAsync(ct);
        // Rejected and no newer answer since: the guest is told, and what is saved stays the current answer.
        var rejected = latest?.Status == RsvpChangeRequest.Rejected && (rsvp is null || latest.ResolvedAt > rsvp.UpdatedAt);
        var useRequest = latest is not null && !rejected && (latest.Status == RsvpChangeRequest.Pending || rsvp is null || latest.RequestedAt > rsvp.UpdatedAt);
        var appliedResponse = rsvp?.ResponsePayload is { } payload ? ReadChange(payload) : null;
        var response = useRequest ? ReadChange(latest!.Payload) : appliedResponse;
        var pendingRequest = pending is null ? null : ToDto(pending, guest.Party!.RecipientName);
        if (pendingRequest is { Reason: RsvpChangeRequest.ExtraPeopleReason, Change.Attendees: { } requestedAttendees }
            && appliedResponse?.Attendees is { } appliedAttendees)
        {
            // The stored response contains the active attendees that fit when this request was received.
            var appliedCount = appliedAttendees.Count(a => a.Decision != Declined);
            pendingRequest = pendingRequest with
            {
                ExtraAttendees = requestedAttendees.Where(a => a.Decision != Declined).Skip(appliedCount).ToArray()
            };
        }
        var receipt = rejected ? RsvpMessages.ChangeNotAccepted(latest!.Reason, hasSavedAnswer: rsvp is not null) : useRequest ? latest!.Reason switch
        {
            RsvpChangeRequest.LateReason => "Phản hồi của bạn đã được gửi sau hạn xác nhận. Gia đình đã nhận thông tin và sẽ liên hệ nếu cần điều chỉnh.",
            RsvpChangeRequest.ExtraPeopleReason => RsvpMessages.ExtraPeopleReceived(pendingRequest?.ExtraAttendees?.Count ?? 0),
            _ => "Gia đình đã nhận thay đổi của bạn và sẽ liên hệ nếu cần điều chỉnh."
        } : null;
        var voice = ThankYouVoices.For([], guest.Party!.RecipientName, guest.Party.Honorific);
        string? Address(string? text) => text is null ? null : ThankYouPronouns.Address(text, voice);
        var status = rsvp?.Status ?? Pending;
        var members = await db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null)
            .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var extraAllowed = await AllowExtraSlotRequestsAsync(guest.WeddingId, ct);
        var policyAutoApproveLimit = await PolicyAutoApproveExtraLimitAsync(guest.WeddingId, ct);
        var autoApproveRemaining = RsvpAutoApprovalPolicy.RemainingAllowance(
            guest.AdditionalGuestAllowance, policyAutoApproveLimit, guest.AutoApprovedExtraCount, allowExtraSlotRequests: extraAllowed);
        var threshold = members.Count + guest.AdditionalGuestAllowance;
        var over = rsvp?.OverThreshold(threshold) ?? false;
        var answered = rsvp is not null && status is Attending or Declined;
        return new(guest.Id, guest.Party!.RecipientName, rsvp?.Version ?? 0, rsvp?.Id, status,
            status == RsvpResponse.Maybe ? rsvp!.MaybePartySize : rsvp?.ConfirmedPartySize ?? 0, threshold, over,
            Address(rsvp is null ? null : status == Pending && rsvp.ResponsePayload is not null ? "Đã ghi nhận phản hồi. Bạn chưa chọn thành viên nào cho tiệc này." : RsvpMessages.ThankYou(status, deadline)),
            Address(pending?.Reason == RsvpChangeRequest.ExtraPeopleReason
                ? $"Đã xác nhận {rsvp?.ConfirmedPartySize ?? 0} người. Phản hồi bổ sung đang chờ chủ tiệc xử lý."
                : pending is not null ? RsvpMessages.Locked : over ? RsvpMessages.OverLimit(threshold) : null), rsvp?.Note, members.FirstOrDefault()?.DietaryNote,
            members.Select(p => new RsvpPlaceDto(p.Id, p.InvitationOrder,
                RsvpPlaceStatus.Of(answered && p.AttendanceStatus is not (Pending or RsvpResponse.Maybe),
                    p.AttendanceStatus == Attending, p.AttendanceStatus == Declined), p.Id)).ToList(),
            members.Select(p => new RsvpParticipantDto(p.Id, p.FullName, "MEMBER", p.AttendanceStatus, p.Id)).ToList(),
            locked, deadline, pendingRequest, rsvp?.SubmittedAt, rsvp?.UpdatedAt, db.CurrentReceptionId, response,
            useRequest || rejected ? latest!.RequestedAt : rsvp?.UpdatedAt, Address(receipt), rsvp?.MaybePartySize ?? 0, phase, rejected,
            autoApproveRemaining, extraAllowed);
    }

    private async Task<bool> AllowExtraSlotRequestsAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is not { } receptionId) return true;
        return await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.Id == receptionId && r.WeddingId == weddingId)
            .Select(r => (bool?)r.AllowExtraSlotRequests).SingleOrDefaultAsync(ct) ?? true;
    }

    private async Task<int> PolicyAutoApproveExtraLimitAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is { } receptionId)
            return await db.Set<ReceptionRsvpPolicy>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId)
                .Select(x => (int?)x.AutoApproveExtraLimit).SingleOrDefaultAsync(ct) ?? 0;
        return await db.Set<WeddingRsvpSettings>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => (int?)x.AutoApproveExtraLimit).SingleOrDefaultAsync(ct) ?? 0;
    }

    // Public receipts describe what was received, or politely that a change could not be applied; never who decided or why.
    private static RsvpDto GuestView(RsvpDto value) => value with
    { Message = value.ReceiptNotice };

    // Threshold of the invitation: people invited on it + the wedding plus-one limit.
    private async Task<int> Threshold(ReceptionInvitation guest, CancellationToken ct) =>
        await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null, ct) + guest.AdditionalGuestAllowance;

    private static RsvpRequestDto ToDto(RsvpChangeRequest request, string recipientName) =>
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
            var decision = Text("decision") ?? RsvpResponse.Declined;
            return new(r.TryGetProperty("expectedVersion", out var v) && v.TryGetInt32(out var version) ? version : 0, decision,
                decision == RsvpResponse.Declined ? null : Math.Max(1, Count("participantIds") + Count("plusOnes")), Text("note"));
        }
    }

    private Task<DateTimeOffset?> Deadline(Guid weddingId, CancellationToken ct) => db.CurrentReceptionId is { } receptionId
        ? db.Set<WeddingReception>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == receptionId).Select(x => x.RsvpDeadline).SingleOrDefaultAsync(ct)
        : db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.RsvpDeadline).SingleOrDefaultAsync(ct);

    private async Task<string?> LockReason(Guid weddingId, Guid guestId, DateTimeOffset now, CancellationToken ct)
    {
        var invitation = await db.Set<ReceptionInvitation>().SingleAsync(g => g.Id == guestId, ct);
        return await GuestLifecyclePersistence.Phase(db, invitation, ct) switch
        { "EXPIRED" => RsvpChangeRequest.LateReason, "LOCKED" => RsvpChangeRequest.LockedReason, _ => null };
    }

    // Where the answer came from (committee Q6): the guest link, a host entering an answer received by phone/chat/in person,
    // or a guest request approved by a host. audit_logs.actor_guest_id points at the legacy guests table, so a guest-link
    // change is logged as SYSTEM with the planning guest id.
    private static AuditLog Audit(Guid weddingId, Guid rsvpId, string action, Guid? actor, Guid guestId, SubmitRsvp input, RsvpChangeRequest? approved) =>
        AuditLog.ForEntity(weddingId, "rsvp_responses", rsvpId, action, actor, null, JsonSerializer.Serialize(new
        {
            source = approved is not null ? "GUEST_REQUEST" : actor is null ? RsvpSource.GuestLink : input.Source ?? RsvpSource.Other,
            guestId, requestId = approved?.Id
        }, SnapshotJson));

    private static string? Normalize(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    // People coming (ATTENDING) plus any un-RSVPed/MAYBE places already checked in under OPTIONAL, optionally scoped by group.
    private Task<long> Occupied(Guid weddingId, CancellationToken ct, GuestGroupKind[]? groups = null) =>
        ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct, groups);

    private async Task<Wedding> LockWedding(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await db.RequireActiveReceptionAsync(weddingId, ct);
        return wedding;
    }

    private async Task<ReceptionInvitation?> LockGuest(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (guest is null) return null;
        if (db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            return null;
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        return guest.Party?.ArchivedAt is null ? guest : null;
    }

    // Unknown, malformed, closed-wedding or inactive-owner tokens all give the same 404, so nothing leaks.
    // Same validity rule as GET /api/guest-invitations/{token} (InvitationDesignStore.FindPublicAsync).
    private async Task<(Wedding Wedding, ReceptionInvitation Guest)> LockToken(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(x => x.InvitationToken == token && x.ArchivedAt == null)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId"), MatchedByParty = false }).SingleOrDefaultAsync(ct);
        if (candidate is null)
        {
            var party = await db.Set<Party>().AsNoTracking()
                .Where(p => p.InvitationToken == token && p.ArchivedAt == null)
                .Select(p => new { p.Id, p.WeddingId })
                .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
            var partyInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                                          join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                                          from r in recs.DefaultIfEmpty()
                                          where g.WeddingId == party.WeddingId && g.PartyId == party.Id && g.ArchivedAt == null
                                              && (EF.Property<Guid?>(g, "ReceptionId") == null || r != null && r.Status == WeddingReceptionStatus.ACTIVE)
                                          select new { g.Id, g.WeddingId, ReceptionId = EF.Property<Guid?>(g, "ReceptionId"), MatchedByParty = true }).ToListAsync(ct);
            if (partyInvitations.Count == 0) throw InvitationUnavailable();
            if (partyInvitations.Count > 1)
                throw Rule("MULTI_RECEPTION_HUB_REQUIRED", "Lời mời này áp dụng cho nhiều tiệc. Vui lòng phản hồi qua giao diện RSVP đa tiệc (/hub).");
            candidate = partyInvitations[0];
        }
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
        if (guest is null || (candidate.MatchedByParty ? guest.Party?.InvitationToken != token : guest.InvitationToken != token))
            throw InvitationUnavailable();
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
