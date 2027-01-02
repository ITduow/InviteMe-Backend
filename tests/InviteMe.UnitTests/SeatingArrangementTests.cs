using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;
public sealed class SeatingArrangementTests
{
    private static PlanningSeatingDto Source(int tableCount, params (int Size, GuestGroupKind Group)[] rows)
    {
        var guests = rows.Select((row,i) => new PlanningGuestDto(Guid.NewGuid(),1,$"Guest {i}",null,row.Size,"GROOM",row.Group,null,null)).ToArray();
        var places = guests.SelectMany((guest,i) => Enumerable.Range(1,rows[i].Size).Select(n => new PlanningSeatingPlace(Guid.NewGuid(),guest.Id,n,null))).ToArray();
        return new(Guid.NewGuid(),0,Enumerable.Range(0,tableCount).Select(i => new PlanningTableDto(Guid.NewGuid(),$"T{i+1}",10,null,"GROOM",i/2+1,i%2+1)).ToArray(),guests,places,[]);
    }

    [Fact]
    public void FullPlanKeepsOneHundredSeatsAndReportsFiveNewUnrespondedPlaces()
    {
        var source = Source(10, Enumerable.Repeat((1, GuestGroupKind.FAMILY), 105).ToArray());
        var assigned = source.Places.Take(100).Select((place, index) =>
            new PlanningAssignmentDto(place.Id, source.Tables[index / 10].Id, index % 10 + 1)).ToArray();
        source = source with { Assignments = assigned, CanvasLayout = new(false, new(), new(), null, [], "GROOM") };

        var preview = SeatingArranger.Preview(source, new(0));

        Assert.Equal(100, preview.PreservedCount);
        Assert.Equal(0, preview.NewlyAssignedCount);
        Assert.Empty(preview.ReleasedAssignments);
        Assert.Equal(5, preview.Unassigned.Sum(p => p.GuestIds.Count));
        Assert.Equal(assigned.OrderBy(a => a.GuestId), preview.Assignments);
    }

    [Fact]
    public void DeclinedPlacesStayOutOfTheQueueAndCheckedInPlacesKeepTheirSeats()
    {
        var source = Source(1, (3, GuestGroupKind.FAMILY));
        var tableId = source.Tables[0].Id;
        var checkedIn = new PlanningAssignmentDto(source.Places[0].Id, tableId, 1);
        var releasable = new PlanningAssignmentDto(source.Places[1].Id, tableId, 2);
        var preview = SeatingArranger.Preview(source with
        {
            Assignments = [checkedIn, releasable],
            Places = [source.Places[0] with { IsCheckedIn = true, IsDeclined = true },
                source.Places[1] with { IsDeclined = true }, source.Places[2] with { IsDeclined = true }]
        }, new(0));

        Assert.Equal(checkedIn, Assert.Single(preview.Assignments));
        Assert.Equal(releasable, Assert.Single(preview.ReleasedAssignments));
        Assert.Empty(preview.Unassigned);
    }

    [Fact]
    public void APersonMarkedAsNotComingIsNotSeatedAgainUnlessTheyCheckedIn()
    {
        var source = Source(1, (3, GuestGroupKind.FAMILY));
        var preview = SeatingArranger.Preview(source with
        {
            Places = [source.Places[0] with { SeatReleased = true }, source.Places[1],
                source.Places[2] with { SeatReleased = true, IsCheckedIn = true }]
        }, new(0));

        Assert.Equal(new[] { source.Places[1].Id, source.Places[2].Id }.Order(), preview.Assignments.Select(a => a.GuestId).Order());
        Assert.Empty(preview.Unassigned);
    }

    [Fact]
    public void ExistingTablesFitTwentySixPlacesInWholeRelationshipGroupsDeterministically()
    {
        var source=Source(3,(4,GuestGroupKind.RELATIVES),(3,GuestGroupKind.RELATIVES),(2,GuestGroupKind.RELATIVES),
            (4,GuestGroupKind.FRIENDS),(3,GuestGroupKind.FRIENDS),(2,GuestGroupKind.FRIENDS),
            (3,GuestGroupKind.COLLEAGUES),(2,GuestGroupKind.COLLEAGUES),(2,GuestGroupKind.COLLEAGUES),(1,GuestGroupKind.COLLEAGUES));
        var result=SeatingArranger.Preview(source,new(0));
        Assert.Equal(26,result.NewlyAssignedCount);Assert.Empty(result.Unassigned);Assert.Empty(source.Assignments);
        Assert.Equal(result.Assignments,SeatingArranger.Preview(source,new(0)).Assignments);
        Assert.Equal(26,result.Assignments.Select(a=>a.GuestId).Distinct().Count());
        foreach(var table in result.Assignments.GroupBy(a=>a.TableId))
        {
            Assert.InRange(table.Count(),1,10);
            Assert.Single(table.Select(a=>source.Guests.Single(g=>g.Id==source.Places.Single(p=>p.Id==a.GuestId).ReceptionInvitationId).Group).Distinct());
        }
        foreach(var guest in source.Guests)
            Assert.Single(result.Assignments.Where(a=>source.Places.Any(p=>p.ReceptionInvitationId==guest.Id&&p.Id==a.GuestId)).Select(a=>a.TableId).Distinct());
    }

