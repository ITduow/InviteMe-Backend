using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class ReceptionRsvpWindowTests
{
    private static readonly DateTimeOffset Now = new(2027, 6, 1, 12, 0, 0, TimeSpan.Zero);
    [Fact]
    public void InheritedDeadlineIsEffectiveWithoutCopyingItIntoReception()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.BRIDE, Now);
        reception.ConfigureRsvp(Now.AddDays(-2), null, true, Now, Now.AddDays(1));
        Assert.Null(reception.RsvpDeadline);
        Assert.Equal("EXPIRED", reception.RsvpPhase(Now, Now.AddHours(-1)));
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(reception.RsvpOpensAt, null, false, Now, Now.AddHours(-1)));
        reception.ConfigureRsvp(reception.RsvpOpensAt, null, false, Now, Now.AddDays(1));
        Assert.Equal("OPEN", reception.RsvpPhase(Now, Now.AddDays(1)));
    }
    [Fact]
    public void ScheduleOpensAutomaticallyAndDeadlineOverridesRetainedLock()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.GROOM, Now);
        Assert.Equal("NOT_OPEN", reception.RsvpPhase(Now));
        reception.ConfigureRsvp(Now.AddHours(1), Now.AddDays(1), false, Now);
        Assert.Equal("NOT_OPEN", reception.RsvpPhase(Now));
        Assert.Equal("OPEN", reception.RsvpPhase(Now.AddHours(1)));
        reception.ConfigureRsvp(reception.RsvpOpensAt, reception.RsvpDeadline, true, Now.AddHours(2));
        Assert.Equal("LOCKED", reception.RsvpPhase(Now.AddHours(2)));
        Assert.Equal("EXPIRED", reception.RsvpPhase(Now.AddDays(1)));
        Assert.True(reception.RsvpLocked);
    }
    [Fact]
    public void ExtendingDeadlinePreservesLockAndUnlockCannotBypassDeadline()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.BRIDE, Now);
        reception.ConfigureRsvp(Now, Now.AddHours(1), true, Now);
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(Now, Now.AddHours(1), false, Now.AddHours(2)));
        reception.ConfigureRsvp(Now, Now.AddDays(1), true, Now.AddHours(2));
        Assert.Equal("LOCKED", reception.RsvpPhase(Now.AddHours(2)));
        reception.ConfigureRsvp(Now, Now.AddDays(1), false, Now.AddHours(2));
        Assert.Equal("OPEN", reception.RsvpPhase(Now.AddHours(2)));
    }
    [Fact]
    public void OpenedReceptionCannotBeResetToPlanningByRescheduling()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.JOINT, Now);
        reception.ConfigureRsvp(Now, Now.AddDays(1), false, Now);
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(null, Now.AddDays(1), false, Now));
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(Now.AddHours(1), Now.AddDays(1), false, Now));
    }
    [Fact]
    public void InvalidWindowAndEndedReceptionRejectChanges()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.JOINT, Now);
        Assert.Throws<ArgumentException>(() => reception.ConfigureRsvp(Now, Now, false, Now));
        reception.Configure(Now.AddDays(-2), Now.AddDays(-1), "Asia/Ho_Chi_Minh", null, null, null, null, Now);
        Assert.Equal("CLOSED", reception.RsvpPhase(Now));
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(Now, null, false, Now));
    }
}
