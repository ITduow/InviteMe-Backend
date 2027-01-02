using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class SeatingBaselinePersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task<SeatingBaselineMetaDto?> ReadMetaAsync(
        InviteMeDbContext db,
        Guid weddingId,
        CancellationToken ct)
    {
        return await db.Set<SeatingPlanBaseline>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => new SeatingBaselineMetaDto(x.CapturedAt, x.CapturedBy, x.CapturedTrigger, x.SourcePlanVersion))
            .SingleOrDefaultAsync(ct);
    }

    public static async Task<SeatingBaselineDto?> ReadScopedAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid? explicitReceptionId,
        bool ignoreQueryFilters,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct)
    {
        var query = ignoreQueryFilters
            ? db.Set<SeatingPlanBaseline>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == explicitReceptionId)
            : db.Set<SeatingPlanBaseline>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId);

        var row = await query.SingleOrDefaultAsync(ct);
        if (row is null) return null;

        var payload = DeserializePayload(row.SnapshotJson);
        if (payload is null) return null;

        if (groupScope is not null)
        {
            var scopedTables = payload.Tables
                .Where(t => t.Group.HasValue && groupScope.Contains(t.Group.Value))
                .ToArray();
            var scopedTableIds = scopedTables.Select(t => t.Id).ToHashSet();
            var scopedAssignments = payload.Assignments
                .Where(a => scopedTableIds.Contains(a.TableId) && (!a.Group.HasValue || groupScope.Contains(a.Group.Value)))
                .ToArray();
            payload = payload with
            {
                Tables = scopedTables,
                Assignments = scopedAssignments,
                CanvasLayout = null
            };
        }

        return new SeatingBaselineDto(
            weddingId,
            new SeatingBaselineMetaDto(row.CapturedAt, row.CapturedBy, row.CapturedTrigger, row.SourcePlanVersion),
            payload);
    }

    public static async Task<Dictionary<Guid, (string TableName, int SeatNumber)>> ReadPlannedSeatsByPlaceAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid? receptionId,
        CancellationToken ct)
    {
        var row = await db.Set<SeatingPlanBaseline>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId)
            .Select(x => x.SnapshotJson)
            .SingleOrDefaultAsync(ct);
        if (row is null) return [];

        var payload = DeserializePayload(row);
        if (payload is null) return [];

        var map = new Dictionary<Guid, (string TableName, int SeatNumber)>(payload.Assignments.Count);
        foreach (var item in payload.Assignments)
            map.TryAdd(item.GuestId, (item.TableName, item.SeatNumber));
        return map;
    }

    public static async Task<SeatingBaselineDto> CaptureCoreAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid? receptionId,
        bool ignoreQueryFilters,
        PlanningSeatingDto currentSnapshot,
        Guid? actorId,
        string trigger,
        DateTimeOffset now,
        bool confirmOverwrite,
        CancellationToken ct)
    {
        var existingQuery = ignoreQueryFilters
            ? db.Set<SeatingPlanBaseline>().IgnoreQueryFilters()
                .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId)
            : db.Set<SeatingPlanBaseline>()
                .Where(x => x.WeddingId == weddingId);

        var existing = await existingQuery.SingleOrDefaultAsync(ct);
        if (existing is not null && trigger == SeatingPlanBaseline.TriggerAutoOnReceptionStart)
        {
            var existingPayload = DeserializePayload(existing.SnapshotJson)
                ?? SeatingComparisonEngine.BuildSnapshotPayload(currentSnapshot);
            return new SeatingBaselineDto(
                weddingId,
                new SeatingBaselineMetaDto(existing.CapturedAt, existing.CapturedBy, existing.CapturedTrigger, existing.SourcePlanVersion),
                existingPayload);
        }

        if (existing is not null && !confirmOverwrite)
        {
            var hasCheckIns = ignoreQueryFilters
                ? await db.Set<GuestCheckIn>().IgnoreQueryFilters().AnyAsync(
                    c => c.WeddingId == weddingId && EF.Property<Guid?>(c, "ReceptionId") == receptionId, ct)
                : await db.Set<GuestCheckIn>().AnyAsync(c => c.WeddingId == weddingId, ct);
            if (hasCheckIns)
            {
                throw Rule(
                    "SEATING_BASELINE_ALREADY_CAPTURED",
                    "Sơ đồ dự kiến đã được chốt và tiệc đã có khách check-in. Hãy xác nhận ghi đè nếu bạn thực sự muốn chụp lại mốc dự kiến mới.");
            }
        }

        var payload = SeatingComparisonEngine.BuildSnapshotPayload(currentSnapshot);
        var jsonDoc = JsonSerializer.SerializeToDocument(payload);

        if (existing is null)
        {
            existing = new SeatingPlanBaseline
            {
                WeddingId = weddingId,
                SourcePlanVersion = currentSnapshot.Version,
                CapturedTrigger = trigger,
                CapturedAt = now.ToUniversalTime(),
                CapturedBy = actorId,
                SnapshotJson = jsonDoc
            };
            db.Add(existing);
            if (receptionId.HasValue)
                db.Entry(existing).Property("ReceptionId").CurrentValue = receptionId;
        }
        else
        {
            existing.SnapshotJson.Dispose();
            existing.SourcePlanVersion = currentSnapshot.Version;
            existing.CapturedTrigger = trigger;
            existing.CapturedAt = now.ToUniversalTime();
            existing.CapturedBy = actorId;
            existing.SnapshotJson = jsonDoc;
        }

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_plan_baselines", existing.Id, "SEATING_BASELINE_CAPTURED", actorId));
        return new SeatingBaselineDto(
            weddingId,
            new SeatingBaselineMetaDto(existing.CapturedAt, existing.CapturedBy, existing.CapturedTrigger, existing.SourcePlanVersion),
            payload);
    }

    public static async Task<PlanningSeatingDto> BuildReceptionSnapshotIgnoringFiltersAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid receptionId,
        CancellationToken ct)
    {
        var layout = await db.Set<SeatingPlan>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId, ct);
        var tables = await db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId)
            .OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new PlanningTableDto(x.Id, x.Name, x.Capacity, x.Group, x.Side, x.Row, x.Column, x.IsReserve, x.ReserveOpenedAt, x.IsExtraEmergency, x.EmergencyReserveReason))
            .ToListAsync(ct);

        var guestRows = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking()
            .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId && x.ArchivedAt == null)
            .ToListAsync(ct);
        var guests = guestRows.OrderBy(g => g.RecipientName).ThenBy(g => g.Id)
            .Select(g => new PlanningGuestDto(
                g.Id,
                g.Version,
                g.RecipientName,
                g.Honorific,
                g.Members.Count(p => p.ArchivedAt == null),
                g.Side,
                InvitationProfile.SharedGroup(g.Members),
                InvitationProfile.FirstPhone(g.Members),
                g.Note,
                InvitationProfile.FirstEmail(g.Members)))
            .ToList();

        var invitationIds = guestRows.Select(g => g.Id).ToArray();
        var checkedInKeys = invitationIds.Length == 0
            ? []
            : (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && EF.Property<Guid?>(c, "ReceptionId") == receptionId && invitationIds.Contains(c.Guest.ReceptionInvitationId))
                .Select(c => new { PersonId = c.GuestId, InvitationId = c.Guest.ReceptionInvitationId })
                .ToListAsync(ct))
                .Select(x => (x.PersonId, x.InvitationId))
                .ToHashSet();

        var places = guestRows
            .OrderBy(i => i.Id)
            .SelectMany(i => i.Members
                .Where(p => p.ArchivedAt == null && p.WeddingId == weddingId)
                .OrderBy(p => p.InvitationOrder)
                .Select(p => new PlanningSeatingPlace(
                    p.Id,
                    i.Id,
                    p.InvitationOrder,
                    new PlanningPersonDto(p.Id, p.FullName, "MEMBER", p.AttendanceStatus),
                    p.AttendanceStatus == RsvpResponse.Declined,
                    checkedInKeys.Contains((p.Id, i.Id)),
                    p.SeatReleasedAt != null)))
            .ToList();

        var visibleGuestIds = places.Select(p => p.Id).ToHashSet();
        var tableIds = tables.Select(t => t.Id).ToArray();
        var assignments = tableIds.Length == 0
            ? []
            : (await db.Set<SeatAssignment>().AsNoTracking()
                .Where(a => tableIds.Contains(a.TableId))
                .Select(a => new PlanningAssignmentDto(a.GuestId, a.TableId, a.SeatNumber))
                .ToListAsync(ct))
                .Where(a => visibleGuestIds.Contains(a.GuestId))
                .ToList();

        var arrivalRows = tableIds.Length == 0
            ? []
            : await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.WeddingId == weddingId && EF.Property<Guid?>(a, "ReceptionId") == receptionId
                    && a.DeletedAt == null && a.Status != ReceptionArrivalRecord.Official
                    && a.TableId.HasValue && tableIds.Contains(a.TableId.Value))
                .ToListAsync(ct);
        var arrivalSeats = arrivalRows.SelectMany(a => a.SeatNumbers.Select((n, index) => new PlanningArrivalSeatDto(
            a.Id, a.TableId!.Value, n, index < a.MemberNames.Length ? a.MemberNames[index] : a.GuestName))).ToArray();

        CanvasLayout? canvas = null;
        if (layout?.CanvasLayout is { } doc)
        {
            try { canvas = doc.Deserialize<CanvasLayout>(JsonOptions); }
            catch (JsonException) { canvas = null; }
        }

        return new PlanningSeatingDto(
            weddingId,
            layout?.Version ?? 0,
            tables,
            guests,
            places,
            assignments,
            layout?.BrideTablesPerRow ?? 2,
            layout?.GroomTablesPerRow ?? 2,
            layout?.PositionPriority ?? SeatingPlanner.DefaultPositionPriority,
            canvas,
            arrivalSeats);
    }

    private static SeatingBaselineSnapshotPayload? DeserializePayload(JsonDocument? doc)
    {
        if (doc is null) return null;
        try
        {
            // Old baselines stored the person in PlaceId and the invitation in GuestId.
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("Assignments", out var rows) && !root.TryGetProperty("assignments", out rows))
                return null;
            if (rows.ValueKind != JsonValueKind.Array) return null;
            if (!rows.EnumerateArray().Any(row => row.ValueKind == JsonValueKind.Object &&
                (row.TryGetProperty("PlaceId", out _) || row.TryGetProperty("placeId", out _))))
                return doc.Deserialize<SeatingBaselineSnapshotPayload>(JsonOptions);

            var copy = root.Deserialize<System.Text.Json.Nodes.JsonObject>()!;
            var assignments = (copy["Assignments"] ?? copy["assignments"])!.AsArray();
            foreach (var row in assignments.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                if (!row.Remove("PlaceId", out var person) && !row.Remove("placeId", out person)) continue;
                if (!row.Remove("GuestId", out var invitation)) row.Remove("guestId", out invitation);
                row["ReceptionInvitationId"] = invitation;
                row["GuestId"] = person;
            }
            return copy.Deserialize<SeatingBaselineSnapshotPayload>(JsonOptions);
        }
        catch (JsonException) { return null; }
    }
}
