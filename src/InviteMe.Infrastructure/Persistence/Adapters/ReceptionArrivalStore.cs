using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class ReceptionArrivalStore(InviteMeDbContext db, TimeProvider clock, IReceptionStore reception,
    IWeddingPermissionService permissions, InviteMe.Infrastructure.Notifications.WeddingNotifier notifier) : IReceptionArrivalStore
{
    private IQueryable<ReceptionArrivalRecord> Active(Guid weddingId) => db.Set<ReceptionArrivalRecord>()
        .Where(x => x.WeddingId == weddingId && x.DeletedAt == null);
    private IQueryable<GuestCheckIn> Official(Guid weddingId) =>
        from c in db.Set<GuestCheckIn>() join g in db.Set<ReceptionInvitation>() on c.GuestId equals g.Id
        where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null select c;

    public async Task<ArrivalPage> ListAsync(Guid weddingId, int page, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var query = Active(weddingId).AsNoTracking();
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.ArrivedAt).ThenBy(x => x.Id).Skip((page - 1) * 20).Take(20).ToListAsync(ct);
        var officialIds = await Official(weddingId).Select(c => c.PlaceId).ToHashSetAsync(ct);
        var summary = await query.GroupBy(x => 1).Select(g => new
        {
            Recorded = g.Sum(x => x.PeopleCount),
            Waiting = g.Sum(x => x.Status == ReceptionArrivalRecord.Waiting ? x.PeopleCount : 0),
            NotAdmitted = g.Sum(x => x.Status == ReceptionArrivalRecord.NotAdmitted ? x.PeopleCount : 0),
            Exceptions = g.Sum(x => x.Status == ReceptionArrivalRecord.ExceptionEntry ? x.PeopleCount : 0)
        }).SingleOrDefaultAsync(ct);
        await tx.CommitAsync(ct);
        return new(rows.Select(r => Dto(r, officialIds.Count(id => r.OfficialPlaceIds.Contains(id)))).ToArray(), total, page,
            new(summary?.Recorded ?? 0, summary?.Waiting ?? 0, summary?.NotAdmitted ?? 0, summary?.Exceptions ?? 0,
                officialIds.Count, officialIds.Count + (summary?.Exceptions ?? 0)));
    }

    public async Task<ArrivalDto> RecordAsync(Guid weddingId, RecordArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var prior = await db.Set<ReceptionArrivalRecord>().SingleOrDefaultAsync(x => x.Id == input.Id, ct);
        if (prior is not null)
        {
            if (prior.WeddingId != weddingId || prior.DeletedAt != null || prior.GuestName != PlanningText.Clean(input.GuestName)
                || prior.PeopleCount != input.PeopleCount || prior.LinkedGuestId != input.LinkedGuestId)
                throw Conflict("ARRIVAL_ID_REUSED");
            return await Dto(prior, ct);
        }
        if (await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AnyAsync(x => x.Id == input.Id, ct)) throw Conflict("ARRIVAL_ID_REUSED");
        await Guest(weddingId, input.LinkedGuestId, ct);
        var record = new ReceptionArrivalRecord { Id = input.Id, WeddingId = weddingId, ReceptionId = db.CurrentReceptionId,
            GuestName = PlanningText.Clean(input.GuestName), PeopleCount = input.PeopleCount,
            ArrivedAt = clock.GetUtcNow(), RecordedBy = actor, Note = input.Note?.Trim(), LinkedGuestId = input.LinkedGuestId };
        db.Add(record); Audit(record, actor, "ARRIVAL_RECORDED");
        await notifier.ArrivalAsync(weddingId, InviteMe.Application.Features.Notifications.NotificationTypes.ArrivalPendingReview,
            new(record.Id, record.GuestName, record.PeopleCount, record.ReceptionId), actor, ct);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(record, 0);
    }

    public async Task<ArrivalDto> ChangeAsync(Guid weddingId, Guid id, ChangeArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct); Version(row, input.ExpectedVersion);
        if (row.Status == ReceptionArrivalRecord.Official || input.Status is not (ReceptionArrivalRecord.Waiting or ReceptionArrivalRecord.NotAdmitted or ReceptionArrivalRecord.ExceptionEntry))
            throw Rule("ARRIVAL_INVALID_TRANSITION", "Bản ghi đã tiế. nhận không được sửa bằng sổ đến quầy. Hãy dùng chức năng hủy check-in nếu ghi sai.");
        if (input.Status == ReceptionArrivalRecord.ExceptionEntry || row.Status == ReceptionArrivalRecord.ExceptionEntry)
        {
            if (wedding.OwnerUserId != actor) throw new ApplicationProblemException(ProblemKind.Forbidden, "ARRIVAL_OWNER_REQUIRED", "Chỉ chủ tiệc được xác nhận hoặc sửa ngoại lệ đã vào ngoài hạn mức.");
            if (input.Status != ReceptionArrivalRecord.ExceptionEntry) throw Rule("ARRIVAL_INVALID_TRANSITION", "Hủy bản ghi ngoại lệ sai trước khi ghi nhận lại, không chuyển thẳng thành check-in.");
        }
        row.GuestName = input.GuestName is null ? row.GuestName : PlanningText.Clean(input.GuestName);
        row.PeopleCount = input.PeopleCount ?? row.PeopleCount;
        row.Status = input.Status; row.Note = input.Reason!.Trim(); row.DecidedBy = actor; row.DecidedAt = clock.GetUtcNow(); row.Version++;
        Audit(row, actor, "ARRIVAL_STATUS_CHANGED"); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await Dto(row, ct);
    }

    public async Task<ArrivalDto> AdmitAsync(Guid weddingId, Guid id, AdmitArrival input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct);
        if (row.Status == ReceptionArrivalRecord.Official)
        {
            if (input.ExistingGuestId is { } target && target != row.LinkedGuestId) throw Conflict("ARRIVAL_ALREADY_ADMITTED");
            return await Dto(row, ct);
        }
        Version(row, input.ExpectedVersion);
        if (row.Status != ReceptionArrivalRecord.Waiting) throw Rule("ARRIVAL_NOT_WAITING", "Chỉ bản ghi chờ tiếp nhận được chuyển thành khách chính thức.");
        var guestId = input.ExistingGuestId ?? row.LinkedGuestId;
        await Guest(weddingId, guestId, ct);
        Guid[] places;
        if (input.UseExistingPlaces)
        {
            if (guestId is null) throw Rule("ARRIVAL_GUEST_REQUIRED", "Chọn lời mời hiện có trước khi check-in.");
            places = await db.Set<InvitationSlot>().Where(p => p.InvitationId == guestId && !db.Set<GuestCheckIn>().Any(c => c.PlaceId == p.Id))
                .OrderBy(p => p.AttendanceStatus == "ATTENDING" ? 0 : p.AttendanceStatus == "MAYBE" ? 1 : p.AttendanceStatus == "PENDING" ? 2 : 3)
                .ThenBy(p => p.Position)
                .Select(p => p.Id).Take(row.PeopleCount).ToArrayAsync(ct);
            if (places.Length != row.PeopleCount) throw Rule("ARRIVAL_NOT_ENOUGH_PLACES", "Lời mời không còn đủ suất chưa check-in. Chỉ chọn số người thực sự đến hoặc dùng tiếp nhận người đi kèm phát sinh.");
            await reception.CheckInAsync(weddingId, guestId.Value, places, actor, ct);
        }
        else
        {
            await permissions.RequireAsync(weddingId, guestId is null ? WeddingPermission.WALK_IN_MANAGE : WeddingPermission.CHECKIN_MANAGE, ct);
            var outcome = await reception.AddWalkInAsync(weddingId, row.Id,
                new AddWalkIn(guestId, row.GuestName, row.PeopleCount), actor, ct);
            guestId = outcome.GuestId; places = outcome.PlaceIds.ToArray();
        }
        row.LinkedGuestId = guestId; row.OfficialPlaceIds = places; row.Status = ReceptionArrivalRecord.Official;
        row.DecidedBy = actor; row.DecidedAt = clock.GetUtcNow(); row.Version++;
        Audit(row, actor, "ARRIVAL_ADMITTED"); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await Dto(row, ct);
    }

    public async Task DeleteAsync(Guid weddingId, Guid id, int version, string reason, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        var row = await Row(weddingId, id, ct); Version(row, version);
        if (row.Status == ReceptionArrivalRecord.Official && await Official(weddingId).AnyAsync(c => row.OfficialPlaceIds.Contains(c.PlaceId), ct))
            throw Rule("ARRIVAL_ALREADY_OFFICIAL", "Bản ghi đã tiếp nhận chính thức. Hãy hủy check-in trước khi xóa bản ghi đón tiếp.");
        if (row.Status == ReceptionArrivalRecord.ExceptionEntry && wedding.OwnerUserId != actor)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ARRIVAL_OWNER_REQUIRED", "Chỉ chủ tiệc được hủy ngoại lệ đã xác nhận.");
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
            metadata: JsonSerializer.Serialize(new { row.GuestName, row.Status, row.PeopleCount, row.LinkedGuestId, row.DecidedAt, reason = reason ?? row.Note })));
    private async Task<ArrivalDto> Dto(ReceptionArrivalRecord row, CancellationToken ct) =>
        Dto(row, await Official(row.WeddingId).CountAsync(c => row.OfficialPlaceIds.Contains(c.PlaceId), ct));
    private static ArrivalDto Dto(ReceptionArrivalRecord row, int count) => new(row.Id, row.GuestName, row.PeopleCount,
        row.ArrivedAt, row.Status, row.RecordedBy, row.Note, row.LinkedGuestId, count, row.Version, row.DecidedBy, row.DecidedAt);
}
