using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.UnitTests;

public sealed class NotificationTests
{
    private static readonly Guid Guest = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static RsvpWriteResult Result(int version, string status, int people, bool queued = false, bool overLimit = false) =>
        new(Guid.NewGuid(), new RsvpDto(Guest, "Gia đình chú Ba", version, version == 0 ? null : Guid.NewGuid(), status, people, 3,
            overLimit, null, null, null, null, [], [], false, null, null, null, null), Queued: queued, OverLimit: overLimit);

    [Fact]
    public void FirstAnswerIsSubmittedWithTheSavedNumberOfPeople()
    {
        var note = RsvpNotifications.For(Result(1, "ATTENDING", 2), previousVersion: 0, "ATTENDING", 2);

        Assert.NotNull(note);
        Assert.Equal(NotificationTypes.RsvpSubmitted, note.Value.Type);
        Assert.Equal(new RsvpNotificationData(Guest, "Gia đình chú Ba", "ATTENDING", 2, 3), note.Value.Data);
    }

    [Fact]
    public void CategoryClassificationMatchesActionRequiredAndUpdates()
    {
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.RsvpChangeRequested));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.GiftClaimed));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.GiftDeskPending));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.GiftItemDeclared));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.GiftUnmatched));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.ArrivalPendingReview));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.CheckInNoSeat));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.CapacityExceeded));
        Assert.Equal(NotificationCategories.ActionRequired, NotificationCategories.CategoryOf(NotificationTypes.ExceptionArrival));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.RsvpSubmitted));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.RsvpUpdated));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.GiftReceived));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.RsvpOverLimit));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.ReceptionStarted));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.VipGuestArrived));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.ReserveTableOpened));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.ArrivalMilestone));
        Assert.Equal(NotificationCategories.Updates, NotificationCategories.CategoryOf(NotificationTypes.DuplicateQrAlert));

        // Guard against DB notifications.notification_type varchar(30) limit.
        string[] allTypes =
        [
            NotificationTypes.RsvpSubmitted, NotificationTypes.RsvpUpdated, NotificationTypes.RsvpOverLimit,
            NotificationTypes.RsvpChangeRequested, NotificationTypes.GiftClaimed, NotificationTypes.GiftDeskPending,
            NotificationTypes.GiftItemDeclared, NotificationTypes.GiftReceived, NotificationTypes.GiftUnmatched,
            NotificationTypes.ArrivalPendingReview, NotificationTypes.ReceptionStarted, NotificationTypes.VipGuestArrived,
            NotificationTypes.CheckInNoSeat, NotificationTypes.ReserveTableOpened, NotificationTypes.CapacityExceeded,
            NotificationTypes.ArrivalMilestone, NotificationTypes.ExceptionArrival, NotificationTypes.DuplicateQrAlert
        ];
        Assert.All(allTypes, t => Assert.True(t.Length <= 30, $"{t} exceeds 30 chars"));
    }

    [Fact]
    public void ReceptionCheckInNotificationsEmitOnlyMilestonesAndActionableExceptions()
    {
        var receptionId = Guid.NewGuid();
        var place1 = Guid.NewGuid();
        var place2 = Guid.NewGuid();

        // Normal seated non-VIP guest after reception already started produces ZERO bell notifications (anti-spam).
        var normal = ReceptionNotifications.ForCheckIn(new CheckInNotificationContext(
            receptionId, "Tiệc tối", Guest, "Anh Nam", 2, InviteMe.Domain.Guests.GuestGroupKind.FRIENDS,
            IsFirstCheckIn: false, UnseatedGuestIds: [], TableName: "Bàn 5", OverCapacityBy: 0));
        Assert.Empty(normal);

        // First VIP guest arriving with 1 unseated place and hall over capacity produces all 4 distinct alerts.
        var critical = ReceptionNotifications.ForCheckIn(new CheckInNotificationContext(
            receptionId, "Tiệc tối", Guest, "Bác Minh", 2, InviteMe.Domain.Guests.GuestGroupKind.VIP,
            IsFirstCheckIn: true, UnseatedGuestIds: [place1, place2], TableName: "Bàn 1", OverCapacityBy: 3));
        Assert.Equal(
            [NotificationTypes.ReceptionStarted, NotificationTypes.VipGuestArrived, NotificationTypes.CheckInNoSeat, NotificationTypes.CapacityExceeded],
            critical.Select(x => x.Type).ToArray());
        Assert.Equal(2, critical.Single(x => x.Type == NotificationTypes.CheckInNoSeat).Data.People);
        Assert.Equal([place1, place2], critical.Single(x => x.Type == NotificationTypes.CheckInNoSeat).Data.GuestIds);
        Assert.Equal(3, critical.Single(x => x.Type == NotificationTypes.CapacityExceeded).Data.OverCapacityBy);
        Assert.Equal("VIP", critical.Single(x => x.Type == NotificationTypes.VipGuestArrived).Data.Group);
    }

    [Theory]
    [InlineData(InviteMe.Domain.Guests.GuestGroupKind.VIP, true)]
    [InlineData(InviteMe.Domain.Guests.GuestGroupKind.FAMILY, true)]
    [InlineData(InviteMe.Domain.Guests.GuestGroupKind.FRIENDS, false)]
    [InlineData(InviteMe.Domain.Guests.GuestGroupKind.COLLEAGUES, false)]
    [InlineData(InviteMe.Domain.Guests.GuestGroupKind.OTHER, false)]
    public void VipDetectionIncludesOnlyVipAndFamilyGroups(InviteMe.Domain.Guests.GuestGroupKind group, bool expected) =>
        Assert.Equal(expected, ReceptionNotifications.IsVipGroup(group));

    [Theory]
    [InlineData(0, 0, 100, null)]
    [InlineData(10, 24, 100, null)]
    [InlineData(24, 25, 100, 25)]
    [InlineData(25, 49, 100, null)]
    [InlineData(20, 52, 100, 50)]
    [InlineData(74, 75, 100, 75)]
    [InlineData(89, 90, 100, 90)]
    [InlineData(99, 100, 100, 100)]
    [InlineData(100, 105, 100, null)]
    [InlineData(0, 5, 0, null)]
    public void CrossedMilestoneReturnsHighestNewlyCrossedThresholdOnly(int prev, int curr, int expected, int? milestone) =>
        Assert.Equal(milestone, ReceptionNotifications.CrossedMilestone(prev, curr, expected));

    [Fact]
    public void CheckInEmitsArrivalMilestoneAndExceptionArrivalWhenTriggered()
    {
        var receptionId = Guid.NewGuid();
        var place1 = Guid.NewGuid();

        var alerts = ReceptionNotifications.ForCheckIn(new CheckInNotificationContext(
            receptionId, "Tiệc trưa", Guest, "Chú Sáu", 2, InviteMe.Domain.Guests.GuestGroupKind.FRIENDS,
            IsFirstCheckIn: false, UnseatedGuestIds: [place1], TableName: null, OverCapacityBy: 0,
            PreviousArrived: 48, CurrentArrived: 50, ExpectedGuestCount: 100, IsExceptionArrival: true));

        Assert.Contains(alerts, a => a.Type == NotificationTypes.ArrivalMilestone
            && a.Data.Milestone == 50 && a.Data.ArrivedCount == 50 && a.Data.ExpectedCount == 100);
        Assert.Contains(alerts, a => a.Type == NotificationTypes.ExceptionArrival
            && a.Data.GuestId == Guest && a.Data.People == 2);
    }

    [Fact]
    public void DuplicateQrAlertFiresOnlyAfterCooldown()
    {
        var receptionId = Guid.NewGuid();
        Assert.Null(ReceptionNotifications.ForDuplicateQrAlert(receptionId, "Tiệc tối", Guest, "Anh An", TimeSpan.FromSeconds(90)));
        var alert = ReceptionNotifications.ForDuplicateQrAlert(receptionId, "Tiệc tối", Guest, "Anh An", TimeSpan.FromMinutes(5));
        Assert.NotNull(alert);
        Assert.Equal(NotificationTypes.DuplicateQrAlert, alert.Value.Type);
        Assert.Equal(5, alert.Value.Data.MinutesSinceFirstCheckIn);
    }

    [Theory]
    [InlineData(NotificationTypes.ReceptionStarted, false, true, true, false)]
    [InlineData(NotificationTypes.ArrivalMilestone, false, true, true, false)]
    [InlineData(NotificationTypes.VipGuestArrived, true, false, true, false)]
    [InlineData(NotificationTypes.CheckInNoSeat, true, true, false, false)]
    [InlineData(NotificationTypes.ArrivalPendingReview, true, true, false, false)]
    [InlineData(NotificationTypes.ExceptionArrival, true, true, false, false)]
    [InlineData(NotificationTypes.CapacityExceeded, true, true, false, false)]
    [InlineData(NotificationTypes.ReserveTableOpened, true, true, false, false)]
    [InlineData(NotificationTypes.DuplicateQrAlert, true, true, false, false)]
    [InlineData(NotificationTypes.ReceptionStarted, true, false, false, true)]
    [InlineData(NotificationTypes.VipGuestArrived, false, true, false, true)]
    [InlineData(NotificationTypes.CheckInNoSeat, false, false, true, true)]
    public void ReceptionNotificationSettingsToggleEachAlertGroup(
        string type, bool onStart, bool onVip, bool onExceptions, bool expected)
    {
        var settings = new ReceptionNotificationSettings(onStart, onVip, onExceptions);
        Assert.Equal(expected, ReceptionNotifications.IsEnabledBySettings(type, settings));
    }

    [Fact]
    public async Task InvalidCategoryIsRefused()
    {
        var handler = new NotificationHandler(new NoStore(), new User());
        var ex = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.ListAsync(null, false, 1, 20, CancellationToken.None, "UNKNOWN"));
        Assert.Equal("INVALID_CATEGORY", ex.Code);
    }

    [Fact]
    public void ChangedAnswerIsUpdated() =>
        Assert.Equal(NotificationTypes.RsvpUpdated, RsvpNotifications.For(Result(3, "DECLINED", 0), 2, "DECLINED", null)?.Type);

    [Fact]
    public void SameAnswerAgainProducesNoNotification() =>
        Assert.Null(RsvpNotifications.For(Result(2, "ATTENDING", 2), 2, "ATTENDING", 2));

    [Fact]
    public void AnswerOverTheThresholdIsFlagged() =>
        Assert.Equal(NotificationTypes.RsvpOverLimit, RsvpNotifications.For(Result(1, "ATTENDING", 5, overLimit: true), 0, "ATTENDING", 5)?.Type);

    [Fact]
    public void ChangeSentWhileLockedIsAChangeRequestWithTheRequestedAnswer()
    {
        // The current answer (version 2, attending 2) is unchanged; the notification describes what the guest asked for.
        var note = RsvpNotifications.For(Result(2, "ATTENDING", 2, queued: true), 2, "DECLINED", null);

        Assert.Equal(NotificationTypes.RsvpChangeRequested, note?.Type);
        Assert.Equal("DECLINED", note?.Data.Decision);
        Assert.Equal(0, note?.Data.People);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 51)]
    public async Task InvalidPagesAreRefused(int page, int pageSize)
    {
        var handler = new NotificationHandler(new NoStore(), new User());

        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() => handler.ListAsync(null, false, page, pageSize, CancellationToken.None));
        Assert.Equal("INVALID_PAGE", error.Code);
    }

    private sealed class User : ICurrentUser
    {
        public Guid? UserId => Guid.NewGuid();
    }

    private sealed class NoStore : INotificationStore
    {
        public Task<NotificationPage> ListAsync(Guid userId, Guid? weddingId, bool unreadOnly, string? category, int page, int pageSize, CancellationToken ct) =>
            throw new InvalidOperationException();
        public Task<int> UnreadCountAsync(Guid userId, Guid? weddingId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<NotificationUnreadCounts> UnreadCountsAsync(Guid userId, Guid? weddingId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<NotificationReadResult> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<NotificationReadResult> MarkAllReadAsync(Guid userId, Guid? weddingId, CancellationToken ct) => throw new InvalidOperationException();
    }
}
