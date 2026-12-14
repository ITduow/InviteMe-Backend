using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Infrastructure.Authentication;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class ReceptionStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IReceptionStore
{
    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);
    private const string Attending = "ATTENDING";

    private static string NormalizeGuestName(string? value)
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

    public Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>
        (from g in db.Set<ReceptionInvitation>().AsNoTracking()
         join wg in db.Set<Party>().AsNoTracking() on g.PartyId equals wg.Id
         join w in db.Weddings on g.WeddingId equals w.Id
         join owner in db.Users on w.OwnerUserId equals owner.Id
         where g.Id == guestId && g.WeddingId == weddingId && g.ArchivedAt == null && owner.Status == "ACTIVE" && (w.Status == "DRAFT" || w.Status == "PUBLISHED")
         select new ReceptionGuest(g.Id, wg.RecipientName, wg.Honorific)).SingleOrDefaultAsync(ct);

    // One wedding's guests are a few hundred rows; the handler matches names without accents in memory.
    public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct)
        => await CandidatesScopedAsync(weddingId, ct, null);

    public async Task<IReadOnlyList<ReceptionCandidate>> CandidatesScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
        var guestQuery = db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (scopeIds is not null) guestQuery = guestQuery.Where(x => scopeIds.Contains(x.Party!.Group));
        var guests = await guestQuery
            .Select(x => new { x.Id, x.Party!.RecipientName, x.Party.Honorific, x.Party.Side, x.Party.Phone }).ToListAsync(ct);
        var people = (await (from p in db.Set<InvitationSlot>().AsNoTracking()
                             join g in db.Set<ReceptionInvitation>() on p.InvitationId equals g.Id
                             where g.WeddingId == weddingId && (scopeIds == null || scopeIds.Contains(g.Party!.Group))
                             select new { p.InvitationId, FullName = (p.Guest == null ? p.DisplayLabel : p.Guest.FullName) }).ToListAsync(ct)).ToLookup(x => x.InvitationId, x => x.FullName);
        var places = (await (from place in db.Set<InvitationSlot>().AsNoTracking()
                             join g in db.Set<ReceptionInvitation>() on place.InvitationId equals g.Id
                             where g.WeddingId == weddingId && (scopeIds == null || scopeIds.Contains(g.Party!.Group))
                             join assignment in db.Set<SeatAssignment>() on place.Id equals assignment.PlaceId into assignments
                             from assignment in assignments.DefaultIfEmpty()
                             join table in db.Set<SeatingTable>() on assignment.TableId equals table.Id into tables
                             from table in tables.DefaultIfEmpty()
                             select new
                             {
                                 place.InvitationId, Table = table == null ? null : table.Name,
                                 CheckedIn = db.Set<GuestCheckIn>().Any(c => c.PlaceId == place.Id)
                             }).ToListAsync(ct)).ToLookup(x => x.InvitationId);
        return guests.Select(g => new ReceptionCandidate(g.Id, g.RecipientName, g.Honorific, g.Side, g.Phone, people[g.Id].ToList(),
            places[g.Id].Count(), places[g.Id].Count(x => x.CheckedIn),
            places[g.Id].Where(x => x.Table is not null).Select(x => x.Table!).Distinct().Order(StringComparer.Ordinal).ToList())).ToList();
    }

    // ON CONFLICT keeps the first check-in of a place when two counters confirm it at once; only new rows get an audit entry.
    public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid guestId, IReadOnlyList<Guid> placeIds, Guid actor,
        CancellationToken ct) => CheckInAsync(weddingId, guestId, placeIds, actor, null, ct);

    public async Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid guestId, IReadOnlyList<Guid> placeIds, Guid actor,
        string? capacityOverrideReason, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockWedding(db, weddingId, ct);
        _ = await db.Set<ReceptionInvitation>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not in this wedding.");
        var settings = await ReceptionPolicyPersistence.Read(db, weddingId, ct);
        var policy = settings.RsvpCheckInPolicy;
        var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guestId, ct);
        var answered = rsvp is not null && rsvp.Status is RsvpResponse.Attending or RsvpResponse.Declined;
        var requestedIds = placeIds.Distinct().ToArray();
        var currentPlaces = await (from place in db.Set<InvitationSlot>()
                                   where place.InvitationId == guestId && requestedIds.Contains(place.Id)
                                   join participant in db.Set<InvitationSlot>() on place.ParticipantId equals (Guid?)participant.Id into participants
                                   from participant in participants.DefaultIfEmpty()
                                   select new
                                   {
                                       place.Id, place.ParticipantId,
                                       Attending = participant != null && participant.AttendanceStatus == Attending,
                                       Declined = participant != null && participant.AttendanceStatus == "DECLINED",
                                       Undecided = participant != null && (participant.AttendanceStatus == "PENDING" || participant.AttendanceStatus == "MAYBE"),
                                       AlreadyRealCheckedIn = db.Set<GuestCheckIn>().Any(x => x.PlaceId == place.Id && x.ExceptionReason != DemoMarkers.CheckIn),
                                       HasDemoCheckIn = db.Set<GuestCheckIn>().Any(x => x.PlaceId == place.Id && x.ExceptionReason == DemoMarkers.CheckIn)
                                   }).ToListAsync(ct);
        if (currentPlaces.Count != placeIds.Count || requestedIds.Length != placeIds.Count)
            throw Rule("PLACE_NOT_IN_INVITATION", "Some places do not belong to this invitation.");
        var toCheckIn = new List<(Guid Id, Guid? ParticipantId, string Status, bool HasDemoCheckIn)>();
        foreach (var place in currentPlaces)
        {
            if (place.AlreadyRealCheckedIn) continue;
            var status = RsvpPlaceStatus.Of(answered && !place.Undecided, place.Attending, place.Declined);
            if (status == RsvpPlaceStatus.Unused)
                throw Rule(rsvp?.Status == RsvpResponse.Declined ? "RSVP_DECLINED" : "RSVP_PLACE_NOT_ATTENDING",
                    rsvp?.Status == RsvpResponse.Declined
                        ? "This guest declined the invitation and cannot be checked in."
                        : "This invited place is not attending and cannot be checked in.");
            if (status == RsvpPlaceStatus.Pending && policy == WeddingRsvpSettings.CheckInRequired)
                throw Rule("RSVP_CONFIRMATION_REQUIRED", "This wedding requires an RSVP response before check-in.");
            toCheckIn.Add((place.Id, place.ParticipantId, status, place.HasDemoCheckIn));
        }
        // Unanswered / MAYBE places arriving under OPTIONAL were not yet counted in ATTENDING capacity:
        // - Hard-block when physically arrived people already fill MaxCapacity.
        // - Soft-block (require capacityOverrideReason) when committed RSVPs fill MaxCapacity but physical seats remain.
        if (toCheckIn.Count > 0 && await db.ReceptionHasStartedAsync(weddingId, ct))
        {
            var maxEntered = await ReceptionGuestPersistence.CapacityAsync(db, weddingId, ct);
            var alreadyEntered = await ReceptionGuestPersistence.ArrivedCountAsync(db, weddingId, ct);
            var arrivals = await db.Set<ReceptionArrivalRecord>().Where(a => a.WeddingId == weddingId && a.DeletedAt == null && (a.Status == ReceptionArrivalRecord.WalkInAdmitted || a.Status == ReceptionArrivalRecord.ExceptionEntry)).SumAsync(a => a.PeopleCount, ct);
            if (maxEntered is { } limit && alreadyEntered + arrivals + toCheckIn.Count(x => !x.HasDemoCheckIn) > limit)
                throw Rule("CAPACITY_EXCEEDED", "Tiệc đã đủ người theo sức chứa.");
        }
        var pendingNew = toCheckIn.Count(x => x.Status == RsvpPlaceStatus.Pending && !x.HasDemoCheckIn);
        string? usedCapacityOverride = null;
        if (pendingNew > 0)
        {
            var capacity = await ReceptionGuestPersistence.CapacityAsync(db, weddingId, ct);
            if (capacity is { } max)
            {
                var arrived = await ReceptionGuestPersistence.ArrivedCountAsync(db, weddingId, ct);
                var committed = await ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct);
                if (arrived + pendingNew > max)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_EXCEEDED",
                        $"Venue capacity is full ({arrived}/{max} arrived). Cannot check in {pendingNew} more unconfirmed guest(s).")
                    {
                        Extensions = new Dictionary<string, object?>
                        {
                            ["maxCapacity"] = max,
                            ["arrived"] = arrived,
                            ["committed"] = committed,
                            ["requested"] = pendingNew,
                            ["canOverride"] = false
                        }
                    };
                if (committed + pendingNew > max)
                {
                    var cleaned = string.IsNullOrWhiteSpace(capacityOverrideReason) ? null : PlanningText.Clean(capacityOverrideReason);
                    if (cleaned is null)
                        throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_COMMITTED_EXCEEDED",
                            $"Committed RSVPs have reached venue capacity ({committed}/{max}), though {max - arrived} physical seat(s) are currently unoccupied. Provide a capacity override reason to proceed.")
                        {
                            Extensions = new Dictionary<string, object?>
                            {
                                ["maxCapacity"] = max,
                                ["arrived"] = arrived,
                                ["committed"] = committed,
                                ["requested"] = pendingNew,
                                ["canOverride"] = true
                            }
                        };
                    usedCapacityOverride = cleaned;
                }
            }
        }
        var now = clock.GetUtcNow();
        var inserted = new List<Guid>();
        foreach (var place in toCheckIn)
        {
            var method = place.Status == RsvpPlaceStatus.Pending
                ? CheckInMethod.CounterVerified
                : CheckInMethod.Normal;
            var rawRsvpStatus = rsvp?.Status ?? "NOT_RESPONDED";
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.guest_check_ins
                    ("Id", "WeddingId", "GuestId", "PlaceId", "ParticipantId", "CheckedInAt", "CheckedInBy", "ExceptionReason", "Kind", "CheckInMethod", "OriginalRsvpStatus", reception_id)
                VALUES
                    ({Guid.NewGuid()}, {weddingId}, {guestId}, {place.Id}, {place.ParticipantId}, {now}, {actor}, NULL,
                     {CheckInKind.Invited}, {method}, {rawRsvpStatus}, {db.CurrentReceptionId})
                ON CONFLICT ("PlaceId") DO UPDATE SET
                    "ParticipantId" = EXCLUDED."ParticipantId",
                    "CheckedInAt" = EXCLUDED."CheckedInAt",
                    "CheckedInBy" = EXCLUDED."CheckedInBy",
                    "ExceptionReason" = NULL,
                    "Kind" = EXCLUDED."Kind",
                    "CheckInMethod" = EXCLUDED."CheckInMethod",
                    "OriginalRsvpStatus" = EXCLUDED."OriginalRsvpStatus",
                    reception_id = EXCLUDED.reception_id
                WHERE inviteme.guest_check_ins."ExceptionReason" = {DemoMarkers.CheckIn}
                """, ct);
            if (rows == 0) continue;
            inserted.Add(place.Id);
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guest_check_ins", place.Id, "GUEST_CHECKED_IN", actor, null,
                JsonSerializer.Serialize(new
                {
                    guestId, placeId = place.Id, participantId = place.ParticipantId, placeStatus = place.Status,
                    checkInMethod = method, originalRsvpStatus = rawRsvpStatus,
                    capacityOverrideReason = place.Status == RsvpPlaceStatus.Pending ? usedCapacityOverride : null
                }, AuditJson)));
        }
        if (inserted.Count > 0) await ReceptionPolicyPersistence.Lock(db, weddingId, ct);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return inserted;
    }

    public Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsAsync(Guid weddingId, CancellationToken ct) => PlaceStatsScopedAsync(weddingId, ct, null);

    public async Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
        var rows = await (from place in db.Set<InvitationSlot>().AsNoTracking()
                          join g in db.Set<ReceptionInvitation>() on place.InvitationId equals g.Id
                          join wg in db.Set<Party>() on g.PartyId equals wg.Id
                          // archived invitations are no longer expected (same rule as RSVP capacity)
                          where g.WeddingId == weddingId && g.ArchivedAt == null && (scopeIds == null || scopeIds.Contains(wg.Group))
                          join person in db.Set<InvitationSlot>() on place.ParticipantId equals (Guid?)person.Id into people
                          from person in people.DefaultIfEmpty()
                          select new
                          {
                              wg.Side,
                              RsvpStatus = db.Set<RsvpResponse>().Where(r => r.GuestId == g.Id).Select(r => r.Status).FirstOrDefault(),
                              Attending = person != null && person.AttendanceStatus == Attending,
                              Declined = person != null && person.AttendanceStatus == "DECLINED",
                              Undecided = person != null && (person.AttendanceStatus == "PENDING" || person.AttendanceStatus == "MAYBE"),
                              CheckIn = db.Set<GuestCheckIn>().Where(c => c.PlaceId == place.Id)
                                  .Select(c => new { c.Kind, c.CheckInMethod, c.OriginalRsvpStatus, c.ExceptionReason }).FirstOrDefault(),
                              Assigned = db.Set<SeatAssignment>().Any(a => a.PlaceId == place.Id)
                          }).ToListAsync(ct);
        return rows.Select(x => new CheckInPlaceStats(x.Side,
            RsvpPlaceStatus.Of(x.RsvpStatus is RsvpResponse.Attending or RsvpResponse.Declined && !x.Undecided, x.Attending, x.Declined), x.CheckIn is not null,
            x.CheckIn?.Kind == CheckInKind.WalkIn, x.CheckIn?.Kind, x.CheckIn?.CheckInMethod,
            x.CheckIn?.OriginalRsvpStatus, x.Assigned,
            x.CheckIn?.ExceptionReason is not null && x.CheckIn.ExceptionReason != DemoMarkers.CheckIn)).ToList();
    }

    public async Task<ArrivalOnlyCheckInStats> ArrivalOnlyStatsAsync(Guid weddingId, CancellationToken ct) =>
        await db.Set<ReceptionArrivalRecord>().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status == ReceptionArrivalRecord.WalkInAdmitted)
            .GroupBy(_ => 1)
            .Select(rows => new ArrivalOnlyCheckInStats(
                rows.Sum(a => a.PeopleCount),
                rows.Sum(a => a.PeopleCount - a.SeatNumbers.Length)))
            .SingleOrDefaultAsync(ct) ?? new ArrivalOnlyCheckInStats(0, 0);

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
                .Select(r => new { r.Type, r.VenueName, r.Timezone })
                .SingleOrDefaultAsync(ct);
            receptionLabel = reception is null ? null : reception.Type switch
            {
                InviteMe.Domain.Weddings.WeddingReceptionType.GROOM => "Nhà trai",
                InviteMe.Domain.Weddings.WeddingReceptionType.BRIDE => "Nhà gái",
                InviteMe.Domain.Weddings.WeddingReceptionType.JOINT => "Tiệc chung",
                _ => reception.Type.ToString()
            };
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

        var guestRows = await db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && (scopeIds == null || scopeIds.Contains(g.Party!.Group)))
            .OrderBy(g => g.Party!.RecipientName).ThenBy(g => g.Id)
            .Select(g => new { g.Id, g.Party!.RecipientName, g.Party.Honorific, g.Party.Side, Group = (GuestGroupKind?)g.Party.Group, ExpectedPeople = g.Slots.Count(s => s.ArchivedAt == null) })
            .ToListAsync(ct);

        var guestIds = guestRows.Select(g => g.Id).ToArray();
        var rsvps = await db.Set<RsvpResponse>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && guestIds.Contains(r.GuestId))
            .ToDictionaryAsync(r => r.GuestId, ct);

        var placeAssignments = await (from place in db.Set<InvitationSlot>().AsNoTracking()
                                      join g in db.Set<ReceptionInvitation>().AsNoTracking() on place.InvitationId equals g.Id
                                      where g.WeddingId == weddingId && g.ArchivedAt == null && (scopeIds == null || scopeIds.Contains(g.Party!.Group))
                                      join assignment in db.Set<SeatAssignment>().AsNoTracking() on place.Id equals assignment.PlaceId into assignments
                                      from assignment in assignments.DefaultIfEmpty()
                                      join table in db.Set<SeatingTable>().AsNoTracking() on assignment.TableId equals table.Id into tables
                                      from table in tables.DefaultIfEmpty()
                                      select new
                                      {
                                          place.Id,
                                          place.InvitationId,
                                          TableName = table == null ? null : table.Name,
                                          SeatNumber = assignment == null ? (int?)null : assignment.SeatNumber
                                      }).ToListAsync(ct);

        var seatByPlace = placeAssignments.ToDictionary(x => x.Id, x => (x.TableName, x.SeatNumber));
        var tablesByGuest = placeAssignments.Where(x => x.TableName != null)
            .GroupBy(x => x.InvitationId)
            .ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Select(t => t.TableName!).Distinct().Order(StringComparer.Ordinal).ToList());

        var checkInRows = await (from c in db.Set<GuestCheckIn>().AsNoTracking()
                                 join g in db.Set<ReceptionInvitation>().AsNoTracking() on c.GuestId equals g.Id
                                 where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null
                                       && (scopeIds == null || scopeIds.Contains(g.Party!.Group))
                                 join p in db.Set<InvitationSlot>().AsNoTracking() on (c.ParticipantId ?? c.PlaceId) equals p.Id into people
                                 from p in people.DefaultIfEmpty()
                                 join staff in db.Users.AsNoTracking() on c.CheckedInBy equals staff.Id into staffs
                                 from staff in staffs.DefaultIfEmpty()
                                 orderby c.CheckedInAt, c.Id
                                 select new
                                 {
                                     c.GuestId,
                                     c.PlaceId,
                                     GuestName = g.Party!.Honorific != null && g.Party!.Honorific != "" ? g.Party!.Honorific + " " + g.Party!.RecipientName : g.Party!.RecipientName,
                                     ParticipantName = p == null ? null : (p.Guest != null ? p.Guest.FullName : (!string.IsNullOrWhiteSpace(p.DisplayLabel) ? p.DisplayLabel : $"Suất #{p.Position}")),
                                     c.Kind,
                                     c.CheckInMethod,
                                     c.CheckedInAt,
                                     StaffName = staff == null ? null : (string.IsNullOrWhiteSpace(staff.FullName) ? staff.Email : staff.FullName),
                                     c.OriginalRsvpStatus,
                                     c.ExceptionReason
                                 }).ToListAsync(ct);

        var checkInsByGuest = checkInRows.GroupBy(x => x.GuestId).ToDictionary(x => x.Key, x => x.Count());
        var addedCompanionsByGuest = checkInRows.Where(x => x.Kind == CheckInKind.InvitedCompanion)
            .GroupBy(x => x.GuestId).ToDictionary(x => x.Key, x => x.Count());
        var walkInGuestIds = checkInRows.Where(x => x.Kind == CheckInKind.WalkIn).Select(x => x.GuestId).ToHashSet();

        var guests = guestRows.Select(g =>
        {
            rsvps.TryGetValue(g.Id, out var rsvp);
            var invitedExpected = Math.Max(0, g.ExpectedPeople - addedCompanionsByGuest.GetValueOrDefault(g.Id, 0));
            return new CheckInExportGuestRow(
                g.Id,
                g.RecipientName,
                g.Honorific,
                g.Side,
                g.Group,
                invitedExpected,
                rsvp?.Status,
                rsvp?.ConfirmedPartySize ?? 0,
                checkInsByGuest.GetValueOrDefault(g.Id, 0),
                tablesByGuest.GetValueOrDefault(g.Id, []),
                walkInGuestIds.Contains(g.Id) && rsvp is null);
        }).ToList();

        var checkIns = checkInRows.Select(c =>
        {
            seatByPlace.TryGetValue(c.PlaceId, out var seat);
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
            arrivalQuery = arrivalQuery.Where(a => a.LinkedGuestId != null && guestIds.Contains(a.LinkedGuestId.Value));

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

    public Task<Guid?> FindGuestIdByPlaceAsync(Guid weddingId, Guid placeId, CancellationToken ct) =>
        (from place in db.Set<InvitationSlot>().AsNoTracking()
         join guest in db.Set<ReceptionInvitation>().AsNoTracking() on place.InvitationId equals guest.Id
         where guest.WeddingId == weddingId && place.Id == placeId && db.Set<GuestCheckIn>().Any(x => x.PlaceId == placeId)
         select (Guid?)guest.Id).SingleOrDefaultAsync(ct);

    // Lock order as RsvpStore: wedding row, then the planning guest row. The key is stored as a planning import batch, which
    // also owns a new walk-in guest (every planning guest belongs to a batch), so a retried request replays its first outcome.
    // Capacity follows RsvpStore: ATTENDING people of active invitations consume it; walk-in people are added as ATTENDING.
    // An archived invitation takes no more people, like check-in by guest id.
    public async Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("WALK_IN:" + JsonSerializer.Serialize(input))));
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockWedding(db, weddingId, ct);
        await db.RequirePreparationAsync(weddingId, ct);
        var prior = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || db.Entry(prior).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
                throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "Idempotency-Key was used for another request.");
            return JsonSerializer.Deserialize<WalkInOutcome>(prior.ResultJson)! with { Replayed = true };
        }
        ReceptionInvitation? guest = null;
        if (input.GuestId is { } guestId)
            guest = await db.Set<ReceptionInvitation>()
                .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
                .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not in this wedding.");

        var settings = await ReceptionPolicyPersistence.Read(db, weddingId, ct);
        var newGuest = guest is null;
        string? checkInMethod = CheckInMethod.Normal;
        string? originalRsvpStatus = null;
        if (newGuest)
        {
            if (settings?.AllowWalkIns != true)
                throw Rule("WALK_INS_DISABLED", "This wedding does not accept uninvited walk-in guests.");

            // Prevent a walk-in from creating a second profile for an invited recipient or named participant.
            // The wedding row is locked above, so concurrent walk-in requests for the same name are checked serially.
            var candidateName = NormalizeGuestName(input.RecipientName);
            var existingNames = await db.Set<ReceptionInvitation>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null)
                .Select(x => x.Party!.RecipientName)
                .Concat(from participant in db.Set<InvitationSlot>().AsNoTracking()
                        join invitedGuest in db.Set<ReceptionInvitation>().AsNoTracking() on participant.InvitationId equals invitedGuest.Id
                        where invitedGuest.WeddingId == weddingId && invitedGuest.ArchivedAt == null
                        select (participant.Guest == null ? participant.DisplayLabel : participant.Guest.FullName))
                .ToListAsync(ct);
            if (existingNames.Any(name => NormalizeGuestName(name) == candidateName))
                throw Rule("WALK_IN_DUPLICATE_GUEST", "A guest with this name already exists. Search for their invitation instead of creating a walk-in.");
        }
        else
        {
            var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest!.Id, ct);
            originalRsvpStatus = rsvp?.Status ?? "NOT_RESPONDED";
            if (rsvp?.Status == RsvpResponse.Declined)
                throw Rule("RSVP_DECLINED", "This guest declined the invitation. Companions cannot be added to bypass that response.");
            var pending = rsvp is null || rsvp.Status is RsvpResponse.Maybe or "PENDING";
            if (pending && (settings?.RsvpCheckInPolicy ?? WeddingRsvpSettings.CheckInRequired) == WeddingRsvpSettings.CheckInRequired)
                throw Rule("RSVP_CONFIRMATION_REQUIRED", "This wedding requires an RSVP response before adding companions.");
            if (pending) checkInMethod = CheckInMethod.CounterVerified;
        }

        var capacity = await ReceptionGuestPersistence.CapacityAsync(db, weddingId, ct);
        var occupied = (int)await ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct);
        var overCapacity = capacity is { } max && occupied + input.People > max;
        if (overCapacity)
            throw Rule("CAPACITY_EXCEEDED", $"Wedding capacity has {Math.Max(0, capacity!.Value - occupied)} places remaining.");

        var position = guest is null ? 0 : await db.Set<InvitationSlot>().Where(x => x.InvitationId == guest.Id).Select(x => (int?)x.Position).MaxAsync(ct) ?? 0;
        var previousExpected = guest?.ExpectedPeople ?? 0;
        if (previousExpected + input.People > 500)
            throw Rule("PARTY_SIZE_LIMIT", "An invitation can reserve at most 500 slots.");
        await GuestCapacity.Require(db, weddingId, input.People, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, input.People, ct);
        var batch = new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        var people = new List<InvitationSlot>();
        if (guest is null)
        {
            var wg = new Party
            {
                Id = Guid.NewGuid(), WeddingId = weddingId, RecipientName = PlanningText.Clean(input.RecipientName),
                Honorific = string.IsNullOrWhiteSpace(input.Honorific) ? null : PlanningText.Clean(input.Honorific),
                Side = string.IsNullOrEmpty(input.Side) ? "UNSPECIFIED" : input.Side,
                Note = "Khách vãng lai, thêm tại quầy lễ tân.",
                InvitationToken = InvitationToken.Generate()
            };
            db.Add(wg);
            guest = new ReceptionInvitation
            {
                Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = wg.Id, Party = wg,
                InvitationToken = InvitationToken.Generate()
            };
            db.Add(guest);
            people.Add(new InvitationSlot { Id = Guid.NewGuid(), InvitationId = guest.Id, PartyId = wg.Id, FullName = wg.RecipientName, AttendanceStatus = Attending });
        }
        else
        {
            await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
            guest.Version++;
        }
        var names = input.Names ?? [];
        for (var i = 0; people.Count < input.People; i++)
            people.Add(new InvitationSlot
            {
                Id = Guid.NewGuid(), InvitationId = guest.Id, Role = "COMPANION", AttendanceStatus = Attending,
                FullName = i < names.Count ? PlanningText.Clean(names[i]) : $"Người đi cùng {position + people.Count + 1}"
            });
        var now = clock.GetUtcNow();
        var placeIds = new List<Guid>();
        for (var i = 0; i < people.Count; i++)
        {
            var slot = people[i]; slot.Position = ++position;
            slot.Register(newGuest && i == 0 ? "PRIMARY" : "COMPANION");
            if (newGuest && i == 0 || i - (newGuest ? 1 : 0) < names.Count)
            {
                var person = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = guest.PartyId, FullName = slot.FullName };
                db.Add(person); slot.GuestId = person.Id; slot.Guest = person;
                if (newGuest && i == 0) guest.Party!.LeaderGuestId = person.Id;
            }
            slot.WeddingId = weddingId; slot.PartyId = guest.PartyId;
            guest.Slots.Add(slot); db.Add(slot); placeIds.Add(slot.Id);
            db.Add(new GuestCheckIn
            {
                Id = Guid.NewGuid(), WeddingId = weddingId, GuestId = guest.Id, PlaceId = slot.Id, ParticipantId = slot.Id, CheckedInAt = now,
                CheckedInBy = actor, Kind = newGuest ? CheckInKind.WalkIn : CheckInKind.InvitedCompanion,
                CheckInMethod = checkInMethod, OriginalRsvpStatus = originalRsvpStatus
            });
        }
        await ReceptionPolicyPersistence.Lock(db, weddingId, ct);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guest.Id, newGuest ? "GUEST_WALK_IN" : "INVITED_COMPANIONS_ADDED", actor, null, JsonSerializer.Serialize(new
        {
            guestId = guest.Id, newGuest, people = input.People, placeIds, capacity, occupiedBefore = occupied, overCapacity,
            checkInMethod, originalRsvpStatus
        }, AuditJson)));
        var outcome = new WalkInOutcome(guest.Id, guest.Party!.RecipientName, guest.Party.Honorific, placeIds, newGuest, overCapacity);
        batch.ResultJson = JsonSerializer.Serialize(outcome);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return outcome;
    }

    // A walk-in person who did not really come stops attending, so they no longer use the wedding capacity;
    // RSVP answers of invited places stay as they were.
    public async Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid placeId, Guid actor, string reason, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guestId = await db.Set<GuestCheckIn>().AsNoTracking().Where(x => x.PlaceId == placeId && x.WeddingId == weddingId)
            .Select(x => (Guid?)x.GuestId).SingleOrDefaultAsync(ct);
        if (guestId is null) return null;
        var guest = await db.Set<ReceptionInvitation>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId.Value} AND \"WeddingId\"={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (db.CurrentReceptionId.HasValue && db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Collection(x => x.Slots).LoadAsync(ct);
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var row = await db.Set<GuestCheckIn>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.guest_check_ins WHERE \"PlaceId\"={placeId} AND \"WeddingId\"={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (row is null) return null;
        db.Remove(row);
        var now = clock.GetUtcNow();
        if (row.Kind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion)
        {
            if (row.ParticipantId is { } personId &&
                await db.Set<InvitationSlot>().SingleOrDefaultAsync(x => x.Id == personId, ct) is { } person)
                person.AttendanceStatus = "DECLINED";
            if (row.Kind == CheckInKind.InvitedCompanion || guest.ExpectedPeople > 1)
            {
                var slot = guest.Slots.SingleOrDefault(s => s.Id == placeId)
                    ?? await db.Set<InvitationSlot>().SingleAsync(s => s.Id == placeId, ct);
                var assignment = await db.Set<SeatAssignment>().SingleOrDefaultAsync(a => a.PlaceId == placeId, ct);
                if (assignment is not null)
                {
                    db.Remove(assignment);
                    var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
                    if (plan is not null) plan.Version++;
                }
                var removedMemberId = slot.GuestId;
                slot.ArchivedAt = now;
                guest.Version++;
                if (removedMemberId is { } mid && mid != guest.Party?.LeaderGuestId &&
                    !await db.Set<InvitationSlot>().IgnoreQueryFilters().AnyAsync(s =>
                        s.WeddingId == weddingId && s.PartyId == guest.PartyId && s.Id != slot.Id && s.ArchivedAt == null && s.GuestId == mid, ct))
                {
                    var addedMember = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == mid && g.PartyId == guest.PartyId && g.ArchivedAt == null, ct);
                    if (addedMember is not null) { addedMember.ArchivedAt = now; addedMember.Version++; }
                }
            }
            else if (row.Kind == CheckInKind.WalkIn)
            {
                var hasOtherCheckIns = await db.Set<GuestCheckIn>()
                    .AnyAsync(x => x.GuestId == guest.Id && x.PlaceId != placeId, ct);
                if (!hasOtherCheckIns)
                {
                    if (guest.InvitationToken is { } revokedGuestToken)
                    {
                        var digest = PublicTokenPersistence.Digest(revokedGuestToken);
                        if (!await db.Set<InviteMe.Domain.Weddings.RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                            db.Add(new InviteMe.Domain.Weddings.RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = db.CurrentReceptionId ?? Guid.Empty, RevokedAt = now });
                    }
                    guest.ArchivedAt = now;
                    guest.InvitationToken = null;
                    guest.Version++;
                    var activeSlots = guest.Slots.Where(s => s.ArchivedAt == null).ToList();
                    foreach (var s in activeSlots) s.ArchivedAt = now;
                    var placeIds = activeSlots.Select(x => x.Id).ToArray();
                    var assignments = placeIds.Length == 0 ? [] : await db.Set<SeatAssignment>().Where(x => placeIds.Contains(x.PlaceId)).ToListAsync(ct);
                    if (assignments.Count > 0)
                    {
                        db.RemoveRange(assignments);
                        var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
                        if (plan is not null) plan.Version++;
                    }
                    if (guest.Party is { ArchivedAt: null } walkInParty &&
                        !await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(x =>
                            x.WeddingId == weddingId && x.PartyId == walkInParty.Id && x.Id != guest.Id && x.ArchivedAt == null, ct))
                    {
                        if (walkInParty.InvitationToken is { } revokedPartyToken)
                        {
                            var digest = PublicTokenPersistence.Digest(revokedPartyToken);
                            if (!await db.Set<InviteMe.Domain.Weddings.RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == digest, ct))
                                db.Add(new InviteMe.Domain.Weddings.RevokedInvitationToken { TokenDigest = digest, SourceReceptionId = db.CurrentReceptionId ?? Guid.Empty, RevokedAt = now });
                        }
                        walkInParty.InvitationToken = null;
                        walkInParty.ArchivedAt = now;
                        walkInParty.UpdatedAt = now;
                        walkInParty.Version++;
                        var partyPeople = await db.Set<Guest>().Where(g => g.WeddingId == weddingId && g.PartyId == walkInParty.Id && g.ArchivedAt == null).ToListAsync(ct);
                        foreach (var p in partyPeople) { p.ArchivedAt = now; p.Version++; }
                    }
                }
            }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guest_check_ins", placeId, "GUEST_CHECK_IN_VOIDED", actor, null, JsonSerializer.Serialize(new
        {
            guestId = row.GuestId, placeId, participantId = row.ParticipantId, kind = row.Kind, row.CheckInMethod,
            row.OriginalRsvpStatus, row.CheckedInAt, row.CheckedInBy, row.ExceptionReason, reason
        }, AuditJson)));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(row.GuestId, now);
    }
}
