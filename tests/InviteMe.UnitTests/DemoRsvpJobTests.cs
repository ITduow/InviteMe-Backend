using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.Guests;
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
        var spread = DemoRsvpJob.SpreadIndices(20, 5, offset: 3);
        Assert.Equal(5, spread.Count);
        Assert.All(spread, idx => Assert.InRange(idx, 0, 19));

        Assert.Equal(0.02, new StartDemoRsvp().DelaySeconds);
        var defaultGifts = new StartDemoGifts();
        Assert.Equal(0.02, defaultGifts.DelaySeconds);
        Assert.Equal(0.65, defaultGifts.GiftRate);
        Assert.Equal(500_000, defaultGifts.DefaultGiftAmount);
        Assert.Null(defaultGifts.GiftAmounts);

        var defaultCheckIn = new StartDemoCheckIn();
        Assert.Equal(0.02, defaultCheckIn.DelaySeconds);
        Assert.Equal(0.85, defaultCheckIn.ArrivalRate);
    }

    [Fact]
    public void DemoProgressIsAvailableForAnyWeddingWithoutConfiguration()
    {
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        Assert.Equal("NOT_STARTED", job.Get(Guid.NewGuid(), Guid.NewGuid()).Status);
        Assert.Equal("NOT_STARTED", job.GetGifts(Guid.NewGuid(), Guid.NewGuid()).Status);
        Assert.Equal("NOT_STARTED", job.GetCheckIn(Guid.NewGuid(), Guid.NewGuid()).Status);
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
    public void GiftKeyFormatsDemoGiftV1PrefixWithCompactGuids()
    {
        var receptionId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var guestId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        Assert.Equal(
            "demo-gift-v1:11111111222233334444555555555555:aaaaaaaabbbbccccddddeeeeeeeeeeee",
            DemoRsvpJob.GiftKey(receptionId, guestId));
    }

    [Fact]
    public async Task InvalidRsvpInputIsRejectedBeforeQueueOrDatabaseAccess()
    {
        var wedding = Guid.NewGuid();
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        foreach (var input in new[]
                 {
                     new StartDemoRsvp(-0.01),
                     new StartDemoRsvp(double.NaN),
                     new StartDemoRsvp(double.PositiveInfinity),
                     new StartDemoRsvp(60.01)
                 })
        {
            var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
                job.StartAsync(wedding, Guid.NewGuid(), Guid.NewGuid(), input, null!, null!, default));
            Assert.Equal(ProblemKind.BadRequest, error.Kind);
            Assert.Equal("DEMO_INPUT_INVALID", error.Code);
        }
    }

    [Fact]
    public async Task InvalidGiftsInputIsRejectedBeforeQueueOrDatabaseAccess()
    {
        var wedding = Guid.NewGuid();
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        var invalidInputs = new[]
        {
            new StartDemoGifts(DelaySeconds: -0.01),
            new StartDemoGifts(DelaySeconds: double.NaN),
            new StartDemoGifts(DelaySeconds: 60.01),
            new StartDemoGifts(GiftRate: 0),
            new StartDemoGifts(GiftRate: -0.1),
            new StartDemoGifts(GiftRate: double.NaN),
            new StartDemoGifts(GiftRate: 1.01),
            new StartDemoGifts(DefaultGiftAmount: 9_999),
            new StartDemoGifts(DefaultGiftAmount: 100_000_001),
            new StartDemoGifts(GiftAmounts: new Dictionary<GuestGroupKind, long> { [GuestGroupKind.FAMILY] = 5_000 }),
            new StartDemoGifts(GiftAmounts: new Dictionary<GuestGroupKind, long> { [GuestGroupKind.VIP] = 100_000_001 }),
            new StartDemoGifts(GiftAmounts: new Dictionary<GuestGroupKind, long> { [(GuestGroupKind)999] = 500_000 })
        };

        foreach (var input in invalidInputs)
        {
            var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
                job.StartGiftsAsync(wedding, Guid.NewGuid(), Guid.NewGuid(), input, null!, default));
            Assert.Equal(ProblemKind.BadRequest, error.Kind);
            Assert.Equal("DEMO_INPUT_INVALID", error.Code);
        }
    }

    [Fact]
    public async Task InvalidCheckInInputIsRejectedBeforeQueueOrDatabaseAccess()
    {
        var wedding = Guid.NewGuid();
        using var job = new DemoRsvpJob(null!, NullLogger<DemoRsvpJob>.Instance);
        var invalidInputs = new[]
        {
            new StartDemoCheckIn(DelaySeconds: -0.01),
            new StartDemoCheckIn(DelaySeconds: double.NaN),
            new StartDemoCheckIn(DelaySeconds: 60.01),
            new StartDemoCheckIn(ArrivalRate: 0),
            new StartDemoCheckIn(ArrivalRate: -0.1),
            new StartDemoCheckIn(ArrivalRate: double.NaN),
            new StartDemoCheckIn(ArrivalRate: 1.01)
        };

        foreach (var input in invalidInputs)
        {
            var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
                job.StartCheckInAsync(wedding, Guid.NewGuid(), Guid.NewGuid(), input, null!, null!, default));
            Assert.Equal(ProblemKind.BadRequest, error.Kind);
            Assert.Equal("DEMO_INPUT_INVALID", error.Code);
        }
    }
}
