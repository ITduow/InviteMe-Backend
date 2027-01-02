using System.Text.Json;
using System.Data;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class PlanningSeatingStore(InviteMeDbContext db, ISeatingDragLeaseService leases, ICurrentUser user, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements, TimeProvider clock, WeddingNotifier notifier) : IPlanningSeatingStore
{
    public Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct) => GetScopedAsync(weddingId, ct, null);
    public async Task<string?> GetReceptionLabelAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is { } rid)
        {
            var reception = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .Where(r => r.Id == rid && r.WeddingId == weddingId)
                .Select(r => new { r.Name, r.VenueName })
                .SingleOrDefaultAsync(ct);
            if (reception is not null)
                return string.IsNullOrWhiteSpace(reception.VenueName)
                    ? reception.Name
                    : $"{reception.Name} — {reception.VenueName}";
        }
        return await db.Weddings.AsNoTracking()
            .Where(w => w.Id == weddingId)
            .Select(w => w.Title)
            .SingleOrDefaultAsync(ct);
    }
    public async Task<PlanningSeatingDto> GetScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        // All collections must describe the same committed version, even during another host's drag/drop.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var result = await Snapshot(weddingId, ct, groupScope);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<SeatingBaselineDto?> GetBaselineScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) =>
        SeatingBaselinePersistence.ReadScopedAsync(db, weddingId, db.CurrentReceptionId, false, groupScope, ct);

    public async Task<SeatingBaselineDto> CaptureBaselineAsync(Guid weddingId, CaptureSeatingBaseline input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var snapshot = await Snapshot(weddingId, ct);
        var baseline = await SeatingBaselinePersistence.CaptureCoreAsync(
            db,
            weddingId,
            db.CurrentReceptionId,
            false,
            snapshot,
            user.UserId,
            SeatingPlanBaseline.TriggerManual,
            clock.GetUtcNow(),
            input.ConfirmOverwrite,
            ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return baseline;
    }

    public async Task<SeatingComparisonDto> GetComparisonScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var current = await Snapshot(weddingId, ct, groupScope);
        var baseline = await SeatingBaselinePersistence.ReadScopedAsync(db, weddingId, db.CurrentReceptionId, false, groupScope, ct);
        await tx.CommitAsync(ct);
        return SeatingComparisonEngine.Compare(baseline, current);
    }

    public Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct) => ChangeScopedAsync(weddingId, input, ct, null);
    public async Task<PlanningSeatingDto> ChangeScopedAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        if (input.Action is "ADD_RESERVE_TABLE" or "OPEN_RESERVE_TABLE" or "DELETE_TABLE" or "REASSIGN_AT_COUNTER")
            await db.RequireActiveReceptionAsync(weddingId, ct);
        if (input.Action is "SET_RESERVE_TABLES" or "CREATE_TABLE" or "CREATE_TABLES" or "UPDATE_TABLE")
            await db.RequirePreparationAsync(weddingId, ct);
        var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        Version(plan?.Version ?? 0, input.ExpectedVersion);
        if (plan is null) { plan = new() { WeddingId = weddingId }; db.Add(plan); }
        var receptionMode = ReadCanvas(plan)?.ReceptionMode ?? "JOINT";
        var singleReception = receptionMode != "JOINT";
        int ColumnsFor(string side) => (singleReception ? receptionMode == "BRIDE" : side == "BRIDE")
            ? plan.BrideTablesPerRow : plan.GroomTablesPerRow;
        if (scopeIds is { Length: 0 }) throw Missing("SEATING_GROUP_SCOPE_EMPTY");
        if (scopeIds is not null && (input.Action is "CREATE_TABLES" or "CREATE_TABLE") && (input.Group is null || !scopeIds.Contains(input.Group.Value)))
            throw Rule("SEATING_GROUP_REQUIRED", "Chỉ được tạo bàn trong nhóm khách được giao.");
        var allTablesQuery = db.Set<SeatingTable>().Where(x => x.WeddingId == weddingId);
        var allTables = await allTablesQuery.ToListAsync(ct);
        var tables = scopeIds is null ? allTables : allTables.Where(x => x.Group != null && scopeIds.Contains(x.Group.Value)).ToList();
        var table = input.TableId is { } id ? tables.SingleOrDefault(x => x.Id == id) ?? throw Missing("TABLE_NOT_FOUND") : null;
        if (table?.IsReserve == true && input.Action == "UPDATE_TABLE")
            throw Rule("RESERVE_TABLE_ARRIVALS_ONLY", "Bàn dự phòng dành cho khách phát sinh. Hãy quản lý cấu hình trong phần dự trù hoặc đón khách.");
        if (input.Action == "DELETE_TABLE")
        {
            if (table?.IsReserve == true)
            {
                if (scopeIds is not null)
                    throw Rule("SEATING_LAYOUT_REQUIRES_WEDDING_SCOPE", "Chỉ chủ tiệc hoặc quản lý toàn sơ đồ mới được xóa bàn dự phòng.");
            }
            else
            {
                await db.RequirePreparationAsync(weddingId, ct);
            }
        }
        if (table?.IsReserve == true && input.Action is "MOVE_PLACES" or "REASSIGN_AT_COUNTER" && table.ReserveOpenedAt is null)
            throw Rule("RESERVE_TABLE_CLOSED", "Bàn dự phòng chưa mở. Hãy mở bàn ở quầy đón khách trước khi chuyển khách vào.");
        if (scopeIds is not null && input.Side is not null && input.Action == "UPDATE_TABLE") throw Rule("SEATING_LAYOUT_REQUIRES_WEDDING_SCOPE", "Layout requires wedding-wide access.");
        if (input.Side is not null && table is not null)
        {
            if (input.Side == "UNSPECIFIED")
            {
                table.Side = null; table.Row = null; table.Column = null;
            }
            else
            {
                var width = ColumnsFor(input.Side);
                var occupied = allTables.Where(t => t.Id != table.Id && (singleReception || t.Side == input.Side))
                    .Select(t => (t.Row, t.Column)).ToHashSet();
                var row = input.Row ?? (singleReception || table.Side == input.Side ? table.Row : null);
                var column = input.Column ?? (singleReception || table.Side == input.Side ? table.Column : null);
                if (row is null || column is null)
                {
                    var index = Enumerable.Range(0, 100 * width).FirstOrDefault(i => !occupied.Contains((i / width + 1, i % width + 1)), -1);
                    if (index < 0) throw Rule("INVALID_TABLE_SLOT", "No free slot.");
                    row = index / width + 1; column = index % width + 1;
                }
                if (column > width || occupied.Contains((row, column))) throw Rule("INVALID_TABLE_SLOT", "Slot unavailable.");
                table.Side = input.Side; table.Row = row; table.Column = column;
            }
        }
        if (input.Action == "UPDATE_TABLE" && table is not null && scopeIds is not null && input.Group is not null && input.Group != table.Group)
            throw Rule("TABLE_GROUP_IMMUTABLE", "Co-host không thể chuyển bàn sang nhóm khác.");
        var activeInvitations = db.Set<ReceptionInvitation>().Include(i => i.Members).Where(i => i.WeddingId == weddingId && i.ArchivedAt == null &&
            (scopeIds == null || i.Members.All(p => p.ArchivedAt != null || scopeIds.Contains(p.Group))));
        var namedMembers = from p in db.Set<Guest>()
                           join i in activeInvitations on p.ReceptionInvitationId equals i.Id
                           where p.ArchivedAt == null && p.WeddingId == weddingId
                           select new { p.Id, p.InvitationOrder, InvitationId = i.Id, p.Group };
        if (scopeIds is not null && table is not null)
        {
            var assignmentsOutsideGroup = await (from assignment in db.Set<SeatAssignment>()
                         join person in db.Set<Guest>() on assignment.GuestId equals person.Id
                         where assignment.TableId == table.Id && person.Group != table.Group
                         select assignment.GuestId).AnyAsync(ct);
            if (assignmentsOutsideGroup)
                throw Rule("SEATING_TABLE_HAS_OUT_OF_SCOPE_GUESTS", "Bàn đang có khách ngoài nhóm được giao; chủ đám cưới cần xử lý trước.");
        }
        void PositionNewTable(SeatingTable created, bool first)
        {
            if (input.Side is null) return; // Keep old API clients compatible; current FE always supplies a side.
            var width = ColumnsFor(input.Side);
            var occupied = allTables.Where(t => singleReception || t.Side == input.Side).Select(t => (t.Row, t.Column)).ToHashSet();
            int row, column;
            if (first && input.Row is { } requestedRow && input.Column is { } requestedColumn)
            {
                row = requestedRow; column = requestedColumn;
                if (column > width || occupied.Contains((row, column))) throw Rule("INVALID_TABLE_SLOT", "Slot unavailable.");
            }
            else
            {
                var index = Enumerable.Range(0, 100 * width).FirstOrDefault(i => !occupied.Contains((i / width + 1, i % width + 1)), -1);
                if (index < 0) throw Rule("INVALID_TABLE_SLOT", "No free slot.");
                row = index / width + 1; column = index % width + 1;
            }
            created.Side = input.Side; created.Row = row; created.Column = column;
            allTables.Add(created);
        }
        IReadOnlyList<Guid>? affected = input.Action switch
        {
            "MOVE_PLACES" => input.ReleaseGuestIds is { Count: > 0 } rel
                ? input.GuestIds!.Concat(rel).Distinct().ToArray()
                : input.GuestIds,
            "SWAP_PLACES" => input.GuestIds,
            "REASSIGN_AT_COUNTER" => (await db.Set<SeatAssignment>()
                .Where(x => x.TableId == input.TableId)
                .Select(x => x.GuestId).ToArrayAsync(ct))
                .Concat(input.GuestIds ?? [])
                .Distinct()
                .ToArray(),
            "MERGE_TABLES" => await db.Set<SeatAssignment>()
                .Where(x => x.TableId == input.TableId || (input.ArrivedOnly && x.TableId == input.TargetTableId))
                .Select(x => x.GuestId).ToArrayAsync(ct),
            "UPDATE_TABLE" or "DELETE_TABLE" => await db.Set<SeatAssignment>().Where(x => x.TableId == input.TableId)
                .Select(x => x.GuestId).ToArrayAsync(ct),
            _ => []
        };
        // Reserve only for the mutation, never a database transaction across the drag itself.
        // Admission stays reserved until commit so an expiring lease cannot be reassigned mid-write.
        using var write = leases.BeginWrite(weddingId, user.UserId ?? throw new InvalidOperationException("Authenticated user required."),
            input.DragToken, affected, input.Action is "UPDATE_TABLE" or "DELETE_TABLE" ? input.TableId : null, db.CurrentReceptionId);
        if (input.Action == "UPDATE_CANVAS_LAYOUT")
        {
            if (scopeIds is not null) throw Rule("SEATING_LAYOUT_REQUIRES_WEDDING_SCOPE", "Layout requires wedding-wide access.");
            var canvas = ValidateCanvas(input.CanvasLayout!, allTables.Select(t => t.Id.ToString()).ToHashSet());
            plan.CanvasLayout = JsonSerializer.SerializeToDocument(WithoutZones(canvas) with { ReceptionMode = canvas.ReceptionMode ?? receptionMode });
        }
        else if (input.Action == "MOVE_TABLE_SLOT")
        {
            if (table!.Side is null || table.Row is null || table.Column is null) throw Rule("TABLE_LAYOUT_REQUIRED", "Assign legacy table layout first.");
            var width = ColumnsFor(table.Side);
            if (input.TargetColumn > width || input.TargetColumn is null || input.TargetRow is null || input.TargetRow < 1)
                throw Rule("INVALID_TABLE_SLOT", "Slot outside layout.");
            var other = allTables.SingleOrDefault(t => (singleReception || t.Side == table.Side) && t.Row == input.TargetRow && t.Column == input.TargetColumn);
            if (other is not null && other.Id != table.Id && scopeIds is not null && (other.Group is null || !scopeIds.Contains(other.Group.Value)))
                throw Rule("TABLE_SLOT_OCCUPIED", "Vị trí này đang có bàn thuộc nhóm khác.");
            var row = table.Row; var column = table.Column; var sourceSide = table.Side;
            table.Side = null; table.Row = null; table.Column = null;
            await db.SaveChangesAsync(ct);
            if (other is not null && other.Id != table.Id) { other.Row = row; other.Column = column; await db.SaveChangesAsync(ct); }
            table.Side = sourceSide; table.Row = input.TargetRow; table.Column = input.TargetColumn;
        }
        else if (input.Action == "UPDATE_LAYOUT")
        {
            if (scopeIds is not null) throw Rule("SEATING_LAYOUT_REQUIRES_WEDDING_SCOPE", "Layout requires wedding-wide access.");
            var originalSides = tables.ToDictionary(t => t.Id, t => t.Side);
            foreach (var t in tables) { t.Side = null; t.Row = null; t.Column = null; }
            await db.SaveChangesAsync(ct);
            plan.BrideTablesPerRow = input.BrideTablesPerRow!.Value;
            plan.GroomTablesPerRow = input.GroomTablesPerRow!.Value;
            foreach (var side in singleReception ? new[] { receptionMode } : new[] { "BRIDE", "GROOM" })
            {
                var width = ColumnsFor(side);
                var sorted = tables.Where(t => originalSides[t.Id] is not null && (singleReception || originalSides[t.Id] == side)).OrderBy(t => t.Name).ThenBy(t => t.Id).ToArray();
                for (var i = 0; i < sorted.Length; i++) { sorted[i].Side = originalSides[sorted[i].Id]; sorted[i].Row = i / width + 1; sorted[i].Column = i % width + 1; }
            }
        }
        else if (input.Action == "SET_RESERVE_TABLES")
        {
            var desired = input.TableCount!.Value;
            var capacity = input.Capacity!.Value;
            if (db.CurrentReceptionId is null || (desired > 0 && !allTables.Any(t => !t.IsReserve)))
                throw Rule("RESERVE_REQUIRES_MAIN_TABLES", "Hãy tạo bàn chính cho tiệc trước.");
            var existing = allTables.Where(t => t.IsReserve).OrderBy(t => t.Name).ToArray();
            if (existing.Length == desired && existing.All(t => t.Capacity == capacity))
                return await Snapshot(weddingId, ct);
            if (existing.Any(t => t.ReserveOpenedAt.HasValue))
                throw Rule("RESERVE_TABLE_ALREADY_OPEN", "Không thể sửa kế hoạch sau khi đã mở bàn.");
            var added = Math.Max(0, desired - existing.Length);
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, added, ct);
            if (allTables.Count - existing.Length + desired > 100) throw Rule("TABLE_LIMIT", "Tối đa 100 bàn.");
            foreach (var reserve in existing.Take(desired)) reserve.Capacity = capacity;
            var removed = existing.Skip(desired).ToArray();
            if (removed.Length > 0)
            {
                db.RemoveRange(removed);
                if (ReadCanvas(plan) is { } canvas)
                {
                    var changed = false;
                    foreach (var r in removed)
                        changed |= canvas.Tables.Remove(r.Id.ToString());
                    if (changed) plan.CanvasLayout = JsonSerializer.SerializeToDocument(canvas);
                }
            }
            var names = allTables.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var side = receptionMode == "BRIDE" ? "BRIDE" : "GROOM";
            var columns = ColumnsFor(side);
            var positions = allTables.Where(t => t.Side == side).Select(t => (t.Row, t.Column)).ToHashSet();
            for (var i = 1; added > 0; i++)
            {
                var name = $"DP {i:00}";
                if (!names.Add(name)) continue;
                var cell = Enumerable.Range(0, 100 * columns).FirstOrDefault(index =>
                    !positions.Contains((index / columns + 1, index % columns + 1)), -1);
                if (cell < 0) throw Rule("INVALID_TABLE_SLOT", "Không còn vị trí cho bàn dự phòng.");
                var row = cell / columns + 1;
                var column = cell % columns + 1;
                positions.Add((row, column));
                db.Add(new SeatingTable { Id = Guid.NewGuid(), WeddingId = weddingId, Name = name, Capacity = capacity,
                    IsReserve = true, Group = null, Side = side, Row = row, Column = column });
                added--;
            }
        }
        else if (input.Action == "ADD_RESERVE_TABLE")
        {
            var count = input.TableCount!.Value;
            var capacity = input.Capacity!.Value;
            if (db.CurrentReceptionId is null || !allTables.Any(t => !t.IsReserve))
                throw Rule("RESERVE_REQUIRES_MAIN_TABLES", "Hãy tạo bàn chính cho tiệc trước.");
            var started = await db.ReceptionHasStartedAsync(weddingId, ct);
            if (input.OpenImmediately && !started)
                throw Rule("RECEPTION_NOT_STARTED", "Chỉ có thể mở bàn dự phòng khi tiệc đã bắt đầu đón khách.");
            var actor = user.UserId ?? throw new InvalidOperationException("Authenticated user required.");
            string? emergencyReason = null;
            if (started)
            {
                if (allTables.Any(t => t.IsReserve && t.ReserveOpenedAt is null))
                    throw Rule("RESERVE_TABLES_STILL_AVAILABLE", "Vẫn còn bàn dự phòng đã chốt chưa mở. Hãy mở bàn dự phòng có sẵn trước khi kê thêm bàn phát sinh.");
                var isOwner = await db.Weddings.AsNoTracking()
                    .AnyAsync(w => w.Id == weddingId && w.OwnerUserId == actor, ct);
                if (!isOwner)
                    throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                        InviteMe.Application.Common.Errors.ProblemKind.Forbidden,
                        "RESERVE_EMERGENCY_OWNER_ONLY",
                        "Chỉ chủ tiệc mới được kê thêm bàn phát sinh ngoài định mức dự phòng đã chốt với nhà hàng.");
                emergencyReason = input.Reason?.Trim();
                if (string.IsNullOrWhiteSpace(emergencyReason))
                    throw Rule("RESERVE_EMERGENCY_REASON_REQUIRED", "Vui lòng nhập xác nhận đã báo nhà hàng trước khi kê thêm bàn phát sinh.");
            }
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, count, ct);
            if (allTables.Count + count > 100)
                throw Rule("TABLE_LIMIT", "Tối đa 100 bàn.");
            var names = allTables.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var side = receptionMode == "BRIDE" ? "BRIDE" : "GROOM";
            var columns = ColumnsFor(side);
            var positions = allTables.Where(t => t.Side == side).Select(t => (t.Row, t.Column)).ToHashSet();
            var now = input.OpenImmediately ? clock.GetUtcNow() : (DateTimeOffset?)null;
            var openedNow = new List<SeatingTable>();
            var remaining = count;
            for (var i = 1; remaining > 0; i++)
            {
                var name = $"DP {i:00}";
                if (!names.Add(name)) continue;
                var cell = Enumerable.Range(0, 100 * columns).FirstOrDefault(index =>
                    !positions.Contains((index / columns + 1, index % columns + 1)), -1);
                if (cell < 0) throw Rule("INVALID_TABLE_SLOT", "Không còn vị trí cho bàn dự phòng.");
                var row = cell / columns + 1;
                var column = cell % columns + 1;
                positions.Add((row, column));
                var created = new SeatingTable
                {
                    Id = Guid.NewGuid(),
                    WeddingId = weddingId,
                    Name = name,
                    Capacity = capacity,
                    IsReserve = true,
                    Group = null,
                    Side = side,
                    Row = row,
                    Column = column,
                    ReserveOpenedAt = now,
                    IsExtraEmergency = started,
                    EmergencyReserveReason = emergencyReason
                };
                db.Add(created);
                if (started)
                {
                    db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", created.Id, "RESERVE_TABLE_EMERGENCY_ADDED", actor,
                        metadata: JsonSerializer.Serialize(new { name = created.Name, capacity = created.Capacity, reason = emergencyReason })));
                }
                if (now.HasValue)
                {
                    db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", created.Id, "RESERVE_TABLE_OPENED", actor));
                    openedNow.Add(created);
                }
                remaining--;
            }
            if (openedNow.Count > 0)
            {
                var receptionName = await GetReceptionLabelAsync(weddingId, ct);
                var actorName = await db.Users.AsNoTracking().Where(u => u.Id == actor).Select(u => u.FullName).SingleOrDefaultAsync(ct);
                foreach (var created in openedNow)
                {
                    var opened = ReceptionNotifications.ForReserveTableOpened(
                        db.CurrentReceptionId, receptionName, created.Id, created.Name, created.Capacity, actorName);
                    await notifier.ReceptionAsync(
                        weddingId, opened.Type, opened.Data,
                        [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
                        excludeActorId: actor, ct);
                }
            }
        }
        else if (input.Action == "OPEN_RESERVE_TABLE")
        {
            if (db.CurrentReceptionId is null || !await db.ReceptionHasStartedAsync(weddingId, ct))
                throw Rule("RECEPTION_NOT_STARTED", "Chỉ có thể mở bàn dự phòng khi tiệc đã bắt đầu đón khách.");
            if (table is null || !table.IsReserve)
                throw Rule("NOT_RESERVE_TABLE", "Chỉ có thể mở bàn dự phòng.");
            if (table.ReserveOpenedAt.HasValue)
                return await Snapshot(weddingId, ct, groupScope);
            var actor = user.UserId ?? throw new InvalidOperationException("Authenticated user required.");
            table.ReserveOpenedAt = clock.GetUtcNow();
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", table.Id, "RESERVE_TABLE_OPENED", actor));
            var receptionName = await GetReceptionLabelAsync(weddingId, ct);
            var actorName = await db.Users.AsNoTracking().Where(u => u.Id == actor).Select(u => u.FullName).SingleOrDefaultAsync(ct);
            var opened = ReceptionNotifications.ForReserveTableOpened(
                db.CurrentReceptionId, receptionName, table.Id, table.Name, table.Capacity, actorName);
            await notifier.ReceptionAsync(
                weddingId, opened.Type, opened.Data,
                [WeddingPermission.CHECKIN_MANAGE, WeddingPermission.SEATING_EDIT],
                excludeActorId: actor, ct);
        }
        else if (input.Action == "CREATE_TABLES")
        {
            var count = input.TableCount!.Value;
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, count, ct);
            if (allTables.Count + count > 100) throw Rule("TABLE_LIMIT", "Tối đa 100 bàn; giảm số bàn cần thêm.");
            var names = allTables.Select(t => t.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var number = 1;
            for (var i = 0; i < count; i++)
            {
                while (names.Contains($"Bàn {number}")) number++;
                var name = $"Bàn {number++}";
                names.Add(name);
                var created = new SeatingTable { Id = Guid.NewGuid(), WeddingId = weddingId, Name = name, Capacity = input.Capacity!.Value, Group = input.Group ?? GuestGroupKind.OTHER };
                PositionNewTable(created, i == 0);
                db.Add(created);
            }
        }
        else if (input.Action == "CREATE_TABLE")
        {
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, 1, ct);
            if (allTables.Count >= 100) throw Rule("TABLE_LIMIT", "Tối đa 100 bàn.");
            var created = new SeatingTable { Id = Guid.NewGuid(), WeddingId = weddingId, Name = input.Name!.Trim(), Capacity = input.Capacity!.Value, Group = input.Group ?? GuestGroupKind.OTHER };
            PositionNewTable(created, true);
            db.Add(created);
        }
        else if (input.Action is "UPDATE_TABLE" or "DELETE_TABLE")
        {
            var assigned = db.Set<SeatAssignment>().Where(x => x.TableId == table!.Id);
            if (input.Action == "UPDATE_TABLE" && await assigned.AnyAsync(x => x.SeatNumber > input.Capacity, ct))
                throw Rule("TABLE_HAS_ASSIGNED_PLACES", "Chuyển các chỗ đang xếp trước khi giảm số ghế.");
            if (input.Action == "DELETE_TABLE")
            {
                var hasArrivals = await db.Set<ReceptionArrivalRecord>()
                    .AnyAsync(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId == table!.Id, ct);
                if (table!.IsReserve)
                {
                    if (await assigned.AnyAsync(ct) || hasArrivals)
                        throw Rule("RESERVE_TABLE_NOT_EMPTY", "Bàn dự phòng đang có khách ngồi. Hãy chuyển hết khách sang bàn khác trước khi xóa.");
                    if (user.UserId is { } actor)
                        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", table.Id, "RESERVE_TABLE_DELETED", actor));
                }
                else
                {
                    var hasCheckedIn = await (from a in db.Set<SeatAssignment>()
                                              join c in db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>() on a.GuestId equals c.GuestId
                                              where a.TableId == table.Id
                                              select a.GuestId).AnyAsync(ct);
                    if (hasCheckedIn || hasArrivals)
                        throw Rule("TABLE_HAS_CHECKED_IN_GUESTS", "Không thể xóa bàn đang có khách đã check-in hoặc khách tại quầy. Hãy chuyển khách sang bàn khác trước.");
                    // Remove seats, not guests/places: they return to the unassigned queue.
                    db.RemoveRange(await assigned.ToListAsync(ct));
                }
                // Checked-in people sit by the seating map; their counter record only remembers the first table and must not hold this one.
                await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().Where(a => a.WeddingId == weddingId && a.TableId == table.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.TableId, (Guid?)null).SetProperty(a => a.SeatNumbers, Array.Empty<int>()), ct);
                db.Remove(table);
                if (ReadCanvas(plan) is { } canvas && canvas.Tables.Remove(table.Id.ToString()))
                    plan.CanvasLayout = JsonSerializer.SerializeToDocument(canvas);
            }
            else { table!.Name = input.Name!.Trim(); table.Capacity = input.Capacity!.Value; if (input.Group.HasValue) table.Group = input.Group; }
        }
        else if (input.Action == "SWAP_PLACES")
        {
            var ids = input.GuestIds!;
            var membersInfo = await namedMembers.Where(p => ids.Contains(p.Id)).ToListAsync(ct);
            if (membersInfo.Count != 2) throw Missing("PLACE_NOT_FOUND");
            var pair = await db.Set<SeatAssignment>().Where(x => ids.Contains(x.GuestId)).ToListAsync(ct);
            if (pair.Count != 2)
                throw Rule("SWAP_REQUIRES_SEATED", "Cả hai khách cần đang có ghế trên sơ đồ để đổi chỗ.");
            var first = pair.Single(a => a.GuestId == ids[0]);
            var second = pair.Single(a => a.GuestId == ids[1]);
            var tableA = tables.SingleOrDefault(t => t.Id == first.TableId) ?? throw Missing("TABLE_NOT_FOUND");
            var tableB = tables.SingleOrDefault(t => t.Id == second.TableId) ?? throw Missing("TABLE_NOT_FOUND");
            if ((tableA.IsReserve && tableA.ReserveOpenedAt is null) || (tableB.IsReserve && tableB.ReserveOpenedAt is null))
                throw Rule("RESERVE_TABLE_CLOSED", "Bàn dự phòng chưa mở. Hãy mở bàn ở quầy đón khách trước khi đổi chỗ.");
            if (scopeIds is not null)
            {
                var groupA = membersInfo.Single(m => m.Id == ids[0]).Group;
                var groupB = membersInfo.Single(m => m.Id == ids[1]).Group;
                if (tableA.Group is null || tableB.Group is null || tableA.Group != groupB || tableB.Group != groupA)
                    throw Rule("SEATING_CROSS_GROUP_MOVE_DENIED", "Không thể đổi chỗ khách sang bàn thuộc nhóm ngoài phạm vi được giao.");
            }
            var destTableA = second.TableId;
            var destSeatA = second.SeatNumber;
            var destTableB = first.TableId;
            var destSeatB = first.SeatNumber;
            db.RemoveRange(pair);
            await db.SaveChangesAsync(ct);
            db.AddRange(
                new SeatAssignment { GuestId = ids[0], TableId = destTableA, SeatNumber = destSeatA },
                new SeatAssignment { GuestId = ids[1], TableId = destTableB, SeatNumber = destSeatB });
        }
        else if (input.Action == "MERGE_TABLES")
        {
            var sourceTable = table!;
            var targetTable = tables.SingleOrDefault(x => x.Id == input.TargetTableId) ?? throw Missing("TABLE_NOT_FOUND");
            if (sourceTable.IsReserve)
                throw Rule("MERGE_MAIN_TABLE_ONLY", "Không thể gộp từ bàn dự phòng sang bàn khác.");
            if (targetTable.IsReserve && targetTable.ReserveOpenedAt is null)
                throw Rule("RESERVE_TABLE_CLOSED", "Bàn dự phòng chưa mở. Hãy mở bàn ở quầy đón khách trước khi gộp khách vào.");
            if (scopeIds is not null)
            {
                var targetOutsideGroup = await (from assignment in db.Set<SeatAssignment>()
                                                join person in db.Set<Guest>() on assignment.GuestId equals person.Id
                                                where assignment.TableId == targetTable.Id && person.Group != targetTable.Group
                                                select assignment.GuestId).AnyAsync(ct);
                if (targetOutsideGroup || (sourceTable.Group != targetTable.Group))
                    throw Rule("SEATING_CROSS_GROUP_MOVE_DENIED", "Co-host chỉ được gộp các bàn trong cùng nhóm được giao.");
            }
            var sourceAssignments = await db.Set<SeatAssignment>().Where(a => a.TableId == sourceTable.Id)
                .OrderBy(a => a.SeatNumber).ToListAsync(ct);
            var targetAssignments = await db.Set<SeatAssignment>().Where(a => a.TableId == targetTable.Id)
                .OrderBy(a => a.SeatNumber).ToListAsync(ct);
            var sourceArrivals = await db.Set<ReceptionArrivalRecord>()
                .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId == sourceTable.Id)
                .OrderBy(a => a.ArrivedAt).ToListAsync(ct);
            var targetArrivals = await db.Set<ReceptionArrivalRecord>()
                .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId == targetTable.Id)
                .ToListAsync(ct);

            List<SeatAssignment> movingAssignments;
            var toUnassign = new List<SeatAssignment>();
            if (input.ArrivedOnly)
            {
                var allSeatGuestIds = sourceAssignments.Concat(targetAssignments).Select(a => a.GuestId).ToArray();
                var checkedInSet = allSeatGuestIds.Length == 0
                    ? []
                    : await db.Set<GuestCheckIn>().AsNoTracking()
                        .Where(c => allSeatGuestIds.Contains(c.GuestId))
                        .Select(c => c.GuestId)
                        .ToHashSetAsync(ct);
                if (!sourceAssignments.Any(a => checkedInSet.Contains(a.GuestId)) && sourceArrivals.Count == 0)
                    throw Rule("MERGE_SOURCE_EMPTY", "Bàn nguồn chưa có khách đã check-in để gộp.");
                // Whoever has not said no keeps a chair, also while still on the way; only people who declined give theirs up.
                var declinedSet = await db.Set<Guest>().AsNoTracking()
                    .Where(g => allSeatGuestIds.Contains(g.Id) && g.AttendanceStatus == RsvpResponse.Declined)
                    .Select(g => g.Id).ToHashSetAsync(ct);
                declinedSet.ExceptWith(checkedInSet);
                movingAssignments = sourceAssignments.Where(a => !declinedSet.Contains(a.GuestId)).ToList();
                toUnassign.AddRange(sourceAssignments.Concat(targetAssignments).Where(a => declinedSet.Contains(a.GuestId)));
                targetAssignments = targetAssignments.Except(toUnassign).ToList();

                var needed = movingAssignments.Count + sourceArrivals.Sum(a => a.PeopleCount);
                var shortfall = targetAssignments.Count + targetArrivals.Sum(a => a.SeatNumbers.Length) + needed - targetTable.Capacity;
                if (shortfall > 0)
                    throw Rule("TABLE_FULL", $"Bàn đích còn thiếu {shortfall} ghế cho khách của cả hai bàn, tính cả người chưa tới. Ai chắc chắn không đến, hãy đánh dấu Không đến ở trang đón khách rồi gộp lại.");
            }
            else
            {
                movingAssignments = sourceAssignments;
                if (movingAssignments.Count == 0 && sourceArrivals.Count == 0)
                    throw Rule("MERGE_SOURCE_EMPTY", "Bàn nguồn hiện đang trống, không có khách để gộp.");
            }

            var targetOccupiedSeats = targetAssignments.Select(a => a.SeatNumber)
                .Concat(targetArrivals.SelectMany(a => a.SeatNumbers))
                .ToHashSet();
            var totalNeeded = movingAssignments.Count + sourceArrivals.Sum(a => a.PeopleCount);
            var freeSeats = Enumerable.Range(1, targetTable.Capacity).Where(n => !targetOccupiedSeats.Contains(n)).ToList();
            if (freeSeats.Count < totalNeeded)
                throw Rule("TABLE_FULL", "Bàn đích không đủ ghế trống để gộp khách từ bàn này.");

            db.RemoveRange(movingAssignments);
            if (toUnassign.Count > 0) db.RemoveRange(toUnassign);
            await db.SaveChangesAsync(ct);

            var cursor = 0;
            if (movingAssignments.Count > 0)
            {
                db.AddRange(movingAssignments.Select(a => new SeatAssignment
                {
                    GuestId = a.GuestId,
                    TableId = targetTable.Id,
                    SeatNumber = freeSeats[cursor++]
                }));
            }
            foreach (var arrival in sourceArrivals)
            {
                var count = arrival.PeopleCount;
                arrival.TableId = targetTable.Id;
                arrival.SeatNumbers = freeSeats.Skip(cursor).Take(count).ToArray();
                arrival.Version++;
                cursor += count;
            }
            if (!targetTable.IsReserve && sourceTable.Group != targetTable.Group)
                targetTable.Group = null;
        }
        else if (input.Action == "REASSIGN_AT_COUNTER")
        {
            var movingIds = input.GuestIds!;
            var targetTable = table!;
            var movingInfo = await namedMembers.Where(p => movingIds.Contains(p.Id)).ToListAsync(ct);
            if (movingInfo.Count != movingIds.Count) throw Missing("PLACE_NOT_FOUND");
            if (scopeIds is not null)
            {
                if (targetTable.Group is null || movingInfo.Any(m => m.Group != targetTable.Group))
                    throw Rule("SEATING_CROSS_GROUP_MOVE_DENIED", "Không thể chuyển khách sang bàn thuộc nhóm ngoài phạm vi được giao.");
            }

            var currentMovingAssignments = await db.Set<SeatAssignment>()
                .Where(a => movingIds.Contains(a.GuestId))
                .ToListAsync(ct);
            var targetTableAssignments = await db.Set<SeatAssignment>()
                .Where(a => a.TableId == targetTable.Id)
                .ToListAsync(ct);
            var targetTableArrivals = await db.Set<ReceptionArrivalRecord>().AsNoTracking()
                .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId == targetTable.Id)
                .Select(a => a.SeatNumbers)
                .ToListAsync(ct);

            var targetOccupantGuestIds = targetTableAssignments.Select(a => a.GuestId).Distinct().ToArray();
            var checkedInSet = targetOccupantGuestIds.Length == 0
                ? []
                : await db.Set<GuestCheckIn>().AsNoTracking()
                    .Where(c => targetOccupantGuestIds.Contains(c.GuestId))
                    .Select(c => c.GuestId)
                    .ToHashSetAsync(ct);
            var targetGuestInfo = targetOccupantGuestIds.Length == 0
                ? new Dictionary<Guid, (string AttendanceStatus, bool SeatReleased, Guid InvitationId, string FullName)>()
                : (await db.Set<Guest>().AsNoTracking()
                    .Where(g => targetOccupantGuestIds.Contains(g.Id))
                    .Select(g => new { g.Id, g.AttendanceStatus, SeatReleased = g.SeatReleasedAt != null, g.ReceptionInvitationId, g.FullName })
                    .ToListAsync(ct))
                    .ToDictionary(x => x.Id, x => (x.AttendanceStatus, x.SeatReleased, InvitationId: x.ReceptionInvitationId, x.FullName));

            var occupantsBySeat = new Dictionary<int, CounterSeatOccupant>();
            foreach (var arrivalSeats in targetTableArrivals)
            {
                foreach (var seatNum in arrivalSeats)
                    occupantsBySeat[seatNum] = new CounterSeatOccupant(null, IsArrivalSeat: true, IsCheckedIn: true, IsDeclined: false, IsSeatReleased: false);
            }
            foreach (var assign in targetTableAssignments)
            {
                var info = targetGuestInfo.GetValueOrDefault(assign.GuestId);
                occupantsBySeat[assign.SeatNumber] = new CounterSeatOccupant(
                    assign.GuestId,
                    IsArrivalSeat: false,
                    IsCheckedIn: checkedInSet.Contains(assign.GuestId),
                    IsDeclined: info.AttendanceStatus == RsvpResponse.Declined,
                    IsSeatReleased: info.SeatReleased);
            }

            var currentByGuest = currentMovingAssignments.ToDictionary(a => a.GuestId, a => (a.TableId, a.SeatNumber));
            var reassignPlan = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
                MovingGuestIds: movingIds,
                TargetTableId: targetTable.Id,
                TargetTableCapacity: targetTable.Capacity,
                RequestedSeatNumbers: input.SeatNumbers,
                ConflictResolution: input.ConflictResolution ?? SeatConflictResolution.EmptyOnly,
                ConfirmSwapCheckedIn: input.ConfirmSwapCheckedIn,
                CurrentAssignmentsByGuest: currentByGuest,
                TargetTableOccupantsBySeat: occupantsBySeat));

            var removeSet = reassignPlan.RemovedAssignmentGuestIds.ToHashSet();
            var toRemove = currentMovingAssignments
                .Concat(targetTableAssignments)
                .DistinctBy(a => a.GuestId)
                .Where(a => removeSet.Contains(a.GuestId))
                .ToList();
            if (toRemove.Count > 0)
            {
                db.RemoveRange(toRemove);
                await db.SaveChangesAsync(ct);
            }

            db.AddRange(reassignPlan.NewAssignments.Select(a => new SeatAssignment
            {
                GuestId = a.GuestId,
                TableId = a.TableId,
                SeatNumber = a.SeatNumber
            }));

            await db.Set<Guest>()
                .Where(p => movingIds.Contains(p.Id) && p.SeatReleasedAt != null)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.SeatReleasedAt, (DateTimeOffset?)null), ct);

            var cleanReason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
            db.AuditLogs.Add(AuditLog.ForEntity(
                weddingId,
                "seat_assignments",
                targetTable.Id,
                "SEAT_REASSIGNED_AT_COUNTER",
                user.UserId,
                JsonSerializer.Serialize(new
                {
                    targetTableId = targetTable.Id,
                    targetTableName = targetTable.Name,
                    movingGuestIds = movingIds,
                    conflictResolution = input.ConflictResolution ?? SeatConflictResolution.EmptyOnly,
                    swappedTargetGuestIds = reassignPlan.SwappedTargetGuestIds,
                    releasedDeclinedGuestIds = reassignPlan.ReleasedDeclinedGuestIds,
                    displacedUnarrivedGuestIds = reassignPlan.DisplacedUnarrivedGuestIds,
                    reason = cleanReason
                })));

            if (reassignPlan.DisplacedUnarrivedGuestIds.Count > 0)
            {
                var receptionName = db.CurrentReceptionId is { } rid
                    ? await db.Set<WeddingReception>().AsNoTracking()
                        .Where(r => r.Id == rid && r.WeddingId == weddingId)
                        .Select(r => r.Name)
                        .SingleOrDefaultAsync(ct)
                    : null;

                foreach (var group in reassignPlan.DisplacedUnarrivedGuestIds
                    .Where(targetGuestInfo.ContainsKey)
                    .GroupBy(id => targetGuestInfo[id].InvitationId))
                {
                    var displacedIds = group.ToArray();
                    var firstName = targetGuestInfo[displacedIds[0]].FullName;
                    await notifier.ReceptionAsync(
                        weddingId,
                        NotificationTypes.CheckInNoSeat,
                        new ReceptionNotificationData(
                            db.CurrentReceptionId,
                            receptionName,
                            group.Key,
                            firstName,
                            displacedIds.Length,
                            TableId: targetTable.Id,
                            TableName: targetTable.Name,
                            GuestIds: displacedIds),
                        [WeddingPermission.SEATING_EDIT],
                        excludeActorId: null,
                        ct);
                }
            }
        }
        else
        {
            var ids = input.GuestIds!;
            var places = await namedMembers.Where(p => ids.Contains(p.Id)).OrderBy(p => p.InvitationId).ThenBy(p => p.InvitationOrder).Select(p => p.Id).ToListAsync(ct);
            if (places.Count != ids.Count) throw Missing("PLACE_NOT_FOUND");
            if (table is not null && scopeIds is not null)
            {
                var destinationGroup = table.Group;
                var sourceGroups = await namedMembers.Where(p => ids.Contains(p.Id)).Select(p => (GuestGroupKind?)p.Group).Distinct().ToListAsync(ct);
                if (destinationGroup is null || sourceGroups.Any(x => x != destinationGroup))
                    throw Rule("SEATING_CROSS_GROUP_MOVE_DENIED", "Không thể xếp khách của nhóm khác vào khu vực này.");
            }
            var old = await db.Set<SeatAssignment>().Where(x => ids.Contains(x.GuestId)).ToListAsync(ct);
            if (table is null && await db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().AnyAsync(x => places.Contains(x.GuestId), ct))
                throw Rule("SEAT_CHECKED_IN_UNASSIGN_DENIED", "Không thể gỡ khách đã check-in ra khỏi sơ đồ bàn. Hãy chuyển sang bàn khác hoặc hủy check-in trước.");
            var releasedAssignments = new List<SeatAssignment>();
            if (table is not null && input.ReleaseGuestIds is { Count: > 0 } releaseIds)
            {
                var releaseRows = await (from assignment in db.Set<SeatAssignment>()
                                         join person in db.Set<Guest>() on assignment.GuestId equals person.Id
                                         join inv in activeInvitations on person.ReceptionInvitationId equals (Guid?)inv.Id
                                         where assignment.TableId == table.Id
                                               && releaseIds.Contains(assignment.GuestId)
                                               && person.ArchivedAt == null
                                               && person.WeddingId == weddingId
                                               && person.AttendanceStatus == RsvpResponse.Declined
                                         select assignment).ToListAsync(ct);
                var anyCheckedIn = await db.Set<GuestCheckIn>()
                    .AnyAsync(c => releaseIds.Contains(c.GuestId), ct);
                if (releaseRows.Count != releaseIds.Count || anyCheckedIn)
                    throw Rule("RELEASE_DECLINED_ONLY", "Chỉ có thể giải phóng ghế của khách đã từ chối và chưa check-in tại bàn này.");
                releasedAssignments.AddRange(releaseRows);
            }
            var free = new List<int>();
            if (table is not null)
            {
                var excluded = ids.Concat(releasedAssignments.Select(x => x.GuestId)).ToHashSet();
                var arrivalOccupied = await db.Set<ReceptionArrivalRecord>()
                    .Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId == table.Id)
                    .Select(a => a.SeatNumbers).ToListAsync(ct);
                var occupied = (await db.Set<SeatAssignment>()
                        .Where(x => x.TableId == table.Id && !excluded.Contains(x.GuestId))
                        .Select(x => x.SeatNumber).ToListAsync(ct))
                    .Concat(arrivalOccupied.SelectMany(x => x))
                    .ToHashSet();
                var start = input.SeatNumber ?? 1;
                if (start < 1 || start > table.Capacity || input.SeatNumber.HasValue && occupied.Contains(start))
                    throw Rule("SEAT_UNAVAILABLE", "Ghế đã có chỗ hoặc nằm ngoài sức chứa.");
                // Match FE preview: continue around the table from the hovered seat, skipping occupied seats.
                free = Enumerable.Range(0, table.Capacity).Select(i => (start - 1 + i) % table.Capacity + 1)
                    .Where(x => !occupied.Contains(x)).ToList();
                if (free.Count < places.Count) throw Rule("TABLE_FULL", "Bàn không đủ chỗ cho cả nhóm.");
            }
            // Delete first to permit swaps/reordering without transient unique-seat violations.
            db.RemoveRange(old);
            if (releasedAssignments.Count > 0) db.RemoveRange(releasedAssignments);
            await db.SaveChangesAsync(ct);
            if (table is not null)
            {
                db.AddRange(places.Select((place, i) => new SeatAssignment { GuestId = place, TableId = table.Id, SeatNumber = free[i] }));
                await db.Set<Guest>().Where(p => places.Contains(p.Id) && p.SeatReleasedAt != null)
                    .ExecuteUpdateAsync(p => p.SetProperty(x => x.SeatReleasedAt, (DateTimeOffset?)null), ct);
            }
        }
        plan.Version++;
        await db.SaveChangesAsync(ct);
        var result = await Snapshot(weddingId, ct, groupScope);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningSeatingDto> ArrangeAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        using var write = leases.BeginWrite(weddingId, user.UserId ?? throw new InvalidOperationException("Authenticated user required."), null, null, null, db.CurrentReceptionId);
        var source = await Snapshot(weddingId, ct);
        if (input.AlgorithmVersion != SeatingArranger.AlgorithmVersion || !string.Equals(input.SourceFingerprint, SeatingSnapshot.Fingerprint(source), StringComparison.OrdinalIgnoreCase))
            throw Conflict("SEATING_SOURCE_CHANGED");
        var proposal = SeatingArranger.Preview(source, input);
        if (proposal.NewlyAssignedCount == 0 && proposal.ReleasedAssignments.Count == 0) return source;
        var fixedIds = source.Assignments.Select(a => a.GuestId).ToHashSet();
        var additions = proposal.Assignments.Where(a => !fixedIds.Contains(a.GuestId)).ToArray();
        var releasedIds = proposal.ReleasedAssignments.Select(a => a.GuestId).ToArray();
        if (releasedIds.Length > 0)
            await db.Set<SeatAssignment>().Where(a => releasedIds.Contains(a.GuestId)).ExecuteDeleteAsync(ct);
        db.AddRange(additions.Select(a => new SeatAssignment { GuestId = a.GuestId, TableId = a.TableId, SeatNumber = a.SeatNumber }));
        var addedGuestIds = additions.Select(a => a.GuestId).ToArray();
        if (addedGuestIds.Length > 0)
            await db.Set<Guest>().Where(p => addedGuestIds.Contains(p.Id) && p.SeatReleasedAt != null)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.SeatReleasedAt, (DateTimeOffset?)null), ct);
        var affectedIds = additions.Concat(proposal.ReleasedAssignments).Select(a => a.TableId).Distinct().ToArray();
        var guests = source.Guests.ToDictionary(g => g.Id);
        var places = source.Places.ToDictionary(p => p.Id);
        foreach (var table in await db.Set<SeatingTable>().Where(t => t.WeddingId == weddingId && affectedIds.Contains(t.Id)).ToListAsync(ct))
        {
            if (table.IsReserve) continue;
            var groups = proposal.Assignments.Where(a => a.TableId == table.Id).Select(a =>
                places.TryGetValue(a.GuestId, out var place) && guests.TryGetValue(place.ReceptionInvitationId, out var guest) ? (GuestGroupKind?)guest.Group : null).Distinct().ToArray();
            if (groups.Length > 0 || source.CanvasLayout?.ReceptionMode is null)
                table.Group = groups.Length == 1 ? groups[0] : null;
        }
        var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(p => p.WeddingId == weddingId, ct);
        if (plan is null) { plan = new() {WeddingId = weddingId}; db.Add(plan); }
        plan.Version++;
        await db.SaveChangesAsync(ct);
        var result = await Snapshot(weddingId, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningSeatingDto> GenerateAsync(Guid weddingId, GenerateSeating input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        await db.RequirePreparationAsync(weddingId, ct);
        using var write = leases.BeginWrite(weddingId, user.UserId ?? throw new InvalidOperationException("Authenticated user required."), null, null, null, db.CurrentReceptionId);
        var source = await Snapshot(weddingId, ct);
        if (input.AlgorithmVersion != SeatingPlanner.AlgorithmVersion || !string.Equals(input.SourceFingerprint, SeatingSnapshot.Fingerprint(source), StringComparison.OrdinalIgnoreCase))
            throw Conflict("SEATING_SOURCE_CHANGED");
        var proposal = SeatingPlanner.Generate(source, input);
        if (input.Draft is not null) proposal = SeatingPlanner.ValidateDraft(source, input);
        var existingReserves = await db.Set<SeatingTable>()
            .Where(t => t.WeddingId == weddingId && t.IsReserve)
            .OrderBy(t => t.Name).ThenBy(t => t.Id)
            .ToListAsync(ct);
        if (existingReserves.Count + proposal.Tables.Count > 100)
            throw Rule("TABLE_LIMIT", "Tổng số bàn (gồm bàn dự phòng) không vượt quá 100 bàn.");
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, proposal.Tables.Count, ct);
        var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if (plan is null) { plan = new() { WeddingId = weddingId }; db.Add(plan); }
        var rows = input.TablesPerRow ?? new();
        plan.PositionPriority = proposal.PositionPriority.ToArray();
        plan.BrideTablesPerRow = rows.Bride; plan.GroomTablesPerRow = rows.Groom; plan.Version++;
        var ids = proposal.Tables.ToDictionary(t => t.Code, _ => Guid.NewGuid());
        var previousCanvas = ReadCanvas(plan);
        Dictionary<string, CanvasTable> preservedReserveCanvas = new();
        if (previousCanvas is not null && existingReserves.Count > 0)
        {
            foreach (var r in existingReserves)
                if (previousCanvas.Tables.TryGetValue(r.Id.ToString(), out var pt))
                    preservedReserveCanvas[r.Id.ToString()] = pt with { Side = null, OutsideZone = false };
        }
        if (input.CanvasLayout is { } canvas)
        {
            ValidateCanvas(canvas, ids.Keys.ToHashSet());
            var mergedTables = canvas.Tables.ToDictionary(pair => ids[pair.Key].ToString(), pair => pair.Value with { Side = null, OutsideZone = false });
            foreach (var pair in preservedReserveCanvas) mergedTables.TryAdd(pair.Key, pair.Value);
            plan.CanvasLayout = JsonSerializer.SerializeToDocument(canvas with
            {
                SplitZones = false, Zones = new(), ReceptionMode = input.ReceptionMode,
                Tables = mergedTables
            });
        }
        else plan.CanvasLayout = JsonSerializer.SerializeToDocument(new CanvasLayout(false, preservedReserveCanvas, new(), null, [], input.ReceptionMode));
        if (existingReserves.Count > 0)
        {
            foreach (var r in existingReserves) { r.Side = null; r.Row = null; r.Column = null; }
            await db.SaveChangesAsync(ct);
        }
        var generatedTables = proposal.Tables.Select(t => new SeatingTable { Id = ids[t.Code], WeddingId = weddingId,
            Name = input.Draft?.Tables?.Single(d => d.Code == t.Code).Name.Trim() ?? t.Code,
            Capacity = t.Capacity, Group = t.Group, Side = t.Side, Row = t.Row, Column = t.Column }).ToArray();
        if (existingReserves.Count > 0)
        {
            var single = input.ReceptionMode != "JOINT";
            var reserveSide = input.ReceptionMode == "BRIDE" ? "BRIDE" : "GROOM";
            var reserveCols = reserveSide == "BRIDE" ? rows.Bride : rows.Groom;
            var occupied = generatedTables
                .Where(t => single || t.Side == reserveSide)
                .Select(t => (t.Row, t.Column))
                .ToHashSet();
            foreach (var r in existingReserves)
            {
                var cell = Enumerable.Range(0, 100 * reserveCols).FirstOrDefault(index =>
                    !occupied.Contains((index / reserveCols + 1, index % reserveCols + 1)), -1);
                if (cell < 0) throw Rule("INVALID_TABLE_SLOT", "Không còn vị trí cho bàn dự phòng.");
                r.Side = reserveSide; r.Row = cell / reserveCols + 1; r.Column = cell % reserveCols + 1;
                occupied.Add((r.Row, r.Column));
            }
        }
        db.AddRange(generatedTables);
        db.AddRange(proposal.Assignments.Select(a => new SeatAssignment { GuestId = a.GuestId, TableId = ids[a.TableCode], SeatNumber = a.SeatNumber }));
        await db.SaveChangesAsync(ct);
        var result = await Snapshot(weddingId, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private static CanvasLayout WithoutZones(CanvasLayout canvas) => canvas with
    {
        SplitZones = false, Zones = new(),
        Tables = canvas.Tables.ToDictionary(pair => pair.Key, pair => pair.Value with { Side = null, OutsideZone = false })
    };

    private static CanvasLayout? ReadCanvas(SeatingPlan? plan) =>
        plan?.CanvasLayout?.Deserialize<CanvasLayout>();

    private static CanvasLayout ValidateCanvas(CanvasLayout canvas, HashSet<string> tableIds)
    {
        static bool Coordinate(double value) => double.IsFinite(value) && Math.Abs(value) <= 1000000;
        static bool Point(double x, double y) => Coordinate(x) && Coordinate(y);
        static bool Size(double? width, double? height) =>
            (width is null && height is null) ||
            (width is > 0 && height is > 0 && Coordinate(width.Value) && Coordinate(height.Value));
        if (canvas.ReceptionMode is not (null or "JOINT" or "GROOM" or "BRIDE") ||
            (canvas.Stage is { } stage && (!Point(stage.X, stage.Y) || !Size(stage.Width, stage.Height))) ||
            canvas.Tables is null || canvas.Tables.Count > tableIds.Count ||
            canvas.Tables.Any(entry => !tableIds.Contains(entry.Key) || entry.Value is null ||
                !Point(entry.Value.X, entry.Value.Y) || entry.Value.Side is not (null or "BRIDE" or "GROOM") ||
                entry.Value.Shape is not (null or "round" or "twoSided" or "fourSided") ||
                (entry.Value.OutsideZone && entry.Value.Side is not null)) ||
            canvas.Zones is null || canvas.Zones.Count > 2 ||
            canvas.Zones.Any(entry => entry.Key is not ("BRIDE" or "GROOM") || entry.Value is null ||
                !Point(entry.Value.X, entry.Value.Y) || entry.Value.Width <= 0 || entry.Value.Height <= 0 ||
                !Point(entry.Value.Width, entry.Value.Height)) ||
            canvas.Objects is null || canvas.Objects.Length > 200 ||
            canvas.Objects.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 100 ||
                item.Type is not ("danceFloor" or "giftTable" or "entrance" or "aisle" or "stage") || !Point(item.X, item.Y) ||
                !Size(item.Width, item.Height)) ||
            canvas.Objects.Select(item => item.Id).Distinct().Count() != canvas.Objects.Length)
            throw Rule("INVALID_CANVAS_LAYOUT", "Canvas layout is invalid.");
        return canvas;
    }

    private async Task<PlanningSeatingDto> Snapshot(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null)
    {
        var scopeIds = groupScope?.ToArray();
        var layout = await db.Set<SeatingPlan>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        var version = layout?.Version ?? 0;
        var tablesQuery = db.Set<SeatingTable>().AsNoTracking().Where(x => x.WeddingId == weddingId);
        if (scopeIds is not null) tablesQuery = tablesQuery.Where(x => x.Group != null && scopeIds.Contains(x.Group.Value));
        var tables = await tablesQuery.OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new PlanningTableDto(x.Id, x.Name, x.Capacity, x.Group, x.Side, x.Row, x.Column, x.IsReserve, x.ReserveOpenedAt, x.IsExtraEmergency, x.EmergencyReserveReason)).ToListAsync(ct);
        var guestQuery = db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (scopeIds is not null) guestQuery = guestQuery.Where(x => x.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group)));
        var guestRows = await guestQuery.ToListAsync(ct);
        var guests = guestRows.OrderBy(g => g.RecipientName).ThenBy(g => g.Id)
            .Select(g => new PlanningGuestDto(g.Id, g.Version, g.RecipientName, g.Honorific, g.Members.Count(p => p.ArchivedAt == null), g.Side,
                InvitationProfile.SharedGroup(g.Members),
                InvitationProfile.FirstPhone(g.Members),
                g.Note,
                InvitationProfile.FirstEmail(g.Members))).ToList();
        var invitationIds = guestRows.Select(g => g.Id).ToArray();
        var checkedInKeys = invitationIds.Length == 0
            ? []
            : (await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && invitationIds.Contains(c.Guest.ReceptionInvitationId))
                .Select(c => new { PersonId = c.GuestId, InvitationId = c.Guest.ReceptionInvitationId })
                .ToListAsync(ct))
                .Select(x => (x.PersonId, x.InvitationId))
                .ToHashSet();
        var places = guestRows
            .OrderBy(invitation => invitation.Id)
            .SelectMany(invitation => invitation.Members
                .Where(person => person.ArchivedAt == null && person.WeddingId == weddingId)
                .OrderBy(person => person.InvitationOrder)
                .Select(person => new PlanningSeatingPlace(
                    person.Id,
                    invitation.Id,
                    person.InvitationOrder,
                    new PlanningPersonDto(person.Id, person.FullName, "MEMBER", person.AttendanceStatus),
                    person.AttendanceStatus == RsvpResponse.Declined,
                    checkedInKeys.Contains((person.Id, invitation.Id)),
                    person.SeatReleasedAt != null,
                    person.Origin == GuestOrigin.WalkIn)))
            .ToList();
        var visibleGuestIds = scopeIds is null && !db.CurrentReceptionId.HasValue ? null : places.Select(p => p.Id).ToHashSet();
        var rawAssignments = await (from a in db.Set<SeatAssignment>().AsNoTracking()
            join t in db.Set<SeatingTable>() on a.TableId equals t.Id where t.WeddingId == weddingId && (scopeIds == null || t.Group != null && scopeIds.Contains(t.Group.Value))
            select new PlanningAssignmentDto(a.GuestId, a.TableId, a.SeatNumber)).ToListAsync(ct);
        var assignments = visibleGuestIds is null ? rawAssignments : rawAssignments.Where(a => visibleGuestIds.Contains(a.GuestId)).ToList();
        var visibleTables = tables.Select(t => t.Id).ToArray();
        var arrivalRows = await db.Set<ReceptionArrivalRecord>().AsNoTracking().Where(a => a.WeddingId == weddingId && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official && a.TableId.HasValue && visibleTables.Contains(a.TableId.Value)).ToListAsync(ct);
        var arrivalSeats = arrivalRows.SelectMany(a => a.SeatNumbers.Select((n, index) => new PlanningArrivalSeatDto(a.Id, a.TableId!.Value, n,
            index < a.MemberNames.Length ? a.MemberNames[index] : a.GuestName))).ToArray();
        int? maxCapacity = db.CurrentReceptionId is { } rid
            ? await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && r.Id == rid)
                .Select(r => r.MaxCapacity).SingleOrDefaultAsync(ct)
              ?? await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct)
            : await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
        var baselineMeta = await SeatingBaselinePersistence.ReadMetaAsync(db, weddingId, ct);
        return new(weddingId, version, tables, guests, places, assignments, layout?.BrideTablesPerRow ?? 2, layout?.GroomTablesPerRow ?? 2, layout?.PositionPriority ?? SeatingPlanner.DefaultPositionPriority, groupScope is null ? ReadCanvas(layout) : null, arrivalSeats, maxCapacity, baselineMeta);
    }
}
