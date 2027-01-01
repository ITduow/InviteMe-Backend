using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Application.Features.Notifications;

/// <summary>
/// In-app notification kinds (notifications.notification_type, at most 30 characters). The client renders the text in the
/// viewer's language from the type and the JSON data, so nothing is stored pre-translated.
/// RSVP kinds go to the couple and to co-hosts who may view that guest's RSVP; gift kinds go to the couple, who confirms gifts.
/// </summary>
public static class NotificationTypes
{
    public const string RsvpSubmitted = "RSVP_SUBMITTED", RsvpUpdated = "RSVP_UPDATED", RsvpOverLimit = "RSVP_OVER_LIMIT",
        RsvpChangeRequested = "RSVP_CHANGE_REQUESTED",
        GiftClaimed = "GIFT_CLAIMED", GiftDeskPending = "GIFT_DESK_PENDING", GiftItemDeclared = "GIFT_ITEM_DECLARED",
        GiftReceived = "GIFT_RECEIVED", GiftUnmatched = "GIFT_UNMATCHED",
        ArrivalPendingReview = "ARRIVAL_PENDING_REVIEW",
        ReceptionStarted = "RECEPTION_STARTED",
        VipGuestArrived = "VIP_GUEST_ARRIVED",
        CheckInNoSeat = "CHECKIN_NO_SEAT",
        ReserveTableOpened = "RESERVE_TABLE_OPENED",
        CapacityExceeded = "CAPACITY_EXCEEDED",
        ArrivalMilestone = "ARRIVAL_MILESTONE",
        ExceptionArrival = "EXCEPTION_ARRIVAL",
        DuplicateQrAlert = "DUPLICATE_QR_ALERT";

    public static readonly IReadOnlySet<string> Gifts = new HashSet<string> { GiftClaimed, GiftDeskPending, GiftItemDeclared, GiftReceived, GiftUnmatched };
    public static readonly IReadOnlySet<string> ActionRequired = new HashSet<string>
    {
        RsvpChangeRequested, GiftClaimed, GiftDeskPending, GiftItemDeclared, GiftUnmatched,
        ArrivalPendingReview, CheckInNoSeat, CapacityExceeded, ExceptionArrival
    };
}

public static class NotificationCategories
{
    public const string All = "ALL", ActionRequired = "ACTION_REQUIRED", Updates = "UPDATES";
    public static readonly IReadOnlySet<string> Valid = new HashSet<string>(StringComparer.Ordinal) { All, ActionRequired, Updates };
    public static string CategoryOf(string type) => NotificationTypes.ActionRequired.Contains(type) ? ActionRequired : Updates;
}

public static class NotificationBusinessStatuses
{
    public const string Pending = "PENDING", Approved = "APPROVED", Rejected = "REJECTED",
        Superseded = "SUPERSEDED", Paid = "PAID", Cancelled = "CANCELLED", Resolved = "RESOLVED";
}

/// <summary>RSVP notification data: who answered, the answer and how many people (MaxAllowedGuests = the invitation's threshold).</summary>
public sealed record RsvpNotificationData(Guid GuestId, string GuestName, string Decision, int People, int MaxAllowedGuests,
    Guid? ReceptionId = null, string? ReceptionName = null, Guid? RequestId = null);

/// <summary>Gift notification data: the gift, who gave it, how and how much (null = not counted yet), or the present a guest declared.
/// The couple checks the money themselves.</summary>
public sealed record GiftNotificationData(Guid GiftId, string? GiverName, string Method, long? Amount, string? ItemName = null,
    Guid? ReceptionId = null, string? ReceptionName = null, Guid? TransactionId = null);