    [Fact]
    public void FixedSeatAndPartiallySeatedInvitationRemainOnTheirTable()
    {
        var source=Source(2,(4,GuestGroupKind.RELATIVES),(4,GuestGroupKind.FRIENDS));
        var pinned=new PlanningAssignmentDto(source.Places[0].Id,source.Tables[0].Id,10);
        source=source with {Assignments=[pinned]};
        var result=SeatingArranger.Preview(source,new(0));
        Assert.Contains(pinned,result.Assignments);Assert.Equal(1,result.PreservedCount);Assert.Equal(7,result.NewlyAssignedCount);
        Assert.All(result.Assignments.Where(a=>source.Places.Take(4).Any(p=>p.Id==a.GuestId)),a=>Assert.Equal(source.Tables[0].Id,a.TableId));
    }

    [Fact]
    public void SearchCanImproveGreedyWithoutSplittingAndFallsBackSafelyAtItsLimit()
    {
        var source=Source(2,new[]{6,5,3,2,2,2}.Select(n=>(n,GuestGroupKind.OTHER)).ToArray());
        var result=SeatingArranger.Preview(source,new(0));Assert.Equal(20,result.NewlyAssignedCount);Assert.Empty(result.Unassigned);
        var bounded=SeatingArranger.Preview(source,new(0),0);
        Assert.Contains("SEARCH_LIMIT_REACHED",bounded.Warnings);
        Assert.Equal(20,bounded.NewlyAssignedCount+bounded.Unassigned.Sum(p=>p.GuestIds.Count));
        Assert.All(bounded.Assignments.GroupBy(a=>a.TableId),g=>Assert.InRange(g.Count(),1,10));
    }

    [Fact]
    public void LegacyTablesRequirePositionsButSharedGuestsCanBeSeated()
    {
        var source=Source(1,(2,GuestGroupKind.OTHER));
        var legacySource=source with {Tables=[source.Tables[0] with {Side=null,Row=null,Column=null}]};
        var legacy=SeatingArranger.Preview(legacySource,new(0));Assert.Equal(0,legacy.NewlyAssignedCount);Assert.Contains("TABLES_NEED_POSITIONS",legacy.Warnings);
        Assert.Equal("NO_TABLE_FITS",Assert.Single(legacy.Unassigned).Code);
        source=source with {Guests=[source.Guests[0] with {Side="MUTUAL"}]};
        Assert.Equal(2, SeatingArranger.Preview(source,new(0)).NewlyAssignedCount);
    }

    [Fact]
    public void ExistingManualSplitsStayFixedAndOppositeSidesCanBeSeated()
    {
        var source=Source(2,(3,GuestGroupKind.RELATIVES));
        var first=new PlanningAssignmentDto(source.Places[0].Id,source.Tables[0].Id,1);
        var second=new PlanningAssignmentDto(source.Places[1].Id,source.Tables[1].Id,1);
        var result=SeatingArranger.Preview(source with {Assignments=[first,second]},new(0));
        Assert.Equal("PARTY_ALREADY_SPLIT",Assert.Single(result.Unassigned).Code);Assert.Contains(first,result.Assignments);Assert.Contains(second,result.Assignments);
        var bride=source with {Guests=[source.Guests[0] with {Side="BRIDE"}]};
        Assert.Equal(3,SeatingArranger.Preview(bride,new(0)).NewlyAssignedCount);
    }

    [Fact]
    public void JointReceptionWithBothSidesPlacesBrideAndGroomPartiesOnMatchingSideTables()
    {
        var brideTableId = Guid.NewGuid();
        var groomTableId = Guid.NewGuid();
        var brideGuest = new PlanningGuestDto(Guid.NewGuid(), 1, "Nhà gái", null, 4, "BRIDE", GuestGroupKind.RELATIVES, null, null);
        var groomGuest = new PlanningGuestDto(Guid.NewGuid(), 1, "Nhà trai", null, 4, "GROOM", GuestGroupKind.RELATIVES, null, null);
        var places = Enumerable.Range(1, 4).Select(n => new PlanningSeatingPlace(Guid.NewGuid(), brideGuest.Id, n, null))
            .Concat(Enumerable.Range(1, 4).Select(n => new PlanningSeatingPlace(Guid.NewGuid(), groomGuest.Id, n, null)))
            .ToArray();
        var source = new PlanningSeatingDto(
            Guid.NewGuid(),
            0,
            [
                new PlanningTableDto(groomTableId, "Bàn Trai 1", 10, null, "GROOM", 1, 1),
                new PlanningTableDto(brideTableId, "Bàn Gái 1", 10, null, "BRIDE", 1, 1)
            ],
            [brideGuest, groomGuest],
            places,
            []);

        var result = SeatingArranger.Preview(source, new(0));
        Assert.Equal(8, result.NewlyAssignedCount);
        Assert.All(result.Assignments.Where(a => places.Take(4).Any(p => p.Id == a.GuestId)), a => Assert.Equal(brideTableId, a.TableId));
        Assert.All(result.Assignments.Where(a => places.Skip(4).Any(p => p.Id == a.GuestId)), a => Assert.Equal(groomTableId, a.TableId));
    }

