using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Common.Authorization;
using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;

public sealed class AuthorizationTests
{
    [Fact]
    public void OwnerHasAllDefinedPermissions()
    {
        var owner = Guid.NewGuid();
        var access = new WeddingAccess(owner, false, new HashSet<WeddingPermission>());
        Assert.All(Enum.GetValues<WeddingPermission>(), permission => Assert.True(access.Allows(owner, permission)));
        Assert.False(access.Allows(owner, (WeddingPermission)999));
        Assert.False(access.Allows(Guid.Empty, WeddingPermission.WEDDING_VIEW));
    }

    [Fact]
    public void CohostOnlyHasExplicitPermissionsWhileActive()
    {
        var owner = Guid.NewGuid();
        var cohost = Guid.NewGuid();
        var access = new WeddingAccess(owner, true, new HashSet<WeddingPermission> { WeddingPermission.GUEST_VIEW });
        Assert.True(access.Allows(cohost, WeddingPermission.GUEST_VIEW));
        Assert.False(access.Allows(cohost, WeddingPermission.GIFT_VIEW));
        Assert.False((access with { IsActiveMember = false }).Allows(cohost, WeddingPermission.GUEST_VIEW));
    }

    [Fact]
    public void ActiveCohostSeesTheWeddingButGetsNothingElseImplicitly()
    {
        var owner = Guid.NewGuid();
        var cohost = Guid.NewGuid();
        var noGrants = new WeddingAccess(owner, true, new HashSet<WeddingPermission>());
        Assert.True(noGrants.Allows(cohost, WeddingPermission.WEDDING_VIEW));
        Assert.True(noGrants.IsWeddingWide(cohost, WeddingPermission.WEDDING_VIEW));
        Assert.All(Enum.GetValues<WeddingPermission>().Where(x => x != WeddingPermission.WEDDING_VIEW),
            permission => Assert.False(noGrants.Allows(cohost, permission)));
        Assert.False((noGrants with { IsActiveMember = false }).Allows(cohost, WeddingPermission.WEDDING_VIEW));

        // A group grant stays a group grant: seeing the wedding does not widen guest access.
        var groupGuests = new WeddingAccess(owner, true, new HashSet<WeddingPermission>(), new HashSet<WeddingPermission>(),
            new Dictionary<WeddingPermission, IReadOnlySet<GuestGroupKind>> { [WeddingPermission.GUEST_VIEW] = new HashSet<GuestGroupKind> { GuestGroupKind.RELATIVES } });
        Assert.True(groupGuests.Allows(cohost, WeddingPermission.WEDDING_VIEW));
        Assert.True(groupGuests.Allows(cohost, WeddingPermission.GUEST_VIEW));
        Assert.False(groupGuests.IsWeddingWide(cohost, WeddingPermission.GUEST_VIEW));
        Assert.False(groupGuests.Allows(cohost, WeddingPermission.CHECKIN_MANAGE));
    }

    [Fact]
    public void CheckInPermissionRequiresWeddingWideGrant()
    {
        var owner = Guid.NewGuid();
        var cohost = Guid.NewGuid();
        var groupOnly = new WeddingAccess(owner, true,
            new HashSet<WeddingPermission> { WeddingPermission.CHECKIN_MANAGE },
            new HashSet<WeddingPermission>(),
            new Dictionary<WeddingPermission, IReadOnlySet<GuestGroupKind>>
            { [WeddingPermission.CHECKIN_MANAGE] = new HashSet<GuestGroupKind> { GuestGroupKind.RELATIVES } });

        Assert.False(groupOnly.Allows(cohost, WeddingPermission.CHECKIN_MANAGE));
        Assert.True((groupOnly with
        {
            WeddingWidePermissions = new HashSet<WeddingPermission> { WeddingPermission.CHECKIN_MANAGE }
        }).Allows(cohost, WeddingPermission.CHECKIN_MANAGE));
    }

    [Fact]
    public async Task ServicePassesBothScopeKeysAndDeniesMissingWedding()
    {
        var wedding = Guid.NewGuid();
        var user = Guid.NewGuid();
        var reader = new AccessReader();
        var service = new WeddingPermissionService(new CurrentUser(user), reader);
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(
            () => service.RequireAsync(wedding, WeddingPermission.WEDDING_VIEW, default));
        Assert.Equal(ProblemKind.Forbidden, error.Kind);
        Assert.Equal((wedding, user), reader.LastRequest);
    }

    [Fact]
    public async Task AnonymousCannotQueryWeddingAccess()
    {
        var reader = new AccessReader();
        var service = new WeddingPermissionService(new CurrentUser(null), reader);
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(
            () => service.RequireAsync(Guid.NewGuid(), WeddingPermission.WEDDING_VIEW, default));
        Assert.Equal(ProblemKind.Unauthenticated, error.Kind);
        Assert.Null(reader.LastRequest);
    }

    [Fact]
    public async Task HasPermissionReturnsExpectedBoolean()
    {
        var user = Guid.NewGuid();
        var wedding = Guid.NewGuid();
        var reader = new AccessReader(new WeddingAccess(user, false, new HashSet<WeddingPermission>()));
        var service = new WeddingPermissionService(new CurrentUser(user), reader);

        Assert.False(await service.HasPermissionAsync(Guid.Empty, WeddingPermission.WEDDING_VIEW, default));
        Assert.True(await service.HasPermissionAsync(wedding, WeddingPermission.WEDDING_VIEW, default));
    }