/// <summary>Day-of-event reception notification data: check-in milestones, VIP arrival, unseated guests, reserve tables and capacity alerts.</summary>
public sealed record ReceptionNotificationData(
    Guid? ReceptionId = null,
    string? ReceptionName = null,
    Guid? GuestId = null,
    string? GuestName = null,
    int? People = null,
    Guid? ArrivalId = null,
    Guid? TableId = null,
    string? TableName = null,
    int? Capacity = null,
    int? OverCapacityBy = null,
    string? Group = null,
    string? ActorName = null,
    IReadOnlyList<Guid>? PlaceIds = null,
    int? Milestone = null,
    int? ArrivedCount = null,
    int? ExpectedCount = null,
    int? MinutesSinceFirstCheckIn = null);

public sealed record CheckInNotificationContext(
    Guid? ReceptionId,
    string? ReceptionName,
    Guid GuestId,
    string GuestName,
    int CheckedInPeople,
    InviteMe.Domain.Guests.GuestGroupKind Group,
    bool IsFirstCheckIn,
    IReadOnlyList<Guid> UnseatedPlaceIds,
    string? TableName,
    int OverCapacityBy,
    int PreviousArrived = 0,
    int CurrentArrived = 0,
    int ExpectedGuestCount = 0,
    bool IsExceptionArrival = false);

public sealed record ReceptionNotificationSettings(
    bool NotifyOnReceptionStart = true,
    bool NotifyOnVipArrival = true,
    bool NotifyOnCheckInExceptions = true)
{
    public static readonly ReceptionNotificationSettings AllEnabled = new();
}

/// <summary>
/// Pure day-of-event notification decision rules. Avoids spamming the bell on every normal check-in:
/// only emits milestones (first arrival, 25/50/75/90/100%), VIP/Family arrivals, duplicate QR warnings,
/// and actionable exceptions (no seat, declined/released guest arrival, over capacity).
/// </summary>
public static class ReceptionNotifications
{
    public static readonly int[] ArrivalMilestones = [25, 50, 75, 90, 100];
    public static readonly TimeSpan DuplicateQrAlertCooldown = TimeSpan.FromMinutes(2);

    public static bool IsEnabledBySettings(string type, ReceptionNotificationSettings settings) => type switch
    {
        NotificationTypes.ReceptionStarted or NotificationTypes.ArrivalMilestone => settings.NotifyOnReceptionStart,
        NotificationTypes.VipGuestArrived => settings.NotifyOnVipArrival,
        NotificationTypes.CheckInNoSeat or NotificationTypes.ArrivalPendingReview
            or NotificationTypes.ExceptionArrival or NotificationTypes.CapacityExceeded
            or NotificationTypes.ReserveTableOpened or NotificationTypes.DuplicateQrAlert => settings.NotifyOnCheckInExceptions,
        _ => true
    };

    public static bool IsVipGroup(InviteMe.Domain.Guests.GuestGroupKind group) =>
        group is InviteMe.Domain.Guests.GuestGroupKind.VIP or InviteMe.Domain.Guests.GuestGroupKind.FAMILY;

    /// <summary>Returns the highest milestone (25/50/75/90/100%) newly crossed by this check-in, or null if none.</summary>
    public static int? CrossedMilestone(int previousArrived, int currentArrived, int expectedGuestCount)
    {
        if (expectedGuestCount <= 0 || currentArrived <= previousArrived) return null;
        var prevPct = Math.Max(0, previousArrived) * 100 / expectedGuestCount;
        var currPct = Math.Max(0, currentArrived) * 100 / expectedGuestCount;
        int? crossed = null;
        foreach (var m in ArrivalMilestones)
        {
            if (prevPct < m && currPct >= m) crossed = m;
        }
        return crossed;
    }

