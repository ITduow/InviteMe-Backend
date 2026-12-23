using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class CoHostInvitationStore(InviteMeDbContext db, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : ICoHostInvitationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<Guid?> GetWeddingOwnerIdAsync(Guid weddingId, CancellationToken ct) => db.Weddings.AsNoTracking()
        .Where(x => x.Id == weddingId).Select(x => (Guid?)x.OwnerUserId).SingleOrDefaultAsync(ct);

    public Task<string?> GetWeddingTitleAsync(Guid weddingId, CancellationToken ct) => db.Weddings.AsNoTracking()
        .Where(x => x.Id == weddingId).Select(x => x.Title).SingleOrDefaultAsync(ct);

    public async Task<Guid> CreateAsync(Guid weddingId, string email, string tokenHash, Guid actorId, DateTimeOffset expiresAt,
        IReadOnlyList<CoHostGrant> grants, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding not found.");
        if (wedding.OwnerUserId != actorId) throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage co-host invitations.");
        var groupIds = grants.Where(x => !x.WeddingWide).SelectMany(x => x.GroupIds).Distinct().ToArray();
        if (groupIds.Any(x => !Enum.IsDefined(x)))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "COHOST_GROUP_NOT_FOUND", "One or more groups do not belong to this wedding.");
        var normalized = email.Trim().ToUpperInvariant();
        var existingUser = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.NormalizedEmail == normalized && x.Status == "ACTIVE", ct);
        if (existingUser?.Id == actorId)
            throw new ApplicationProblemException(ProblemKind.Conflict, "OWNER_CANNOT_BE_COHOST", "The wedding owner cannot be invited as a co-host.");
        if (existingUser is not null && await db.WeddingMembers.AnyAsync(x => x.WeddingId == weddingId && x.UserId == existingUser.Id && x.MemberRole == "CO_HOST" && x.Status == "ACTIVE", ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "COHOST_ALREADY_ACTIVE", "This account is already an active co-host for this wedding.");
        var pending = await db.Set<CoHostInvitation>().Where(x => x.WeddingId == weddingId && x.NormalizedEmail == normalized && (x.Status == "PENDING" || x.Status == "SENT")).ToListAsync(ct);
        foreach (var old in pending) { old.Status = "REVOKED"; old.RevokedAt = DateTimeOffset.UtcNow; }
        // Re-inviting the same pending email replaces its old slot; check quota under the wedding lock after revoking it.
        if (pending.Count > 0) await db.SaveChangesAsync(ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.CoHosts, 1, ct);
        var invitation = new CoHostInvitation { Id = Guid.NewGuid(), WeddingId = weddingId, Email = email.Trim(), NormalizedEmail = normalized,
            TokenHash = tokenHash, InvitedBy = actorId, ExpiresAt = expiresAt, Status = "PENDING" };
        invitation.ReceptionGrantsJson = await CoHostReceptionGrants.ValidateAndSerializeAsync(db, weddingId, grants, ct);
        db.Add(invitation);
        var permissionCodes = grants.Select(x => x.Permission.ToString()).Distinct().ToArray();
        var permissions = await db.Permissions.Where(x => x.Scope == "WEDDING" && permissionCodes.Contains(x.Code)).ToDictionaryAsync(x => x.Code, ct);
        if (permissions.Count != permissionCodes.Length) throw new ApplicationProblemException(ProblemKind.BusinessRule, "PERMISSION_UNAVAILABLE", "One or more requested permissions are unavailable.");
        foreach (var grant in grants.Where(g => g.ReceptionId is null))
        {
            var permissionId = permissions[grant.Permission.ToString()].Id;
            if (grant.WeddingWide) db.Add(new CoHostInvitationGrant { Id = Guid.NewGuid(), InvitationId = invitation.Id, PermissionId = permissionId, ScopeType = "WEDDING" });
            else foreach (var group in grant.GroupIds)
                db.Add(new CoHostInvitationGrant { Id = Guid.NewGuid(), InvitationId = invitation.Id, PermissionId = permissionId, ScopeType = "GUEST_GROUP", Group = group });
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "cohost_invitations", invitation.Id, "COHOST_INVITATION_CREATED", actorId,
            metadata: JsonSerializer.Serialize(new { grants = grants.Select(x => new { permission = x.Permission.ToString(), x.WeddingWide, groupIds = x.GroupIds, x.ReceptionId }) }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return invitation.Id;
    }

    public async Task MarkSentAsync(Guid invitationId, CancellationToken ct)
    {
        await db.Set<CoHostInvitation>().Where(x => x.Id == invitationId && x.Status == "PENDING")
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, "SENT")
                .SetProperty(x => x.SentAt, DateTimeOffset.UtcNow), ct);
    }

    public async Task<CoHostInvitationDto?> GetForAcceptAsync(string tokenHash, Guid userId, CancellationToken ct)
    {
        var item = await (from invite in db.Set<CoHostInvitation>().AsNoTracking()
            join user in db.Users.AsNoTracking() on userId equals user.Id
            join wedding in db.Weddings.AsNoTracking() on invite.WeddingId equals wedding.Id
            where invite.TokenHash == tokenHash && (invite.Status == "PENDING" || invite.Status == "SENT") && invite.ExpiresAt > DateTimeOffset.UtcNow &&
                user.Status == "ACTIVE" && user.EmailConfirmed && user.NormalizedEmail == invite.NormalizedEmail
            select new { Invite = invite, wedding.Title }).SingleOrDefaultAsync(ct);
        if (item is null) return null;
        return await MapAsync(item.Invite, item.Title, ct);
    }

    public async Task AcceptAsync(string tokenHash, Guid userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var weddingId = await db.Set<CoHostInvitation>().Where(x => x.TokenHash == tokenHash)
            .Select(x => (Guid?)x.WeddingId).SingleOrDefaultAsync(ct);
        if (weddingId is null || await db.Weddings.FromSqlInterpolated(
            $"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct) is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "COHOST_INVITATION_NOT_FOUND", "Invitation is invalid, expired, or not available to this account.");
        var invite = await db.Set<CoHostInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.cohost_invitations WHERE \"TokenHash\"={tokenHash} FOR UPDATE").SingleOrDefaultAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId && x.Status == "ACTIVE" && x.EmailConfirmed, ct);
        if (invite is null || user is null || invite.NormalizedEmail != user.NormalizedEmail || invite.ExpiresAt <= DateTimeOffset.UtcNow || invite.Status is not ("PENDING" or "SENT"))
            throw new ApplicationProblemException(ProblemKind.NotFound, "COHOST_INVITATION_NOT_FOUND", "Invitation is invalid, expired, or not available to this account.");
        var member = await db.WeddingMembers.SingleOrDefaultAsync(x => x.WeddingId == invite.WeddingId && x.UserId == userId && x.MemberRole == "CO_HOST", ct);
        if (member?.Status == "ACTIVE") throw new ApplicationProblemException(ProblemKind.Conflict, "COHOST_ALREADY_ACTIVE", "This account is already an active co-host for this wedding.");
        if (member is null) { member = WeddingMember.Create(invite.WeddingId, userId, "CO_HOST", "ACTIVE"); db.Add(member); }
        else member.Activate();
        member.ReceptionGrantsJson = await CoHostReceptionGrants.ValidateAndSerializeAsync(db, invite.WeddingId,
            CoHostReceptionGrants.Read(invite.ReceptionGrantsJson), ct);
        await db.SaveChangesAsync(ct);
        var invitationGrants = await db.Set<CoHostInvitationGrant>().Where(x => x.InvitationId == invite.Id).ToListAsync(ct);
        var oldWedding = await db.WeddingMemberPermissions.Where(x => x.MemberId == member.Id).ToListAsync(ct);
        var oldGroup = await db.WeddingMemberGroupPermissions.Where(x => x.MemberId == member.Id).ToListAsync(ct);
        db.RemoveRange(oldWedding); db.RemoveRange(oldGroup);
        var permissionIds = invitationGrants.Select(x => x.PermissionId).Distinct().ToArray();
        foreach (var grant in invitationGrants.Where(x => x.ScopeType == "WEDDING"))
            db.Add(WeddingMemberPermission.Create(member.Id, grant.PermissionId));
        foreach (var grant in invitationGrants.Where(x => x.ScopeType == "GUEST_GROUP" && x.Group.HasValue))
            db.Add(new WeddingMemberGroupPermission { Id = Guid.NewGuid(), WeddingId = invite.WeddingId, MemberId = member.Id,
                PermissionId = grant.PermissionId, Group = grant.Group!.Value });
        invite.Status = "ACCEPTED"; invite.AcceptedAt = DateTimeOffset.UtcNow; invite.AcceptedUserId = userId;
        db.AuditLogs.Add(AuditLog.ForEntity(invite.WeddingId, "wedding_members", member.Id, "COHOST_INVITATION_ACCEPTED", userId,
            metadata: JsonSerializer.Serialize(new { invitationId = invite.Id, permissionIds }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<CoHostInvitationDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var items = await (from invite in db.Set<CoHostInvitation>().AsNoTracking()
            join wedding in db.Weddings.AsNoTracking() on invite.WeddingId equals wedding.Id
            where invite.WeddingId == weddingId orderby invite.CreatedAt descending
            select new { Invite = invite, wedding.Title }).ToListAsync(ct);
        var result = new List<CoHostInvitationDto>(items.Count);
        foreach (var item in items) result.Add(await MapAsync(item.Invite, item.Title, ct));
        return result;
    }

    public async Task RevokeAsync(Guid weddingId, Guid invitationId, Guid actorId, CancellationToken ct)
    {
        var weddingOwner = await GetWeddingOwnerIdAsync(weddingId, ct);
        if (weddingOwner != actorId) throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage co-host invitations.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var invite = await db.Set<CoHostInvitation>().FromSqlInterpolated(
            $"SELECT * FROM inviteme.cohost_invitations WHERE \"Id\"={invitationId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "COHOST_INVITATION_NOT_FOUND", "Invitation not found.");
        if (invite.Status is "ACCEPTED" or "REVOKED") return;
        invite.Status = "REVOKED"; invite.RevokedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "cohost_invitations", invitationId, "COHOST_INVITATION_REVOKED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<CoHostInvitationDto> MapAsync(CoHostInvitation invite, string title, CancellationToken ct)
    {
        if (invite.ReceptionGrantsJson is not null)
        {
            var receptionGrants = CoHostReceptionGrants.Read(invite.ReceptionGrantsJson);
            var ids = receptionGrants.Select(g => g.ReceptionId).OfType<Guid>().Distinct().ToArray();
            var names = await db.Set<WeddingReception>().Where(r => r.WeddingId == invite.WeddingId && ids.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => (string?)r.Name, ct);
            var scoped = receptionGrants.Select(g =>
            {
                var name = names.GetValueOrDefault(g.ReceptionId ?? Guid.Empty);
                return new CoHostInvitationGrantDto(g.Permission.ToString(), g.WeddingWide, g.GroupIds, g.ReceptionId, name, name);
            }).ToArray();
            return new(invite.Id, invite.WeddingId, invite.Email, invite.Status, invite.ExpiresAt, title, scoped);
        }

        var rows = await (from grant in db.Set<CoHostInvitationGrant>().AsNoTracking()
            join permission in db.Permissions.AsNoTracking() on grant.PermissionId equals permission.Id
            where grant.InvitationId == invite.Id
            select new { permission.Code, grant.ScopeType, grant.Group }).ToListAsync(ct);
        var grants = rows.GroupBy(x => x.Code).Select(g => new CoHostInvitationGrantDto(g.Key,
            g.Any(x => x.ScopeType == "WEDDING"), g.Where(x => x.Group.HasValue).Select(x => x.Group!.Value).Distinct().ToArray())).ToArray();
        return new(invite.Id, invite.WeddingId, invite.Email, invite.Status, invite.ExpiresAt, title, grants);
    }
}
