using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class GuestSeatingMapTests
{
    private static readonly string ValidToken = new('a', 64);

    [Fact]
    public async Task PublicSeatingMapRejectsInvalidOrMissingTokenWithNotFound()
    {
        var handler = CreateHandler(new FakeGuestAccessStore(null, null));

        var bad = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.PublicSeatingMapAsync("short-token", CancellationToken.None));
        Assert.Equal(ProblemKind.NotFound, bad.Kind);
        Assert.Equal("INVITATION_UNAVAILABLE", bad.Code);

        var missing = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.PublicSeatingMapAsync(ValidToken, CancellationToken.None));
        Assert.Equal(ProblemKind.NotFound, missing.Kind);
    }

    [Fact]
    public async Task PublicSeatingMapReturnsEmptyWhenSeatingNotPublished()
    {
        var target = new GuestAccessTarget(Guid.NewGuid(), Guid.NewGuid(), "Nguyễn Văn An", "Bác");
        var handler = CreateHandler(new FakeGuestAccessStore(
            target,
            new GuestSeatingMapDto(target.RecipientName, target.Honorific, false, [])));

        var map = await handler.PublicSeatingMapAsync(ValidToken, CancellationToken.None);

        Assert.False(map.Published);
        Assert.Empty(map.Receptions);
        Assert.Equal("Nguyễn Văn An", map.RecipientName);
    }

    [Fact]
    public async Task PublicSeatingMapSanitizesUnusedPlacesAndHighlightsOnlyActiveAssignedTables()
    {
        var target = new GuestAccessTarget(Guid.NewGuid(), Guid.NewGuid(), "Nguyễn Văn An", "Bác");
        var table1Id = Guid.NewGuid();
        var table2Id = Guid.NewGuid();
        var table3Id = Guid.NewGuid();
        var receptionId = Guid.NewGuid();

        var rawMap = new GuestSeatingMapDto(
            target.RecipientName,
            target.Honorific,
            true,
            [
                new GuestReceptionSeatingMapDto(
                    receptionId,
                    "Tiệc nhà trai",
                    "White Palace",
                    DateTimeOffset.Parse("2026-12-20T11:00:00Z"),
                    "Asia/Ho_Chi_Minh",
                    [
                        new GuestSeatMapAssignmentDto(1, "Nguyễn Văn An", RsvpPlaceStatus.Used, table1Id, "Bàn 01", 2),
                        new GuestSeatMapAssignmentDto(2, "Trần Thị Bình", RsvpPlaceStatus.Unused, table2Id, "Bàn 02", 4),
                    ],
                    [
                        new GuestSeatingMapTableDto(table1Id, "Bàn 01", 10, "GROOM", 1, 1, "round", 300, 260, true, [2]),
                        new GuestSeatingMapTableDto(table2Id, "Bàn 02", 10, "GROOM", 1, 2, "round", 580, 260, true, [4]),
                        new GuestSeatingMapTableDto(table3Id, "Bàn 03", 10, "BRIDE", 1, 1, "twoSided", 900, 260, false, []),
                    ],
                    new GuestSeatingMapLayoutDto(
                        true,
                        2,
                        2,
                        new CanvasPoint(500, 40, 320, 80),
                        new Dictionary<string, CanvasZone>(),
                        [new CanvasObject("entry-1", "entrance", 500, 760, 120, 40)],
                        "JOINT")),
            ]);

        var handler = CreateHandler(new FakeGuestAccessStore(target, rawMap));
        var result = await handler.PublicSeatingMapAsync(ValidToken, CancellationToken.None);

        Assert.True(result.Published);
        var rec = Assert.Single(result.Receptions);
        Assert.Equal(2, rec.Seats.Count);

        // Active seat keeps table and seat number
        Assert.Equal(table1Id, rec.Seats[0].TableId);
        Assert.Equal("Bàn 01", rec.Seats[0].TableName);
        Assert.Equal(2, rec.Seats[0].SeatNumber);

        // UNUSED seat must have table and seat cleared
        Assert.Null(rec.Seats[1].TableId);
        Assert.Null(rec.Seats[1].TableName);
        Assert.Null(rec.Seats[1].SeatNumber);

        // Only table1 remains highlighted; table2 (which only held an UNUSED seat) is no longer highlighted
        var t1 = rec.Tables.Single(t => t.Id == table1Id);
        var t2 = rec.Tables.Single(t => t.Id == table2Id);
        var t3 = rec.Tables.Single(t => t.Id == table3Id);
        Assert.True(t1.IsMyTable);
        Assert.Equal([2], t1.MySeatNumbers);
        Assert.False(t2.IsMyTable);
        Assert.Empty(t2.MySeatNumbers);
        Assert.False(t3.IsMyTable);
        Assert.Empty(t3.MySeatNumbers);
    }

    private static GuestAccessHandler CreateHandler(IGuestAccessStore store) =>
        new(
            store,
            new StubQrRenderer(),
            new GuestLinkOptions("http://localhost:3000"),
            new StubPermissions(),
            new StubUser(),
            new StubPublisher(),
            new RequestValidation<PersonalQrQuery>([new PersonalQrQueryValidator()]),
            new RequestValidation<SeatLookupQuery>([new SeatLookupQueryValidator()]),
            new StubEntitlements());

    private sealed class FakeGuestAccessStore(GuestAccessTarget? target, GuestSeatingMapDto? map) : IGuestAccessStore
    {
        public Task<GuestAccessTarget?> FindAsync(string token, Guid? weddingId, CancellationToken ct) =>
            Task.FromResult(target);
        public Task<IReadOnlyList<ReceptionSeatDto>> SeatsAsync(Guid guestId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReceptionSeatDto>>([]);
        public Task<ReceptionPolicyDto> CheckInPolicyAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult(new ReceptionPolicyDto("OPTIONAL", true));
        public Task<SeatingPublicationDto> PublicationAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult(new SeatingPublicationDto(map?.Published ?? false, null, null));
        public Task<SeatingPublicationDto> SetPublishedAsync(Guid weddingId, Guid? actor, bool published, CancellationToken ct) =>
            Task.FromResult(new SeatingPublicationDto(published, null, actor));
        public Task<GuestSeatingMapDto> PublicSeatingMapForTargetAsync(GuestAccessTarget t, CancellationToken ct) =>
            Task.FromResult(map ?? new GuestSeatingMapDto(t.RecipientName, t.Honorific, false, []));
    }

    private sealed class StubQrRenderer : IQrCodeRenderer
    {
        public string RenderSvg(string text) => "<svg></svg>";
        public byte[] RenderPng(string text) => [];
    }

    private sealed class StubPermissions : IWeddingPermissionService
    {
        public Task<bool> HasPermissionAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task RequireAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<WeddingPermissionScope> RequireScopeAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken) =>
            Task.FromResult(new WeddingPermissionScope(true, new HashSet<GuestGroupKind>()));
    }

    private sealed class StubUser : ICurrentUser
    {
        public Guid? UserId => Guid.NewGuid();
    }

    private sealed class StubPublisher : IPlanningChangePublisher
    {
        public Task PublishAsync(Guid weddingId, PlanningChange change, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubEntitlements : IWeddingEntitlements
    {
        public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlanDto>>([]);
        public Task<WeddingPlanDto> GetAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task RequireFeatureAsync(Guid weddingId, PlanFeature feature, CancellationToken ct) => Task.CompletedTask;
        public Task RequireQuotaAsync(Guid weddingId, PlanQuota quota, int adding, CancellationToken ct) => Task.CompletedTask;
        public Task<PlanLimits> LimitsAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> BrandingBadgeForGuestAsync(string invitationToken, CancellationToken ct) => Task.FromResult(false);
        public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => Task.FromResult<bool?>(true);
    }
}