    [Fact]
    public void ReleasedDeclinedSeatIsFilledByUnseatedCompanionOnSameTable()
    {
        var tableId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var primary = new PlanningSeatingPlace(Guid.NewGuid(), guestId, 1, new(Guid.NewGuid(), "Nguyễn Văn A", "MEMBER", "ATTENDING"));
        var declined = new PlanningSeatingPlace(Guid.NewGuid(), guestId, 2, new(Guid.NewGuid(), "Nguyễn Văn B", "MEMBER", "DECLINED"), IsDeclined: true);
        var companion = new PlanningSeatingPlace(Guid.NewGuid(), guestId, 3, new(Guid.NewGuid(), "Trần Thị C", "MEMBER", "ATTENDING"));
        var source = new PlanningSeatingDto(
            Guid.NewGuid(),
            1,
            [new PlanningTableDto(tableId, "T01", 2, GuestGroupKind.FRIENDS, "GROOM", 1, 1)],
            [new PlanningGuestDto(guestId, 1, "Nguyễn Văn A", null, 3, "GROOM", GuestGroupKind.FRIENDS, null, null)],
            [primary, declined, companion],
            [
                new PlanningAssignmentDto(primary.Id, tableId, 1),
                new PlanningAssignmentDto(declined.Id, tableId, 2)
            ],
            CanvasLayout: new(false, new(), new(), null, [], "JOINT"));

        var preview = SeatingArranger.Preview(source, new(1));

        Assert.Equal(declined.Id, Assert.Single(preview.ReleasedAssignments).GuestId);
        Assert.Equal(1, preview.PreservedCount);
        Assert.Equal(1, preview.NewlyAssignedCount);
        Assert.Empty(preview.Unassigned);
        var companionSeat = Assert.Single(preview.Assignments, a => a.GuestId == companion.Id);
        Assert.Equal(tableId, companionSeat.TableId);
        Assert.Equal(2, companionSeat.SeatNumber);
    }

    [Fact]
    public void AllowCrossGroupFillSeatsWalkInIntoReleasedDeclinedSeatWhileStrictModeKeepsTablePure()
    {
        var tableId = Guid.NewGuid();
        var friendsGuestId = Guid.NewGuid();
        var walkInGuestId = Guid.NewGuid();
        var attendingFriend = new PlanningSeatingPlace(Guid.NewGuid(), friendsGuestId, 1, new(Guid.NewGuid(), "Bạn A", "MEMBER", "ATTENDING"));
        var declinedFriend = new PlanningSeatingPlace(Guid.NewGuid(), friendsGuestId, 2, new(Guid.NewGuid(), "Bạn B", "MEMBER", "DECLINED"), IsDeclined: true);
        var walkIn = new PlanningSeatingPlace(Guid.NewGuid(), walkInGuestId, 1, new(Guid.NewGuid(), "Khách vãng lai 1", "MEMBER", "ATTENDING"), IsCheckedIn: true);

        var source = new PlanningSeatingDto(
            Guid.NewGuid(),
            2,
            [new PlanningTableDto(tableId, "T01", 2, GuestGroupKind.FRIENDS, "GROOM", 1, 1)],
            [
                new PlanningGuestDto(friendsGuestId, 1, "Bạn A", null, 2, "GROOM", GuestGroupKind.FRIENDS, null, null),
                new PlanningGuestDto(walkInGuestId, 1, "Khách vãng lai 1", null, 1, "UNSPECIFIED", GuestGroupKind.OTHER, null, null)
            ],
            [attendingFriend, declinedFriend, walkIn],
            [
                new PlanningAssignmentDto(attendingFriend.Id, tableId, 1),
                new PlanningAssignmentDto(declinedFriend.Id, tableId, 2)
            ],
            CanvasLayout: new(false, new(), new(), null, [], "JOINT"));

        var strict = SeatingArranger.Preview(source, new(2, AllowCrossGroupFill: false));
        Assert.Equal(declinedFriend.Id, Assert.Single(strict.ReleasedAssignments).GuestId);
        Assert.Equal(0, strict.NewlyAssignedCount);
        Assert.Equal(walkInGuestId, Assert.Single(strict.Unassigned).ReceptionInvitationId);

        var flexible = SeatingArranger.Preview(source, new(2, AllowCrossGroupFill: true));
        Assert.Equal(declinedFriend.Id, Assert.Single(flexible.ReleasedAssignments).GuestId);
        Assert.Equal(1, flexible.NewlyAssignedCount);
        Assert.Empty(flexible.Unassigned);
        var walkInSeat = Assert.Single(flexible.Assignments, a => a.GuestId == walkIn.Id);
        Assert.Equal(tableId, walkInSeat.TableId);
        Assert.Equal(2, walkInSeat.SeatNumber);
    }