    [Fact]
    public async Task GroupScopedPermissionAllowsOnlyGuestsInAssignedGroup()
    {
        var user = Guid.NewGuid();
        var wedding = Guid.NewGuid();
        var allowedGroup = GuestGroupKind.RELATIVES;
        var guestGroup = GuestGroupKind.FRIENDS;
        var access = new WeddingAccess(Guid.NewGuid(), true, new HashSet<WeddingPermission> { WeddingPermission.GUEST_VIEW },
            new HashSet<WeddingPermission>(), new Dictionary<WeddingPermission, IReadOnlySet<GuestGroupKind>>
            { [WeddingPermission.GUEST_VIEW] = new HashSet<GuestGroupKind> { allowedGroup } });
        var reader = new AccessReader(access, guestGroup);
        var service = new WeddingPermissionService(new CurrentUser(user), reader);

        var scope = await service.RequireScopeAsync(wedding, WeddingPermission.GUEST_VIEW, default);
        Assert.False(scope.IsWeddingWide);
        Assert.Equal([allowedGroup], scope.GroupIds);
        var denied = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            service.RequireGuestAsync(wedding, WeddingPermission.GUEST_VIEW, Guid.NewGuid(), default));
        Assert.Equal(ProblemKind.NotFound, denied.Kind);

        reader.GuestGroup = allowedGroup;
        await service.RequireGuestAsync(wedding, WeddingPermission.GUEST_VIEW, Guid.NewGuid(), default);
    }

    [Fact]
    public async Task ReceptionScopedAccessAndServiceEnforcePerPermissionReceptions()
    {
        var owner = Guid.NewGuid();
        var cohost = Guid.NewGuid();
        var wedding = Guid.NewGuid();
        var groom = Guid.NewGuid();
        var bride = Guid.NewGuid();

        var access = new WeddingAccess(
            owner,
            IsActiveMember: true,
            Permissions: new HashSet<WeddingPermission> { WeddingPermission.GUEST_VIEW, WeddingPermission.SEATING_VIEW },
            WeddingWidePermissions: new HashSet<WeddingPermission> { WeddingPermission.GUEST_VIEW, WeddingPermission.SEATING_VIEW },
            GroupPermissions: null,
            ReceptionIds: new HashSet<Guid> { groom, bride },
            PermissionReceptionIds: new Dictionary<WeddingPermission, IReadOnlySet<Guid>>
            {
                [WeddingPermission.GUEST_VIEW] = new HashSet<Guid> { groom },
                [WeddingPermission.SEATING_VIEW] = new HashSet<Guid> { bride }
            });

        Assert.True(access.AllowsReception(groom));
        Assert.True(access.AllowsReception(bride));
        Assert.False(access.AllowsReception(Guid.NewGuid()));
        Assert.Equal([groom], access.ReceptionsFor(WeddingPermission.GUEST_VIEW));
        Assert.Equal([bride], access.ReceptionsFor(WeddingPermission.SEATING_VIEW));
        Assert.Empty(access.ReceptionsFor(WeddingPermission.CHECKIN_MANAGE)!);

        var service = new WeddingPermissionService(new CurrentUser(cohost), new AccessReader(access));
        var guestScope = await service.RequireScopeAsync(wedding, WeddingPermission.GUEST_VIEW, default);
        Assert.True(guestScope.IsReceptionRestricted);
        Assert.True(guestScope.AllowsReception(groom));
        Assert.False(guestScope.AllowsReception(bride));

        var unrestricted = new WeddingPermissionScope(true, new HashSet<GuestGroupKind>());
        Assert.False(unrestricted.IsReceptionRestricted);
        Assert.True(unrestricted.AllowsReception(Guid.NewGuid()));
    }

    [Fact]
    public void CoHostReceptionGrantsReadsAndScrubsDeletedReceptions()
    {
        var groom = Guid.NewGuid();
        var bride = Guid.NewGuid();
        Assert.Empty(InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.Read(null));
        Assert.Null(InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.WithoutReception(null, groom));
        Assert.Null(InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.WithoutReception("   ", groom));

        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new InviteMe.Application.Features.Weddings.CoHosts.CoHostGrant(WeddingPermission.GUEST_VIEW, true, [], groom),
            new InviteMe.Application.Features.Weddings.CoHosts.CoHostGrant(WeddingPermission.SEATING_VIEW, true, [], bride)
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        var afterBrideDeleted = InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.WithoutReception(json, bride);
        Assert.NotNull(afterBrideDeleted);
        var remaining = Assert.Single(InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.Read(afterBrideDeleted));
        Assert.Equal((WeddingPermission.GUEST_VIEW, (Guid?)groom), (remaining.Permission, remaining.ReceptionId));

        Assert.Null(InviteMe.Infrastructure.Persistence.Adapters.CoHostReceptionGrants.WithoutReception(afterBrideDeleted, groom));
    }

    private sealed record CurrentUser(Guid? UserId) : ICurrentUser;
    private sealed class AccessReader(WeddingAccess? result = null, GuestGroupKind? guestGroup = null) : IWeddingAccessReader
    {
        public (Guid WeddingId, Guid UserId)? LastRequest { get; private set; }
        public GuestGroupKind? GuestGroup { get; set; } = guestGroup;
        public Task<WeddingAccess?> FindAsync(Guid weddingId, Guid userId, CancellationToken cancellationToken)
        {
            LastRequest = (weddingId, userId);
            return Task.FromResult(result);
        }
        public Task<GuestGroupKind?> FindGuestGroupIdAsync(Guid weddingId, Guid guestId, CancellationToken cancellationToken) => Task.FromResult(GuestGroup);
    }
}
