using InviteMe.Application.Common.Errors;
using InviteMe.Infrastructure.Rsvps;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InviteMe.UnitTests;

public sealed class DemoRsvpJobTests
{
    [Fact]
    public void ThreeHundredInvitationsHaveFifteenNonAttendingSplitBetweenDeclinedAndMaybe()
    {
        Assert.Equal((8, 7), DemoRsvpJob.NonAttendingCounts(300));
        Assert.Equal(8, DemoRsvpJob.DeclinedCount(300));
        Assert.Equal(0.02, new StartDemoRsvp().DelaySeconds);
    }

    [Fact]
    public void DemoRequiresExplicitEnableAndWeddingAllowlist()
    {
        var wedding = Guid.NewGuid();
        var config = new DemoRsvpOptions();
        using var job = new DemoRsvpJob(null!, Options.Create(config), NullLogger<DemoRsvpJob>.Instance);
        Assert.Throws<ApplicationProblemException>(() => job.RequireEnabled(wedding));
        config.Enabled = true;
        Assert.Throws<ApplicationProblemException>(() => job.RequireEnabled(wedding));
        config.AllowedWeddingIds = [wedding];
        job.RequireEnabled(wedding);
        Assert.Throws<ApplicationProblemException>(() => job.RequireEnabled(Guid.NewGuid()));
    }

    [Fact]
    public async Task InvalidInputIsRejectedBeforeQueueOrDatabaseAccess()
    {
        var wedding = Guid.NewGuid();
        using var job = new DemoRsvpJob(null!, Options.Create(new DemoRsvpOptions { Enabled = true, AllowedWeddingIds = [wedding] }),
            NullLogger<DemoRsvpJob>.Instance);
        foreach (var input in new[] { new StartDemoRsvp(-.01), new StartDemoRsvp(double.NaN), new StartDemoRsvp(61), new StartDemoRsvp(DefaultGiftAmount: 1) })
        {
            var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
                job.StartAsync(wedding, Guid.NewGuid(), Guid.NewGuid(), input, null!, null!, default));
            Assert.Equal("DEMO_INPUT_INVALID", error.Code);
        }
    }
}