    public static IReadOnlyList<(string Type, ReceptionNotificationData Data)> ForCheckIn(CheckInNotificationContext ctx)
    {
        var list = new List<(string Type, ReceptionNotificationData Data)>(6);
        if (ctx.IsFirstCheckIn)
        {
            list.Add((NotificationTypes.ReceptionStarted, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                GuestId: ctx.GuestId, GuestName: ctx.GuestName, People: ctx.CheckedInPeople)));
        }
        if (IsVipGroup(ctx.Group))
        {
            list.Add((NotificationTypes.VipGuestArrived, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                GuestId: ctx.GuestId, GuestName: ctx.GuestName, People: ctx.CheckedInPeople,
                TableName: ctx.TableName, Group: ctx.Group.ToString())));
        }
        if (ctx.IsExceptionArrival)
        {
            list.Add((NotificationTypes.ExceptionArrival, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                GuestId: ctx.GuestId, GuestName: ctx.GuestName, People: ctx.CheckedInPeople,
                PlaceIds: ctx.UnseatedPlaceIds.Count > 0 ? ctx.UnseatedPlaceIds : null)));
        }
        if (ctx.UnseatedPlaceIds.Count > 0)
        {
            list.Add((NotificationTypes.CheckInNoSeat, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                GuestId: ctx.GuestId, GuestName: ctx.GuestName, People: ctx.UnseatedPlaceIds.Count,
                PlaceIds: ctx.UnseatedPlaceIds)));
        }
        if (ctx.OverCapacityBy > 0)
        {
            list.Add((NotificationTypes.CapacityExceeded, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                GuestId: ctx.GuestId, GuestName: ctx.GuestName, OverCapacityBy: ctx.OverCapacityBy)));
        }
        if (CrossedMilestone(ctx.PreviousArrived, ctx.CurrentArrived, ctx.ExpectedGuestCount) is { } milestone)
        {
            list.Add((NotificationTypes.ArrivalMilestone, new(
                ReceptionId: ctx.ReceptionId, ReceptionName: ctx.ReceptionName,
                Milestone: milestone, ArrivedCount: ctx.CurrentArrived, ExpectedCount: ctx.ExpectedGuestCount)));
        }
        return list;
    }

    public static (string Type, ReceptionNotificationData Data) ForArrivalPending(
        Guid? receptionId, string? receptionName, Guid arrivalId, string guestName, int people) =>
        (NotificationTypes.ArrivalPendingReview, new(
            ReceptionId: receptionId, ReceptionName: receptionName,
            ArrivalId: arrivalId, GuestName: guestName, People: people));

    public static (string Type, ReceptionNotificationData Data) ForExceptionArrival(
        Guid? receptionId, string? receptionName, Guid? arrivalId, Guid? guestId, string guestName, int people) =>
        (NotificationTypes.ExceptionArrival, new(
            ReceptionId: receptionId, ReceptionName: receptionName,
            ArrivalId: arrivalId, GuestId: guestId, GuestName: guestName, People: people));

    public static (string Type, ReceptionNotificationData Data)? ForDuplicateQrAlert(
        Guid? receptionId, string? receptionName, Guid guestId, string guestName, TimeSpan elapsedSincePreviousCheckIn)
    {
        if (elapsedSincePreviousCheckIn < DuplicateQrAlertCooldown) return null;
        var minutes = Math.Max(2, (int)Math.Round(elapsedSincePreviousCheckIn.TotalMinutes));
        return (NotificationTypes.DuplicateQrAlert, new(
            ReceptionId: receptionId, ReceptionName: receptionName,
            GuestId: guestId, GuestName: guestName, MinutesSinceFirstCheckIn: minutes));
    }

    public static (string Type, ReceptionNotificationData Data) ForReserveTableOpened(
        Guid? receptionId, string? receptionName, Guid tableId, string tableName, int capacity, string? actorName) =>
        (NotificationTypes.ReserveTableOpened, new(
            ReceptionId: receptionId, ReceptionName: receptionName,
            TableId: tableId, TableName: tableName, Capacity: capacity, ActorName: actorName));
}

public sealed record NotificationUnreadCounts(int Count, int ActionRequired, int Updates);

public sealed record NotificationDto(Guid Id, Guid WeddingId, string WeddingTitle, string Type, JsonElement Data,
    DateTimeOffset CreatedAt, DateTimeOffset? ReadAt,
    string Category = NotificationCategories.Updates,
    Guid? ReceptionId = null,
    string? ReceptionName = null,
    string? BusinessStatus = null,
    bool CanAct = false);

