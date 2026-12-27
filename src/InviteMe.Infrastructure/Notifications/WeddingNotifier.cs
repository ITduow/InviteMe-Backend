using System.Text.Json;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Notifications;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Notifications;

/// <summary>
/// Adds in-app notifications to the caller's unit of work (the caller saves and commits), so a notification exists exactly
/// when the RSVP answer or gift it describes was saved.
/// RSVP: the couple and every active co-host allowed to view that guest's RSVP (wedding-wide or the guest's group).
/// Gifts: the couple only, since only the couple confirms gifts; never the account that did the action itself.
/// </summary>
public sealed class WeddingNotifier(InviteMeDbContext db, IWeddingAccessReader access, TimeProvider clock)
{
    public async Task RsvpAsync(Guid weddingId, InviteMe.Domain.Guests.GuestGroupKind? guestGroupId, string type, RsvpNotificationData data, CancellationToken ct)
    {
        var content = JsonSerializer.Serialize(data, RsvpNotifications.Json);
        foreach (var userId in await RsvpViewersAsync(weddingId, guestGroupId, ct))
            db.Add(Notification.ForUser(weddingId, userId, type, content, clock.GetUtcNow()));
    }

    public async Task GiftAsync(Guid weddingId, string type, GiftNotificationData data, Guid? actor, CancellationToken ct)
    {
        var owner = await db.Weddings.AsNoTracking().Where(x => x.Id == weddingId).Select(x => (Guid?)x.OwnerUserId).SingleOrDefaultAsync(ct);
        if (owner is not { } ownerId || ownerId == actor) return;
        db.Add(Notification.ForUser(weddingId, ownerId, type, JsonSerializer.Serialize(data, RsvpNotifications.Json), clock.GetUtcNow()));
    }

    /// <summary>
    /// Emits day-of-event reception notifications to the wedding owner and active co-hosts with any of the required permissions.
    /// Applies anti-spam deduplication for milestone/alert types so concurrent reception counters never flood the bell.
    /// </summary>
    public async Task ReceptionAsync(
        Guid weddingId,
        string type,
        ReceptionNotificationData data,
        IReadOnlyCollection<WeddingPermission> coHostPermissions,
        Guid? excludeActorId,
        CancellationToken ct)
    {
        if (!await IsEnabledForReceptionAsync(weddingId, type, data.ReceptionId, ct)) return;
        if (await IsDuplicateReceptionAlertAsync(weddingId, type, data, ct)) return;
        var recipients = await ReceptionRecipientsAsync(weddingId, coHostPermissions, excludeActorId, ct);
        if (recipients.Count == 0) return;
        var content = JsonSerializer.Serialize(data, RsvpNotifications.Json);
        var now = clock.GetUtcNow();
        foreach (var userId in recipients)
            db.Add(Notification.ForUser(weddingId, userId, type, content, now));
    }

