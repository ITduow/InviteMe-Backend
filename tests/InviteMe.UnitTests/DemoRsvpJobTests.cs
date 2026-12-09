using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Infrastructure.Rsvps;
using Microsoft.Extensions.Logging.Abstractions;

namespace InviteMe.UnitTests;

public sealed class DemoRsvpJobTests
{
    [Fact]
    public void ThreeHundredInvitationsSplitFifteenNonAcceptancesBetweenDeclinedAndMaybe()
    {
        Assert.Equal((8, 7), DemoRsvpJob.NonAttendingCounts(300));
        Assert.Equal(0.02, new StartDemoRsvp().DelaySeconds);
    }

    [Fact]
    public void DemoProgressIsAvailableForAnyWeddingWithoutConfiguration()
    {
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        Assert.Equal("NOT_STARTED", job.Get(Guid.NewGuid(), Guid.NewGuid()).Status);
    }

    [Fact]
    public void AttendingMultiPersonInvitationsBringFullInvitedPlacesMostOfTheTime()
    {
        for (var i = 0; i < 10; i++)
            Assert.Equal(1, DemoRsvpJob.AttendingPartySize(i, 1));

        var twoPerson = Enumerable.Range(0, 10).Select(i => DemoRsvpJob.AttendingPartySize(i, 2)).ToArray();
        Assert.Equal(8, twoPerson.Count(x => x == 2));
        Assert.Equal(2, twoPerson.Count(x => x == 1));

        var fourPerson = Enumerable.Range(0, 10).Select(i => DemoRsvpJob.AttendingPartySize(i, 4)).ToArray();
        Assert.Equal(8, fourPerson.Count(x => x == 4));
        Assert.Equal(2, fourPerson.Count(x => x == 3));
    }

    [Fact]
    public async Task InvalidInputIsRejectedBeforeQueueOrDatabaseAccess()
    {
        var wedding = Guid.NewGuid();
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        foreach (var input in new[] { new StartDemoRsvp(-.01), new StartDemoRsvp(double.NaN), new StartDemoRsvp(61), new StartDemoRsvp(DefaultGiftAmount: 1) })
        {
            var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
                job.StartAsync(wedding, Guid.NewGuid(), Guid.NewGuid(), input, null!, null!, default));
            Assert.Equal("DEMO_INPUT_INVALID", error.Code);
        }
    }
}
