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
        var inv = await db.Set<ReceptionInvitation>().Include(p => p.Members).IgnoreQueryFilters()
            .SingleOrDefaultAsync(p => p.Id == hub.WeddingGuestId && p.ArchivedAt == null, ct)
            ?? throw InvitationUnavailable();
        await PlanningPersistence.LockWedding(db, inv.WeddingId, ct);
        if (inv.InvitationToken != token)
            throw InvitationUnavailable();
        var scopedReceptionId = db.Entry(inv).Property<Guid?>("ReceptionId").CurrentValue;
        if (await PublicTokenPersistence.Retired(db, token, ct)
            || !await ReceptionGuestPersistence.Active(db).AnyAsync(g => g.WeddingId == inv.WeddingId && g.Id == inv.Id, ct))
            throw InvitationUnavailable();
        var allowedReceptionIds = hub.Receptions.Where(r => r.ReceptionId != Guid.Empty).Select(r => r.ReceptionId).ToArray();
        var publicReceptions = await db.Set<WeddingReception>().Where(r => r.WeddingId == inv.WeddingId && allowedReceptionIds.Contains(r.Id)
            && (scopedReceptionId == null || r.Id == scopedReceptionId.Value)).ToListAsync(ct);
        if (publicReceptions.Count > 0 && publicReceptions.All(r => r.RsvpPhase(clock.GetUtcNow()) is "NOT_OPEN" or "CLOSED"))
            throw Rule("RSVP_UNAVAILABLE", "Chưa có tiệc mở nhận phản hồi hoặc các tiệc đã kết thúc.");
        if (input.Members is null || input.Members.Count == 0 || input.Members.Count > ReceptionRsvpPolicy.MaxPartySize)
            throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một lần gửi tối đa {ReceptionRsvpPolicy.MaxPartySize} thành viên.");
        foreach (var candidate in input.Members)
        {
            if (candidate is null || candidate.RequestId == Guid.Empty || !InviteMe.Application.Features.Guests.Planning.PlanningText.Valid(candidate.FullName, 150, required: true))
                throw new FluentValidation.ValidationException("Họ tên thành viên không hợp lệ (1–150 ký tự, không bắt đầu bằng ký tự công thức).");
        }
        var existingMemberCount = await db.Set<Guest>().CountAsync(g => g.WeddingId == inv.WeddingId && g.ReceptionInvitationId == inv.Id && g.ArchivedAt == null, ct)
            + (await DraftsAsync(inv.WeddingId, inv.Id, ct)).Count;
        var created = new List<CreatedRsvpMemberDto>();
        foreach (var member in input.Members)
        {
            var cleanedName = InviteMe.Application.Features.Guests.Planning.PlanningText.Clean(member.FullName);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"RSVP_MEMBER:{inv.Id}:{cleanedName}")));
            var receipt = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == inv.WeddingId && r.Key == member.RequestId, ct);
            if (receipt is not null)
            {
                if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
                var prior = JsonSerializer.Deserialize<RsvpMemberDto>(receipt.ResultJson)!;
                created.Add(new(member.RequestId, prior.Id, prior.FullName)); continue;
            }
            if (existingMemberCount >= ReceptionRsvpPolicy.MaxPartySize)
                throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {ReceptionRsvpPolicy.MaxPartySize} thành viên.");
            existingMemberCount++;
            // Only the name is kept: the hosts' limits decide, when the answer is sent, whether this person joins the invitation.
            var draft = new RsvpDraft(Guid.NewGuid(), cleanedName, inv.Id);
            db.Add(new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = inv.WeddingId,
                Key = member.RequestId, RequestHash = hash, ResultJson = JsonSerializer.Serialize(draft) });
            created.Add(new(member.RequestId, draft.Id, draft.FullName));
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return created;
    }

    // A person typed on the public form who is not a guest yet. The id becomes the Guest id once the answer is accepted.
    private sealed record RsvpDraft(Guid Id, string FullName, Guid RsvpDraftOf);

    private async Task<IReadOnlyDictionary<Guid, string>> DraftsAsync(Guid weddingId, Guid invitationId, CancellationToken ct)
    {
        var marker = $"\"{nameof(RsvpDraft.RsvpDraftOf)}\":\"{invitationId}\"";
        var drafts = (await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.ResultJson.Contains(marker)).Select(r => r.ResultJson).ToListAsync(ct))
            .Select(json => JsonSerializer.Deserialize<RsvpDraft>(json)!).ToArray();
        var ids = drafts.Select(d => d.Id).ToArray();
        // Someone who joined and was removed by the hosts later does not come back as a draft.
        var joined = await db.Set<Guest>().AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToHashSetAsync(ct);
        return drafts.Where(d => !joined.Contains(d.Id)).ToDictionary(d => d.Id, d => d.FullName);
    }

    public async Task<RsvpDto> PublicGetAsync(string token, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, guest) = await LockToken(token, ct);
        var result = await State(guest, ct);
        await tx.CommitAsync(ct); return GuestView(result);
    }

    public async Task<RsvpHubDto> PublicHubGetAsync(string token, CancellationToken ct, Guid? forGuestId = null)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var scopedEntry = await db.Set<ReceptionInvitation>().Include(x => x.Members).IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
            .Select(x => new { Invitation = x, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
            .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
        var scopedRow = scopedEntry.Invitation;
        var tokenRecId = scopedEntry.ReceptionId;
        if (tokenRecId is { } activeRecId &&
            !await db.Set<WeddingReception>().AsNoTracking().AnyAsync(r =>
                r.Id == activeRecId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
            throw InvitationUnavailable();
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scopedRow.WeddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();

        var recEntity = tokenRecId is { } rId
            ? await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == rId && r.Status == WeddingReceptionStatus.ACTIVE, ct)
            : null;
        var pgs = new[] { new { Guest = scopedRow, Reception = recEntity } }.ToList();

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

        var drafts = await DraftsAsync(wedding.Id, scopedRow.Id, ct);
        var knownCompanions = InvitationProfile.ActiveMembers(scopedRow.Members).Select(g => new RsvpHubCompanionDto(g.Id, g.FullName, ""))
            .Concat(drafts.Select(d => new RsvpHubCompanionDto(d.Key, d.Value, ""))).OrderBy(g => g.FullName).ToList();

        var recipient = InvitationProfile.ResolveCoverRecipient(scopedRow.Members, scopedRow.PartyName, forGuestId);
        return new RsvpHubDto(scopedRow.Id, wedding.Title, recipient.RecipientName, recipient.Honorific, receptionDtos, knownCompanions);
    }

    public async Task<RsvpWriteResult> PublicHubSubmitAsync(string token, Guid planningGuestId, SubmitRsvp input,
        RsvpWriteMode mode, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.InvitationToken == token && x.Id == planningGuestId && x.ArchivedAt == null)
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

        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        if (input.Note != DemoMarkers.Rsvp &&
            InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.Group ?? GuestGroupKind.OTHER, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking().SingleOrDefaultAsync(x => x.Id == guestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        return await State(guest, ct);
    }

    public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string status, PageRequest page, CancellationToken ct)
    {
        var query = from r in db.Set<RsvpChangeRequest>().AsNoTracking()
                    join g in db.Set<ReceptionInvitation>() on r.ReceptionInvitationId equals g.Id
                    where r.WeddingId == weddingId && r.Status == status
                    select new { Request = r, Invitation = g };
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Request.RequestedAt).ThenBy(x => x.Request.Id)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize)
            .Select(x => new { x.Request, Members = x.Invitation.Members.ToList(), x.Invitation.PartyName }).ToListAsync(ct);
        return new(rows.Select(x => ToDto(x.Request, InvitationProfile.DisplayName(x.Members, x.PartyName), x.Members)).ToList(), page.Page, page.PageSize, count);
    }

    public async Task<RsvpSettingsDto> SettingsAsync(Guid weddingId, CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct)) throw Missing("WEDDING_NOT_FOUND");
        var receptionId = ReceptionPolicyPersistence.RequireReception(db);
        var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
        var allowExtra = await AllowAdditionalGuestRequestsAsync(weddingId, ct);
        var overridden = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking()
            .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId && x.ArchivedAt == null && x.AdditionalGuestLimitOverride != null)
            .ToListAsync(ct);
        var samples = overridden
            .OrderBy(x => x.RecipientName, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Id)
            .Take(5)
            .Select(x => new RsvpOverrideSampleDto(x.Id, x.RecipientName, x.AdditionalGuestLimitOverride!.Value))
            .ToList();
        return new(weddingId, policy?.Version ?? 0, await Deadline(weddingId, ct),
            policy?.RsvpCheckInPolicy ?? ReceptionRsvpPolicy.CheckInRequired, policy?.AllowWalkIns ?? false, receptionId,
            policy?.DefaultAdditionalGuestLimit ?? 0, allowExtra, overridden.Count, samples);
    }

    public async Task<RsvpDashboardData> DashboardAsync(Guid weddingId, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope, CancellationToken ct)
    {
        // One consistent snapshot of the wedding (a host may be editing while the dashboard reads).
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        var scopedIds = groupScope?.ToArray();
        var guestEntities = await db.Set<ReceptionInvitation>().Include(g => g.Members).AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || g.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group))))
            .ToListAsync(ct);
        var guests = guestEntities.Select(g => new
        {
            g.Id,
            g.RecipientName,
            g.Side,
            Group = (GuestGroupKind?)InvitationProfile.SharedGroup(g.Members),
            g.Phone,
            g.Email,
            g.HandDeliveredAt,
            g.LinkSharedAt,
            ActiveMemberCount = g.Members.Count(p => p.ArchivedAt == null)
        }).ToList();
        var rsvps = await db.Set<RsvpResponse>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToDictionaryAsync(x => x.ReceptionInvitationId, ct);
        var people = (await (from p in db.Set<Guest>().AsNoTracking()
                     join g in db.Set<ReceptionInvitation>() on p.ReceptionInvitationId equals g.Id
                     where p.ArchivedAt == null && g.WeddingId == weddingId && g.ArchivedAt == null &&
                           (scopedIds == null || g.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group)))
                     orderby p.InvitationOrder, p.FullName
                     select new RsvpDashboardPerson(g.Id, "MEMBER", p.AttendanceStatus,
                         p.DietaryNote,
                         db.Set<SeatAssignment>().Any(a => a.GuestId == p.Id),
                         p.FullName,
                         p.Id,
                         p.Origin)).ToListAsync(ct))
            .ToLookup(x => x.GuestId);
        var locked = (await db.Set<InvitationRsvpLock>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.ReceptionInvitationId).ToListAsync(ct)).ToHashSet();
        var pending = (await db.Set<RsvpChangeRequest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == RsvpChangeRequest.Pending)
            .Select(x => x.ReceptionInvitationId).ToListAsync(ct)).ToHashSet();
        var reminders = (await db.Set<RsvpReminder>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { GuestId = x.ReceptionInvitationId, x.Status, x.SentAt, x.CreatedAt }).ToListAsync(ct)).ToLookup(x => x.GuestId);
        var sentJobs = (await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.WeddingId == weddingId && j.ReceptionInvitationId != null &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
            .GroupBy(j => j.ReceptionInvitationId!.Value)
            .Select(x => new { InvitationId = x.Key, Count = x.Count() })
            .ToListAsync(ct)).ToDictionary(x => x.InvitationId, x => x.Count);
        var deadline = await Deadline(weddingId, ct);
        var receptionWindow = db.CurrentReceptionId is { } windowId ? await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == windowId && r.WeddingId == weddingId, ct) : null;
        var lateForAll = receptionWindow is not null ? receptionWindow.RsvpPhase(clock.GetUtcNow()) != "OPEN" : deadline <= clock.GetUtcNow();
        var occupied = await Occupied(weddingId, ct, scopedIds);
        var capacity = db.CurrentReceptionId is { } selectedReception
            ? await db.Set<WeddingReception>().Where(x => x.Id == selectedReception && x.WeddingId == weddingId).Select(x => x.MaxCapacity).SingleAsync(ct)
            : wedding.MaxCapacity;
        var allocations = await GuestCapacity.Allocations(db, weddingId, ct, excludeReleased: true);
        var allocated = guests.Sum(g => allocations.GetValueOrDefault(g.Id));
        await tx.CommitAsync(ct);
        return new(weddingId, scopedIds is null ? capacity : null, occupied, deadline, guests.Select(g =>
        {
            var rsvp = rsvps.GetValueOrDefault(g.Id);
            var threshold = g.ActiveMemberCount;
            var jobCount = sentJobs.GetValueOrDefault(g.Id);
            var onlineSent = jobCount > 0 || g.LinkSharedAt is not null;
            var handDelivered = g.HandDeliveredAt is not null;
            var sendCount = jobCount + (g.LinkSharedAt is not null ? 1 : 0) + (handDelivered ? 1 : 0);
            return new RsvpDashboardGuest(g.Id, g.RecipientName, g.Side, g.Group, g.Group?.Vietnamese(), g.Phone, g.Email,
                rsvp?.Status, rsvp?.ConfirmedPartySize ?? 0, rsvp?.MaybePartySize ?? 0, threshold, rsvp?.OverThreshold(threshold) ?? false,
                rsvp?.Note, rsvp?.SubmittedAt, rsvp?.UpdatedAt,
                lateForAll || locked.Contains(g.Id), pending.Contains(g.Id), people[g.Id].ToList(),
                reminders[g.Id].Count(r => r.Status == RsvpReminder.Sent), reminders[g.Id].Max(r => r.SentAt),
                reminders[g.Id].OrderByDescending(r => r.CreatedAt).Select(r => r.Status).FirstOrDefault(),
                onlineSent, handDelivered, sendCount);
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
            await notifier.RsvpAsync(wedding.Id, guest.Group ?? GuestGroupKind.OTHER, note.Type, note.Data, ct);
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
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest.Id, ct);
        if (mode == RsvpWriteMode.Create && rsvp is not null)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RSVP_ALREADY_EXISTS", "An RSVP already exists for this invitation. Use PUT to update it.");
        if (mode == RsvpWriteMode.Replace && rsvp is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "RSVP_NOT_FOUND", "No RSVP has been submitted for this invitation yet.");
        if (approved is null && (rsvp?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");

        var members = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null)
            .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var memberIds = members.Select(p => p.Id).ToHashSet();
        bool AlreadyNamed(RsvpAttendee attendee) => (attendee.NamedGuestId ?? attendee.GuestId) is { } id && memberIds.Contains(id);
        if (input.Attendees is { } detail && detail.Any(p => p.NamedGuestId.HasValue &&
            (!AlreadyNamed(p) || p.GuestId.HasValue && p.NamedGuestId != p.GuestId)))
            throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
        if (input.Attendees is { } listed && listed.Any(p => p.GuestId.HasValue && !AlreadyNamed(p)))
        {
            var drafts = await DraftsAsync(wedding.Id, guest.Id, ct);
            input = input with { Attendees = listed.Select(p => p.GuestId is not { } id || AlreadyNamed(p) ? p
                : p with { FullName = drafts.GetValueOrDefault(id) ?? throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.") }).ToArray() };
        }
        var additions = input.Attendees?.Count(a => a.Decision != Declined && !AlreadyNamed(a)) ?? 0;
        if (input.Attendees?.Any(a => a.Decision != Declined && !AlreadyNamed(a) && a.GuestId is null && string.IsNullOrWhiteSpace(a.FullName)) == true ||
            input.Attendees is null && input.Decision is Attending or RsvpResponse.Maybe && (input.PartySize ?? 1) > members.Count)
            throw Rule("RSVP_COMPANION_NAME_REQUIRED", "Vui lòng nhập tên người đi cùng.");
        var requestedPeople = members.Count + additions;

        var removeIds = input.RemoveGuestIds is { Count: > 0 } toRemove ? toRemove.ToHashSet() : null;
        if (removeIds is not null)
        {
            if (actor is not null && approved is null)
                throw Rule("RSVP_REMOVE_FORBIDDEN", "Chủ tiệc hãy gỡ thành viên tại màn Quản lý khách.");
            if (removeIds.Any(id => !memberIds.Contains(id)))
                throw Rule("RSVP_INVALID_PARTICIPANT", "Người cần gỡ không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
            if (removeIds.Any(id => members.Single(m => m.Id == id).Origin != GuestOrigin.GuestPlusOne))
                throw Rule("RSVP_REMOVE_FORBIDDEN", "Chỉ có thể gỡ người đi cùng do nhóm tự thêm.");
            var checkedInRemoved = await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(c => removeIds.Contains(c.GuestId) && c.ExceptionReason != DemoMarkers.CheckIn)
                .Select(c => c.GuestId).ToListAsync(ct);
            if (checkedInRemoved.Count > 0)
                throw Rule("RSVP_ALREADY_CHECKED_IN", "Khách đã check-in, không thể gỡ khỏi thiệp.");
            var giftLinkedRemoved = await db.Set<InviteMe.Domain.Gifts.Gift>().AsNoTracking()
                .Where(g => g.WeddingId == wedding.Id && g.GiverGuestId != null && removeIds.Contains(g.GiverGuestId.Value))
                .Select(g => g.GiverGuestId!.Value).ToListAsync(ct);
            if (giftLinkedRemoved.Count > 0)
                throw Rule("RSVP_GUEST_HAS_GIFT", "Người này đã được ghi nhận trong sổ quà mừng, không thể gỡ khỏi thiệp.");
            if (members.Count - removeIds.Count <= 0 && (input.Attendees?.Count(a => a.Decision != Declined && !AlreadyNamed(a)) ?? 0) == 0)
                throw Rule("RSVP_REMOVE_FORBIDDEN", "Không thể gỡ toàn bộ thành viên khỏi thiệp.");
        }

        // 2. Locked (deadline passed or locked by the couple): a guest change is stored as a request for the couple.
        if (actor is null && await LockReason(wedding.Id, guest.Id, now, ct) is { } reason)
        {
            if (await IsLockedNoOpAsync(guest, rsvp, input, status, ct) is { } unchangedResult)
                return unchangedResult;
            return await Queue(wedding, guest, input, reason, now, ct);
        }

        var removedSeatsAttention = false;
        if (removeIds is not null)
        {
            var removedSeats = await db.Set<SeatAssignment>().Where(s => removeIds.Contains(s.GuestId)).ToListAsync(ct);
            if (removedSeats.Count > 0)
            {
                db.RemoveRange(removedSeats);
                removedSeatsAttention = true;
                foreach (var seat in removedSeats)
                    db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "seat_assignments", seat.GuestId, "SEAT_NEEDS_ATTENTION", actor));
            }
            foreach (var person in members.Where(m => removeIds.Contains(m.Id)).ToList())
            {
                person.ArchivedAt = now;
                person.InvitationOrder = 0;
                person.AttendanceStatus = Pending;
                person.DietaryNote = null;
                person.Version++;
                members.Remove(person);
                memberIds.Remove(person.Id);
                db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "guests", person.Id, "RSVP_PLUS_ONE_REMOVED", actor,
                    metadata: JsonSerializer.Serialize(new { receptionInvitationId = guest.Id, fullName = person.FullName }, SnapshotJson)));
            }
            guest.Version++;
            requestedPeople = members.Count + additions;
        }

        if (additions > 0)
        {
            await db.RequirePreparationAsync(wedding.Id, ct, db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue);
            if (requestedPeople > GuestPlanningLimits.MaxPartyGuestsPerReception)
                throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyGuestsLimitMessage);
            var extraAllowed = await AllowAdditionalGuestRequestsAsync(wedding.Id, ct);
            var defaultLimit = await PolicyDefaultAdditionalGuestLimitAsync(wedding.Id, ct);
            var usedPlusOne = members.Count(p => p.Origin == GuestOrigin.GuestPlusOne);
            var queue = actor is null && RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
                additions, guest.AdditionalGuestLimitOverride, defaultLimit, usedPlusOne,
                members.Count, GuestPlanningLimits.MaxPartyGuestsPerReception);
            if (!queue)
            {
                try
                {
                    await GuestCapacity.Require(db, wedding.Id, additions, ct);
                    await entitlements.RequireQuotaAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanQuota.Guests, additions, ct);
                }
                catch (ApplicationProblemException ex) when (actor is null && ex.Code is "RECEPTION_CAPACITY_EXCEEDED" or "WEDDING_CAPACITY_EXCEEDED" or "CAPACITY_EXCEEDED" or "PLAN_LIMIT_REACHED")
                { queue = true; }
            }
            if (queue)
            {
                if (!extraAllowed) throw Rule("RSVP_EXTRA_PEOPLE", "Không còn chỗ hoặc lời mời đã hết giới hạn người đi cùng.");
                var baseChange = input with { People = null, RemoveGuestIds = null, Attendees = input.Attendees!.Where(AlreadyNamed).ToArray() };
                var saved = await Submit(wedding, guest, null, baseChange, mode, null, ct);
                var queued = await Queue(wedding, guest, input with { RemoveGuestIds = null }, RsvpChangeRequest.ExtraPeopleReason, now, ct);
                return queued with { SeatsNeedAttention = saved.SeatsNeedAttention || removedSeatsAttention, OverLimit = true };
            }
        }
        var written = await SaveNamedRsvp(wedding, guest, rsvp, members, actor, input, status, allowIdentityEdits, approved, now, ct, forceChanged: removeIds is not null);
        return removedSeatsAttention ? written with { SeatsNeedAttention = true } : written;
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

    // Older responses and pending requests used participantId for an existing named guest.
    private static string NormalizeStoredGuestIds(string payload)
    {
        if (!payload.Contains("\"participantId\"", StringComparison.Ordinal)) return payload;
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(payload)!;
        foreach (var key in new[] { "attendees", "people" })
        {
            if (snapshot[key] is not System.Text.Json.Nodes.JsonArray entries) continue;
            foreach (var item in entries.OfType<System.Text.Json.Nodes.JsonObject>())
                if (item.Remove("participantId", out var id) && !item.ContainsKey("namedGuestId"))
                    item["namedGuestId"] = id;
        }
        return snapshot.ToJsonString();
    }

    private static bool SameResponse(string? left, string? right)
    {
        if (left is null || right is null) return left == right;
        using var a = JsonDocument.Parse(NormalizeStoredGuestIds(left));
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
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.ReceptionInvitationId == guestId && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var request in pending) request.Resolve(RsvpChangeRequest.Superseded, actor, now);
        return pending.Count > 0;
    }

    // The latest change wins: an older pending request of the same guest is superseded.
    private async Task<RsvpWriteResult?> IsLockedNoOpAsync(ReceptionInvitation guest, RsvpResponse? rsvp, SubmitRsvp input, string status, CancellationToken ct)
    {
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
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
            (p.NamedGuestId == null || p.NamedGuestId == member.Id) && Normalize(p.FullName) == Normalize(member.FullName)))) return null;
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
                && saved.People.Zip(incoming.People).All(pair => pair.First.NamedGuestId == pair.Second.NamedGuestId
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
            if (s.Decision != a.Decision || s.GuestId != a.GuestId || s.NamedGuestId != a.NamedGuestId)
                return false;
            if (a.GuestId is null && Normalize(a.FullName) != Normalize(s.FullName))
                return false;
        }
        return true;
    }

    private async Task<RsvpWriteResult> Queue(Wedding wedding, ReceptionInvitation guest, SubmitRsvp input, string reason, DateTimeOffset now, CancellationToken ct)
    {
        now = clock.GetUtcNow();
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.ReceptionInvitationId == guest.Id && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var old in pending) old.Resolve(RsvpChangeRequest.Superseded, null, now);
        if (pending.Count > 0) await db.SaveChangesAsync(ct); // release uq_planning_rsvp_requests_pending_guest
        var request = RsvpChangeRequest.Create(wedding.Id, guest.Id, JsonSerializer.Serialize(input, SnapshotJson), reason, now);
        db.Add(request);
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_change_requests", request.Id, "RSVP_CHANGE_REQUESTED", null,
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
        var guest = await LockGuest(weddingId, request.ReceptionInvitationId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(request).ReloadAsync(ct); // re-read under the guest lock: a concurrent decision now sees it resolved
        if (request.Status != RsvpChangeRequest.Pending) throw Rule("REQUEST_NOT_PENDING", "This change request was already handled.");
        RsvpWriteResult result;
        if (approve)
        {
            var asked = ReadChange(request.Payload);
            var change = WithoutRemoved(asked, await db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == guest.Id).ToListAsync(ct));
            if (asked.Attendees is { Count: > 0 } && change.Attendees is { Count: 0 })
                throw Rule("REQUEST_PEOPLE_REMOVED", "Những người trong yêu cầu này không còn trong thiệp mời. Hãy từ chối yêu cầu.");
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
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest.Id, ct);
        if (rsvp?.Status != RsvpResponse.Attending) throw Rule("RSVP_NOT_ATTENDING", "Chỉ thiệp đã xác nhận tham dự mới có thể đánh dấu đã xem.");
        if (rsvp.AcceptedPartySize != rsvp.ConfirmedPartySize)
        {
            // The guest's version is kept on purpose: the guest form must not get a conflict because the couple looked at it.
            rsvp.Accept(clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_responses", rsvp.Id, "RSVP_OVER_LIMIT_ACCEPTED", actor,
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
            ids.UnionWith(await db.Set<ReceptionInvitation>().Where(x => x.WeddingId == weddingId && x.Members.Any(m => m.ArchivedAt == null && m.Group == group)).Select(x => x.Id).ToListAsync(ct));
        }
        if (!input.Locked)
        {
            var rec = db.CurrentReceptionId is { } recId ? await db.Set<WeddingReception>().SingleAsync(r => r.Id == recId && r.WeddingId == weddingId, ct) : null;
            if (await Deadline(weddingId, ct) <= clock.GetUtcNow() || rec?.EndsAt <= clock.GetUtcNow() || rec is { Status: not WeddingReceptionStatus.ACTIVE })
                throw Rule("RSVP_REOPEN_BLOCKED", "Không thể mở lại RSVP sau hạn xác nhận hoặc khi tiệc đã kết thúc. Hãy kiểm tra deadline và trạng thái tiệc.");
        }
        var existing = await db.Set<InvitationRsvpLock>().Where(x => x.WeddingId == weddingId && ids.Contains(x.ReceptionInvitationId)).ToListAsync(ct);
        int affected;
        if (input.Locked)
        {
            var now = clock.GetUtcNow();
            var added = ids.Except(existing.Select(x => x.ReceptionInvitationId)).ToList();
            db.AddRange(added.Select(id => InvitationRsvpLock.Create(weddingId, id, actor, now)));
            affected = added.Count;
        }
        else { db.RemoveRange(existing); affected = existing.Count; }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_rsvp_locks", weddingId, input.Locked ? "RSVP_LOCKED" : "RSVP_UNLOCKED", actor,
            JsonSerializer.Serialize(new { guests = ids.Count, input.Group }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(affected, input.Locked);
    }

    public async Task<RsvpSettingsDto> SaveSettingsAsync(Guid weddingId, SaveRsvpSettings input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var receptionId = ReceptionPolicyPersistence.RequireReception(db);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
        if ((policy?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
        if (policy is null) { policy = new ReceptionRsvpPolicy { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
        var oldPolicy = policy.RsvpCheckInPolicy;
        var nextPolicy = input.RsvpCheckInPolicy ?? policy.RsvpCheckInPolicy;
        var nextWalkIns = input.AllowWalkIns ?? policy.AllowWalkIns;
        // A trial check-in before the start does not decide the rule; the owner confirms it when the reception starts.
        if ((policy.RsvpCheckInPolicy != nextPolicy || policy.AllowWalkIns && !nextWalkIns) &&
            await db.ReceptionHasStartedAsync(weddingId, ct) &&
            (policy.CheckInPolicyLocked || await db.Set<GuestCheckIn>().AnyAsync(x => x.WeddingId == weddingId && x.ExceptionReason != DemoMarkers.CheckIn, ct)))
            throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
        policy.Update(nextPolicy, nextWalkIns, input.DefaultAdditionalGuestLimit);
        if (input.AllowAdditionalGuestRequests is { } nextAllowExtra)
        {
            var reception = await db.Set<WeddingReception>().SingleAsync(r => r.Id == receptionId && r.WeddingId == weddingId, ct);
            reception.SetAllowAdditionalGuestRequests(nextAllowExtra, clock.GetUtcNow());
        }
        if (oldPolicy == ReceptionRsvpPolicy.CheckInOptional && nextPolicy == ReceptionRsvpPolicy.CheckInRequired)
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

    // ---------- helpers ----------

    // Main-sheet edge case: a party already seated at a table now has more confirmed people. Their new places have no seat;
    // RSVP does not seat them (hosts decide) but flags them so seating shows "needs a seat" and the dashboard warns.
    private async Task<RsvpDto> State(ReceptionInvitation guest, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest.Id, ct);
        var deadline = await Deadline(guest.WeddingId, ct);
        var phase = await GuestLifecyclePersistence.Phase(db, guest, ct);
        var locked = phase != "OPEN";
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking().SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
        var latest = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .Where(x => x.ReceptionInvitationId == guest.Id && x.Status != RsvpChangeRequest.Superseded)
            .OrderByDescending(x => x.RequestedAt).FirstOrDefaultAsync(ct);
        // Rejected and no newer answer since: the guest is told, and what is saved stays the current answer.
        var rejected = latest?.Status == RsvpChangeRequest.Rejected && (rsvp is null || latest.ResolvedAt > rsvp.UpdatedAt);
        var useRequest = latest is not null && !rejected && (latest.Status == RsvpChangeRequest.Pending || rsvp is null || latest.RequestedAt > rsvp.UpdatedAt);
        var appliedResponse = rsvp?.ResponsePayload is { } payload ? ReadChange(payload) : null;
        var response = useRequest ? ReadChange(latest!.Payload) : appliedResponse;
        var everyone = await db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == guest.Id)
            .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var members = everyone.Where(p => p.ArchivedAt == null).ToList();
        var pendingRequest = pending is null ? null : ToDto(pending, guest.RecipientName, everyone);
        var receipt = rejected ? RsvpMessages.ChangeNotAccepted(latest!.Reason, hasSavedAnswer: rsvp is not null) : useRequest ? latest!.Reason switch
        {
            RsvpChangeRequest.LateReason => "Phản hồi của bạn đã được gửi sau hạn xác nhận. Gia đình đã nhận thông tin và sẽ liên hệ nếu cần điều chỉnh.",
            RsvpChangeRequest.ExtraPeopleReason => RsvpMessages.ExtraPeopleReceived(pendingRequest?.ExtraAttendees?.Count ?? 0),
            _ => "Gia đình đã nhận thay đổi của bạn và sẽ liên hệ nếu cần điều chỉnh."
        } : null;
        var voice = ThankYouVoices.For([], guest.RecipientName, guest.Honorific);
        string? Address(string? text) => text is null ? null : ThankYouPronouns.Address(text, voice);
        var status = rsvp?.Status ?? Pending;
        var extraAllowed = await AllowAdditionalGuestRequestsAsync(guest.WeddingId, ct);
        var defaultLimit = await PolicyDefaultAdditionalGuestLimitAsync(guest.WeddingId, ct);
        var usedPlusOne = members.Count(p => p.Origin == GuestOrigin.GuestPlusOne);
        var effectiveLimit = RsvpAutoApprovalPolicy.EffectiveLimit(guest.AdditionalGuestLimitOverride, defaultLimit);
        var remaining = RsvpAutoApprovalPolicy.RemainingAllowance(
            guest.AdditionalGuestLimitOverride, defaultLimit, usedPlusOne, members.Count, GuestPlanningLimits.MaxPartyGuestsPerReception);
        var pendingExtraCount = pendingRequest?.ExtraAttendees?.Count ?? 0;
        var threshold = members.Count + remaining;
        var activeMemberIds = members.Select(p => p.Id).ToArray();
        var checkedInIds = activeMemberIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(c => activeMemberIds.Contains(c.GuestId) && c.ExceptionReason != DemoMarkers.CheckIn)
                .Select(c => c.GuestId).ToListAsync(ct)).ToHashSet();
        var giftGiverIds = activeMemberIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.Set<InviteMe.Domain.Gifts.Gift>().AsNoTracking()
                .Where(g => g.WeddingId == guest.WeddingId && g.GiverGuestId != null && activeMemberIds.Contains(g.GiverGuestId.Value))
                .Select(g => g.GiverGuestId!.Value).ToListAsync(ct)).ToHashSet();
        var over = rsvp?.OverThreshold(threshold) ?? false;
        var answered = rsvp is not null && status is Attending or Declined;
        return new(guest.Id, guest.RecipientName, rsvp?.Version ?? 0, rsvp?.Id, status,
            status == RsvpResponse.Maybe ? rsvp!.MaybePartySize : rsvp?.ConfirmedPartySize ?? 0, threshold, over,
            Address(rsvp is null ? null : status == Pending && rsvp.ResponsePayload is not null ? "Đã ghi nhận phản hồi. Bạn chưa chọn thành viên nào cho tiệc này." : RsvpMessages.ThankYou(status, deadline)),
            Address(pending?.Reason == RsvpChangeRequest.ExtraPeopleReason
                ? $"Đã xác nhận {rsvp?.ConfirmedPartySize ?? 0} người. Phản hồi bổ sung đang chờ chủ tiệc xử lý."
                : pending is not null ? RsvpMessages.Locked : over ? RsvpMessages.OverLimit(threshold) : null), rsvp?.Note, members.FirstOrDefault()?.DietaryNote,
            members.Select(p => new RsvpPlaceDto(p.Id, p.InvitationOrder,
                RsvpPlaceStatus.Of(answered && p.AttendanceStatus is not (Pending or RsvpResponse.Maybe),
                    p.AttendanceStatus == Attending, p.AttendanceStatus == Declined))).ToList(),
            members.Select(p =>
            {
                var isPlusOne = p.Origin == GuestOrigin.GuestPlusOne;
                var blockedReason = !isPlusOne ? null
                    : checkedInIds.Contains(p.Id) ? "CHECKED_IN"
                    : giftGiverIds.Contains(p.Id) ? "HAS_GIFT"
                    : null;
                return new RsvpParticipantDto(p.Id, p.FullName, "MEMBER", p.AttendanceStatus, p.Id, p.DietaryNote,
                    p.Origin,
                    CanGuestEditName: !locked && isPlusOne,
                    CanGuestRemove: !locked && isPlusOne && blockedReason is null,
                    GuestRemoveBlockedReason: blockedReason);
            }).ToList(),
            locked, deadline, pendingRequest, rsvp?.SubmittedAt, rsvp?.UpdatedAt, db.CurrentReceptionId, response,
            useRequest || rejected ? latest!.RequestedAt : rsvp?.UpdatedAt, Address(receipt), rsvp?.MaybePartySize ?? 0, phase, rejected,
            guest.AdditionalGuestLimitOverride, effectiveLimit, usedPlusOne, remaining, pendingExtraCount, extraAllowed);
    }

    private async Task<bool> AllowAdditionalGuestRequestsAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is not { } receptionId) return true;
        return await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.Id == receptionId && r.WeddingId == weddingId)
            .Select(r => (bool?)r.AllowAdditionalGuestRequests).SingleOrDefaultAsync(ct) ?? true;
    }

    private async Task<int> PolicyDefaultAdditionalGuestLimitAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is { } receptionId)
            return await db.Set<ReceptionRsvpPolicy>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId)
                .Select(x => (int?)x.DefaultAdditionalGuestLimit).SingleOrDefaultAsync(ct) ?? 0;
        return 0;
    }

    // Public receipts describe what was received, or politely that a change could not be applied; never who decided or why.
    private static RsvpDto GuestView(RsvpDto value) => value with
    { Message = value.ReceiptNotice };

    // Threshold of the invitation: people invited on it + remaining self-add allowance.
    private async Task<int> Threshold(ReceptionInvitation guest, CancellationToken ct)
    {
        var active = await db.Set<Guest>().AsNoTracking()
            .Where(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null)
            .Select(p => p.Origin).ToListAsync(ct);
        var defaultLimit = await PolicyDefaultAdditionalGuestLimitAsync(guest.WeddingId, ct);
        return active.Count + RsvpAutoApprovalPolicy.RemainingAllowance(
            guest.AdditionalGuestLimitOverride, defaultLimit, active.Count(o => o == GuestOrigin.GuestPlusOne),
            active.Count, GuestPlanningLimits.MaxPartyGuestsPerReception);
    }

    // The form sends no name for people already on the invitation, so theirs is added for the hosts.
    // members = everyone ever on the invitation, removed people included.
    private static RsvpRequestDto ToDto(RsvpChangeRequest request, string recipientName, IReadOnlyCollection<Guest> members)
    {
        var names = members.ToDictionary(m => m.Id, m => m.FullName);
        bool Named(RsvpAttendee a) => (a.GuestId ?? a.NamedGuestId) is { } id && names.ContainsKey(id);
        var change = ReadChange(request.Payload);
        var pending = request.Status == RsvpChangeRequest.Pending;
        if (pending && WithoutRemoved(change, members) is { Attendees.Count: > 0 } left) change = left;
        change = change with { Attendees = change.Attendees?.Select(a => Named(a) ? a with { FullName = names[(a.GuestId ?? a.NamedGuestId)!.Value] } : a).ToArray() };
        // Who the hosts decide about: the people asked for who are not on the invitation yet.
        var extra = pending && request.Reason == RsvpChangeRequest.ExtraPeopleReason
            ? (change.Attendees ?? []).Where(a => a.Decision != Declined && !Named(a)).ToArray() : null;
        return new(request.Id, request.ReceptionInvitationId, recipientName, request.Reason, request.Status, change, request.RequestedAt, request.ResolvedAt, extra);
    }

    // The hosts may have removed someone after the guest sent the request: the rest of it still stands.
    private static SubmitRsvp WithoutRemoved(SubmitRsvp change, IEnumerable<Guest> members)
    {
        var removed = members.Where(m => m.ArchivedAt != null).Select(m => m.Id).ToHashSet();
        return change.Attendees is { } people && people.Any(a => (a.GuestId ?? a.NamedGuestId) is { } id && removed.Contains(id))
            ? Canonical(change with { Attendees = people.Where(a => (a.GuestId ?? a.NamedGuestId) is not { } id || !removed.Contains(id)).ToArray() }) : change;
    }

    // Requests stored before 27/10/2026 hold participantIds / plusOnes instead of partySize: read them as a number of people.
    private static SubmitRsvp ReadChange(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<SubmitRsvp>(NormalizeStoredGuestIds(payload), SnapshotJson)!;
        }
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
    // or a guest request approved by a host. Guest-link changes are logged as SYSTEM with the invitation id in metadata.
    private static AuditLog Audit(Guid weddingId, Guid rsvpId, string action, Guid? actor, Guid guestId, SubmitRsvp input, RsvpChangeRequest? approved) =>
        AuditLog.ForEntity(weddingId, "rsvp_responses", rsvpId, action, actor, JsonSerializer.Serialize(new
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
        await db.Entry(guest).Collection(x => x.Members).LoadAsync(ct);
        return guest;
    }

    // Unknown, malformed, closed-wedding or inactive-owner tokens all give the same 404, so nothing leaks.
    // Same validity rule as GET /api/guest-invitations/{token} (InvitationDesignStore.FindPublicAsync).
    private async Task<(Wedding Wedding, ReceptionInvitation Guest)> LockToken(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(x => x.InvitationToken == token && x.ArchivedAt == null)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") }).SingleOrDefaultAsync(ct)
            ?? throw InvitationUnavailable();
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
        if (guest is null || guest.InvitationToken != token)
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