    private async Task<bool> IsEnabledForReceptionAsync(Guid weddingId, string type, Guid? receptionId, CancellationToken ct)
    {
        if (receptionId is not { } rid) return true;
        var settings = await db.Set<WeddingReception>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Id == rid && r.WeddingId == weddingId)
            .Select(r => new ReceptionNotificationSettings(r.NotifyOnReceptionStart, r.NotifyOnVipArrival, r.NotifyOnCheckInExceptions))
            .SingleOrDefaultAsync(ct);
        return settings is null || ReceptionNotifications.IsEnabledBySettings(type, settings);
    }

    private async Task<bool> IsDuplicateReceptionAlertAsync(Guid weddingId, string type, ReceptionNotificationData data, CancellationToken ct)
    {
        if (type == NotificationTypes.ReceptionStarted)
        {
            var existing = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.ReceptionStarted && n.Channel == Notification.InApp)
                .Select(n => n.Content)
                .ToListAsync(ct);
            return existing.Any(c => MatchesReception(c, data.ReceptionId));
        }
        if (type == NotificationTypes.CapacityExceeded)
        {
            var unread = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.CapacityExceeded && n.Channel == Notification.InApp && n.ReadAt == null)
                .Select(n => n.Content)
                .ToListAsync(ct);
            return unread.Any(c => MatchesReception(c, data.ReceptionId));
        }
        if (type == NotificationTypes.CheckInNoSeat && data.GuestId is { } guestId)
        {
            var guestToken = $"\"{guestId:D}\"";
            var unread = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.CheckInNoSeat && n.Channel == Notification.InApp && n.ReadAt == null)
                .Select(n => n.Content)
                .ToListAsync(ct);
            return unread.Any(c => c.Contains(guestToken, StringComparison.OrdinalIgnoreCase) && MatchesReception(c, data.ReceptionId));
        }
        if (type == NotificationTypes.ArrivalMilestone && data.Milestone is { } milestone)
        {
            var milestoneToken = $"\"milestone\":{milestone}";
            var existing = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.ArrivalMilestone && n.Channel == Notification.InApp)
                .Select(n => n.Content)
                .ToListAsync(ct);
            return existing.Any(c => c.Contains(milestoneToken, StringComparison.OrdinalIgnoreCase) && MatchesReception(c, data.ReceptionId));
        }
        if (type == NotificationTypes.DuplicateQrAlert && data.GuestId is { } dupGuestId)
        {
            var guestToken = $"\"{dupGuestId:D}\"";
            var recentCutoff = clock.GetUtcNow() - TimeSpan.FromMinutes(5);
            var recent = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.DuplicateQrAlert && n.Channel == Notification.InApp
                    && (n.ReadAt == null || n.CreatedAt >= recentCutoff))
                .Select(n => n.Content)
                .ToListAsync(ct);
            return recent.Any(c => c.Contains(guestToken, StringComparison.OrdinalIgnoreCase) && MatchesReception(c, data.ReceptionId));
        }
        if (type == NotificationTypes.ExceptionArrival && data.GuestId is { } exGuestId)
        {
            var guestToken = $"\"{exGuestId:D}\"";
            var unread = await db.Notifications.AsNoTracking()
                .Where(n => n.WeddingId == weddingId && n.NotificationType == NotificationTypes.ExceptionArrival && n.Channel == Notification.InApp && n.ReadAt == null)
                .Select(n => n.Content)
                .ToListAsync(ct);
            return unread.Any(c => c.Contains(guestToken, StringComparison.OrdinalIgnoreCase) && MatchesReception(c, data.ReceptionId));
        }
        return false;
    }

    private static bool MatchesReception(string content, Guid? receptionId)
    {
        if (receptionId is null) return true;
        return content.Contains($"\"{receptionId.Value:D}\"", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<Guid>> ReceptionRecipientsAsync(
        Guid weddingId,
        IReadOnlyCollection<WeddingPermission> coHostPermissions,
        Guid? excludeActorId,
        CancellationToken ct)
    {
        var owner = await db.Weddings.AsNoTracking().Where(x => x.Id == weddingId).Select(x => (Guid?)x.OwnerUserId).SingleOrDefaultAsync(ct);
        if (owner is null) return [];
        var members = await db.WeddingMembers.AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == "ACTIVE")
            .Select(x => x.UserId).ToListAsync(ct);
        var recipients = new List<Guid>();
        if (excludeActorId != owner.Value) recipients.Add(owner.Value);
        foreach (var userId in members.Where(x => x != owner.Value && x != excludeActorId).Distinct())
        {
            if (coHostPermissions.Count == 0) continue;
            var grants = await access.FindAsync(weddingId, userId, ct);
            if (grants is null) continue;
            if (coHostPermissions.Any(p => grants.IsWeddingWide(userId, p)))
                recipients.Add(userId);
        }
        return recipients;
    }

    private async Task<IReadOnlyList<Guid>> RsvpViewersAsync(Guid weddingId, InviteMe.Domain.Guests.GuestGroupKind? guestGroupId, CancellationToken ct)
    {
        var owner = await db.Weddings.AsNoTracking().Where(x => x.Id == weddingId).Select(x => (Guid?)x.OwnerUserId).SingleOrDefaultAsync(ct);
        if (owner is null) return [];
        var members = await db.WeddingMembers.AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == "ACTIVE")
            .Select(x => x.UserId).ToListAsync(ct);
        var viewers = new List<Guid> { owner.Value };
        foreach (var userId in members.Where(x => x != owner.Value).Distinct())
        {
            var grants = await access.FindAsync(weddingId, userId, ct);
            if (grants is null || !grants.Allows(userId, WeddingPermission.RSVP_VIEW)) continue;
            if (grants.IsWeddingWide(userId, WeddingPermission.RSVP_VIEW)
                || guestGroupId is { } group && grants.GroupsFor(WeddingPermission.RSVP_VIEW).Contains(group))
                viewers.Add(userId);
        }
        return viewers;
    }
}
