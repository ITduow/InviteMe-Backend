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
        Assert.Equal(5, preview.Unassigned.Sum(p => p.PlaceIds.Count));
        Assert.Equal(assigned.OrderBy(a => a.PlaceId), preview.Assignments);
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
    public void ExistingTablesFitTwentySixPlacesInWholeRelationshipGroupsDeterministically()
    {
        var source=Source(3,(4,GuestGroupKind.RELATIVES),(3,GuestGroupKind.RELATIVES),(2,GuestGroupKind.RELATIVES),
            (4,GuestGroupKind.FRIENDS),(3,GuestGroupKind.FRIENDS),(2,GuestGroupKind.FRIENDS),
            (3,GuestGroupKind.COLLEAGUES),(2,GuestGroupKind.COLLEAGUES),(2,GuestGroupKind.COLLEAGUES),(1,GuestGroupKind.COLLEAGUES));
        var result=SeatingArranger.Preview(source,new(0));
        Assert.Equal(26,result.NewlyAssignedCount);Assert.Empty(result.Unassigned);Assert.Empty(source.Assignments);
        Assert.Equal(result.Assignments,SeatingArranger.Preview(source,new(0)).Assignments);
        Assert.Equal(26,result.Assignments.Select(a=>a.PlaceId).Distinct().Count());
        foreach(var table in result.Assignments.GroupBy(a=>a.TableId))
        {
            Assert.InRange(table.Count(),1,10);
            Assert.Single(table.Select(a=>source.Guests.Single(g=>g.Id==source.Places.Single(p=>p.Id==a.PlaceId).GuestId).Group).Distinct());
        }
        foreach(var guest in source.Guests)
            Assert.Single(result.Assignments.Where(a=>source.Places.Any(p=>p.GuestId==guest.Id&&p.Id==a.PlaceId)).Select(a=>a.TableId).Distinct());
    }

    [Fact]
    public void FixedSeatAndPartiallySeatedInvitationRemainOnTheirTable()
    {
        var source=Source(2,(4,GuestGroupKind.RELATIVES),(4,GuestGroupKind.FRIENDS));
        var pinned=new PlanningAssignmentDto(source.Places[0].Id,source.Tables[0].Id,10);
        source=source with {Assignments=[pinned]};
        var result=SeatingArranger.Preview(source,new(0));
        Assert.Contains(pinned,result.Assignments);Assert.Equal(1,result.PreservedCount);Assert.Equal(7,result.NewlyAssignedCount);
        Assert.All(result.Assignments.Where(a=>source.Places.Take(4).Any(p=>p.Id==a.PlaceId)),a=>Assert.Equal(source.Tables[0].Id,a.TableId));
    }

    [Fact]
    public void SearchCanImproveGreedyWithoutSplittingAndFallsBackSafelyAtItsLimit()
    {
        var source=Source(2,new[]{6,5,3,2,2,2}.Select(n=>(n,GuestGroupKind.OTHER)).ToArray());
        var result=SeatingArranger.Preview(source,new(0));Assert.Equal(20,result.NewlyAssignedCount);Assert.Empty(result.Unassigned);
        var bounded=SeatingArranger.Preview(source,new(0),0);
        Assert.Contains("SEARCH_LIMIT_REACHED",bounded.Warnings);
        Assert.Equal(20,bounded.NewlyAssignedCount+bounded.Unassigned.Sum(p=>p.PlaceIds.Count));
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
        Assert.All(result.Assignments.Where(a => places.Take(4).Any(p => p.Id == a.PlaceId)), a => Assert.Equal(brideTableId, a.TableId));
        Assert.All(result.Assignments.Where(a => places.Skip(4).Any(p => p.Id == a.PlaceId)), a => Assert.Equal(groomTableId, a.TableId));
    }
}
