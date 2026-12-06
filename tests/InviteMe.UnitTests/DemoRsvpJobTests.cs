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
        Assert.Equal(8, DemoRsvpJob.DeclinedCount(300));
        Assert.Equal(0.02, new StartDemoRsvp().DelaySeconds);
    }

    [Fact]
    public void DemoProgressIsAvailableForAnyWeddingWithoutConfiguration()
    {
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        Assert.Equal("NOT_STARTED", job.Get(Guid.NewGuid(), Guid.NewGuid()).Status);
        Assert.Equal("NOT_STARTED", job.Get(Guid.NewGuid(), Guid.NewGuid()).Status);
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
