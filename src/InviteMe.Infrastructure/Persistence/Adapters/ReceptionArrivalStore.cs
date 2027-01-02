using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Seating;
using InviteMe.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class ReceptionArrivalStore(InviteMeDbContext db, TimeProvider clock, IReceptionStore reception,
    IWeddingPermissionService permissions, WeddingNotifier notifier) : IReceptionArrivalStore
{
    private IQueryable<ReceptionArrivalRecord> Active(Guid weddingId) => db.Set<ReceptionArrivalRecord>()
        .Where(x => x.WeddingId == weddingId && x.DeletedAt == null);
    private IQueryable<GuestCheckIn> Official(Guid weddingId) =>
        from c in db.Set<GuestCheckIn>()
        join p in db.Set<Guest>() on c.GuestId equals p.Id
        join g in db.Set<ReceptionInvitation>() on p.ReceptionInvitationId equals g.Id
        where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null select c;

    public async Task<ArrivalPage> ListAsync(Guid weddingId, int page, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var query = Active(weddingId).AsNoTracking();
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.ArrivedAt).ThenBy(x => x.Id).Skip((page - 1) * 20).Take(20).ToListAsync(ct);
        var officialIds = await Official(weddingId).Select(c => c.GuestId).ToHashSetAsync(ct);
        var summary = await query.GroupBy(x => 1).Select(g => new
        {
            Recorded = g.Sum(x => x.PeopleCount),
            Waiting = g.Sum(x => x.Status == ReceptionArrivalRecord.Waiting ? x.PeopleCount : 0),
            NotAdmitted = g.Sum(x => x.Status == ReceptionArrivalRecord.NotAdmitted ? x.PeopleCount : 0),
            Exceptions = g.Sum(x => x.Status == ReceptionArrivalRecord.ExceptionEntry ? x.PeopleCount : 0)
        }).SingleOrDefaultAsync(ct);
        var allTables = await db.Set<SeatingTable>().AsNoTracking().Where(t => t.WeddingId == weddingId)
            .OrderBy(t => t.Name).Select(t => new { t.Id, t.Name, t.Capacity, t.ReserveOpenedAt, t.IsReserve, t.Side, t.IsExtraEmergency, t.EmergencyReserveReason }).ToArrayAsync(ct);
        var tables = allTables.Where(t => t.IsReserve).ToArray();
        var mainTableRows = allTables.Where(t => !t.IsReserve).ToArray();
        var allTableIds = allTables.Select(t => t.Id).ToArray();
        var occupied = await query.Where(a => a.Status != ReceptionArrivalRecord.Official && a.TableId.HasValue && allTableIds.Contains(a.TableId.Value))
            .GroupBy(a => a.TableId!.Value).Select(g => new { Id = g.Key, Count = g.Sum(a => a.PeopleCount) })
            .ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var officialSeats = await db.Set<SeatAssignment>().AsNoTracking().Where(a => allTableIds.Contains(a.TableId))
            .GroupBy(a => a.TableId).ToDictionaryAsync(g => g.Key, g => g.Count(), ct);
        var receiving = await db.ReceptionHasStartedAsync(weddingId, ct)
            && await db.Set<WeddingReception>().AnyAsync(r => r.WeddingId == weddingId && r.Id == db.CurrentReceptionId && r.Status == WeddingReceptionStatus.ACTIVE, ct);
        var hall = await ReceptionGuestPersistence.HallUsageAsync(db, weddingId, ct);
        // Official people may have been moved on the seating plan since, so their table is read from there.
        var rowPeople = rows.SelectMany(r => r.OfficialGuestIds).ToArray();
        var seats = await db.Set<SeatAssignment>().AsNoTracking().Where(a => rowPeople.Contains(a.GuestId)).ToListAsync(ct);
        var people = from person in db.Set<Guest>().AsNoTracking()
                     join invitation in db.Set<ReceptionInvitation>() on person.ReceptionInvitationId equals (Guid?)invitation.Id
                     where invitation.WeddingId == weddingId && invitation.ArchivedAt == null && person.ArchivedAt == null
                     select person;
        var checkedIn = Official(weddingId).Select(x => x.GuestId);
        var confirmed = await people.CountAsync(p => p.AttendanceStatus == "ATTENDING" && p.SeatReleasedAt == null &&
            !Official(weddingId).Any(x => x.GuestId == p.Id && (x.Kind == CheckInKind.WalkIn || x.Kind == CheckInKind.InvitedCompanion)), ct);
        var unanswered = await people.CountAsync(p => (p.AttendanceStatus == "PENDING" || p.AttendanceStatus == "MAYBE") &&
            p.SeatReleasedAt == null && !checkedIn.Contains(p.Id), ct);
        var declinedSeated = await people.CountAsync(p => p.AttendanceStatus == "DECLINED" && !checkedIn.Contains(p.Id) &&
            db.Set<SeatAssignment>().Any(a => a.GuestId == p.Id), ct);
        var declinedByTable = await (from a in db.Set<SeatAssignment>().AsNoTracking()
                                     join p in people on a.GuestId equals p.Id
                                     where allTableIds.Contains(a.TableId) && p.AttendanceStatus == "DECLINED" && !checkedIn.Contains(p.Id)
                                     group a by a.TableId into g
                                     select new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var rowTableIds = rows.Where(r => r.TableId.HasValue).Select(r => r.TableId!.Value)
            .Concat(seats.Select(s => s.TableId))
            .ToHashSet();
        var mainTables = mainTableRows
            .Select(t => new ArrivalMainTable(
                t.Id, t.Name, t.Capacity,
                occupied.GetValueOrDefault(t.Id) + officialSeats.GetValueOrDefault(t.Id),
                t.Side,
                declinedByTable.GetValueOrDefault(t.Id)))
            .Where(t => t.Occupied < t.Capacity || t.DeclinedSeated > 0 || rowTableIds.Contains(t.Id))
            .OrderByDescending(t => (t.Capacity - t.Occupied) + t.DeclinedSeated)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();
        var pendingRequests = await db.Set<RsvpChangeRequest>().CountAsync(r => r.Status == RsvpChangeRequest.Pending &&
            db.Set<ReceptionInvitation>().Any(g => g.Id == r.ReceptionInvitationId && g.WeddingId == weddingId && g.ArchivedAt == null), ct);
        await tx.CommitAsync(ct);
        ArrivalDto Listed(ReceptionArrivalRecord r)
        {
            var dto = Dto(r, officialIds.Count(id => r.OfficialGuestIds.Contains(id)));
            if (r.Status != ReceptionArrivalRecord.Official) return dto;
            var own = seats.Where(a => r.OfficialGuestIds.Contains(a.GuestId)).ToArray();
            return own.Select(a => a.TableId).Distinct().Count() == 1
                ? dto with { TableId = own[0].TableId, SeatNumbers = own.Select(a => a.SeatNumber).Order().ToArray() }
                : dto with { TableId = null, SeatNumbers = own.Select(a => a.SeatNumber).Order().ToArray() };
        }
        return new(rows.Select(Listed).ToArray(), total, page,
            new(summary?.Recorded ?? 0, summary?.Waiting ?? 0, summary?.NotAdmitted ?? 0, summary?.Exceptions ?? 0,
                officialIds.Count, officialIds.Count + (summary?.Exceptions ?? 0)),
            tables.Select(t => new ArrivalReserveTable(t.Id, t.Name, t.Capacity, occupied.GetValueOrDefault(t.Id) + officialSeats.GetValueOrDefault(t.Id), t.ReserveOpenedAt.HasValue, t.IsExtraEmergency, t.EmergencyReserveReason)).ToArray(), receiving,
            hall.Max - hall.Kept, confirmed, hall.Kept - confirmed, unanswered, pendingRequests, declinedSeated, mainTables);
    }

    public async Task<ArrivalDto> RecordAsync(Guid weddingId, RecordArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var prior = await db.Set<ReceptionArrivalRecord>().SingleOrDefaultAsync(x => x.Id == input.Id, ct);
        if (prior is not null)
        {
            if (prior.WeddingId != weddingId || prior.DeletedAt != null || prior.GuestName != PlanningText.Clean(input.GuestName)
                || prior.PeopleCount != input.PeopleCount || prior.LinkedReceptionInvitationId != input.LinkedReceptionInvitationId
                || !prior.MemberNames.SequenceEqual(input.MemberNames ?? []))
                throw Conflict("ARRIVAL_ID_REUSED");
            return await Dto(prior, ct);
        }
        if (await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AnyAsync(x => x.Id == input.Id, ct)) throw Conflict("ARRIVAL_ID_REUSED");
        await Guest(weddingId, input.LinkedReceptionInvitationId, ct);
        var record = new ReceptionArrivalRecord { Id = input.Id, WeddingId = weddingId, ReceptionId = db.CurrentReceptionId,
            GuestName = PlanningText.Clean(input.GuestName), PeopleCount = input.PeopleCount,
            ArrivedAt = clock.GetUtcNow(), RecordedBy = actor, Note = input.Note?.Trim(), LinkedReceptionInvitationId = input.LinkedReceptionInvitationId,
            MemberNames = input.MemberNames?.ToArray() ?? [] };
        db.Add(record); Audit(record, actor, "ARRIVAL_RECORDED");
        var receptionName = await CurrentReceptionNameAsync(weddingId, ct);
        var guestLabel = string.IsNullOrWhiteSpace(record.GuestName) ? "Khách tại quầy" : record.GuestName;
        var wasDeclined = input.LinkedReceptionInvitationId is { } linkedId &&
            await db.Set<RsvpResponse>().AsNoTracking().AnyAsync(r => r.ReceptionInvitationId == linkedId && r.Status == RsvpResponse.Declined, ct);
        if (wasDeclined)
        {
            var exceptionAlert = ReceptionNotifications.ForExceptionArrival(
                db.CurrentReceptionId, receptionName, record.Id, input.LinkedReceptionInvitationId, guestLabel, record.PeopleCount);
            await notifier.ReceptionAsync(
                weddingId, exceptionAlert.Type, exceptionAlert.Data,
                [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
                excludeActorId: actor, ct);
        }
        else
        {
            var pending = ReceptionNotifications.ForArrivalPending(
                db.CurrentReceptionId, receptionName, record.Id, guestLabel, record.PeopleCount);
            await notifier.ReceptionAsync(
                weddingId, pending.Type, pending.Data,
                [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.WALK_IN_MANAGE],
                excludeActorId: actor, ct);
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(record, 0);
    }

    public async Task<ArrivalDto> ChangeAsync(Guid weddingId, Guid id, ChangeArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct); Version(row, input.ExpectedVersion);
        if (row.Status == ReceptionArrivalRecord.Official || input.Status is not (ReceptionArrivalRecord.Waiting or ReceptionArrivalRecord.NotAdmitted or ReceptionArrivalRecord.ExceptionEntry))
            throw Rule("ARRIVAL_INVALID_TRANSITION", "Bản ghi đã tiếp nhận không được sửa bằng sổ đến quầy. Hãy dùng chức năng hủy check-in nếu ghi sai.");
        if (input.Status == ReceptionArrivalRecord.ExceptionEntry || row.Status == ReceptionArrivalRecord.ExceptionEntry)
        {
            if (wedding.OwnerUserId != actor) throw new ApplicationProblemException(ProblemKind.Forbidden, "ARRIVAL_OWNER_REQUIRED", "Chỉ chủ tiệc được xác nhận hoặc sửa ngoại lệ đã vào ngoài hạn mức.");
            if (input.Status != ReceptionArrivalRecord.ExceptionEntry) throw Rule("ARRIVAL_INVALID_TRANSITION", "Hủy bản ghi ngoại lệ sai trước khi ghi nhận lại, không chuyển thẳng thành check-in.");
        }
        if (row.MemberNames.Length > 0 && input.PeopleCount is { } people && people != row.MemberNames.Length)
            throw Rule("ARRIVAL_INVALID_INPUT", "Số người được tính theo danh sách tên đã ghi nhận.");
        if (input.Status == ReceptionArrivalRecord.ExceptionEntry)
        {
            var hall = await ReceptionGuestPersistence.HallUsageAsync(db, weddingId, ct);
            var alreadyInside = row.Status == ReceptionArrivalRecord.ExceptionEntry ? row.PeopleCount : 0;
            var added = (input.PeopleCount ?? row.PeopleCount) - alreadyInside;
            if (added > 0 && hall.Entered + added > hall.Max) throw HallFull();
        }
        var enteringException = input.Status == ReceptionArrivalRecord.ExceptionEntry && row.Status != ReceptionArrivalRecord.ExceptionEntry;
        row.GuestName = input.GuestName is null ? row.GuestName : PlanningText.Clean(input.GuestName);
        if (input.GuestName is not null && row.MemberNames.Length > 0)
            row.MemberNames = [row.GuestName, .. row.MemberNames.Skip(1)];
        row.PeopleCount = input.PeopleCount ?? row.PeopleCount;
        row.Status = input.Status; row.Note = input.Reason!.Trim(); row.DecidedBy = actor; row.DecidedAt = clock.GetUtcNow(); row.Version++;
        Audit(row, actor, "ARRIVAL_STATUS_CHANGED");
        if (enteringException)
        {
            var receptionName = await CurrentReceptionNameAsync(weddingId, ct);
            var exAlert = ReceptionNotifications.ForExceptionArrival(
                db.CurrentReceptionId, receptionName, row.Id, row.LinkedReceptionInvitationId,
                string.IsNullOrWhiteSpace(row.GuestName) ? "Khách ngoại lệ" : row.GuestName, row.PeopleCount);
            await notifier.ReceptionAsync(
                weddingId, exAlert.Type, exAlert.Data,
                [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
                excludeActorId: actor, ct);
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await Dto(row, ct);
    }

    public async Task<ArrivalDto> AdmitAsync(Guid weddingId, Guid id, AdmitArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct);
        if (row.Status == ReceptionArrivalRecord.Official)
        {
            if (input.ExistingGuestId is { } target && target != row.LinkedReceptionInvitationId) throw Conflict("ARRIVAL_ALREADY_ADMITTED");
            return await Dto(row, ct);
        }
        Version(row, input.ExpectedVersion);
        if (row.Status != ReceptionArrivalRecord.Waiting)
            throw Rule("ARRIVAL_NOT_WAITING", "Chỉ lượt đang chờ mới được tiếp nhận chính thức.");
        // People with a place on an invitation may arrive early; adding new people is for the reception itself.
        if (!input.UseExistingPlaces) await RequireReceiving(weddingId, ct);
        var guestId = input.ExistingGuestId ?? row.LinkedReceptionInvitationId;
        await Guest(weddingId, guestId, ct);
        // An invitation that said no stays as it is: whoever still comes is an independent walk-in.
        if (!input.UseExistingPlaces && guestId is { } linked &&
            await db.Set<RsvpResponse>().AnyAsync(r => r.ReceptionInvitationId == linked && r.Status == RsvpResponse.Declined, ct))
            guestId = null;
        string? overrideReason = null;
        Guid[] places;
        if (input.UseExistingPlaces)
        {
            if (guestId is null) throw Rule("ARRIVAL_GUEST_REQUIRED", "Chọn lời mời hiện có trước khi check-in.");
            places = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == guestId && p.ArchivedAt == null && !db.Set<GuestCheckIn>().Any(c => c.GuestId == p.Id))
                .OrderBy(p => p.AttendanceStatus == "ATTENDING" ? 0 : p.AttendanceStatus == "MAYBE" ? 1 : p.AttendanceStatus == "PENDING" ? 2 : 3)
                .ThenBy(p => p.InvitationOrder)
                .Select(p => p.Id).Take(row.PeopleCount).ToArrayAsync(ct);
            if (places.Length != row.PeopleCount) throw Rule("ARRIVAL_NOT_ENOUGH_PLACES", "Lời mời không còn đủ khách chưa check-in. Chỉ chọn số người thực sự đến hoặc dùng tiếp nhận người đi kèm phát sinh.");
            await reception.CheckInAsync(weddingId, guestId.Value, places, actor, input.CapacityOverrideReason, ct);
        }
        else
        {
            await permissions.RequireAsync(weddingId, guestId is null ? WeddingPermission.WALK_IN_MANAGE : WeddingPermission.CHECKIN_MANAGE, ct);
            var entered = input.MemberNames ?? (row.MemberNames.Length > 0
                ? row.MemberNames
                : [row.GuestName, .. Enumerable.Repeat("", row.PeopleCount - 1)]);
            if (entered.Count != row.PeopleCount)
                throw Rule("ARRIVAL_NAMES_REQUIRED", "Số tên phải khớp với số người, người nào chưa rõ tên thì để trống.");
            var names = await NameEveryone(row, entered, ct);
            overrideReason = await RequireRoom(weddingId, row.PeopleCount, input.CapacityOverrideReason, ct);
            var outcome = await reception.AdmitNamedArrivalAsync(weddingId, row.Id,
                new AddWalkIn(guestId, guestId is null ? names[0] : null, row.PeopleCount,
                    Names: guestId is null ? names[1..] : names, ConfirmDifferentPerson: input.ConfirmDifferentPerson), actor, ct);
            row.GuestName = names[0];
            row.MemberNames = names;
            guestId = outcome.ReceptionInvitationId; places = outcome.GuestIds.ToArray();
        }
        row.LinkedReceptionInvitationId = guestId; row.OfficialGuestIds = places; row.Status = ReceptionArrivalRecord.Official;
        row.DecidedBy = actor; row.DecidedAt = clock.GetUtcNow(); row.Version++;
        Audit(row, actor, "ARRIVAL_ADMITTED", overrideReason);
        if (row.TableId is null && !input.UseExistingPlaces && guestId is { } admittedGuestId && places.Length > 0
            && await db.Set<SeatingTable>().AnyAsync(t => t.WeddingId == weddingId, ct))
        {
            var receptionName = await CurrentReceptionNameAsync(weddingId, ct);
            await notifier.ReceptionAsync(
                weddingId, NotificationTypes.CheckInNoSeat,
                new ReceptionNotificationData(db.CurrentReceptionId, receptionName, admittedGuestId, row.GuestName, places.Length, GuestIds: places),
                [WeddingPermission.SEATING_EDIT], excludeActorId: null, ct);
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await Dto(row, ct);
    }

    public async Task<ArrivalDto> AssignTableAsync(Guid weddingId, Guid id, AssignArrivalTable input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        await RequireReceiving(weddingId, ct);
        var row = await Row(weddingId, id, ct);
        if (row.Status != ReceptionArrivalRecord.Official)
            throw Rule("ARRIVAL_NOT_ADMITTED", "Chỉ bố trí bàn cho khách vãng lai đã tiếp nhận chính thức.");
        // Official people are guests with their own seat; only the ones the counter added are seated from here.
        var people = await Official(weddingId).Where(c => row.OfficialGuestIds.Contains(c.GuestId) &&
                (c.Kind == CheckInKind.WalkIn || c.Kind == CheckInKind.InvitedCompanion)).Select(c => c.GuestId).ToArrayAsync(ct);
        if (people.Length == 0) throw Rule("ARRIVAL_NOT_ADMITTED", "Nhóm này không còn ai đang check-in để bố trí bàn.");
        var current = await db.Set<SeatAssignment>().Where(a => people.Contains(a.GuestId)).ToListAsync(ct);
        if (current.Count == people.Length && current.All(a => a.TableId == input.TableId))
            return await Dto(row, ct);
        Version(row, input.ExpectedVersion);
        var table = await db.Set<SeatingTable>().SingleOrDefaultAsync(t => t.Id == input.TableId && t.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "TABLE_NOT_FOUND", "Không tìm thấy bàn trong tiệc này.");
        if (table.IsReserve && table.ReserveOpenedAt is null) throw Rule("RESERVE_TABLE_CLOSED", "Bàn dự phòng chưa mở.");
        var assignedRows = await db.Set<SeatAssignment>().Where(a => a.TableId == table.Id && !people.Contains(a.GuestId)).ToListAsync(ct);
        var occupied = assignedRows.Select(a => a.SeatNumber).ToHashSet();
        var needed = people.Length;
        var available = Enumerable.Range(1, table.Capacity).Where(n => !occupied.Contains(n)).Take(needed).ToArray();
        if (available.Length < needed && input.ReleaseDeclinedSeats && !table.IsReserve)
        {
            var shortfall = needed - available.Length;
            var checkedInSet = await Official(weddingId).Select(c => c.GuestId).ToHashSetAsync(ct);
            var candidateGuestIds = assignedRows.Select(a => a.GuestId).Where(pid => !checkedInSet.Contains(pid)).ToArray();
            var declinedGuestIds = candidateGuestIds.Length == 0
                ? []
                : await db.Set<Guest>().AsNoTracking()
                    .Where(p => p.WeddingId == weddingId && p.ArchivedAt == null && p.AttendanceStatus == RsvpResponse.Declined && candidateGuestIds.Contains(p.Id))
                    .Select(p => p.Id)
                    .ToHashSetAsync(ct);
            var toRelease = assignedRows
                .Where(a => declinedGuestIds.Contains(a.GuestId))
                .OrderBy(a => a.SeatNumber)
                .Take(shortfall)
                .ToArray();
            if (available.Length + toRelease.Length < needed)
                throw Rule("TABLE_FULL", "Bàn không đủ chỗ cho cả nhóm.");
            if (toRelease.Length > 0)
            {
                db.RemoveRange(toRelease);
                await db.SaveChangesAsync(ct);
                foreach (var rel in toRelease)
                {
                    occupied.Remove(rel.SeatNumber);
                    db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seat_assignments", rel.GuestId, "DECLINED_SEAT_RELEASED_FOR_WALKIN", actor,
                        metadata: JsonSerializer.Serialize(new { tableId = table.Id, seatNumber = rel.SeatNumber, arrivalId = row.Id })));
                }
                available = Enumerable.Range(1, table.Capacity).Where(n => !occupied.Contains(n)).Take(needed).ToArray();
            }
        }
        if (available.Length != needed) throw Rule("TABLE_FULL", "Bàn không đủ chỗ cho cả nhóm.");
        // Delete first: a chair may be taken again by the same group.
        db.RemoveRange(current);
        await db.SaveChangesAsync(ct);
        db.AddRange(people.Select((person, index) => new SeatAssignment
        { GuestId = person, TableId = table.Id, SeatNumber = available[index] }));
        row.TableId = table.Id;
        row.SeatNumbers = available;
        row.Version++;
        Audit(row, actor, "ARRIVAL_TABLE_ASSIGNED");
        await AdvanceSeating(weddingId, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await Dto(row, ct);
    }

    public async Task OpenTableAsync(Guid weddingId, Guid tableId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        await RequireReceiving(weddingId, ct);
        var table = await FindReserveTable(weddingId, tableId, ct);
        if (table.ReserveOpenedAt.HasValue) return;
        table.ReserveOpenedAt = clock.GetUtcNow();
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", tableId, "RESERVE_TABLE_OPENED", actor));
        await AdvanceSeating(weddingId, ct);
        var receptionName = await CurrentReceptionNameAsync(weddingId, ct);
        var actorName = await db.Users.AsNoTracking().Where(u => u.Id == actor).Select(u => u.FullName).SingleOrDefaultAsync(ct);
        var opened = ReceptionNotifications.ForReserveTableOpened(
            db.CurrentReceptionId, receptionName, table.Id, table.Name, table.Capacity, actorName);
        await notifier.ReceptionAsync(
            weddingId, opened.Type, opened.Data,
            [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
            excludeActorId: actor, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<string?> CurrentReceptionNameAsync(Guid weddingId, CancellationToken ct) =>
        db.CurrentReceptionId is { } rid
            ? await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.Id == rid && r.WeddingId == weddingId)
                .Select(r => r.Name)
                .SingleOrDefaultAsync(ct)
            : null;

    // Every person is a guest with a seat, so people whose name was not asked get one the desk can recognise:
    // named people come first and the others are numbered under them, or under the number of the group.
    private async Task<string[]> NameEveryone(ReceptionArrivalRecord row, IReadOnlyList<string> entered, CancellationToken ct)
    {
        var known = entered.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        if (known.Length == entered.Count) return known;
        var group = known.FirstOrDefault() ?? await NumberedName(row, ct);
        if (known.Length == 0) known = [group];
        var prefix = group.Length > 130 ? group[..130] : group;
        return [.. known, .. Enumerable.Range(known.Length + 1, entered.Count - known.Length).Select(n => $"{prefix} - người {n}")];
    }
    // A name the desk gave out itself must not be questioned as a duplicate, so numbers already on the list are skipped.
    private async Task<string> NumberedName(ReceptionArrivalRecord row, CancellationToken ct)
    {
        var invitations = db.Set<ReceptionInvitation>().AsNoTracking().Where(g => g.WeddingId == row.WeddingId && g.ArchivedAt == null);
        var names = (await invitations.Include(g => g.Members).ToListAsync(ct)).Select(g => g.RecipientName).ToList();
        names.AddRange(await (from person in db.Set<Guest>().AsNoTracking()
                              join invitation in invitations on person.ReceptionInvitationId equals (Guid?)invitation.Id
                              where person.ArchivedAt == null
                              select person.FullName).ToListAsync(ct));
        var taken = names.Select(ReceptionStore.NormalizeGuestName).ToHashSet();
        var number = await db.Set<ReceptionArrivalRecord>()
            .CountAsync(a => a.WeddingId == row.WeddingId && a.ReceptionId == row.ReceptionId && a.ArrivedAt <= row.ArrivedAt, ct);
        while (taken.Contains(ReceptionStore.NormalizeGuestName($"Khách vãng lai {number}"))) number++;
        return $"Khách vãng lai {number}";
    }
    // Same two steps as checking in unanswered guests: a full hall is final, places kept for confirmed guests who
    // have not arrived may be given away with a reason. Returns the reason when it was needed.
    private async Task<string?> RequireRoom(Guid weddingId, int people, string? reason, CancellationToken ct)
    {
        var (max, entered, kept) = await ReceptionGuestPersistence.HallUsageAsync(db, weddingId, ct);
        if (max is not { } limit || kept + people <= limit) return null;
        if (entered + people > limit) throw HallFull();
        if (!string.IsNullOrWhiteSpace(reason)) return reason.Trim();
        throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_COMMITTED_EXCEEDED",
            $"Tiệc còn {Math.Max(0, limit - kept)} chỗ cho khách vãng lai, phần còn lại giữ cho khách đã xác nhận.")
        {
            Extensions = new Dictionary<string, object?>
            {
                ["maxCapacity"] = limit, ["arrived"] = entered, ["committed"] = kept, ["requested"] = people, ["canOverride"] = true
            }
        };
    }
    private static ApplicationProblemException HallFull() => Rule("CAPACITY_EXCEEDED", "Tiệc không còn đủ sức chứa để tiếp nhận nhóm này.");

    private async Task RequireReceiving(Guid weddingId, CancellationToken ct)
    {
        if (!await db.ReceptionHasStartedAsync(weddingId, ct))
            throw Rule("RECEPTION_NOT_RECEIVING", "Hãy bắt đầu đón khách trước khi thực hiện thao tác.");
    }

    private async Task<SeatingTable> FindReserveTable(Guid weddingId, Guid tableId, CancellationToken ct) =>
        await db.Set<SeatingTable>().SingleOrDefaultAsync(t => t.Id == tableId && t.WeddingId == weddingId && t.IsReserve, ct)
        ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RESERVE_TABLE_NOT_FOUND", "Không tìm thấy bàn dự phòng trong tiệc này.");

    private async Task AdvanceSeating(Guid weddingId, CancellationToken ct)
    {
        var plan = await db.Set<SeatingPlan>().SingleAsync(p => p.WeddingId == weddingId, ct);
        plan.Version++;
    }

    public async Task DeleteAsync(Guid weddingId, Guid id, int version, string reason, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct); Version(row, version);
        if (row.Status == ReceptionArrivalRecord.Official && await Official(weddingId).AnyAsync(c => row.OfficialGuestIds.Contains(c.GuestId), ct))
            throw Rule("ARRIVAL_ALREADY_OFFICIAL", "Bản ghi đã tiếp nhận chính thức. Hãy hủy check-in trước khi xóa bản ghi đón tiếp.");
        if (row.Status == ReceptionArrivalRecord.ExceptionEntry && wedding.OwnerUserId != actor)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ARRIVAL_OWNER_REQUIRED", "Chỉ chủ tiệc được hủy ngoại lệ đã xác nhận.");
        if (row.TableId.HasValue)
        {
            row.TableId = null;
            row.SeatNumbers = [];
            await AdvanceSeating(weddingId, ct);
        }
        row.DeletedAt = clock.GetUtcNow(); row.Version++;
        Audit(row, actor, "ARRIVAL_VOIDED", reason); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }

    private async Task<Wedding> LockWedding(Guid id, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={id} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding not found.");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await db.RequireActiveReceptionAsync(id, ct);
        return wedding;
    }
    private async Task<ReceptionArrivalRecord> Row(Guid weddingId, Guid id, CancellationToken ct) =>
        await Active(weddingId).SingleOrDefaultAsync(x => x.Id == id, ct)
        ?? throw new ApplicationProblemException(ProblemKind.NotFound, "ARRIVAL_NOT_FOUND", "Bản ghi không tồn tại trong tiệc này.");
    private async Task Guest(Guid weddingId, Guid? id, CancellationToken ct)
    {
        if (id is not null && !await db.Set<ReceptionInvitation>().AnyAsync(g => g.WeddingId == weddingId && g.Id == id && g.ArchivedAt == null, ct))
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest not found in this reception.");
    }
    private static void Version(ReceptionArrivalRecord row, int version)
    { if (row.Version != version) throw Conflict("ARRIVAL_CONCURRENCY_CONFLICT"); }
    private static ApplicationProblemException Conflict(string code) => new(ProblemKind.Conflict, code, "Bản ghi đã thay đổi. Tải lại trước khi xử lý.");
    private static ApplicationProblemException Rule(string code, string message) => new(ProblemKind.BusinessRule, code, message);
    private void Audit(ReceptionArrivalRecord row, Guid actor, string action, string? reason = null) =>
        db.AuditLogs.Add(AuditLog.ForEntity(row.WeddingId, "reception_arrival_records", row.Id, action, actor,
            metadata: JsonSerializer.Serialize(new { row.GuestName, row.Status, row.PeopleCount, row.LinkedReceptionInvitationId, row.TableId, row.SeatNumbers, row.DecidedAt, reason = reason ?? row.Note })));
    private async Task<ArrivalDto> Dto(ReceptionArrivalRecord row, CancellationToken ct) =>
        Dto(row, await Official(row.WeddingId).CountAsync(c => row.OfficialGuestIds.Contains(c.GuestId), ct));
    private static ArrivalDto Dto(ReceptionArrivalRecord row, int count) => new(row.Id, row.GuestName, row.PeopleCount,
        row.ArrivedAt, row.Status, row.RecordedBy, row.Note, row.LinkedReceptionInvitationId, count, row.Version, row.DecidedBy, row.DecidedAt, row.TableId, row.SeatNumbers, row.MemberNames);
}
