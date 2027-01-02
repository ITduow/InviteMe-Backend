using InviteMe.Application.Features.Rsvps;

namespace InviteMe.UnitTests;

public sealed class RsvpValidationTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static bool Valid(SubmitRsvp input) => new SubmitRsvpValidator().Validate(input).IsValid;

    [Fact]
    public void SamePersonCannotClaimTwoSlotsButTwoPeopleMayShareAName()
    {
        var person = Guid.NewGuid();
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", 2, Attendees:
            [new(A, "Nhi", "ATTENDING", person), new(B, "Nhi", "ATTENDING", person)])));
        Assert.True(Valid(new SubmitRsvp(0, "ATTENDING", 2, Attendees:
            [new(A, "Nhi", "ATTENDING", person), new(B, "Nhi", "ATTENDING", Guid.NewGuid())])));
    }

    [Fact]
    public void AcceptsAttendingMaybeDecliningWithANumberOfPeople()
    {
        Assert.True(Valid(new SubmitRsvp(1, "ATTENDING", 2)));
        Assert.True(Valid(new SubmitRsvp(0, "ATTENDING", 1))); // 0 = first answer (no RSVP yet)
        Assert.True(Valid(new SubmitRsvp(1, "MAYBE", 3)));
        Assert.True(Valid(new SubmitRsvp(1, "DECLINED")));
        Assert.True(Valid(new SubmitRsvp(1, "DECLINED", 0)));
        Assert.True(Valid(new SubmitRsvp(1, "ATTENDING", 10, Note: new string('x', 500), DietaryNote: new string('y', 200))));
    }

    [Fact]
    public void RejectsInconsistentOrOversizedInput()
    {
        Assert.False(Valid(new SubmitRsvp(-1, "ATTENDING", 1)));
        Assert.False(Valid(new SubmitRsvp(1, "PENDING", 1)));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING")));      // how many people?
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 0)));
        Assert.False(Valid(new SubmitRsvp(1, "MAYBE")));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 11)));
        Assert.False(Valid(new SubmitRsvp(1, "DECLINED", 2)));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 1, Note: new string('x', 501))));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 1, DietaryNote: new string('y', 201))));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 1, Source: "FAX")));
        Assert.False(Valid(new SubmitRsvp(1, "ATTENDING", 1, Source: RsvpSource.GuestLink))); // set by the system, not by callers
        Assert.True(Valid(new SubmitRsvp(1, "ATTENDING", 1, Source: RsvpSource.Phone)));
    }

    [Fact]
    public void DetailedResponsesAllowOptionalNamesAndDeriveCountsFromOneList()
    {
        var people = new RsvpAttendee[] { new(A, null, "ATTENDING"), new(null, "", "MAYBE"), new(B, "Bình", "DECLINED") };
        Assert.True(Valid(new SubmitRsvp(0, "ATTENDING", Attendees: people)));
        Assert.True(Valid(new SubmitRsvp(0, "DECLINED", Attendees: people))); // summary is derived by persistence
        Assert.True(Valid(new SubmitRsvp(0, "DECLINED", Attendees: []))); // empty selection is not a refusal
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", Attendees: [people[0], people[0]])));
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", Attendees: [people[0] with { Decision = "WAITLISTED" }])));
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", Attendees: [people[0] with { FullName = new string('a', 151) }])));
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", Attendees: Enumerable.Repeat(new RsvpAttendee(null, null, "ATTENDING"), 11).ToArray())));
        Assert.False(Valid(new SubmitRsvp(0, "ATTENDING", People: [new(null, "An")], Attendees: people)));
    }

    [Fact]
    public void OverLimitMessageAndThankYouFollowTheAnswer()
    {
        Assert.Contains("tối đa 3 người", RsvpMessages.OverLimit(3));
        Assert.StartsWith("Cảm ơn bạn đã xác nhận", RsvpMessages.ThankYou("ATTENDING", null));
        Assert.Contains("Rất tiếc", RsvpMessages.ThankYou("DECLINED", null));
        Assert.Contains("12:00 ngày 30/10/2026", RsvpMessages.ThankYou("MAYBE", DateTimeOffset.Parse("2026-10-30T05:00:00Z")));
        Assert.Null(RsvpMessages.ThankYou("PENDING", null));
    }

    [Theory]
    [InlineData(null, 0, 0, 1, 0)] // default strict manual approval
    [InlineData(null, 2, 0, 1, 2)] // reception default allows up to 2 self-add companions
    [InlineData(null, 2, 1, 2, 1)] // 1 already added -> 1 remaining
    [InlineData(null, 2, 2, 3, 0)] // 2 already added -> 0 remaining (anti-abuse on repeated edits)
    [InlineData(null, 2, 5, 6, 0)] // never negative
    [InlineData(1, 2, 0, 1, 1)]    // explicit override (1) overrides higher reception default (2) - fixes BUG-02
    [InlineData(1, 2, 1, 2, 0)]    // explicit override (1) exhausted after 1st companion - cannot fall back to reception default (2)
    [InlineData(0, 3, 0, 1, 0)]    // explicit override (0) locks a specific invitation despite reception default (3)
    [InlineData(4, 0, 0, 1, 4)]    // VIP override (4) works even when reception default is 0
    [InlineData(9, 0, 0, 4, 6)]    // bounded by hard party cap (10 - 4 = 6)
    public void PlanDRemainingAllowanceUsesSingleSourceOverrideOrDefaultAndPartyCap(
        int? invitationOverride, int receptionDefaultLimit, int usedPlusOnes, int activeGuests, int expected)
    {
        Assert.Equal(expected, InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.RemainingAllowance(
            invitationOverride, receptionDefaultLimit, usedPlusOnes, activeGuests, maxPartyGuests: 10));
    }

    [Fact]
    public void PlanDPolicyQueuesWhenExceedingEffectiveLimitOrHardCap10()
    {
        // Within reception default (2): 1 or 2 companions are auto-added
        Assert.False(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 2, invitationLimitOverride: null, receptionDefaultLimit: 2, usedPlusOneCount: 0,
            activeGuestCount: 1, maxPartyGuests: 10));

        // Exceeds reception default (3 > 2): queued for couple approval
        Assert.True(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 3, invitationLimitOverride: null, receptionDefaultLimit: 2, usedPlusOneCount: 0,
            activeGuestCount: 1, maxPartyGuests: 10));

        // BUG-02 regression: override=1 on reception with default=2 -> adding 1st succeeds, adding 2nd later is queued!
        Assert.False(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 1, invitationLimitOverride: 1, receptionDefaultLimit: 2, usedPlusOneCount: 0,
            activeGuestCount: 1, maxPartyGuests: 10));
        Assert.True(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 1, invitationLimitOverride: 1, receptionDefaultLimit: 2, usedPlusOneCount: 1,
            activeGuestCount: 2, maxPartyGuests: 10));

        // Hard party cap (11 > 10): always rejected/queued even with generous limit
        Assert.True(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 1, invitationLimitOverride: 9, receptionDefaultLimit: 0, usedPlusOneCount: 0,
            activeGuestCount: 10, maxPartyGuests: 10));

        // No extra companions added: never queued
        Assert.False(InviteMe.Domain.Rsvps.RsvpAutoApprovalPolicy.ShouldQueueExtraCompanions(
            additions: 0, invitationLimitOverride: null, receptionDefaultLimit: 0, usedPlusOneCount: 0,
            activeGuestCount: 2, maxPartyGuests: 10));
    }

    [Fact]
    public void ReceptionPolicyDefaultsLimitToZeroAndValidatorBoundsToNine()
    {
        var receptionPolicy = new InviteMe.Domain.Rsvps.ReceptionRsvpPolicy { WeddingId = Guid.NewGuid(), ReceptionId = Guid.NewGuid() };
        receptionPolicy.Update(policy: InviteMe.Domain.Rsvps.ReceptionRsvpPolicy.CheckInRequired, allowWalkIns: false);
        Assert.Equal(0, receptionPolicy.DefaultAdditionalGuestLimit);

        receptionPolicy.Update(policy: InviteMe.Domain.Rsvps.ReceptionRsvpPolicy.CheckInRequired, allowWalkIns: false, defaultAdditionalGuestLimit: 2);
        Assert.Equal(2, receptionPolicy.DefaultAdditionalGuestLimit);

        var validator = new SaveRsvpSettingsValidator();
        Assert.True(validator.Validate(new SaveRsvpSettings(0, DefaultAdditionalGuestLimit: 0, AllowAdditionalGuestRequests: false)).IsValid);
        Assert.True(validator.Validate(new SaveRsvpSettings(0, DefaultAdditionalGuestLimit: 9, AllowAdditionalGuestRequests: true)).IsValid);
        Assert.False(validator.Validate(new SaveRsvpSettings(0, DefaultAdditionalGuestLimit: -1)).IsValid);
        Assert.False(validator.Validate(new SaveRsvpSettings(0, DefaultAdditionalGuestLimit: 10)).IsValid);
    }

    [Fact]
    public void ExtraPeopleReceiptIsPoliteMentionsCountAndAdaptsHonorific()
    {
        var elder = InviteMe.Application.Features.AI.ThankYouVoices.For([], "An", "Bác");
        var polite = InviteMe.Domain.AI.ThankYouPronouns.Address(RsvpMessages.ExtraPeopleReceived(3), elder);
        Assert.Contains("Cảm ơn bác", polite);
        Assert.Contains("3 người đi cùng bổ sung", polite);
        Assert.Contains("Gia đình sẽ liên hệ", polite);
        Assert.DoesNotContain("bạn", polite, StringComparison.OrdinalIgnoreCase);

        var generic = RsvpMessages.ExtraPeopleReceived(0);
        Assert.Contains("Gia đình sẽ liên hệ", generic);
    }

    [Fact]
    public void OverThresholdWarnsUntilTheCoupleHasSeenTheNumber()
    {
        var rsvp = InviteMe.Domain.Rsvps.RsvpResponse.Create(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        rsvp.Submit("ATTENDING", 2, 0, DateTimeOffset.UtcNow);
        Assert.False(rsvp.OverThreshold(2));
        rsvp.Submit("ATTENDING", 3, 0, DateTimeOffset.UtcNow);
        Assert.True(rsvp.OverThreshold(2));
        rsvp.Accept(DateTimeOffset.UtcNow);
        Assert.Equal((3, false), (rsvp.AcceptedPartySize!.Value, rsvp.OverThreshold(2)));
        rsvp.Submit("ATTENDING", 4, 0, DateTimeOffset.UtcNow);
        Assert.True(rsvp.OverThreshold(2)); // more than the number seen
        rsvp.Submit("MAYBE", 0, 9, DateTimeOffset.UtcNow);
        Assert.False(rsvp.OverThreshold(2)); // MAYBE is never counted
    }

    [Fact]
    public void RulesSettingsAndLocksAreValidated()
    {
        var settings = new SaveRsvpSettingsValidator();
        Assert.True(settings.Validate(new SaveRsvpSettings(0)).IsValid);
        Assert.True(settings.Validate(new SaveRsvpSettings(3, DefaultAdditionalGuestLimit: 9)).IsValid);
        Assert.False(settings.Validate(new SaveRsvpSettings(0, DefaultAdditionalGuestLimit: 10)).IsValid);
        Assert.False(settings.Validate(new SaveRsvpSettings(-1)).IsValid);
        Assert.True(settings.Validate(new SaveRsvpSettings(0, "REQUIRED", true)).IsValid);
        Assert.True(settings.Validate(new SaveRsvpSettings(0, "OPTIONAL")).IsValid);
        Assert.False(settings.Validate(new SaveRsvpSettings(0, "ALWAYS")).IsValid);
        var locks = new LockRsvpsValidator();
        Assert.True(locks.Validate(new LockRsvps(true, [A])).IsValid);
        Assert.True(locks.Validate(new LockRsvps(false, Group: InviteMe.Domain.Guests.GuestGroupKind.RELATIVES)).IsValid);
        Assert.False(locks.Validate(new LockRsvps(true)).IsValid);
        Assert.False(locks.Validate(new LockRsvps(true, [A, A])).IsValid);
        Assert.False(locks.Validate(new LockRsvps(true, Group: (InviteMe.Domain.Guests.GuestGroupKind)99)).IsValid);
    }

    [Fact]
    public void ChangeRequestIsResolvedOnlyOnce()
    {
        var request = InviteMe.Domain.Rsvps.RsvpChangeRequest.Create(Guid.NewGuid(), Guid.NewGuid(), "{}", "LOCKED", DateTimeOffset.UtcNow);
        request.Resolve(InviteMe.Domain.Rsvps.RsvpChangeRequest.Approved, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal("APPROVED", request.Status);
        Assert.Throws<InvalidOperationException>(() => request.Resolve(InviteMe.Domain.Rsvps.RsvpChangeRequest.Rejected, null, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void PlanningRsvpKeepsStatusAndHeadcountConsistentAndAdvancesVersion()
    {
        var rsvp = InviteMe.Domain.Rsvps.RsvpResponse.Create(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal(0, rsvp.Version);
        rsvp.Submit("ATTENDING", 2, 0, DateTimeOffset.UtcNow); rsvp.SetNote("  hi  ", DateTimeOffset.UtcNow); rsvp.Advance();
        Assert.Equal((1, "ATTENDING", 2, "hi"), (rsvp.Version, rsvp.Status, rsvp.ConfirmedPartySize, rsvp.Note));
        rsvp.SetNote(" ", DateTimeOffset.UtcNow); Assert.Null(rsvp.Note);
        rsvp.Submit("MAYBE", 0, 3, DateTimeOffset.UtcNow);
        Assert.Equal((0, 3), (rsvp.ConfirmedPartySize, rsvp.MaybePartySize));
        Assert.Throws<ArgumentException>(() => rsvp.Submit("MAYBE", 1, 3, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => rsvp.Submit("MAYBE", 0, 0, DateTimeOffset.UtcNow));
        rsvp.Submit("ATTENDING", 1, 1, DateTimeOffset.UtcNow);
        Assert.Equal((1, 1), (rsvp.ConfirmedPartySize, rsvp.MaybePartySize));
        Assert.Throws<ArgumentException>(() => rsvp.Submit("ATTENDING", 1, -1, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => rsvp.Submit("DECLINED", 1, 0, DateTimeOffset.UtcNow));
        rsvp.Submit("PENDING", 0, 0, DateTimeOffset.UtcNow);
        Assert.Equal(("PENDING", 0, 0), (rsvp.Status, rsvp.ConfirmedPartySize, rsvp.MaybePartySize));
        Assert.Throws<ArgumentException>(() => rsvp.Submit("PENDING", 1, 0, DateTimeOffset.UtcNow));
    }

    private static RsvpDashboardGuest G(string name, string side, string? status, int maybe = 0, bool request = false, bool over = false,
        params (string Origin, string Attendance, string? Diet)[] people) =>
        new(Guid.NewGuid(), name, side, null, null, "+84", "a@b.c", status, people.Count(p => p.Attendance == "ATTENDING"), maybe, 4, over, null, null, null,
            false, request, people.Select(p => new RsvpDashboardPerson(Guid.NewGuid(), "MEMBER", p.Attendance, p.Diet,
                Origin: InviteMe.Domain.Guests.GuestOrigin.Allowed.Contains(p.Origin) ? p.Origin : InviteMe.Domain.Guests.GuestOrigin.HostInvited)).ToList());

    [Fact]
    public void DashboardCsvHasOneLinePerInvitationEscapesCellsAndBlocksSpreadsheetFormulas()
    {
        var guest = G("=HYPERLINK(\"x\")", "BRIDE", "ATTENDING", people: [("HOST_INVITED", "ATTENDING", "Chay\nít dầu"), ("GUEST_PLUS_ONE", "ATTENDING", null)]);
        var text = System.Text.Encoding.UTF8.GetString(RsvpDashboardMath.Csv([guest], contacts: true)[3..]);
        var line = text.Split("\r\n")[1];
        Assert.StartsWith("\"'=HYPERLINK(\"\"x\"\")\",BRIDE,,'+84,a@b.c,ATTENDING,4,2,0,,\"Chay\nít dầu\",", line);
        Assert.Equal(3, text.Split("\r\n").Length); // header + one invitation + trailing newline
        Assert.DoesNotContain("+84", System.Text.Encoding.UTF8.GetString(RsvpDashboardMath.Csv([guest], contacts: false)));
    }

    [Fact]
    public void DashboardCountsInvitationsByAnswerAndPeopleExpected()
    {
        var data = new RsvpDashboardData(Guid.NewGuid(), 6, 5, null, [
            G("Khoa", "GROOM", "ATTENDING", over: true, people: [("HOST_INVITED", "ATTENDING", null), ("GUEST_PLUS_ONE", "ATTENDING", null), ("HOST_APPROVED_EXTRA", "ATTENDING", null)]),
            G("Lan", "BRIDE", "DECLINED", people: [("HOST_INVITED", "DECLINED", null)]),
            G("Mai", "BRIDE", "MAYBE", maybe: 3, people: [("HOST_INVITED", "PENDING", null)]),
            G("Bao", "BRIDE", "ATTENDING", request: true, people: [("HOST_INVITED", "ATTENDING", "Chay")]),
            G("Tu", "BRIDE", null, people: [("HOST_INVITED", "PENDING", null)])]);
        var d = RsvpDashboardMath.Summarize(data, new RsvpDashboardFilter(), DateTimeOffset.UtcNow);
        Assert.Equal((5, 2, 1, 1, 1, 60.0m), (d.Invitations.Invited, d.Invitations.Attending, d.Invitations.Maybe, d.Invitations.Declined,
            d.Invitations.NotResponded, d.Invitations.ResponseRate));
        Assert.Equal((2, 1, 1), (d.NeedsAction.Invitations, d.NeedsAction.OverLimit, d.NeedsAction.ChangeRequests));
        Assert.Equal((4, 2, 3), (d.People.Expected, d.People.Companions, d.People.Maybe));
        Assert.Equal((2, 2, 1, 1), (d.People.ConfirmedInvitations, d.People.HostInvitedConfirmed, d.People.GuestPlusOneConfirmed, d.People.HostApprovedExtraConfirmed));
        Assert.Equal((1L, false, true), (d.Capacity.Remaining!.Value, d.Capacity.OverCapacity, d.Capacity.MaybeMayExceed)); // 5 coming + 3 maybe > 6
        Assert.Equal(1, d.Notes.InvitationsWithDietaryNote);
        Assert.Equal(4, RsvpDashboardMath.Summarize(data, new RsvpDashboardFilter(Side: "BRIDE"), DateTimeOffset.UtcNow).Invitations.Invited);
        Assert.Equal(["Bao", "Khoa"], RsvpDashboardMath.Filter(data, new RsvpDashboardFilter(Status: RsvpGuestStatus.NeedsAction)).Select(g => g.RecipientName));
        Assert.Equal(["Bao", "Khoa"], RsvpDashboardMath.Filter(data, new RsvpDashboardFilter(Status: RsvpGuestStatus.Attending)).Select(g => g.RecipientName));
        Assert.Equal(["Mai"], RsvpDashboardMath.Filter(data, new RsvpDashboardFilter(Status: RsvpGuestStatus.Maybe)).Select(g => g.RecipientName));
        var row = RsvpDashboardMath.Row(data.Guests[0], contacts: false);
        Assert.Equal((4, 3, true, true, (string?)null), (row.MaxAllowedGuests, row.People, row.OverLimit, row.NeedsAction, row.Phone));
    }
}
