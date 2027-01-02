using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Notifications;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

/// <summary>
/// The bell of one account. A notification is only listed while the account still owns or co-hosts its wedding, so a revoked
/// co-host stops seeing that wedding's guests and gifts at once.
/// </summary>
public sealed class NotificationStore(InviteMeDbContext db, TimeProvider clock, IWeddingAccessReader access) : INotificationStore
{
    private static readonly string[] ActionTypeList = NotificationTypes.ActionRequired.ToArray();

    public async Task<NotificationPage> ListAsync(Guid userId, Guid? weddingId, bool unreadOnly, string? category, int page, int pageSize, CancellationToken ct)
    {
        var mine = Visible(userId, weddingId);
        var byCategory = category switch
        {
            NotificationCategories.ActionRequired => mine.Where(x => ActionTypeList.Contains(x.NotificationType)),
            NotificationCategories.Updates => mine.Where(x => !ActionTypeList.Contains(x.NotificationType)),
            _ => mine
        };
        var query = unreadOnly ? byCategory.Where(x => x.ReadAt == null) : byCategory;
        var total = await query.CountAsync(ct);
        var rows = await (from n in query
                          join w in db.Weddings on n.WeddingId equals w.Id
                          orderby n.CreatedAt descending, n.Id
                          select new { n.Id, n.WeddingId, w.Title, w.OwnerUserId, n.NotificationType, n.Content, n.CreatedAt, n.ReadAt })
            .Skip((page - 1) * pageSize).Take(pageSize).AsNoTracking().ToListAsync(ct);

        var counts = await UnreadCountsAsync(userId, weddingId, ct);
        if (rows.Count == 0)
            return new([], counts.Count, page, pageSize, total, counts);

        var parsed = rows.Select(r => new { Row = r, Data = Data(r.Content) }).ToList();

        // Batch-resolve missing reception context for legacy RSVP rows and business statuses for action items.
        var guestIdsNeedingReception = parsed
            .Where(x => x.Row.NotificationType.StartsWith("RSVP_", StringComparison.Ordinal) && ReadGuid(x.Data, "receptionId") is null)
            .Select(x => ReadGuid(x.Data, "guestId"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var guestReceptionMap = guestIdsNeedingReception.Length == 0
            ? new Dictionary<Guid, Guid?>()
            : await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => guestIdsNeedingReception.Contains(g.Id))
                .Select(g => new { g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                .ToDictionaryAsync(x => x.Id, x => x.ReceptionId, ct);

        var receptionIds = parsed
            .Select(x => ReadGuid(x.Data, "receptionId") ?? (ReadGuid(x.Data, "guestId") is { } gid && guestReceptionMap.TryGetValue(gid, out var recId) ? recId : null))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var receptionMap = receptionIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => receptionIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name, ct);

        var requestIds = parsed
            .Where(x => x.Row.NotificationType == NotificationTypes.RsvpChangeRequested)
            .Select(x => ReadGuid(x.Data, "requestId"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var requestMap = requestIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<RsvpChangeRequest>().AsNoTracking()
                .Where(r => requestIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Status, ct);

        // Legacy RSVP_CHANGE_REQUESTED notifications created before requestId was stored: match by guestId.
        var legacyRequestGuestIds = parsed
            .Where(x => x.Row.NotificationType == NotificationTypes.RsvpChangeRequested && ReadGuid(x.Data, "requestId") is null)
            .Select(x => ReadGuid(x.Data, "guestId"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var legacyPendingGuestIds = legacyRequestGuestIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.Set<RsvpChangeRequest>().AsNoTracking()
                .Where(r => legacyRequestGuestIds.Contains(r.ReceptionInvitationId) && r.Status == RsvpChangeRequest.Pending)
                .Select(r => r.ReceptionInvitationId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();

        var giftIds = parsed
            .Where(x => NotificationTypes.Gifts.Contains(x.Row.NotificationType))
            .Select(x => ReadGuid(x.Data, "giftId"))
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var giftMap = giftIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<Gift>().AsNoTracking()
                .Where(g => giftIds.Contains(g.Id))
                .ToDictionaryAsync(g => g.Id, g => g.Status, ct);

        var transactionIds = parsed
            .Where(x => x.Row.NotificationType == NotificationTypes.GiftUnmatched)
            .Select(x => ReadGuid(x.Data, "transactionId"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var transactionMap = transactionIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<GiftTransaction>().AsNoTracking()
                .Where(t => transactionIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Status, ct);

        var arrivalIds = parsed
            .Where(x => x.Row.NotificationType is NotificationTypes.ArrivalPendingReview or NotificationTypes.ExceptionArrival)
            .Select(x => ReadGuid(x.Data, "arrivalId"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var arrivalMap = arrivalIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
                .Where(a => arrivalIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, a => a.Status, ct);

        // Live resolution for CHECKIN_NO_SEAT and EXCEPTION_ARRIVAL: resolved once every referenced place is seated or no longer checked in.
        var noSeatGuestIds = parsed
            .Where(x => x.Row.NotificationType is NotificationTypes.CheckInNoSeat or NotificationTypes.ExceptionArrival)
            .SelectMany(x => ReadGuestIds(x.Data))
            .Distinct()
            .ToArray();
        var stillUnseatedCheckedInPlaces = noSeatGuestIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => noSeatGuestIds.Contains(c.GuestId) && !db.Set<SeatAssignment>().IgnoreQueryFilters().Any(s => s.GuestId == c.GuestId))
                .Select(c => c.GuestId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();

        // Live resolution for CAPACITY_EXCEEDED: check whether any referenced wedding/reception still exceeds max capacity.
        var capacityTargets = parsed
            .Where(x => x.Row.NotificationType == NotificationTypes.CapacityExceeded)
            .Select(x => (x.Row.WeddingId, ReceptionId: ReadGuid(x.Data, "receptionId")))
            .Distinct()
            .ToArray();
        var capacityStillExceeded = new HashSet<(Guid WeddingId, Guid? ReceptionId)>();
        foreach (var target in capacityTargets)
        {
            int? max = target.ReceptionId is { } rid
                ? await db.Set<WeddingReception>().IgnoreQueryFilters().AsNoTracking()
                    .Where(r => r.Id == rid && r.WeddingId == target.WeddingId)
                    .Select(r => r.MaxCapacity).SingleOrDefaultAsync(ct)
                : await db.Weddings.AsNoTracking().Where(w => w.Id == target.WeddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
            if (max is not { } limit) continue;
            var officialEntered = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(c => c.WeddingId == target.WeddingId
                    && (target.ReceptionId == null || EF.Property<Guid?>(c, "ReceptionId") == target.ReceptionId), ct);
            var walkInEntered = await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.WeddingId == target.WeddingId && a.DeletedAt == null
                    && (target.ReceptionId == null || a.ReceptionId == target.ReceptionId)
                    && a.Status == ReceptionArrivalRecord.ExceptionEntry)
                .SumAsync(a => (int?)a.PeopleCount, ct) ?? 0;
            if (officialEntered + walkInEntered > limit) capacityStillExceeded.Add(target);
        }

        // Permission check for CanAct per wedding.
        var grantsByWedding = new Dictionary<Guid, WeddingAccess?>();
        foreach (var item in parsed.Where(x => x.Row.OwnerUserId != userId).Select(x => x.Row.WeddingId).Distinct())
            grantsByWedding[item] = await access.FindAsync(item, userId, ct);

        var dtos = parsed.Select(item =>
        {
            var r = item.Row;
            var d = item.Data;
            var categoryOfItem = NotificationCategories.CategoryOf(r.NotificationType);
            var receptionId = ReadGuid(d, "receptionId")
                ?? (ReadGuid(d, "guestId") is { } gid && guestReceptionMap.TryGetValue(gid, out var recId) ? recId : null);
            var receptionName = ReadString(d, "receptionName")
                ?? (receptionId is { } rid && receptionMap.TryGetValue(rid, out var rType) ? rType : null);

            string? businessStatus = r.NotificationType switch
            {
                NotificationTypes.RsvpChangeRequested => ResolveRsvpRequestStatus(d, requestMap, legacyPendingGuestIds),
                NotificationTypes.GiftClaimed or NotificationTypes.GiftDeskPending or NotificationTypes.GiftItemDeclared =>
                    ReadGuid(d, "giftId") is { } giftId && giftMap.TryGetValue(giftId, out var gs) ? MapGiftStatus(gs) : null,
                NotificationTypes.GiftReceived => NotificationBusinessStatuses.Paid,
                NotificationTypes.GiftUnmatched =>
                    ReadGuid(d, "transactionId") is { } txId && transactionMap.TryGetValue(txId, out var ts)
                        ? (ts == GiftTransaction.Unmatched ? NotificationBusinessStatuses.Pending : NotificationBusinessStatuses.Resolved)
                        : null,
                NotificationTypes.ArrivalPendingReview =>
                    ReadGuid(d, "arrivalId") is { } arrId && arrivalMap.TryGetValue(arrId, out var ars)
                        ? (ars == ReceptionArrivalRecord.Waiting ? NotificationBusinessStatuses.Pending : NotificationBusinessStatuses.Resolved)
                        : null,
                NotificationTypes.CheckInNoSeat => ResolveNoSeatStatus(d, stillUnseatedCheckedInPlaces),
                NotificationTypes.ExceptionArrival =>
                    ReadGuid(d, "arrivalId") is { } exArrId && arrivalMap.TryGetValue(exArrId, out var exStatus)
                        ? (exStatus == ReceptionArrivalRecord.Waiting ? NotificationBusinessStatuses.Pending : NotificationBusinessStatuses.Resolved)
                        : ReadGuestIds(d).Count > 0
                            ? ResolveNoSeatStatus(d, stillUnseatedCheckedInPlaces)
                            : NotificationBusinessStatuses.Resolved,
                NotificationTypes.CapacityExceeded =>
                    capacityStillExceeded.Contains((r.WeddingId, ReadGuid(d, "receptionId")))
                        ? NotificationBusinessStatuses.Pending
                        : NotificationBusinessStatuses.Resolved,
                _ => null
            };

            var isOwner = r.OwnerUserId == userId;
            grantsByWedding.TryGetValue(r.WeddingId, out var grants);
            var canAct = categoryOfItem == NotificationCategories.ActionRequired && r.NotificationType switch
            {
                NotificationTypes.RsvpChangeRequested => isOwner || (grants?.IsWeddingWide(userId, WeddingPermission.GUEST_EDIT) ?? false),
                NotificationTypes.GiftClaimed or NotificationTypes.GiftDeskPending or NotificationTypes.GiftItemDeclared or NotificationTypes.GiftUnmatched =>
                    isOwner || (grants?.IsWeddingWide(userId, WeddingPermission.GIFT_EDIT) ?? false),
                NotificationTypes.ArrivalPendingReview => isOwner || (grants?.IsWeddingWide(userId, WeddingPermission.CHECKIN_MANAGE) ?? false),
                NotificationTypes.CheckInNoSeat => isOwner || (grants?.IsWeddingWide(userId, WeddingPermission.SEATING_EDIT) ?? false),
                NotificationTypes.CapacityExceeded or NotificationTypes.ExceptionArrival => isOwner
                    || (grants?.IsWeddingWide(userId, WeddingPermission.SEATING_EDIT) ?? false)
                    || (grants?.IsWeddingWide(userId, WeddingPermission.CHECKIN_MANAGE) ?? false),
                _ => false
            };

            return new NotificationDto(r.Id, r.WeddingId, r.Title, r.NotificationType, d, r.CreatedAt, r.ReadAt,
                categoryOfItem, receptionId, receptionName, businessStatus, canAct);
        }).ToList();

        return new(dtos, counts.Count, page, pageSize, total, counts);
    }

    public Task<int> UnreadCountAsync(Guid userId, Guid? weddingId, CancellationToken ct) =>
        Visible(userId, weddingId).CountAsync(x => x.ReadAt == null, ct);

    public async Task<NotificationUnreadCounts> UnreadCountsAsync(Guid userId, Guid? weddingId, CancellationToken ct)
    {
        var grouped = await Visible(userId, weddingId)
            .Where(x => x.ReadAt == null)
            .GroupBy(x => ActionTypeList.Contains(x.NotificationType))
            .Select(g => new { IsAction = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var actionRequired = grouped.Where(x => x.IsAction).Sum(x => x.Count);
        var updates = grouped.Where(x => !x.IsAction).Sum(x => x.Count);
        return new(actionRequired + updates, actionRequired, updates);
    }

    public async Task<NotificationReadResult> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var notification = await Visible(userId, null).SingleOrDefaultAsync(x => x.Id == notificationId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "NOTIFICATION_NOT_FOUND", "Notification not found.");
        var changed = notification.MarkRead(clock.GetUtcNow());
        if (changed) await db.SaveChangesAsync(ct);
        return new(changed ? 1 : 0, await UnreadCountAsync(userId, null, ct));
    }

    public async Task<NotificationReadResult> MarkAllReadAsync(Guid userId, Guid? weddingId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var updated = await Visible(userId, weddingId).Where(x => x.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadAt, now), ct);
        return new(updated, await UnreadCountAsync(userId, null, ct));
    }

    private IQueryable<Notification> Visible(Guid userId, Guid? weddingId) =>
        db.Notifications.Where(n => n.RecipientUserId == userId && n.Channel == Notification.InApp
            && (weddingId == null || n.WeddingId == weddingId)
            && db.Weddings.Any(w => w.Id == n.WeddingId && w.Status != "ARCHIVED" && (w.OwnerUserId == userId
                || db.WeddingMembers.Any(m => m.WeddingId == w.Id && m.UserId == userId && m.Status == "ACTIVE"))));

    private static JsonElement Data(string content)
    {
        try { return JsonDocument.Parse(content).RootElement.Clone(); }
        catch (JsonException) { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    private static Guid? ReadGuid(JsonElement data, string property)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var guid) ? guid : null;
    }

    // Stored alerts sent before the seating contract changed still contain placeIds.
    private static IReadOnlyList<Guid> ReadGuestIds(JsonElement data) =>
        ReadGuidArray(data, data.ValueKind == JsonValueKind.Object && data.TryGetProperty("guestIds", out _) ? "guestIds" : "placeIds");

    private static IReadOnlyList<Guid> ReadGuidArray(JsonElement data, string property)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<Guid>();
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var guid))
                list.Add(guid);
        return list;
    }

    private static string ResolveNoSeatStatus(JsonElement data, HashSet<Guid> stillUnseated)
    {
        var ids = ReadGuestIds(data);
        if (ids.Count == 0) return NotificationBusinessStatuses.Resolved;
        return ids.Any(stillUnseated.Contains) ? NotificationBusinessStatuses.Pending : NotificationBusinessStatuses.Resolved;
    }

    private static string? ReadString(JsonElement data, string property)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? ResolveRsvpRequestStatus(JsonElement data, Dictionary<Guid, string> requestMap, HashSet<Guid> legacyPendingGuestIds)
    {
        if (ReadGuid(data, "requestId") is { } reqId && requestMap.TryGetValue(reqId, out var status))
            return status;
        if (ReadGuid(data, "guestId") is { } guestId)
            return legacyPendingGuestIds.Contains(guestId) ? NotificationBusinessStatuses.Pending : NotificationBusinessStatuses.Resolved;
        return null;
    }

    private static string MapGiftStatus(string giftStatus) => giftStatus switch
    {
        Gift.Pending or Gift.Claimed => NotificationBusinessStatuses.Pending,
        Gift.Paid => NotificationBusinessStatuses.Paid,
        Gift.Cancelled => NotificationBusinessStatuses.Cancelled,
        _ => NotificationBusinessStatuses.Resolved
    };
}