public sealed record NotificationPage(IReadOnlyList<NotificationDto> Items, int UnreadCount, int Page, int PageSize, int TotalCount,
    NotificationUnreadCounts? UnreadByCategory = null);

public sealed record NotificationReadResult(int Updated, int UnreadCount);

/// <summary>Which RSVP notification a guest's own answer produces (host-entered answers produce none).</summary>
public static class RsvpNotifications
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="previousVersion">RSVP version before the answer (0 = never answered).</param>
    /// <returns>null when nothing changed, e.g. the same answer sent again.</returns>
    public static (string Type, RsvpNotificationData Data)? For(RsvpWriteResult result, int previousVersion, string decision, int? people,
        string? receptionName = null)
    {
        var rsvp = result.Rsvp;
        if (result.Queued)
            return (NotificationTypes.RsvpChangeRequested,
                new(rsvp.GuestId, rsvp.RecipientName, decision, decision == "DECLINED" ? 0 : people ?? 1, rsvp.MaxAllowedGuests,
                    rsvp.ReceptionId, receptionName, rsvp.PendingRequest?.Id));
        if (rsvp.Version == previousVersion) return null;
        var data = new RsvpNotificationData(rsvp.GuestId, rsvp.RecipientName, rsvp.Status, rsvp.PartySize, rsvp.MaxAllowedGuests,
            rsvp.ReceptionId, receptionName);
        if (result.OverLimit) return (NotificationTypes.RsvpOverLimit, data);
        return (previousVersion == 0 ? NotificationTypes.RsvpSubmitted : NotificationTypes.RsvpUpdated, data);
    }
}

public interface INotificationStore
{
    /// <summary>Notifications of one account, newest first, only for weddings it still owns or co-hosts.</summary>
    Task<NotificationPage> ListAsync(Guid userId, Guid? weddingId, bool unreadOnly, string? category, int page, int pageSize, CancellationToken ct);
    Task<int> UnreadCountAsync(Guid userId, Guid? weddingId, CancellationToken ct);
    Task<NotificationUnreadCounts> UnreadCountsAsync(Guid userId, Guid? weddingId, CancellationToken ct);
    Task<NotificationReadResult> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct);
    Task<NotificationReadResult> MarkAllReadAsync(Guid userId, Guid? weddingId, CancellationToken ct);
}

public sealed class NotificationHandler(INotificationStore store, ICurrentUser user)
{
    public const int MaxPageSize = 50;

    public Task<NotificationPage> ListAsync(Guid? weddingId, bool unreadOnly, int page, int pageSize, CancellationToken ct,
        string? category = null)
    {
        if (page < 1 || pageSize is < 1 or > MaxPageSize)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_PAGE", $"Page must be 1 or more and page size 1 to {MaxPageSize}.");
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? NotificationCategories.All : category.Trim().ToUpperInvariant();
        if (!NotificationCategories.Valid.Contains(normalizedCategory))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_CATEGORY", "Category must be ALL, ACTION_REQUIRED, or UPDATES.");
        return store.ListAsync(User(), weddingId, unreadOnly, normalizedCategory, page, pageSize, ct);
    }

    public Task<int> UnreadCountAsync(Guid? weddingId, CancellationToken ct) => store.UnreadCountAsync(User(), weddingId, ct);

    public Task<NotificationUnreadCounts> UnreadCountsAsync(Guid? weddingId, CancellationToken ct) => store.UnreadCountsAsync(User(), weddingId, ct);

    public Task<NotificationReadResult> MarkReadAsync(Guid id, CancellationToken ct) => store.MarkReadAsync(User(), id, ct);

    public Task<NotificationReadResult> MarkAllReadAsync(Guid? weddingId, CancellationToken ct) => store.MarkAllReadAsync(User(), weddingId, ct);

    private Guid User() => user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
}
