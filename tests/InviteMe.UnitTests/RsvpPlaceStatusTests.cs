using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;

namespace InviteMe.UnitTests;

// One rule for "is this reserved place used?", shared by RSVP, check-in and seating.
public sealed class RsvpPlaceStatusTests
{
    [Theory]
    // No answer yet: every place is undecided.
    [InlineData(null, null, RsvpPlaceStatus.Pending)]
    [InlineData(null, "PENDING", RsvpPlaceStatus.Pending)]
    // MAYBE is not a firm answer: keep the place.
    [InlineData("MAYBE", null, RsvpPlaceStatus.Pending)]
    [InlineData("MAYBE", "PENDING", RsvpPlaceStatus.Pending)]
    // Someone comes on the place.
    [InlineData("ATTENDING", "ATTENDING", RsvpPlaceStatus.Used)]
    // "Invited 4, coming 2": the places without a coming person are not used.
    [InlineData("ATTENDING", null, RsvpPlaceStatus.Unused)]
    [InlineData("ATTENDING", "DECLINED", RsvpPlaceStatus.Unused)]
    // A person on the place who is still undecided keeps it pending.
    [InlineData("ATTENDING", "PENDING", RsvpPlaceStatus.Pending)]
    // Declined invitation or declined person: nobody uses the place.
    [InlineData("DECLINED", "DECLINED", RsvpPlaceStatus.Unused)]
    [InlineData("DECLINED", null, RsvpPlaceStatus.Unused)]
    [InlineData(null, "DECLINED", RsvpPlaceStatus.Unused)]
    public void ForPlaceFollowsTheRsvpAnswer(string? rsvpStatus, string? personAttendance, string expected) =>
        Assert.Equal(expected, RsvpPlaceStatus.ForPlace(rsvpStatus, personAttendance));

    [Fact]
    public void ForPlaceMatchesTheOriginalRule()
    {
        string?[] answers = [null, "ATTENDING", "MAYBE", "DECLINED"];
        string?[] people = [null, "PENDING", "ATTENDING", "DECLINED"];
        foreach (var answer in answers)
        foreach (var person in people)
        {
            // The rule RSVP used before it was shared (RsvpStore.PlaceStatuses).
            var original = RsvpPlaceStatus.Of(answer is not null && answer != "MAYBE" && (person is null || person != "PENDING"),
                person == "ATTENDING", person == "DECLINED");
            Assert.Equal(original, RsvpPlaceStatus.ForPlace(answer, person));
        }
    }

    [Fact]
    public void SeatingPlaceDefaultsToPendingForOlderCallers()
    {
        var place = new PlanningSeatingPlace(Guid.NewGuid(), Guid.NewGuid(), 1, null);
        Assert.Equal(RsvpPlaceStatus.Pending, place.PlaceStatus);
    }

    [Fact]
    public void SeatingFingerprintChangesWhenAPlaceStopsBeingUsed()
    {
        // A preview made before a guest declined must not be applied on top of the new answer.
        var place = new PlanningSeatingPlace(Guid.NewGuid(), Guid.NewGuid(), 1, null, RsvpPlaceStatus.Used);
        var source = new PlanningSeatingDto(Guid.NewGuid(), 0, [], [], [place], []);
        var declined = source with { Places = [place with { PlaceStatus = RsvpPlaceStatus.Unused }] };
        Assert.NotEqual(SeatingSnapshot.Fingerprint(source), SeatingSnapshot.Fingerprint(declined));
    }
}
