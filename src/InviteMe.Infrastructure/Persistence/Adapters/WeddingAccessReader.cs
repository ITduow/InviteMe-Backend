using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class WeddingAccessReader(InviteMeDbContext db) : IWeddingAccessReader
{
    private static readonly Dictionary<string, WeddingPermission> PermissionMap =
        Enum.GetValues<WeddingPermission>().ToDictionary(x => x.ToString(), StringComparer.Ordinal);

    public async Task<WeddingAccess?> FindAsync(Guid weddingId, Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (weddingId == Guid.Empty || userId == Guid.Empty)
        {
            return null;
        }

        var rows = await BuildQuery(weddingId, userId).ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        if (rows[0].OwnerUserId != userId && rows[0].ReceptionGrantsJson is { } json)
            return ScopedAccess(rows[0].OwnerUserId, weddingId, json);

        var weddingPermissions = rows
            .Where(x => x.PermissionCode is not null && PermissionMap.ContainsKey(x.PermissionCode))
            .Select(x => PermissionMap[x.PermissionCode!])
            .ToHashSet();

        var groupRows = await (from member in db.WeddingMembers.AsNoTracking()
                               join user in db.Users.AsNoTracking() on member.UserId equals user.Id
                               join grant in db.WeddingMemberGroupPermissions.AsNoTracking() on member.Id equals grant.MemberId
                               join permission in db.Permissions.AsNoTracking() on grant.PermissionId equals permission.Id
                               where member.WeddingId == weddingId && member.UserId == userId && member.Status == "ACTIVE" &&
                                     user.Status == "ACTIVE" && grant.WeddingId == weddingId && permission.Scope == "WEDDING"
                               select new { permission.Code, grant.Group }).ToListAsync(cancellationToken);
        var groupPermissions = groupRows.Where(x => PermissionMap.ContainsKey(x.Code))
            .GroupBy(x => PermissionMap[x.Code])
            .ToDictionary(x => x.Key, x => (IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>)x.Select(row => row.Group).ToHashSet());

        IncludeGuestView(weddingPermissions, groupPermissions);
        var allPermissions = weddingPermissions.Concat(groupPermissions.Keys).ToHashSet();

        return new WeddingAccess(
            rows[0].OwnerUserId,
            rows[0].IsActiveMember,
            allPermissions,
            weddingPermissions,
            groupPermissions);
    }

    private static void IncludeGuestView(HashSet<WeddingPermission> wide,
        Dictionary<WeddingPermission, IReadOnlySet<GuestGroupKind>> groups)
    {
        if (wide.Contains(WeddingPermission.GUEST_EDIT))
            wide.Add(WeddingPermission.GUEST_VIEW);
        if (groups.TryGetValue(WeddingPermission.GUEST_EDIT, out var editableGroups))
            groups[WeddingPermission.GUEST_VIEW] = groups
                .GetValueOrDefault(WeddingPermission.GUEST_VIEW, new HashSet<GuestGroupKind>())
                .Concat(editableGroups).ToHashSet();
    }

    private WeddingAccess ScopedAccess(Guid ownerId, Guid weddingId, string json)
    {
        var grants = CoHostReceptionGrants.Read(json);
        var receptionIds = grants.Select(g => g.ReceptionId).OfType<Guid>().ToHashSet();
        var byPermission = grants.Where(g => g.ReceptionId.HasValue)
            .GroupBy(g => g.Permission)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<Guid>)g.Select(x => x.ReceptionId!.Value).ToHashSet());
        if (byPermission.TryGetValue(WeddingPermission.GUEST_EDIT, out var editableReceptions))
        {
            byPermission[WeddingPermission.GUEST_VIEW] = byPermission
                .GetValueOrDefault(WeddingPermission.GUEST_VIEW, new HashSet<Guid>())
                .Concat(editableReceptions)
                .ToHashSet();
        }
        var current = grants.Where(g => db.ReceptionContext?.WeddingId == weddingId &&
            g.ReceptionId == db.CurrentReceptionId).ToArray();
        var wide = current.Where(g => g.WeddingWide).Select(g => g.Permission).ToHashSet();
        var groups = current.Where(g => !g.WeddingWide).ToDictionary(g => g.Permission,
            g => (IReadOnlySet<GuestGroupKind>)g.GroupIds.ToHashSet());
        IncludeGuestView(wide, groups);
        return new WeddingAccess(ownerId, true, wide.Concat(groups.Keys).ToHashSet(), wide, groups, receptionIds, byPermission);
    }

    public Task<IReadOnlyDictionary<InviteMe.Domain.Guests.GuestGroupKind, string>> FindGroupNamesAsync(Guid weddingId, IReadOnlyCollection<InviteMe.Domain.Guests.GuestGroupKind> groupIds,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<InviteMe.Domain.Guests.GuestGroupKind, string>>(
            groupIds.ToDictionary(x => x, x => x.Vietnamese()));

    public async Task<InviteMe.Domain.Guests.GuestGroupKind?> FindGuestGroupIdAsync(Guid weddingId, Guid guestId, CancellationToken cancellationToken)
    {
        if (db.CurrentReceptionId is { } scopedReceptionId)
        {
            var scopedInvitationGroup = await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId && EF.Property<Guid?>(x, "ReceptionId") == scopedReceptionId)
                .Select(x => (InviteMe.Domain.Guests.GuestGroupKind?)x.Party!.Group)
                .SingleOrDefaultAsync(cancellationToken);
            if (scopedInvitationGroup.HasValue)
                return scopedInvitationGroup;

            return await db.Set<InviteMe.Domain.Guests.Party>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.ReceptionId == scopedReceptionId)
                .Select(x => (InviteMe.Domain.Guests.GuestGroupKind?)x.Group)
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (db.ReceptionContext?.IsRestrictedCoHost == true)
            return null;

        var fromInvitation = await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId)
            .Select(x => (InviteMe.Domain.Guests.GuestGroupKind?)x.Party!.Group)
            .SingleOrDefaultAsync(cancellationToken);
        if (fromInvitation.HasValue)
            return fromInvitation;

        return await db.Set<InviteMe.Domain.Guests.Party>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId)
            .Select(x => (InviteMe.Domain.Guests.GuestGroupKind?)x.Group)
            .SingleOrDefaultAsync(cancellationToken);
    }

    internal IQueryable<WeddingAccessRow> BuildQuery(Guid weddingId, Guid userId)
    {
        return from wedding in db.Weddings.AsNoTracking()
               from actor in db.Users.AsNoTracking().Where(x => x.Id == userId && x.Status == "ACTIVE")
               where wedding.Id == weddingId && wedding.Status != "ARCHIVED"
               from member in db.WeddingMembers.AsNoTracking()
                   .Where(x => x.WeddingId == wedding.Id && x.UserId == actor.Id && x.Status == "ACTIVE").DefaultIfEmpty()
               from grant in db.WeddingMemberPermissions.AsNoTracking()
                   .Where(x => member != null && x.MemberId == member.Id).DefaultIfEmpty()
               from permission in db.Permissions.AsNoTracking()
                   .Where(x => grant != null && x.Id == grant.PermissionId && x.Scope == "WEDDING").DefaultIfEmpty()
               select new WeddingAccessRow(
                   wedding.OwnerUserId,
                   member != null,
                   permission == null ? null : permission.Code,
                   member == null ? null : member.ReceptionGrantsJson);
    }
}

internal sealed record WeddingAccessRow(
    Guid OwnerUserId,
    bool IsActiveMember,
    string? PermissionCode,
    string? ReceptionGrantsJson);
