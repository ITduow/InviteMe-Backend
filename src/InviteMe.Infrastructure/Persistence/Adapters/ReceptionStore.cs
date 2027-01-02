using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Authentication;
using InviteMe.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class ReceptionStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements,
    WeddingNotifier notifier) : IReceptionStore
{
    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);
    private const string Attending = "ATTENDING";

    internal static string NormalizeGuestName(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant().Replace('đ', 'd').Replace('.', ' ').Replace(',', ' ')
            .Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
            if (char.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                folded.Append(character);
        return string.Join(' ', folded.ToString().Normalize(NormalizationForm.FormC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid receptionInvitationId, CancellationToken ct)
    {
        var g = await (from inv in db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking()
            join w in db.Weddings on inv.WeddingId equals w.Id
            join owner in db.Users on w.OwnerUserId equals owner.Id
            where inv.Id == receptionInvitationId && inv.WeddingId == weddingId && inv.ArchivedAt == null && owner.Status == "ACTIVE" && (w.Status == "DRAFT" || w.Status == "PUBLISHED")
            select inv).SingleOrDefaultAsync(ct);
        return g is null ? null : new ReceptionGuest(g.Id, g.RecipientName, g.Honorific);
    }

    // One wedding's guests are a few hundred rows; the handler matches names without accents in memory.
    public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct)
        => await CandidatesScopedAsync(weddingId, ct, null);

    public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
        var guestQuery = db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (scopeIds is not null) guestQuery = guestQuery.Where(x => x.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group)));
        var guestEntities = await guestQuery.ToListAsync(ct);
        var guests = guestEntities
            .Select(x => new { x.Id, x.RecipientName, x.Honorific, x.Side, Phone = x.Phone }).ToList();
            var roster = await (from p in db.Set<Guest>().AsNoTracking()
                                join i in guestQuery on p.ReceptionInvitationId equals i.Id
                                where p.ArchivedAt == null
                                join seat in db.Set<SeatAssignment>() on p.Id equals seat.GuestId into seats
                                from seat in seats.DefaultIfEmpty()
                                join table in db.Set<SeatingTable>() on seat.TableId equals table.Id into tables
                                from table in tables.DefaultIfEmpty()
                                select new { i.Id, p.FullName, Table = table == null ? null : table.Name,
                                    CheckedIn = db.Set<GuestCheckIn>().Any(c => c.GuestId == p.Id) }).ToListAsync(ct);
            var byInvitation = roster.ToLookup(p => p.Id);
            return guests.Select(g => new ReceptionCandidate(g.Id, g.RecipientName, g.Honorific, g.Side, g.Phone,
                byInvitation[g.Id].Select(p => p.FullName).ToList(), byInvitation[g.Id].Count(), byInvitation[g.Id].Count(p => p.CheckedIn),
                byInvitation[g.Id].Where(p => p.Table is not null).Select(p => p.Table!).Distinct().Order(StringComparer.Ordinal).ToList())).ToList();
    }

    // ON CONFLICT keeps the first check-in of a place when two counters confirm it at once; only new rows get an audit entry.
    public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor,
        CancellationToken ct) => CheckInAsync(weddingId, receptionInvitationId, guestIds, actor, null, null, ct);

    public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor,
        string? capacityOverrideReason, CancellationToken ct) =>
        CheckInAsync(weddingId, receptionInvitationId, guestIds, actor, capacityOverrideReason, null, ct);

    public async Task<int> OverCapacityAsync(Guid weddingId, CancellationToken ct)
    {
        var hall = await ReceptionGuestPersistence.HallUsageAsync(db, weddingId, ct);
        return hall.Max is { } max ? Math.Max(0, hall.Entered - max) : 0;
    }

    public async Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor,
        string? capacityOverrideReason, string? declinedOverrideReason, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockWedding(db, weddingId, ct);
        _ = await db.Set<ReceptionInvitation>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={receptionInvitationId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not in this wedding.");
        var settings = await ReceptionPolicyPersistence.Read(db, weddingId, ct);
        var policy = settings.RsvpCheckInPolicy;
        var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.ReceptionInvitationId == receptionInvitationId, ct);
        var answered = rsvp is not null && rsvp.Status is RsvpResponse.Attending or RsvpResponse.Declined;
        var requestedIds = guestIds.Distinct().ToArray();
        var currentPlaces = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == receptionInvitationId && p.WeddingId == weddingId &&
                p.ArchivedAt == null && requestedIds.Contains(p.Id)).Select(p => new
                {
                    p.Id,
                    p.AttendanceStatus,
                    Attending = p.AttendanceStatus == Attending,
                    Declined = p.AttendanceStatus == "DECLINED",
                    Undecided = p.AttendanceStatus == "PENDING" || p.AttendanceStatus == "MAYBE",
                    Released = p.SeatReleasedAt != null,
                    AlreadyRealCheckedIn = db.Set<GuestCheckIn>().Any(c => c.GuestId == p.Id && c.ExceptionReason != DemoMarkers.CheckIn),
                    HasDemoCheckIn = db.Set<GuestCheckIn>().Any(c => c.GuestId == p.Id && c.ExceptionReason == DemoMarkers.CheckIn)
                }).ToListAsync(ct);
        if (currentPlaces.Count != guestIds.Count || requestedIds.Length != guestIds.Count)
            throw Rule("PLACE_NOT_IN_INVITATION", "Some places do not belong to this invitation.");
        var cleanDeclinedOverride = string.IsNullOrWhiteSpace(declinedOverrideReason) ? null : PlanningText.Clean(declinedOverrideReason);
        var toCheckIn = new List<(Guid Id, string Status, string AttendanceStatus, bool HasDemoCheckIn, bool Released, bool IsDeclinedOverride)>();
        foreach (var place in currentPlaces)
        {
            if (place.AlreadyRealCheckedIn) continue;
            var status = RsvpPlaceStatus.Of(answered && !place.Undecided, place.Attending, place.Declined);
            if (status == RsvpPlaceStatus.Unused)
            {
                if (cleanDeclinedOverride is null)
                    throw Rule(rsvp?.Status == RsvpResponse.Declined || place.Declined ? "RSVP_DECLINED" : "RSVP_PLACE_NOT_ATTENDING",
                        rsvp?.Status == RsvpResponse.Declined || place.Declined
                            ? "Khách đã báo không tham dự trước đó. Nhập lý do xác nhận tại quầy để tiếp nhận khách này vào tiệc."
                            : "Khách mời này chưa xác nhận tham dự nên chưa thể check-in chính thức.");
                toCheckIn.Add((place.Id, status, place.AttendanceStatus, place.HasDemoCheckIn, place.Released, true));
                continue;
            }
            if (status == RsvpPlaceStatus.Pending && policy == ReceptionRsvpPolicy.CheckInRequired)
                throw Rule("RSVP_CONFIRMATION_REQUIRED", "This wedding requires an RSVP response before check-in.");
            toCheckIn.Add((place.Id, status, place.AttendanceStatus, place.HasDemoCheckIn, place.Released, false));
        }
        // Confirmed guests always get in: their place was kept, and if someone else was given it the counter only sees how
        // many people are over. Unanswered / MAYBE / declined-override people use the places that are left, together with walk-ins:
        // - Hard-block when the people inside already fill the hall.
        // - Soft-block (require capacityOverrideReason) when only places kept for confirmed guests remain.
        // A demo check-in being replaced is already counted inside.
        var entering = toCheckIn.Where(x => !x.HasDemoCheckIn).ToArray();
        var unplannedNew = entering.Count(x => x.Status == RsvpPlaceStatus.Pending || x.IsDeclinedOverride);
        string? usedCapacityOverride = null;
        var overCapacityBy = 0;
        if (entering.Length > 0 && await ReceptionGuestPersistence.HallUsageAsync(db, weddingId, ct) is { Max: { } max } hall)
        {
            overCapacityBy = Math.Max(0, hall.Entered + entering.Length - max);
            // Confirmed people who were marked absent gave their place back, so they need one again.
            var needed = unplannedNew + entering.Count(x => x.Status != RsvpPlaceStatus.Pending && !x.IsDeclinedOverride && x.Released);
            if (unplannedNew > 0 && (overCapacityBy > 0 || hall.Kept + needed > max))
            {
                var canOverride = overCapacityBy == 0;
                usedCapacityOverride = string.IsNullOrWhiteSpace(capacityOverrideReason) ? null : PlanningText.Clean(capacityOverrideReason);
                if (!canOverride || usedCapacityOverride is null)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, canOverride ? "CAPACITY_COMMITTED_EXCEEDED" : "CAPACITY_EXCEEDED",
                        canOverride
                            ? $"Committed RSVPs have reached venue capacity ({hall.Kept}/{max}), though {max - hall.Entered} physical seat(s) are currently unoccupied. Provide a capacity override reason to proceed."
                            : "Tiệc đã đủ người theo sức chứa.")
                    {
                        Extensions = new Dictionary<string, object?>
                        {
                            ["maxCapacity"] = max, ["arrived"] = hall.Entered, ["committed"] = hall.Kept,
                            ["requested"] = canOverride ? needed : entering.Length, ["canOverride"] = canOverride
                        }
                    };
            }
        }
        var hadPriorRealCheckIn = await db.Set<GuestCheckIn>().AsNoTracking()
            .AnyAsync(c => c.WeddingId == weddingId && c.ExceptionReason != DemoMarkers.CheckIn, ct);
        var now = clock.GetUtcNow();
        var inserted = new List<Guid>();
        foreach (var place in toCheckIn)
        {
            var method = place.Status == RsvpPlaceStatus.Pending || place.IsDeclinedOverride
                ? CheckInMethod.CounterVerified
                : CheckInMethod.Normal;
            var rawRsvpStatus = place.IsDeclinedOverride
                ? "DECLINED"
                : CheckInStatusRules.ResolveGuestOriginalRsvpStatus(place.AttendanceStatus, rsvp?.Status);
            var exceptionReason = place.IsDeclinedOverride ? cleanDeclinedOverride : null;
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.guest_check_ins
                    ("Id", "WeddingId", "GuestId", "CheckedInAt", "CheckedInBy", "ExceptionReason", "Kind", "CheckInMethod", "OriginalRsvpStatus", reception_id)
                VALUES
                    ({Guid.NewGuid()}, {weddingId}, {place.Id}, {now}, {actor}, {exceptionReason},
                     {CheckInKind.Invited}, {method}, {rawRsvpStatus}, {db.CurrentReceptionId})
                ON CONFLICT ("GuestId") DO UPDATE SET
                    "CheckedInAt" = EXCLUDED."CheckedInAt",
                    "CheckedInBy" = EXCLUDED."CheckedInBy",
                    "ExceptionReason" = EXCLUDED."ExceptionReason",
                    "Kind" = EXCLUDED."Kind",
                    "CheckInMethod" = EXCLUDED."CheckInMethod",
                    "OriginalRsvpStatus" = EXCLUDED."OriginalRsvpStatus",
                    reception_id = EXCLUDED.reception_id
                WHERE inviteme.guest_check_ins."ExceptionReason" = {DemoMarkers.CheckIn}
                """, ct);
            if (rows == 0) continue;
            inserted.Add(place.Id);
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guest_check_ins", place.Id, "GUEST_CHECKED_IN", actor,
                JsonSerializer.Serialize(new
                {
                    receptionInvitationId, guestId = place.Id, placeStatus = place.Status,
                    checkInMethod = method, originalRsvpStatus = rawRsvpStatus,
                    capacityOverrideReason = (place.Status == RsvpPlaceStatus.Pending || place.IsDeclinedOverride) ? usedCapacityOverride : null,
                    declinedOverrideReason = exceptionReason,
                    overCapacityBy
                }, AuditJson)));
        }
        if (inserted.Count > 0)
        {
            await ReceptionPolicyPersistence.Lock(db, weddingId, ct);
            // A released person came after all: they count again and need a seat again.
            await db.Set<Guest>().Where(p => inserted.Contains(p.Id) && p.SeatReleasedAt != null)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.SeatReleasedAt, (DateTimeOffset?)null), ct);
            var isExceptionArrival = toCheckIn.Any(x => (x.Released || x.IsDeclinedOverride) && inserted.Contains(x.Id));
            await EmitCheckInNotificationsAsync(weddingId, receptionInvitationId, inserted, overCapacityBy, !hadPriorRealCheckIn, isExceptionArrival, ct);
        }
        else if (currentPlaces.Count > 0 && currentPlaces.All(p => p.AlreadyRealCheckedIn))
        {
            var latestCheckedInAt = await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && requestedIds.Contains(c.GuestId) && c.ExceptionReason != DemoMarkers.CheckIn)
                .MaxAsync(c => (DateTimeOffset?)c.CheckedInAt, ct);
            if (latestCheckedInAt is { } prevAt)
            {
                await EmitDuplicateQrAlertAsync(weddingId, receptionInvitationId, now - prevAt, ct);
            }
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return inserted;
    }

    public Task<IReadOnlyList<CheckInGuestStats>> GuestStatsAsync(Guid weddingId, CancellationToken ct) => GuestStatsScopedAsync(weddingId, ct, null);

    public async Task<IReadOnlyList<CheckInGuestStats>> GuestStatsScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
            var members = await (from p in db.Set<Guest>().AsNoTracking()
                                 join i in db.Set<ReceptionInvitation>() on p.ReceptionInvitationId equals i.Id
                                 where i.WeddingId == weddingId && i.ArchivedAt == null && p.ArchivedAt == null &&
                                       (scopeIds == null || i.Members.All(x => x.ArchivedAt != null || scopeIds.Contains(x.Group)))
                                 join c in db.Set<GuestCheckIn>() on p.Id equals c.GuestId into arrivals
                                 from arrival in arrivals.DefaultIfEmpty()
                                 select new { p.Side, p.AttendanceStatus, p.SeatReleasedAt,
                                     CheckedIn = arrival != null, Kind = arrival == null ? null : arrival.Kind,
                                     Method = arrival == null ? null : arrival.CheckInMethod, Original = arrival == null ? null : arrival.OriginalRsvpStatus,
                                     Exception = arrival == null ? null : arrival.ExceptionReason,
                                     Assigned = db.Set<SeatAssignment>().Any(a => a.GuestId == p.Id) }).ToListAsync(ct);
            return members.Select(p => new CheckInGuestStats(p.Side,
                RsvpPlaceStatus.Of(p.AttendanceStatus is Attending or "DECLINED", p.AttendanceStatus == Attending && p.SeatReleasedAt is null, p.AttendanceStatus == "DECLINED"),
                p.CheckedIn, p.Kind == CheckInKind.WalkIn, p.Kind, p.Method, p.Original, p.Assigned,
                p.Exception is not null && p.Exception != DemoMarkers.CheckIn)).ToList();
    }

    public async Task<CheckInExportData> ExportDataAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<GuestGroupKind>? groupScope)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var scopeIds = groupScope?.ToArray();

        string? receptionLabel = null;
        string timezone;
        if (db.CurrentReceptionId is { } receptionId)
        {
            var reception = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .Where(r => r.Id == receptionId && r.WeddingId == weddingId)
                .Select(r => new { r.Name, r.VenueName, r.Timezone })
                .SingleOrDefaultAsync(ct);
            receptionLabel = reception?.Name;
            if (!string.IsNullOrWhiteSpace(reception?.VenueName))
                receptionLabel = $"{receptionLabel} — {reception.VenueName}";
            timezone = reception?.Timezone ?? "Asia/Ho_Chi_Minh";
        }
        else
        {
            timezone = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == weddingId)
                .Select(s => s.Timezone)
                .SingleOrDefaultAsync(ct) ?? "Asia/Ho_Chi_Minh";
        }

        var guestEntities = await db.Set<ReceptionInvitation>().Include(g => g.Members).AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && (scopeIds == null || g.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group))))
            .ToListAsync(ct);
        var guestRows = guestEntities
            .OrderBy(g => g.RecipientName).ThenBy(g => g.Id)
            .Select(g => new { g.Id, g.RecipientName, g.Honorific, g.Side, Group = (GuestGroupKind?)InvitationProfile.SharedGroup(g.Members), ActiveMemberCount = g.Members.Count(p => p.ArchivedAt == null) })
            .ToList();

        var receptionInvitationIds = guestRows.Select(g => g.Id).ToArray();
        var rsvps = await db.Set<RsvpResponse>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && receptionInvitationIds.Contains(r.ReceptionInvitationId))
            .ToDictionaryAsync(r => r.ReceptionInvitationId, ct);

        var placeAssignments = await (from p in db.Set<Guest>().AsNoTracking()
                     where receptionInvitationIds.Contains(p.ReceptionInvitationId) && p.ArchivedAt == null
                     join assignment in db.Set<SeatAssignment>() on p.Id equals assignment.GuestId
                     join table in db.Set<SeatingTable>() on assignment.TableId equals table.Id
                      select new { p.Id, InvitationId = p.ReceptionInvitationId, TableName = (string?)table.Name, SeatNumber = (int?)assignment.SeatNumber }).ToListAsync(ct);

        var seatByPlace = placeAssignments.ToDictionary(x => x.Id, x => (x.TableName, x.SeatNumber));
        var tablesByGuest = placeAssignments.Where(x => x.TableName != null)
            .GroupBy(x => x.InvitationId)
            .ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Select(t => t.TableName!).Distinct().Order(StringComparer.Ordinal).ToList());
        var guestLabelById = guestRows.ToDictionary(g => g.Id, g => !string.IsNullOrWhiteSpace(g.Honorific) ? g.Honorific + " " + g.RecipientName : g.RecipientName);

        var checkInRows = await (from c in db.Set<GuestCheckIn>().AsNoTracking()
                                 join p in db.Set<Guest>().AsNoTracking() on c.GuestId equals p.Id
                                 join g in db.Set<ReceptionInvitation>().AsNoTracking() on p.ReceptionInvitationId equals g.Id
                                 where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null
                                       && (scopeIds == null || g.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group)))
                                 join staff in db.Users.AsNoTracking() on c.CheckedInBy equals staff.Id into staffs
                                 from staff in staffs.DefaultIfEmpty()
                                 orderby c.CheckedInAt, c.Id
                                 select new
                                 {
                                     InvitationId = g.Id,
                                     GuestId = c.GuestId,
                                     GuestName = guestLabelById.GetValueOrDefault(g.Id, ""),
                                     ParticipantName = (string?)p.FullName,
                                     c.Kind,
                                     c.CheckInMethod,
                                     c.CheckedInAt,
                                     StaffName = staff == null ? null : (string.IsNullOrWhiteSpace(staff.FullName) ? staff.Email : staff.FullName),
                                     c.OriginalRsvpStatus,
                                     c.ExceptionReason
                                 }).ToListAsync(ct);

        var checkInsByGuest = checkInRows.GroupBy(x => x.InvitationId).ToDictionary(x => x.Key, x => x.Count());
        var addedCompanionsByGuest = checkInRows.Where(x => x.Kind == CheckInKind.InvitedCompanion)
            .GroupBy(x => x.InvitationId).ToDictionary(x => x.Key, x => x.Count());
        var walkInInvitationIds = checkInRows.Where(x => x.Kind == CheckInKind.WalkIn).Select(x => x.InvitationId).ToHashSet();

        var guests = guestRows.Select(g =>
        {
            rsvps.TryGetValue(g.Id, out var rsvp);
            var invitedGuestCount = Math.Max(0, g.ActiveMemberCount - addedCompanionsByGuest.GetValueOrDefault(g.Id, 0));
            return new CheckInExportGuestRow(
                g.Id,
                g.RecipientName,
                g.Honorific,
                g.Side,
                g.Group,
                invitedGuestCount,
                rsvp?.Status,
                rsvp?.ConfirmedPartySize ?? 0,
                checkInsByGuest.GetValueOrDefault(g.Id, 0),
                tablesByGuest.GetValueOrDefault(g.Id, []),
                walkInInvitationIds.Contains(g.Id) && rsvp is null);
        }).ToList();

        var checkIns = checkInRows.Select(c =>
        {
            seatByPlace.TryGetValue(c.GuestId, out var seat);
            return new CheckInExportDetailRow(
                c.GuestName,
                c.ParticipantName,
                c.Kind,
                c.CheckInMethod,
                c.CheckedInAt,
                c.StaffName,
                seat.TableName,
                seat.SeatNumber,
                c.OriginalRsvpStatus,
                c.ExceptionReason == DemoMarkers.CheckIn ? null : c.ExceptionReason);
        }).ToList();

        var arrivalQuery = db.Set<ReceptionArrivalRecord>().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official);
        if (scopeIds is not null)
            arrivalQuery = arrivalQuery.Where(a => a.LinkedReceptionInvitationId != null && receptionInvitationIds.Contains(a.LinkedReceptionInvitationId.Value));

        var arrivals = await (from a in arrivalQuery
                              join staff in db.Users.AsNoTracking() on a.RecordedBy equals staff.Id into staffs
                              from staff in staffs.DefaultIfEmpty()
                              orderby a.ArrivedAt, a.Id
                              select new CheckInExportArrivalRow(
                                  a.GuestName,
                                  a.PeopleCount,
                                  a.Status,
                                  a.ArrivedAt,
                                  staff == null ? null : (string.IsNullOrWhiteSpace(staff.FullName) ? staff.Email : staff.FullName),
                                  a.Note)).ToListAsync(ct);

        await tx.CommitAsync(ct);
        return new CheckInExportData(receptionLabel, timezone, guests, checkIns, arrivals);
    }

    public Task<Guid?> FindReceptionInvitationIdByGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>
        db.Set<GuestCheckIn>().AsNoTracking().Where(c => c.WeddingId == weddingId &&
            c.GuestId == guestId)
            .Select(c => (Guid?)c.Guest.ReceptionInvitationId).SingleOrDefaultAsync(ct);

    // Lock order as RsvpStore: wedding row, then the planning guest row. The key is stored as a planning import batch, which
    // also owns a new walk-in guest (every planning guest belongs to a batch), so a retried request replays its first outcome.
    // Capacity follows RsvpStore: ATTENDING people of active invitations consume it; walk-in people are added as ATTENDING.
    // An archived invitation takes no more people, like check-in by guest id.
    public Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct) =>
        AddWalkInCore(weddingId, key, input, actor, receivingArrival: false, ct);

    public Task<WalkInOutcome> AdmitNamedArrivalAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct) =>
        AddWalkInCore(weddingId, key, input, actor, receivingArrival: true, ct);

    private async Task<WalkInOutcome> AddWalkInCore(Guid weddingId, Guid key, AddWalkIn input, Guid actor,
        bool receivingArrival, CancellationToken ct)
    {
        // Keep the serialized fingerprint stable for retries of pre-rename walk-ins.
        var fingerprint = new { GuestId = input.ReceptionInvitationId, input.RecipientName, input.People, input.Honorific, input.Side, input.Names, input.ConfirmDifferentPerson };
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("WALK_IN:" + JsonSerializer.Serialize(fingerprint))));
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockWedding(db, weddingId, ct);
        if (!receivingArrival) await db.RequirePreparationAsync(weddingId, ct);
        var prior = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || db.Entry(prior).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
                throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "Idempotency-Key was used for another request.");
            return JsonSerializer.Deserialize<WalkInOutcome>(prior.ResultJson)! with { Replayed = true };
        }
        ReceptionInvitation? guest = null;
        if (input.ReceptionInvitationId is { } receptionInvitationId)
            guest = await db.Set<ReceptionInvitation>()
                .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={receptionInvitationId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
                .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not in this wedding.");

        var settings = await ReceptionPolicyPersistence.Read(db, weddingId, ct);
        var newGuest = guest is null;

        {
            var requiredNames = input.People - (newGuest ? 1 : 0);
            if ((input.Names?.Count ?? 0) != requiredNames ||
                newGuest && !PlanningText.Valid(input.RecipientName, 150, required: true) ||
                input.Names?.Any(n => !PlanningText.Valid(n, 150, required: true)) == true)
                throw Rule("ARRIVAL_NAMES_REQUIRED", "Nhập đủ họ tên từng người trước khi check-in chính thức.");
        }
        string? checkInMethod = CheckInMethod.Normal;
        string? originalRsvpStatus = null;
        if (newGuest)
        {
            if (settings?.AllowWalkIns != true)
                throw Rule("WALK_INS_DISABLED", "This wedding does not accept uninvited walk-in guests.");

            // Prevent a walk-in from creating a second profile for an invited recipient or named participant.
            // The wedding row is locked above, so concurrent walk-in requests for the same name are checked serially.
            // Someone who declined and still comes is a walk-in, so that person (not the whole invitation) is skipped.
            var candidateName = NormalizeGuestName(input.RecipientName);
            var invited = (await db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null).ToListAsync(ct))
                .Select(x => new { x.Id, x.RecipientName }).ToList();
            var people = (await (from participant in db.Set<Guest>().AsNoTracking()
                                 join invitedGuest in db.Set<ReceptionInvitation>().AsNoTracking() on participant.ReceptionInvitationId equals invitedGuest.Id
                                 where invitedGuest.WeddingId == weddingId && invitedGuest.ArchivedAt == null && participant.ArchivedAt == null
                                 select new { invitedGuest.Id, participant.FullName, Declined = participant.AttendanceStatus == "DECLINED" })
                .ToListAsync(ct)).Where(p => NormalizeGuestName(p.FullName) == candidateName).ToArray();
            var declinedIn = people.Where(p => p.Declined).Select(p => p.Id).ToHashSet();
            var sameName = people.Any(p => !p.Declined) ||
                invited.Any(x => !declinedIn.Contains(x.Id) && NormalizeGuestName(x.RecipientName) == candidateName);
            if (sameName && !input.ConfirmDifferentPerson)
                throw Rule("WALK_IN_DUPLICATE_GUEST", "A guest with this name already exists. Search for their invitation instead of creating a walk-in.");
        }
        else
        {
            var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.ReceptionInvitationId == guest!.Id, ct);
            originalRsvpStatus = CheckInStatusRules.ResolveCompanionOriginalRsvpStatus(rsvp?.Status);
            if (rsvp?.Status == RsvpResponse.Declined)
                throw Rule("RSVP_DECLINED", "This guest declined the invitation. Companions cannot be added to bypass that response.");
            var pending = rsvp is null || rsvp.Status is RsvpResponse.Maybe or "PENDING";
            if (pending && (settings?.RsvpCheckInPolicy ?? ReceptionRsvpPolicy.CheckInRequired) == ReceptionRsvpPolicy.CheckInRequired)
                throw Rule("RSVP_CONFIRMATION_REQUIRED", "This wedding requires an RSVP response before adding companions.");
            if (pending) checkInMethod = CheckInMethod.CounterVerified;
        }

        // The arrivals ledger has already decided whether the hall has room for this group; the rules below are for
        // people added before the reception starts, who still use invited places and the plan.
        var capacity = await ReceptionGuestPersistence.CapacityAsync(db, weddingId, ct);
        var occupied = (int)await ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct);
        var overCapacity = !receivingArrival && capacity is { } max && occupied + input.People > max;
        if (overCapacity)
            throw Rule("CAPACITY_EXCEEDED", $"Sức chứa của tiệc chỉ còn {Math.Max(0, capacity!.Value - occupied)} chỗ.");

        var position = guest is null ? 0 : await db.Set<Guest>().Where(p => p.ReceptionInvitationId == guest.Id).MaxAsync(p => (int?)p.InvitationOrder, ct) ?? 0;
        var previousExpected = guest?.NamedGuestCount ?? 0;
        if (previousExpected + input.People > 500) throw Rule("PARTY_SIZE_LIMIT", "Too many people on one invitation.");
        if (!receivingArrival)
            await GuestCapacity.Require(db, weddingId, input.People, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.Guests, input.People, ct);
        var batch = new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        if (guest is null)
        {
            guest = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = weddingId,
                PartyName = PlanningText.Clean(input.RecipientName),
                InvitationToken = InvitationToken.Generate()
            };
            db.Add(guest);
        }
        else
        {
            await db.Entry(guest).Collection(x => x.Members).LoadAsync(ct);
            guest.Version++;
        }
        var names = newGuest ? new[] { PlanningText.Clean(input.RecipientName) }.Concat(input.Names ?? []).ToArray() : (input.Names ?? []).ToArray();
        var walkInSide = newGuest ? (string.IsNullOrEmpty(input.Side) ? "UNSPECIFIED" : input.Side) : guest.Side;
        var walkInGroup = newGuest ? GuestGroupKind.OTHER : (guest.Group ?? GuestGroupKind.OTHER);
        var walkInHonorific = newGuest ? (string.IsNullOrWhiteSpace(input.Honorific) ? null : PlanningText.Clean(input.Honorific)) : null;
        var hadPriorRealCheckIn = await db.Set<GuestCheckIn>().AsNoTracking()
            .AnyAsync(c => c.WeddingId == weddingId && c.ExceptionReason != DemoMarkers.CheckIn, ct);
        var now = clock.GetUtcNow();
        var guestIds = new List<Guid>(input.People);
        for (var i = 0; i < input.People; i++)
        {
            position++;
            var person = new Guest
            {
                Id = Guid.NewGuid(),
                WeddingId = weddingId,
                ReceptionInvitationId = guest.Id,
                Origin = GuestOrigin.WalkIn,
                FullName = PlanningText.Clean(names[i]),
                Honorific = i == 0 ? walkInHonorific : null,
                Side = walkInSide,
                Group = walkInGroup,
                Note = newGuest && i == 0 ? "Khách vãng lai, thêm tại quầy lễ tân." : null,
                InvitationOrder = position,
                AttendanceStatus = Attending
            };
            db.Add(person); // also puts the person into guest.Members
            var checkInKey = person.Id;
            guestIds.Add(checkInKey);
            db.Add(new GuestCheckIn { Id = Guid.NewGuid(), WeddingId = weddingId, GuestId = person.Id,
                CheckedInAt = now, CheckedInBy = actor,
                Kind = newGuest ? CheckInKind.WalkIn : CheckInKind.InvitedCompanion, CheckInMethod = checkInMethod, OriginalRsvpStatus = originalRsvpStatus });
        }
        await ReceptionPolicyPersistence.Lock(db, weddingId, ct);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guest.Id, newGuest ? "GUEST_WALK_IN" : "INVITED_COMPANIONS_ADDED", actor, JsonSerializer.Serialize(new
        {
            receptionInvitationId = guest.Id, newGuest, people = input.People, guestIds, capacity, occupiedBefore = occupied, overCapacity,
            checkInMethod, originalRsvpStatus, confirmedDifferentPerson = input.ConfirmDifferentPerson
        }, AuditJson)));
        var outcome = new WalkInOutcome(guest.Id, guest.RecipientName, guest.Honorific, guestIds, newGuest, overCapacity);
        batch.ResultJson = JsonSerializer.Serialize(outcome);
        await db.SaveChangesAsync(ct);
        if (!receivingArrival)
        {
            var walkInOver = await OverCapacityAsync(weddingId, ct);
            await EmitCheckInNotificationsAsync(weddingId, guest.Id, guestIds, walkInOver, !hadPriorRealCheckIn, isExceptionArrival: false, ct);
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return outcome;
    }

    private async Task EmitCheckInNotificationsAsync(
        Guid weddingId,
        Guid receptionInvitationId,
        IReadOnlyList<Guid> checkedInGuestIds,
        int overCapacityBy,
        bool isFirstCheckIn,
        bool isExceptionArrival,
        CancellationToken ct)
    {
        if (checkedInGuestIds.Count == 0) return;
        var info = await db.Set<ReceptionInvitation>().AsNoTracking()
            .Include(g => g.Members)
            .SingleOrDefaultAsync(g => g.Id == receptionInvitationId && g.WeddingId == weddingId, ct);
        if (info is null) return;
        var displayName = string.IsNullOrWhiteSpace(info.Honorific)
            ? info.RecipientName
            : $"{info.Honorific.Trim()} {info.RecipientName}";
        var guestGroup = info.Group ?? GuestGroupKind.OTHER;
        string? receptionName = null;
        if (db.CurrentReceptionId is { } rid)
        {
            receptionName = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.Id == rid && r.WeddingId == weddingId)
                .Select(r => r.Name)
                .SingleOrDefaultAsync(ct);
        }
        var seated = await (from a in db.Set<SeatAssignment>().AsNoTracking()
                            join t in db.Set<SeatingTable>().AsNoTracking() on a.TableId equals t.Id
                            where checkedInGuestIds.Contains(a.GuestId)
                            select new { a.GuestId, t.Name }).ToListAsync(ct);
        var seatedSet = seated.Select(x => x.GuestId).ToHashSet();
        // A reception that does not arrange tables has no chair to look for.
        var unseated = await db.Set<SeatingTable>().AnyAsync(t => t.WeddingId == weddingId, ct)
            ? checkedInGuestIds.Where(id => !seatedSet.Contains(id)).ToArray() : [];
        var tableName = seated.Select(x => x.Name).Distinct(StringComparer.Ordinal).FirstOrDefault();

        var expectedGuestCount = await (from p in db.Set<Guest>().AsNoTracking()
                                    join i in db.Set<ReceptionInvitation>().AsNoTracking() on p.ReceptionInvitationId equals (Guid?)i.Id
                                    where i.WeddingId == weddingId && i.ArchivedAt == null && p.ArchivedAt == null
                                          && p.AttendanceStatus != "DECLINED"
                                    select p.Id).CountAsync(ct);
        var officialArrived = await db.Set<GuestCheckIn>().AsNoTracking()
            .CountAsync(c => c.WeddingId == weddingId && c.ExceptionReason != DemoMarkers.CheckIn, ct);
        var arrivalOnlyAdmitted = await db.Set<ReceptionArrivalRecord>().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.DeletedAt == null
                && a.Status == ReceptionArrivalRecord.ExceptionEntry)
            .SumAsync(a => (int?)a.PeopleCount, ct) ?? 0;
        var currentArrived = officialArrived + arrivalOnlyAdmitted;
        var previousArrived = Math.Max(0, currentArrived - checkedInGuestIds.Count);

        var alerts = ReceptionNotifications.ForCheckIn(new CheckInNotificationContext(
            db.CurrentReceptionId, receptionName, receptionInvitationId, displayName, checkedInGuestIds.Count,
            guestGroup, isFirstCheckIn, unseated, tableName, overCapacityBy,
            previousArrived, currentArrived, expectedGuestCount, isExceptionArrival));
        foreach (var (type, data) in alerts)
        {
            IReadOnlyCollection<WeddingPermission> coHostPerms = type switch
            {
                NotificationTypes.CheckInNoSeat => [WeddingPermission.SEATING_EDIT],
                NotificationTypes.CapacityExceeded or NotificationTypes.ExceptionArrival => [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
                NotificationTypes.VipGuestArrived => [WeddingPermission.CHECKIN_MANAGE],
                _ => [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_VIEW]
            };
            await notifier.ReceptionAsync(weddingId, type, data, coHostPerms, excludeActorId: null, ct);
        }
    }

    private async Task EmitDuplicateQrAlertAsync(Guid weddingId, Guid receptionInvitationId, TimeSpan elapsed, CancellationToken ct)
    {
        if (elapsed < ReceptionNotifications.DuplicateQrAlertCooldown) return;
        var info = await db.Set<ReceptionInvitation>().AsNoTracking()
            .Include(g => g.Members)
            .SingleOrDefaultAsync(g => g.Id == receptionInvitationId && g.WeddingId == weddingId, ct);
        if (info is null) return;
        var displayName = string.IsNullOrWhiteSpace(info.Honorific)
            ? info.RecipientName
            : $"{info.Honorific.Trim()} {info.RecipientName}";
        string? receptionName = null;
        if (db.CurrentReceptionId is { } rid)
        {
            receptionName = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.Id == rid && r.WeddingId == weddingId)
                .Select(r => r.Name)
                .SingleOrDefaultAsync(ct);
        }
        var alert = ReceptionNotifications.ForDuplicateQrAlert(db.CurrentReceptionId, receptionName, receptionInvitationId, displayName, elapsed);
        if (alert is not { } item) return;
        await notifier.ReceptionAsync(weddingId, item.Type, item.Data, [WeddingPermission.CHECKIN_MANAGE], excludeActorId: null, ct);
    }

    // Same lock order as check-in, so a person cannot be checked in and released at the same time.
    public async Task<bool> ReleaseSeatsAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        if (!await db.ReceptionHasStartedAsync(weddingId, ct))
            throw Rule("RECEPTION_NOT_RECEIVING", "Hãy bắt đầu đón khách trước khi thực hiện thao tác.");
        if (!await db.Set<ReceptionInvitation>().AnyAsync(g => g.Id == receptionInvitationId && g.WeddingId == weddingId && g.ArchivedAt == null, ct))
            throw Missing("GUEST_NOT_FOUND");
        var people = await db.Set<Guest>().Where(p => p.WeddingId == weddingId && p.ReceptionInvitationId == receptionInvitationId &&
            p.ArchivedAt == null && guestIds.Contains(p.Id)).ToListAsync(ct);
        if (people.Count != guestIds.Count) throw Rule("PLACE_NOT_IN_INVITATION", "Some places do not belong to this invitation.");
        if (await db.Set<GuestCheckIn>().AnyAsync(c => guestIds.Contains(c.GuestId), ct))
            throw Rule("PLACE_ALREADY_CHECKED_IN", "Có người trong nhóm vừa được check-in. Tải lại rồi chọn lại.");
        var absent = people.Where(p => p.SeatReleasedAt is null).ToList();
        if (absent.Count == 0) return false;
        var hadPriorRealCheckIn = await db.Set<GuestCheckIn>().AsNoTracking()
            .AnyAsync(c => c.WeddingId == weddingId && c.ExceptionReason != DemoMarkers.CheckIn, ct);
        var now = clock.GetUtcNow();
        var ids = absent.Select(p => p.Id).ToArray();
        var seats = await db.Set<SeatAssignment>().Where(a => ids.Contains(a.GuestId)).ToListAsync(ct);
        foreach (var person in absent)
        {
            person.SeatReleasedAt = now;
            person.Version++;
            var seat = seats.SingleOrDefault(a => a.GuestId == person.Id);
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", person.Id, "GUEST_SEAT_RELEASED", actor,
                JsonSerializer.Serialize(new { receptionInvitationId, guestId = person.Id, tableId = seat?.TableId, seat?.SeatNumber }, AuditJson)));
        }
        if (seats.Count > 0)
        {
            db.RemoveRange(seats);
            var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(p => p.WeddingId == weddingId, ct);
            if (plan is not null) plan.Version++;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // A walk-in person who did not really come stops attending, so they no longer use the wedding capacity;
    // RSVP answers of invited places stay as they were.
    public async Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid guestId, Guid actor, string reason, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var checkIn = await db.Set<GuestCheckIn>().AsNoTracking().Where(x => x.WeddingId == weddingId &&
                x.GuestId == guestId)
            .Select(x => new { InvitationId = x.Guest.ReceptionInvitationId, x.GuestId }).SingleOrDefaultAsync(ct);
        if (checkIn is null) return null;
        var receptionInvitationId = checkIn.InvitationId;
        var guest = await db.Set<ReceptionInvitation>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={receptionInvitationId} AND \"WeddingId\"={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (db.CurrentReceptionId.HasValue && db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Collection(x => x.Members).LoadAsync(ct);
        var row = await db.Set<GuestCheckIn>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.guest_check_ins WHERE \"GuestId\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (row is null) return null;
        db.Remove(row);
        var hadPriorRealCheckIn = await db.Set<GuestCheckIn>().AsNoTracking()
            .AnyAsync(c => c.WeddingId == weddingId && c.ExceptionReason != DemoMarkers.CheckIn, ct);
        var now = clock.GetUtcNow();
        if (row.Kind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion)
        {
            var person = await db.Set<Guest>().SingleAsync(p => p.Id == row.GuestId && p.ReceptionInvitationId == guest.Id, ct);
            person.ArchivedAt = now; person.AttendanceStatus = "DECLINED"; person.Version++;
            var assigned = await db.Set<SeatAssignment>().SingleOrDefaultAsync(a => a.GuestId == person.Id, ct);
            if (assigned is not null)
            {
                db.Remove(assigned);
                var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(p => p.WeddingId == weddingId, ct);
                if (plan is not null) plan.Version++;
            }
            guest.Version++;
            if (row.Kind == CheckInKind.WalkIn && !await db.Set<Guest>().AnyAsync(p => p.ReceptionInvitationId == guest.Id && p.Id != person.Id && p.ArchivedAt == null, ct))
            {
                guest.ArchivedAt = now;
                if (guest.InvitationToken is { } token)
                    db.Add(new InviteMe.Domain.Weddings.RevokedInvitationToken { TokenDigest = PublicTokenPersistence.Digest(token), SourceReceptionId = db.CurrentReceptionId ?? Guid.Empty, RevokedAt = now });
                guest.InvitationToken = null;
                guest.ArchivedAt = now;
            }
        }
        // Keep ReceptionArrivalRecord synchronized when voiding check-ins created via the arrival ledger.
        var linkedArrivals = await db.Set<ReceptionArrivalRecord>()
            .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status == ReceptionArrivalRecord.Official)
            .ToListAsync(ct);
        foreach (var arrival in linkedArrivals.Where(a => a.OfficialGuestIds.Contains(guestId)))
        {
            var remainingIds = arrival.OfficialGuestIds.Where(id => id != guestId).ToArray();
            var anyStillCheckedIn = remainingIds.Length > 0 && await db.Set<GuestCheckIn>().AsNoTracking()
                .AnyAsync(c => c.WeddingId == weddingId && remainingIds.Contains(c.GuestId), ct);
            if (!anyStillCheckedIn)
            {
                arrival.Status = ReceptionArrivalRecord.NotAdmitted;
                arrival.TableId = null;
                arrival.SeatNumbers = [];
                var voidNote = $"Đã hủy check-in: {reason}";
                var combined = string.IsNullOrWhiteSpace(arrival.Note) ? voidNote : $"{arrival.Note} | {voidNote}";
                arrival.Note = combined.Length > 500 ? combined[..500] : combined;
                arrival.DecidedBy = actor;
                arrival.DecidedAt = now;
                arrival.Version++;
                db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_arrivals", arrival.Id, "ARRIVAL_VOIDED_BY_CHECKIN", actor,
                    JsonSerializer.Serialize(new { arrivalId = arrival.Id, voidedGuestId = guestId, reason }, AuditJson)));
            }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guest_check_ins", guestId, "GUEST_CHECK_IN_VOIDED", actor, JsonSerializer.Serialize(new
        {
            receptionInvitationId = guest.Id, guestId, kind = row.Kind, row.CheckInMethod,
            row.OriginalRsvpStatus, row.CheckedInAt, row.CheckedInBy, row.ExceptionReason, reason
        }, AuditJson)));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(guest.Id, now);
    }
}
