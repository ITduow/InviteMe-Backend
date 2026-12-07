using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Api.Hubs;

[Authorize]
public sealed class WeddingHub(IWeddingPermissionService permissions, ISeatingDragLeaseService leases,
    IPlanningSeatingStore seating, IAccountStore accounts, IWeddingAccessReader access,
    BuilderPresenceRegistry builderPresence, ReceptionExecutionContext? receptionContext = null, InviteMeDbContext? db = null, ReceptionRealtimeRegistry? receptionRegistry = null) : Hub
{
    public async Task JoinWedding(Guid weddingId)
    {
        try
        {
            await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, Context.ConnectionAborted);
        }
        catch (ApplicationProblemException)
        {
            throw new HubException("WEDDING_ACCESS_DENIED");
        }
        var grant = await access.FindAsync(weddingId, UserId, Context.ConnectionAborted);
        if (grant is null || !grant.Allows(UserId, WeddingPermission.WEDDING_VIEW))
            throw new HubException("WEDDING_ACCESS_DENIED");
        if (grant.ReceptionIds is not null)
        {
            receptionRegistry?.Track(weddingId, UserId, Context.ConnectionId, GroupName(weddingId));
            foreach (var receptionId in grant.ReceptionIds)
            {
                var group = ReceptionUpdatesGroup(weddingId, receptionId);
                receptionRegistry?.Track(weddingId, UserId, Context.ConnectionId, group);
                await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
                var latest = await access.FindAsync(weddingId, UserId, Context.ConnectionAborted);
                if (latest is null || !latest.IsActiveCohost(UserId) || !latest.AllowsReception(receptionId))
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, CancellationToken.None);
            }
            return;
        }
        await JoinCoHostGroup(weddingId, GroupName(weddingId), WeddingPermission.WEDDING_VIEW, weddingWideEvents: true);
    }

    public async Task LeaveWedding(Guid weddingId)
    {
        leases.Disconnect(Context.ConnectionId, weddingId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(weddingId), Context.ConnectionAborted);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SeatingGroupName(weddingId), Context.ConnectionAborted);
        if (receptionRegistry is not null)
        {
            foreach (var group in receptionRegistry.RemoveConnection(weddingId, Context.ConnectionId))
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        }
    }

    public async Task<IReadOnlyList<BuilderPresenceDto>> JoinBuilder(Guid weddingId, Guid sessionId, string? displayName,
        string? pageId, string? sectionId)
    {
        await RequireBuilderOwner(weddingId);
        if (sessionId == Guid.Empty) throw new HubException("BUILDER_SESSION_INVALID");
        var location = new BuilderPresenceLocation(CleanToken(pageId, 100), CleanToken(sectionId, 100), null, "viewing");
        var group = GroupName(weddingId);
        await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        var snapshot = builderPresence.Join(weddingId, sessionId, UserId, Context.ConnectionId,
            CleanDisplayName(displayName), location);
        var own = snapshot.Single(item => item.SessionId == sessionId);
        await Clients.Caller.SendAsync("builderPresenceSnapshot", snapshot, Context.ConnectionAborted);
        await Clients.OthersInGroup(group).SendAsync("builderPresenceChanged", own, Context.ConnectionAborted);
        return snapshot;
    }

    public async Task UpdateBuilderPresence(Guid weddingId, Guid sessionId, string? displayName,
        string? pageId, string? sectionId, string? fieldPath, string? status)
    {
        await RequireBuilderOwner(weddingId);
        if (!builderPresence.AllowLocationUpdate(Context.ConnectionId)) return;
        var location = new BuilderPresenceLocation(CleanToken(pageId, 100), CleanToken(sectionId, 100),
            CleanFieldPath(fieldPath), CleanStatus(status));
        var update = builderPresence.Update(weddingId, sessionId, UserId, Context.ConnectionId,
            CleanDisplayName(displayName), location);
        if (!update.Changed || update.Presence is null) return;
        await Clients.OthersInGroup(GroupName(weddingId))
            .SendAsync("builderPresenceChanged", update.Presence, Context.ConnectionAborted);
    }

    public async Task<IReadOnlyList<BuilderPresenceDto>> HeartbeatBuilder(Guid weddingId, Guid sessionId)
    {
        await RequireBuilderOwner(weddingId);
        if (!builderPresence.Heartbeat(weddingId, sessionId, UserId, Context.ConnectionId))
            throw new HubException("BUILDER_SESSION_EXPIRED");
        return builderPresence.Snapshot(weddingId);
    }

    public async Task LeaveBuilder(Guid weddingId, Guid sessionId)
    {
        await RequireBuilderOwner(weddingId);
        if (!builderPresence.Leave(weddingId, sessionId, UserId, Context.ConnectionId)) return;
        await Clients.OthersInGroup(GroupName(weddingId))
            .SendAsync("builderPresenceLeft", sessionId, Context.ConnectionAborted);
    }

    public Task<SeatingDragSnapshot> GetSeatingDrags(Guid weddingId) => GetSeatingDragsCore(weddingId, null);
    public Task<SeatingDragSnapshot> GetReceptionSeatingDrags(Guid weddingId, Guid receptionId) => GetSeatingDragsCore(weddingId, receptionId);

    public async Task LeaveReceptionSeating(Guid weddingId, Guid receptionId)
    {
        leases.Disconnect(Context.ConnectionId, weddingId, receptionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SeatingGroupName(weddingId, receptionId), Context.ConnectionAborted);
    }

    private async Task<SeatingDragSnapshot> GetSeatingDragsCore(Guid weddingId, Guid? receptionId)
    {
        await RequireSeating(weddingId, false, receptionId);
        var grant = await access.FindAsync(weddingId, UserId, Context.ConnectionAborted);
        if (grant is not null && !grant.IsWeddingWide(UserId, WeddingPermission.SEATING_VIEW))
            return new(weddingId, 0, [], receptionId);
        if (receptionRegistry?.Join(SeatingGroupName(weddingId, receptionId), Context.ConnectionId) == false) throw new HubException("RECEPTION_UNAVAILABLE");
        await JoinCoHostGroup(weddingId, SeatingGroupName(weddingId, receptionId), WeddingPermission.SEATING_VIEW);
        if (receptionRegistry?.IsClosed(SeatingGroupName(weddingId, receptionId)) == true)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, SeatingGroupName(weddingId, receptionId), Context.ConnectionAborted);
            throw new HubException("RECEPTION_UNAVAILABLE");
        }
        return leases.Snapshot(weddingId, receptionId);
    }

    public Task<SeatingDragLease> StartSeatingDrag(Guid weddingId, IReadOnlyList<Guid> placeIds) => StartSeatingDragCore(weddingId, null, placeIds);
    public Task<SeatingDragLease> StartReceptionSeatingDrag(Guid weddingId, Guid receptionId, IReadOnlyList<Guid> placeIds) => StartSeatingDragCore(weddingId, receptionId, placeIds);

    private async Task<SeatingDragLease> StartSeatingDragCore(Guid weddingId, Guid? receptionId, IReadOnlyList<Guid> placeIds)
    {
        await RequireSeating(weddingId, true, receptionId);
        if (placeIds.Count is < 1 or > 500) throw new HubException("INVALID_DRAG_PLACES");
        // Only places inside the caller's seating edit scope can be locked: a group co-host cannot hold other groups' guests.
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_EDIT, Context.ConnectionAborted);
        var plan = await seating.GetScopedAsync(weddingId, Context.ConnectionAborted, scope.IsWeddingWide ? null : scope.GroupIds);
        if (placeIds.Any(id => !plan.Places.Any(p => p.Id == id)))
        {
            if (!scope.IsWeddingWide)
            {
                var fullPlan = await seating.GetAsync(weddingId, Context.ConnectionAborted);
                if (placeIds.All(id => fullPlan.Places.Any(p => p.Id == id)))
                    throw new HubException("SEATING_SCOPE_DENIED");
            }
            throw new HubException("PLACE_NOT_FOUND");
        }
        var account = await accounts.GetAsync(UserId, Context.ConnectionAborted);
        return Lease(() => leases.Acquire(weddingId, UserId, Context.ConnectionId, account?.DisplayName ?? "Cohost", placeIds, receptionId));
    }

    public Task<SeatingDragLease> RenewSeatingDrag(Guid weddingId, Guid token) => RenewSeatingDragCore(weddingId, null, token);
    public Task<SeatingDragLease> RenewReceptionSeatingDrag(Guid weddingId, Guid receptionId, Guid token) => RenewSeatingDragCore(weddingId, receptionId, token);

    private async Task<SeatingDragLease> RenewSeatingDragCore(Guid weddingId, Guid? receptionId, Guid token)
    {
        await RequireSeating(weddingId, true, receptionId);
        return Lease(() => leases.Renew(weddingId, token, UserId, Context.ConnectionId, receptionId));
    }

    public Task TargetSeatingDrag(Guid weddingId, Guid token, Guid? tableId, int? seatNumber) => TargetSeatingDragCore(weddingId, null, token, tableId, seatNumber);
    public Task TargetReceptionSeatingDrag(Guid weddingId, Guid receptionId, Guid token, Guid? tableId, int? seatNumber) => TargetSeatingDragCore(weddingId, receptionId, token, tableId, seatNumber);

    private async Task TargetSeatingDragCore(Guid weddingId, Guid? receptionId, Guid token, Guid? tableId, int? seatNumber)
    {
        await RequireSeating(weddingId, true, receptionId);
        if (tableId == Guid.Empty || seatNumber is < 1 or > 20 || (seatNumber != null && tableId == null))
            throw new HubException("INVALID_DRAG_TARGET");
        Lease(() => { leases.Target(weddingId, token, UserId, Context.ConnectionId, tableId, seatNumber, receptionId); return true; });
    }

    public Task EndSeatingDrag(Guid weddingId, Guid token) => EndSeatingDragCore(weddingId, null, token);
    public Task EndReceptionSeatingDrag(Guid weddingId, Guid receptionId, Guid token) => EndSeatingDragCore(weddingId, receptionId, token);

    private Task EndSeatingDragCore(Guid weddingId, Guid? receptionId, Guid token)
    {
        Lease(() => { leases.Release(weddingId, token, UserId, Context.ConnectionId, receptionId); return true; });
        return Task.CompletedTask;
    }

    public Task MoveSeatingPointer(Guid weddingId, Guid token, string anchor, double x, double y, long sequence)
        => QueuePointer(weddingId, null, token, anchor, x, y, sequence, null, null, false);

    public Task MoveSeatingPointerWithTarget(Guid weddingId, Guid token, string anchor, double x, double y, long sequence,
        Guid? tableId, int? seatNumber)
        => QueuePointer(weddingId, null, token, anchor, x, y, sequence, tableId, seatNumber, true);

    public Task MoveReceptionSeatingPointer(Guid weddingId, Guid receptionId, Guid token, string anchor, double x, double y, long sequence)
        => QueuePointer(weddingId, receptionId, token, anchor, x, y, sequence, null, null, false);

    public Task MoveReceptionSeatingPointerWithTarget(Guid weddingId, Guid receptionId, Guid token, string anchor, double x, double y, long sequence,
        Guid? tableId, int? seatNumber)
        => QueuePointer(weddingId, receptionId, token, anchor, x, y, sequence, tableId, seatNumber, true);

    private Task QueuePointer(Guid weddingId, Guid? receptionId, Guid token, string anchor, double x, double y, long sequence,
        Guid? tableId, int? seatNumber, bool hasTarget)
    {
        if (anchor is null || !double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1 || sequence < 0 ||
            !(anchor is "queue" or "board" || (anchor.StartsWith("table:", StringComparison.Ordinal) && Guid.TryParse(anchor[6..], out _))))
            throw new HubException("INVALID_DRAG_POINTER");
        if (tableId == Guid.Empty || seatNumber is < 1 or > 20 || (seatNumber != null && tableId == null))
            throw new HubException("INVALID_DRAG_TARGET");
        // The live lease already establishes permission and tab ownership. No DB lookup on pointer movement.
        Lease(() => { leases.QueuePointer(weddingId, token, UserId, Context.ConnectionId, anchor, x, y, sequence, tableId, seatNumber, hasTarget, receptionId); return true; });
        return Task.CompletedTask;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        receptionRegistry?.Forget(Context.ConnectionId);
        leases.Disconnect(Context.ConnectionId);
        if (builderPresence.LeaveConnection(Context.ConnectionId) is { } presence)
            await Clients.Group(GroupName(presence.WeddingId)).SendAsync("builderPresenceLeft", presence.SessionId);
        await base.OnDisconnectedAsync(exception);
    }

    private Guid UserId => Guid.Parse(Context.User!.FindFirst("sub")!.Value);
    private async Task JoinCoHostGroup(Guid weddingId, string group, WeddingPermission permission, bool weddingWideEvents = false)
    {
        receptionRegistry?.Track(weddingId, UserId, Context.ConnectionId, group);
        await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        var grant = await access.FindAsync(weddingId, UserId, Context.ConnectionAborted);
        if (grant is not null && grant.Allows(UserId, permission) &&
            ((weddingWideEvents && grant.ReceptionIds is null) || (!weddingWideEvents && grant.IsWeddingWide(UserId, permission))))
            return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, CancellationToken.None);
        throw new HubException("WEDDING_ACCESS_DENIED");
    }

    private async Task RequireSeating(Guid weddingId, bool edit, Guid? receptionId = null)
    {
        if (receptionId is { } rid)
        {
            if (receptionContext is not { Enabled: true } || db is null) throw new HubException("RECEPTION_NOT_FOUND");
            var active = await db.Set<WeddingReception>().AsNoTracking().AnyAsync(
                x => x.WeddingId == weddingId && x.Id == rid && x.Status == WeddingReceptionStatus.ACTIVE,
                Context.ConnectionAborted);
            if (!active) throw new HubException("RECEPTION_NOT_FOUND");
            receptionContext.Bind(weddingId, rid);
        }
        try
        {
            await permissions.RequireAsync(weddingId, WeddingPermission.SEATING_VIEW, Context.ConnectionAborted);
            if (edit) await permissions.RequireAsync(weddingId, WeddingPermission.SEATING_EDIT, Context.ConnectionAborted);
        }
        catch (ApplicationProblemException) { throw new HubException("SEATING_ACCESS_DENIED"); }
    }

    private async Task RequireBuilderOwner(Guid weddingId)
    {
        try
        {
            var userId = UserId;
            if (await access.FindAsync(weddingId, userId, Context.ConnectionAborted) is not { } grant || !grant.IsOwner(userId))
                throw new HubException("WEBSITE_OWNER_REQUIRED");
        }
        catch (ApplicationProblemException) { throw new HubException("WEDDING_ACCESS_DENIED"); }
        catch (FormatException) { throw new HubException("AUTHENTICATION_REQUIRED"); }
    }

    private static string CleanDisplayName(string? value)
    {
        var clean = new string((value ?? string.Empty).Where(character => !char.IsControl(character)).Take(40).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Người chỉnh sửa" : clean;
    }

    private static string? CleanToken(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = new string(value.Where(character => !char.IsControl(character)).Take(maxLength).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }

    private static string? CleanFieldPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = new string(value.Where(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '[' or ']' or ':')
            .Take(160).ToArray());
        return clean.Length == 0 ? null : clean;
    }

    private static string CleanStatus(string? value) => value is "editing" or "idle" ? value : "viewing";
    private static T Lease<T>(Func<T> action)
    {
        try { return action(); }
        catch (ApplicationProblemException error) { throw new HubException(error.Code); }
    }

    internal static string GroupName(Guid weddingId) => $"wedding:{weddingId:D}";
    internal static string ReceptionUpdatesGroup(Guid weddingId, Guid receptionId) => $"wedding:{weddingId:D}:reception:{receptionId:D}:updates";
    internal static string SeatingGroupName(Guid weddingId, Guid? receptionId = null) =>
        receptionId is { } rid ? $"seating:{weddingId:D}:{rid:D}" : $"seating:{weddingId:D}";
}
