using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class CheckInAndSummaryFixesTests
{
    private const string Token = "ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34";
    private static readonly Guid WeddingId = Guid.NewGuid();
    private static readonly Guid ReceptionId = Guid.NewGuid();
    private static readonly Guid InvitationId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 11, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("ATTENDING", "ATTENDING", "ATTENDING")]
    [InlineData("MAYBE", "ATTENDING", "MAYBE")]
    [InlineData("PENDING", "ATTENDING", "NOT_RESPONDED")]
    [InlineData("PENDING", "PENDING", "NOT_RESPONDED")]
    [InlineData("DECLINED", "ATTENDING", "DECLINED")]
    [InlineData("DECLINED", "DECLINED", "DECLINED")]
    [InlineData(null, "PENDING", "NOT_RESPONDED")]
    [InlineData("PENDING", null, "NOT_RESPONDED")]
    public void ResolveGuestOriginalRsvpStatus_UsesPerPersonStatusAndNeverEmitsPending(
        string? personAttendanceStatus,
        string? partyRsvpStatus,
        string expected)
    {
        var actual = CheckInStatusRules.ResolveGuestOriginalRsvpStatus(personAttendanceStatus, partyRsvpStatus);
        Assert.Equal(expected, actual);
        Assert.NotEqual("PENDING", actual);
    }

    [Theory]
    [InlineData("ATTENDING", "ATTENDING")]
    [InlineData("MAYBE", "MAYBE")]
    [InlineData("PENDING", "NOT_RESPONDED")]
    [InlineData(null, "NOT_RESPONDED")]
    [InlineData("DECLINED", "DECLINED")]
    public void ResolveCompanionOriginalRsvpStatus_NormalizesPendingToNotResponded(
        string? partyRsvpStatus,
        string expected)
    {
        var actual = CheckInStatusRules.ResolveCompanionOriginalRsvpStatus(partyRsvpStatus);
        Assert.Equal(expected, actual);
        Assert.NotEqual("PENDING", actual);
    }

    [Fact]
    public async Task CheckInHandler_ForwardsDeclinedOverrideReasonAndValidatesLength()
    {
        var store = new RecordingReceptionStore();
        var handler = BuildHandler(store, [WeddingPermission.CHECKIN_MANAGE]);

        var result = await handler.CheckInAsync(
            WeddingId,
            new CheckInGuests(Token, null, [store.PlaceId], CapacityOverrideReason: null, DeclinedOverrideReason: "Khách đổi ý đến dự trực tiếp"),
            default);

        Assert.Equal("Khách đổi ý đến dự trực tiếp", store.CapturedDeclinedOverrideReason);
        var guest = Assert.Single(result.Guests);
        Assert.Equal(CheckInOutcome.CheckedIn, guest.Result);

        var tooLong = new string('x', 501);
        await Assert.ThrowsAsync<ValidationException>(() =>
            handler.CheckInAsync(
                WeddingId,
                new CheckInGuests(Token, null, [store.PlaceId], DeclinedOverrideReason: tooLong),
                default));
    }

    [Fact]
    public async Task CheckInHandler_WithDeclinedOverrideReason_StillRequiresCheckInManagePermission()
    {
        var store = new RecordingReceptionStore();
        var handler = BuildHandler(store, [WeddingPermission.GUEST_VIEW]);

        var err = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.CheckInAsync(
                WeddingId,
                new CheckInGuests(Token, null, [store.PlaceId], DeclinedOverrideReason: "Khách đến"),
                default));

        Assert.Equal(ProblemKind.Forbidden, err.Kind);
        Assert.Null(store.CapturedDeclinedOverrideReason);
    }

    [Fact]
    public void SeatingComparison_MarksAdmittedWalkInPlaceAsIsWalkInTrue()
    {
        var t1 = Guid.NewGuid();
        var gInvited = Guid.NewGuid();
        var pInvited = Guid.NewGuid();
        var gWalkIn = Guid.NewGuid();
        var pWalkIn = Guid.NewGuid();

        var baselinePlan = new PlanningSeatingDto(
            WeddingId,
            1,
            [new PlanningTableDto(t1, "T01", 10, GuestGroupKind.FAMILY, "GROOM", 1, 1)],
            [new PlanningGuestDto(gInvited, 1, "Nguyễn Văn An", null, 1, "GROOM", GuestGroupKind.FAMILY, null, null)],
            [new PlanningSeatingPlace(pInvited, gInvited, 1, new PlanningPersonDto(pInvited, "Nguyễn Văn An", "MEMBER", "ATTENDING"))],
            [new PlanningAssignmentDto(pInvited, t1, 1)]);

        var baseline = new SeatingBaselineDto(
            WeddingId,
            new SeatingBaselineMetaDto(Now.AddHours(-1), UserId, SeatingPlanBaseline.TriggerAutoOnReceptionStart, 1),
            SeatingComparisonEngine.BuildSnapshotPayload(baselinePlan));

        var currentPlan = new PlanningSeatingDto(
            WeddingId,
            2,
            baselinePlan.Tables,
            [
                .. baselinePlan.Guests,
                new PlanningGuestDto(gWalkIn, 1, "Khách Vãng Lai 1", null, 1, "UNSPECIFIED", GuestGroupKind.OTHER, null, null)
            ],
            [
                new PlanningSeatingPlace(pInvited, gInvited, 1, new PlanningPersonDto(pInvited, "Nguyễn Văn An", "MEMBER", "ATTENDING"), false, true),
                new PlanningSeatingPlace(pWalkIn, gWalkIn, 1, new PlanningPersonDto(pWalkIn, "Khách Vãng Lai 1", "MEMBER", "ATTENDING"), false, true, false, IsWalkIn: true)
            ],
            [
                new PlanningAssignmentDto(pInvited, t1, 1),
                new PlanningAssignmentDto(pWalkIn, t1, 2)
            ]);

        var comparison = SeatingComparisonEngine.Compare(baseline, currentPlan);
        var walkInRow = Assert.Single(comparison.Guests, g => g.GuestId == pWalkIn);
        Assert.Equal(SeatChangeKind.AddedNew, walkInRow.ChangeKind);
        Assert.True(walkInRow.IsWalkIn);
    }

    [Fact]
    public void PostReceptionSummaryCalculator_PreservesAllMathematicalInvariantsWithoutDoubleCounting()
    {
        var invMixed = Guid.NewGuid();
        var invManual = Guid.NewGuid();
        var invWalkIn = Guid.NewGuid();

        // Mixed party (4 invited members): 2 ATTENDING, 1 DECLINED, 1 PENDING (online RSVP)
        var gAtt1 = Guid.NewGuid();
        var gAtt2 = Guid.NewGuid();
        var gDec1 = Guid.NewGuid();
        var gPen1 = Guid.NewGuid();
        // Manual party (2 invited members): 1 MAYBE, 1 PENDING (host updated manually)
        var gMay1 = Guid.NewGuid();
        var gPen2 = Guid.NewGuid();
        // Counter-added: 1 companion on invMixed + 1 walk-in on invWalkIn
        var gComp = Guid.NewGuid();
        var gWalk = Guid.NewGuid();

        var mainTable = Guid.NewGuid();
        var reserveOpen = Guid.NewGuid();
        var reserveClosed = Guid.NewGuid();

        var input = new PostReceptionSummaryInput(
            Now: Now,
            Header: new PostReceptionHeaderDto(ReceptionId, WeddingId, "Lễ Thành Hôn", WeddingReceptionStatus.FINALIZED,
                Now.AddHours(-4), Now, "Asia/Ho_Chi_Minh", "White Palace", null, Now, UserId, "Chủ tiệc", 2),
            MaxCapacity: 20,
            Invitations:
            [
                new(invMixed, GuestGroupKind.FAMILY),
                new(invManual, GuestGroupKind.FRIENDS),
                new(invWalkIn, GuestGroupKind.OTHER)
            ],
            Guests:
            [
                new(gAtt1, invMixed, GuestGroupKind.FAMILY, "ATTENDING", GuestOrigin.HostInvited),
                new(gAtt2, invMixed, GuestGroupKind.FAMILY, "ATTENDING", GuestOrigin.HostInvited),
                new(gDec1, invMixed, GuestGroupKind.FAMILY, "DECLINED", GuestOrigin.HostInvited),
                new(gPen1, invMixed, GuestGroupKind.FAMILY, "PENDING", GuestOrigin.HostInvited),
                new(gMay1, invManual, GuestGroupKind.FRIENDS, "MAYBE", GuestOrigin.HostInvited),
                new(gPen2, invManual, GuestGroupKind.FRIENDS, "PENDING", GuestOrigin.HostInvited),
                new(gComp, invMixed, GuestGroupKind.FAMILY, "ATTENDING", GuestOrigin.WalkIn),
                new(gWalk, invWalkIn, GuestGroupKind.OTHER, "ATTENDING", GuestOrigin.WalkIn)
            ],
            Rsvps:
            [
                new(Guid.NewGuid(), invMixed, "ATTENDING", 2, 0, "WEDDING_GUEST"),
                new(Guid.NewGuid(), invManual, "MAYBE", 0, 1, "USER")
            ],
            PendingChangeRequests: [],
            CheckIns:
            [
                // Real check-ins: gAtt1 (confirmed), gPen1 (not responded), gDec1 (declined override), gComp (companion), gWalk (walk-in)
                new(gAtt1, invMixed, CheckInKind.Invited, CheckInMethod.Normal, "ATTENDING", null),
                new(gPen1, invMixed, CheckInKind.Invited, CheckInMethod.CounterVerified, "NOT_RESPONDED", null),
                new(gDec1, invMixed, CheckInKind.Invited, CheckInMethod.CounterVerified, "DECLINED", "Khách đổi ý đến"),
                new(gComp, invMixed, CheckInKind.InvitedCompanion, CheckInMethod.Normal, "ATTENDING", null),
                new(gWalk, invWalkIn, CheckInKind.WalkIn, CheckInMethod.Normal, null, null),
                // Demo check-in on gAtt2 MUST be excluded from summary!
                new(gAtt2, invMixed, CheckInKind.Invited, CheckInMethod.Normal, "ATTENDING", DemoMarkers.CheckIn)
            ],
            Arrivals:
            [
                new(ReceptionArrivalRecord.Official, 1),
                new(ReceptionArrivalRecord.ExceptionEntry, 2),
                new(ReceptionArrivalRecord.Waiting, 1),
                new(ReceptionArrivalRecord.NotAdmitted, 3)
            ],
            Tables:
            [
                new(mainTable, "T01", "GROOM", GuestGroupKind.FAMILY, 10, false, null, false, null),
                new(reserveOpen, "DP 01", "GROOM", GuestGroupKind.OTHER, 10, true, Now.AddHours(-1), false, null),
                new(reserveClosed, "DP 02", "GROOM", GuestGroupKind.OTHER, 10, true, null, false, null)
            ],
            Assignments:
            [
                new(mainTable, gAtt1),
                new(mainTable, gComp),
                new(reserveOpen, gWalk)
            ],
            Gifts:
            [
                // Confirmed PAID cash gift
                new(Gift.Cash, Gift.Paid, null, 1_000_000, Now),
                // Active pending cash envelope (still pending)
                new(Gift.Cash, Gift.Claimed, 500_000, null, Now),
                // Expired QR gift (>24h ago) MUST NOT be counted as pending reconciliation!
                new(Gift.Qr, Gift.Pending, 2_000_000, null, Now.AddHours(-2)),
                // Valid (not yet expired) QR gift
                new(Gift.Qr, Gift.Pending, 300_000, null, Now.AddHours(10)),
                // Cancelled gift
                new(Gift.Transfer, Gift.Cancelled, 900_000, null, Now)
            ],
            UnmatchedTransactionAmounts: [250_000],
            BaselineComparison: null);

        var summary = PostReceptionSummaryCalculator.Compute(input);

        // 1. Invited counts exclude counter-added walk-in & companion
        Assert.Equal(2, summary.Overview.InvitedParties);
        Assert.Equal(6, summary.Overview.InvitedPlaces);

        // 2. Demo check-in excluded: 5 real official check-ins + 2 exception people = 7 actual entered
        Assert.Equal(5, summary.Overview.CheckedInTotal);
        Assert.Equal(2, summary.Overview.ExceptionAdmittedPeople);
        Assert.Equal(7, summary.Overview.ActualEnteredTotal);
        Assert.Equal(1, summary.RsvpAnalysis.ConfirmedAndCheckedIn); // only gAtt1, NOT gAtt2 (demo) or gPen1!
        Assert.Equal(1, summary.RsvpAnalysis.ConfirmedWithoutCheckIn); // gAtt2
        Assert.Equal(0.5, summary.RsvpAnalysis.ConfirmedCheckInRate);
        Assert.Equal(1, summary.RsvpAnalysis.UnplannedArrivalsFromNotResponded); // gPen1
        Assert.Equal(1, summary.RsvpAnalysis.UnplannedArrivalsFromDeclined); // gDec1

        // 3. RSVP Source invariant: OnlinePlaces + ManualPlaces + NotRespondedSourcePlaces == InvitedPlaces (6)
        Assert.Equal(3, summary.RsvpAnalysis.OnlinePlaces); // gAtt1, gAtt2, gDec1
        Assert.Equal(1, summary.RsvpAnalysis.ManualPlaces); // gMay1
        Assert.Equal(2, summary.RsvpAnalysis.NotRespondedSourcePlaces); // gPen1 + gPen2
        Assert.Equal(
            summary.Overview.InvitedPlaces,
            summary.RsvpAnalysis.OnlinePlaces + summary.RsvpAnalysis.ManualPlaces + summary.RsvpAnalysis.NotRespondedSourcePlaces);

        // 4. GuestGroups match RsvpAnalysis exactly & CheckInRate <= 1.0 (uses ConfirmedAndCheckedIn / Confirmed)
        Assert.Equal(summary.Overview.InvitedPlaces, summary.GuestGroups.Sum(g => g.InvitedPlaces));
        Assert.Equal(summary.RsvpAnalysis.AttendingPlaces, summary.GuestGroups.Sum(g => g.ConfirmedPlaces));
        Assert.Equal(summary.RsvpAnalysis.MaybePlaces, summary.GuestGroups.Sum(g => g.MaybePlaces));
        Assert.Equal(summary.RsvpAnalysis.DeclinedPlaces, summary.GuestGroups.Sum(g => g.DeclinedPlaces));
        Assert.Equal(summary.RsvpAnalysis.NotRespondedPlaces, summary.GuestGroups.Sum(g => g.NotRespondedPlaces));
        Assert.Equal(summary.RsvpAnalysis.ConfirmedAndCheckedIn, summary.GuestGroups.Sum(g => g.ConfirmedAndCheckedIn));
        Assert.Equal(summary.CheckInAndArrival.InvitedPrimary, summary.GuestGroups.Sum(g => g.CheckedInInvited));

        var familyGroup = Assert.Single(summary.GuestGroups, g => g.Group == GuestGroupKind.FAMILY);
        Assert.Equal((4, 2, 0, 1, 1), (familyGroup.InvitedPlaces, familyGroup.ConfirmedPlaces, familyGroup.MaybePlaces, familyGroup.DeclinedPlaces, familyGroup.NotRespondedPlaces));
        Assert.Equal(3, familyGroup.CheckedInInvited); // gAtt1 + gPen1 + gDec1
        Assert.Equal(1, familyGroup.ConfirmedAndCheckedIn); // gAtt1 only!
        Assert.Equal(0.5, familyGroup.CheckInRate); // 1/2 = 0.5, NOT 3/2 = 1.5!

        // 5. Seating invariants: CheckedInWithAssignedSeat + CheckedInWithoutSeat == ActualEnteredTotal
        Assert.Equal(3, summary.SeatingAndCapacity.CheckedInWithAssignedSeat); // gAtt1, gComp, gWalk
        Assert.Equal(4, summary.SeatingAndCapacity.CheckedInWithoutSeat); // gPen1, gDec1 + 2 exception people
        Assert.Equal(
            summary.Overview.ActualEnteredTotal,
            summary.SeatingAndCapacity.CheckedInWithAssignedSeat + summary.SeatingAndCapacity.CheckedInWithoutSeat);

        // 6. Real WalkInSeats per table + reserve table reconciliation + ActiveTablesWithCheckedIn
        Assert.Equal(2, summary.SeatingAndCapacity.ReserveTables);
        Assert.Equal(1, summary.SeatingAndCapacity.OpenReserveTables);
        Assert.Equal(2, summary.SeatingAndCapacity.ActiveTablesWithCheckedIn); // mainTable + reserveOpen
        Assert.Equal(1, Assert.Single(summary.SeatingAndCapacity.Tables, t => t.TableId == mainTable).WalkInSeats); // gComp
        Assert.Equal(1, Assert.Single(summary.SeatingAndCapacity.Tables, t => t.TableId == reserveOpen).WalkInSeats); // gWalk
        Assert.Equal(0, Assert.Single(summary.SeatingAndCapacity.Tables, t => t.TableId == reserveClosed).WalkInSeats);

        // 7. GiftSummary excludes expired QR from pending reconciliation
        Assert.NotNull(summary.GiftSummary);
        Assert.Equal(1_000_000, summary.GiftSummary!.ConfirmedAmountVnd);
        Assert.Equal(2, summary.GiftSummary.PendingReconciliationCount); // cash envelope + valid QR (expired QR excluded!)
        Assert.Equal(800_000, summary.GiftSummary.PendingAmountVnd); // 500k + 300k
    }

    private static ReceptionHandler BuildHandler(RecordingReceptionStore store, WeddingPermission[] permissions) =>
        new(
            store,
            store,
            new GrantedPermissions(permissions),
            new StubCurrentUser(UserId),
            new RecordingChanges(),
            new RequestValidation<ReceptionSearchQuery>([new ReceptionSearchQueryValidator()]),
            new RequestValidation<CheckInGuests>([new CheckInGuestsValidator()]),
            new RequestValidation<AddWalkIn>([new AddWalkInValidator()]),
            new RequestValidation<VoidCheckIn>([new VoidCheckInValidator()]),
            new RequestValidation<ReleaseSeats>([new ReleaseSeatsValidator()]),
            new AllowAllEntitlements());

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public string? Email => "staff@example.com";
        public bool IsAuthenticated => true;
        public bool EmailConfirmed => true;
    }

    private sealed class RecordingReceptionStore : IReceptionStore, IGuestAccessStore
    {
        public Guid PlaceId { get; } = Guid.NewGuid();
        public string? CapturedDeclinedOverrideReason { get; private set; }

        public Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>
            Task.FromResult<ReceptionGuest?>(guestId == InvitationId ? new(InvitationId, "Nguyễn Văn An", "Anh") : null);
        public Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReceptionCandidate>>([]);
        public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<Guid>>(guestIds);
        public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, string? capacityOverrideReason, string? declinedOverrideReason, CancellationToken ct)
        {
            CapturedDeclinedOverrideReason = declinedOverrideReason;
            return Task.FromResult<IReadOnlyCollection<Guid>>(guestIds);
        }
        public Task<IReadOnlyList<CheckInGuestStats>> GuestStatsAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CheckInGuestStats>>([]);
        public Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid guestId, Guid actor, string reason, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<GuestAccessTarget?> FindAsync(string token, Guid? expectedWeddingId, CancellationToken ct) =>
            Task.FromResult<GuestAccessTarget?>(token == Token ? new(InvitationId, WeddingId, "Nguyễn Văn An", "Anh") : null);
        public Task<IReadOnlyList<ReceptionSeatDto>> SeatsAsync(Guid guestId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReceptionSeatDto>>([
                new(PlaceId, 1, "Nguyễn Văn An", RsvpPlaceStatus.Unused, "Bàn 1", 1, Now, CheckInKind.Invited, CheckInMethod.CounterVerified, "DECLINED")
            ]);
        public Task<ReceptionPolicyDto> CheckInPolicyAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult(new ReceptionPolicyDto("OPTIONAL", true));
        public Task<SeatingPublicationDto> PublicationAsync(Guid weddingId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SeatingPublicationDto> SetPublishedAsync(Guid weddingId, Guid? actor, bool published, CancellationToken ct) => throw new NotSupportedException();
    }
}