    [Fact]
    public void FlexibleArrangeRespectsArrivalSeatsAndUsesOpenReserveOnlyNeverClosedReserve()
    {
        var mainId = Guid.NewGuid();
        var openReserveId = Guid.NewGuid();
        var closedReserveId = Guid.NewGuid();
        var seatedGuestId = Guid.NewGuid();
        var walkInGuestId = Guid.NewGuid();
        var seatedPlace = new PlanningSeatingPlace(Guid.NewGuid(), seatedGuestId, 1, new(Guid.NewGuid(), "Khách 1", "MEMBER", "ATTENDING"));
        var walkInPlace = new PlanningSeatingPlace(Guid.NewGuid(), walkInGuestId, 1, new(Guid.NewGuid(), "Vãng lai 1", "MEMBER", "ATTENDING"), IsCheckedIn: true);

        var source = new PlanningSeatingDto(
            Guid.NewGuid(),
            3,
            [
                new PlanningTableDto(mainId, "T01", 2, GuestGroupKind.FRIENDS, "GROOM", 1, 1),
                new PlanningTableDto(openReserveId, "DP 01", 2, null, "GROOM", 2, 1, IsReserve: true, ReserveOpenedAt: DateTimeOffset.UtcNow),
                new PlanningTableDto(closedReserveId, "DP 02", 10, null, "GROOM", 3, 1, IsReserve: true, ReserveOpenedAt: null)
            ],
            [
                new PlanningGuestDto(seatedGuestId, 1, "Khách 1", null, 1, "GROOM", GuestGroupKind.FRIENDS, null, null),
                new PlanningGuestDto(walkInGuestId, 1, "Vãng lai 1", null, 1, "UNSPECIFIED", GuestGroupKind.OTHER, null, null)
            ],
            [seatedPlace, walkInPlace],
            [new PlanningAssignmentDto(seatedPlace.Id, mainId, 1)],
            CanvasLayout: new(false, new(), new(), null, [], "JOINT"),
            ArrivalSeats: [new PlanningArrivalSeatDto(Guid.NewGuid(), mainId, 2, "Khách tạm")]);

        // Main table has seat 1 (seatedPlace) + seat 2 (ArrivalSeat), so it is full -> must fall back to openReserveId
        var preview = SeatingArranger.Preview(source, new(3, AllowCrossGroupFill: true));
        Assert.Equal(1, preview.NewlyAssignedCount);
        var placed = Assert.Single(preview.Assignments, a => a.GuestId == walkInPlace.Id);
        Assert.Equal(openReserveId, placed.TableId);
        Assert.Equal(1, placed.SeatNumber);

        // If the open reserve table is closed, walk-in must stay unassigned (never touch closed reserve tables)
        var allClosed = source with
        {
            Tables = [source.Tables[0], source.Tables[1] with { ReserveOpenedAt = null }, source.Tables[2]]
        };
        var blocked = SeatingArranger.Preview(allClosed, new(3, AllowCrossGroupFill: true));
        Assert.Equal(0, blocked.NewlyAssignedCount);
        Assert.Equal("NO_TABLE_FITS", Assert.Single(blocked.Unassigned).Code);
    }

    [Fact]
    public void MovePlacesValidatorEnforcesReleasePlaceIdsRules()
    {
        var validator = new ChangePlanningSeatingValidator();
        var tableId = Guid.NewGuid();
        var incoming = Guid.NewGuid();
        var declined = Guid.NewGuid();

        Assert.True(validator.Validate(new ChangePlanningSeating(1, "MOVE_PLACES", TableId: tableId, GuestIds: [incoming], ReleaseGuestIds: [declined])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MOVE_PLACES", TableId: null, GuestIds: [incoming], ReleaseGuestIds: [declined])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MOVE_PLACES", TableId: tableId, GuestIds: [incoming], ReleaseGuestIds: [incoming])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "DELETE_TABLE", TableId: tableId, ReleaseGuestIds: [declined])).IsValid);
    }
}
