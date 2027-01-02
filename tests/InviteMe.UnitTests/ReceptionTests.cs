using FluentValidation;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

// Report5 Unit Test sheets 06 - 10. The UTCID of each case is its first argument or the comment above it. The RSVP and
// capacity rules run in the store's transaction (integration tests); here the handler must pass its refusal on and stay silent.
public sealed class ReceptionTests
{
    private const string Token = "ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34";
    private static readonly Guid Wedding = Guid.NewGuid(), Duc = Guid.NewGuid(), Binh = Guid.NewGuid(), User = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 11, 0, 0, TimeSpan.Zero);

    // ---------------- 06. Reception Guest Search ----------------

    [Theory]
    [InlineData("UTCID01", "nguyen van duc", "Nguyễn Văn Đức")]
    [InlineData("UTCID02", "BÌNH", "Trần Thị Bình")]
    [InlineData("UTCID03", "be na", "Nguyễn Văn Đức")] // companion
    [InlineData("UTCID05", "567", null)]               // 3 digits do not match a phone
    [InlineData("UTCID07", "zz", null)]
    public async Task SearchIgnoresAccentsAndCase(string utcid, string q, string? expected)
    {
        Assert.NotEmpty(utcid);
        var found = await Handler(new Store()).SearchAsync(Wedding, new(q), default);
        Assert.Equal(expected is null ? [] : [expected], found.Select(x => x.RecipientName));
    }

    [Fact] // UTCID04
    public async Task SearchByPhoneDigitsDoesNotReturnThePhone()
    {
        var found = Assert.Single(await Handler(new Store()).SearchAsync(Wedding, new("234567"), default));
        Assert.Equal((Duc, 3, 1, "BRIDE"), (found.ReceptionInvitationId, found.Places, found.CheckedIn, found.Side));
        Assert.Equal(("REQUIRED", false), (found.RsvpCheckInPolicy, found.AllowWalkIns));
        Assert.DoesNotContain("0901", System.Text.Json.JsonSerializer.Serialize(found));
    }

    [Theory]
    [InlineData("UTCID06", 1)]
    [InlineData("UTCID09", 101)]
    public async Task SearchTextIsTwoToAHundredCharacters(string utcid, int length)
    {
        Assert.NotEmpty(utcid);
        var error = await Assert.ThrowsAsync<ValidationException>(() => Handler(new Store()).SearchAsync(Wedding, new(new string('x', length)), default));
        Assert.Equal("Type 2 to 100 characters of a name or phone number.", Assert.Single(error.Errors).ErrorMessage);
    }

    [Fact] // UTCID08
    public async Task SearchAcceptsAHundredCharacters() =>
        Assert.Empty(await Handler(new Store()).SearchAsync(Wedding, new(new string('x', 100)), default));

    [Fact] // UTCID10
    public Task SearchNeedsCheckInManage() => Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
        () => Handler(new Store(), [WeddingPermission.GUEST_VIEW]).SearchAsync(Wedding, new("binh"), default));

    [Fact] // UTCID11
    public async Task SearchReturnsTheFirstTwentyInNameOrder()
    {
        var store = new Store { Candidates = Enumerable.Range(1, 25).Reverse().Select(i => Candidate(Guid.NewGuid(), $"Khách Mời {i:00}")).ToList() };
        var found = await Handler(store).SearchAsync(Wedding, new("khach moi"), default);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => $"Khách Mời {i:00}"), found.Select(x => x.RecipientName));
    }

    // ---------------- 07. Guest Check-in ----------------

    [Fact] // UTCID01
    public async Task CheckInShowsNameTableAndSeatAndTellsTheOtherCounters()
    {
        var store = new Store();
        var events = new RecordingChanges();
        var result = await Handler(store, events: events).CheckInAsync(Wedding, new(Token, null, [store.Place]), default);
        var place = Assert.Single(result.Places);
        Assert.Equal(("Nguyễn Văn Đức", "Bác"), (result.RecipientName, result.Honorific));
        Assert.Equal(("Nguyễn Văn Đức", "Bàn 1", 1, CheckInOutcome.CheckedIn, CheckInKind.Invited, CheckInMethod.Normal, "ATTENDING"),
            (place.PersonName, place.Table, place.SeatNumber, place.Result, place.Kind, place.CheckInMethod, place.OriginalRsvpStatus));
        Assert.Equal(["GuestCheckedIn"], events.Types);
        Assert.Equal(User, store.Actor);
    }

    [Fact] // UTCID02
    public async Task ASecondScanIsAlreadyCheckedInAndSendsNoEvent()
    {
        var store = new Store { Inserted = false };
        var events = new RecordingChanges();
        var result = await Handler(store, events: events).CheckInAsync(Wedding, new(Token, null, [store.Place]), default);
        Assert.Equal((CheckInOutcome.AlreadyCheckedIn, Now), (Assert.Single(result.Places).Result, result.Places[0].CheckedInAt));
        Assert.Empty(events.Types);
    }

    [Fact] // UTCID03
    public async Task AGuestWithoutAnAnswerAdmittedByTheOptionalPolicyIsCounterVerified()
    {
        var store = new Store { Status = RsvpPlaceStatus.Pending, Table = null, Method = CheckInMethod.CounterVerified, Original = "NOT_RESPONDED" };
        var place = Assert.Single((await Handler(store).CheckInAsync(Wedding, new(null, Duc, [store.Place]), default)).Places);
        Assert.Equal((CheckInOutcome.CheckedIn, RsvpPlaceStatus.Pending, (string?)null, CheckInMethod.CounterVerified, "NOT_RESPONDED"),
            (place.Result, place.Status, place.Table, place.CheckInMethod, place.OriginalRsvpStatus));
    }

    [Theory]
    [InlineData("UTCID04", "RSVP_CONFIRMATION_REQUIRED")] // no answer, policy REQUIRED
    [InlineData("UTCID05", "RSVP_DECLINED")]
    [InlineData("UTCID06", "RSVP_PLACE_NOT_ATTENDING")]
    [InlineData("UTCID07", "PLACE_NOT_IN_INVITATION")]
    public async Task ARefusedCheckInIsPassedOnWithoutAnEvent(string utcid, string code)
    {
        Assert.NotEmpty(utcid);
        var store = new Store { Refusal = code };
        var events = new RecordingChanges();
        await Problem(ProblemKind.BusinessRule, code, () => Handler(store, events: events).CheckInAsync(Wedding, new(Token, null, [store.Place]), default));
        Assert.Empty(events.Types);
    }

    [Theory]
    [InlineData("UTCID08", true, true, "one", "Send either the scanned code or the reception invitation id.")]
    [InlineData("UTCID09", false, false, "one", "Send either the scanned code or the reception invitation id.")]
    [InlineData("UTCID10", true, false, "none", "Choose 1 to 50 different guests.")]
    [InlineData("UTCID11", true, false, "twice", "Choose 1 to 50 different guests.")]
    [InlineData("UTCID12", true, false, "51", "Choose 1 to 50 different guests.")]
    public async Task CheckInInputIsValidatedBeforeTheStore(string utcid, bool code, bool guestId, string places, string message)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        IReadOnlyList<Guid> ids = places switch
        {
            "none" => [], "twice" => [store.Place, store.Place], "51" => Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToList(), _ => [store.Place]
        };
        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            Handler(store).CheckInAsync(Wedding, new(code ? Token : null, guestId ? Duc : null, ids), default));
        Assert.Equal(message, Assert.Single(error.Errors).ErrorMessage);
        Assert.Null(store.Actor);
    }

    [Fact] // UTCID13
    public async Task FiftyPlacesAreCheckedInTogether()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();
        var result = await Handler(new Store { Places = ids }).CheckInAsync(Wedding, new(null, Duc, ids), default);
        Assert.Equal(ids, result.Places.Select(x => x.GuestId)); // in the requested order
    }

    [Fact] // UTCID14
    public Task AnUnknownGuestIsNotFound() => Problem(ProblemKind.NotFound, "GUEST_NOT_FOUND",
        () => Handler(new Store()).CheckInAsync(Wedding, new(null, Guid.NewGuid(), [Guid.NewGuid()]), default));

    [Fact] // UTCID15
    public Task AnUnknownTokenIsNotFound() => Problem(ProblemKind.NotFound, "INVITATION_UNAVAILABLE",
        () => Handler(new Store()).CheckInAsync(Wedding, new(new string('f', 64), null, [Guid.NewGuid()]), default));

    [Fact] // UTCID16
    public async Task ACodeThatIsNotAnInvitationIsRefused()
    {
        var store = new Store();
        await Assert.ThrowsAsync<ValidationException>(() => Handler(store).CheckInAsync(Wedding, new("https://example.com/not-a-qr", null, [store.Place]), default));
        Assert.Null(store.Actor);
    }

    [Fact] // UTCID17
    public Task CheckInNeedsCheckInManage() => Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
        () => Handler(new Store(), [WeddingPermission.GUEST_EDIT]).CheckInAsync(Wedding, new(Token, null, [Guid.NewGuid()]), default));

    [Fact] // UTCID18
    public Task CheckInNeedsASignedInUser() => Problem(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED",
        () => Handler(new Store(), user: null).CheckInAsync(Wedding, new(Token, null, [Guid.NewGuid()]), default));

    [Fact] // UTCID19
    public Task CheckInNeedsThePlanFeature() => Problem(ProblemKind.Forbidden, PlanRules.LimitReached,
        () => Handler(new Store(), plans: new DenyFeature(PlanFeature.Checkin)).CheckInAsync(Wedding, new(Token, null, [Guid.NewGuid()]), default));

    // ---------------- 08. Walk-in Guests ----------------

    private static readonly string Key = Guid.NewGuid().ToString();

    [Fact] // UTCID01
    public async Task AnUninvitedGuestIsAddedAndCheckedIn()
    {
        var store = new Store { Kind = CheckInKind.WalkIn };
        var events = new RecordingChanges();
        var result = await Handler(store, [WeddingPermission.WALK_IN_MANAGE], events)
            .WalkInAsync(Wedding, Key, new(null, "Phạm Thị Dung", 1, "Chị", "BRIDE"), default);
        Assert.True(result.NewGuest);
        Assert.Equal((CheckInOutcome.CheckedIn, CheckInKind.WalkIn), (Assert.Single(result.Places).Result, result.Places[0].Kind));
        Assert.Equal(["PlanningWalkInAdded", "GuestCheckedIn"], events.Types);
    }

    [Fact] // UTCID02
    public async Task AReplayedRequestSendsNoEvent()
    {
        var store = new Store { Replayed = true };
        var events = new RecordingChanges();
        var result = await Handler(store, [WeddingPermission.WALK_IN_MANAGE], events).WalkInAsync(Wedding, Key, new(null, "Phạm Thị Dung", 1), default);
        Assert.Single(result.Places);
        Assert.Empty(events.Types);
    }

    [Theory]
    [InlineData("UTCID03", null)]
    [InlineData("UTCID04", "abc")]
    [InlineData("UTCID05", "00000000-0000-0000-0000-000000000000")]
    public async Task TheIdempotencyKeyIsANonEmptyUuid(string utcid, string? key)
    {
        Assert.NotEmpty(utcid);
        var error = await Assert.ThrowsAsync<ValidationException>(() => Handler(new Store(), [WeddingPermission.WALK_IN_MANAGE])
            .WalkInAsync(Wedding, key, new(null, "A", 1), default));
        Assert.Equal("Idempotency-Key must be a non-empty UUID.", Assert.Single(error.Errors).ErrorMessage);
    }

    public static TheoryData<string, AddWalkIn, bool> WalkIns => new()
    {
        { "UTCID06", new(Duc, "A", 1), false },
        { "UTCID07", new(null, "  ", 1), false },
        { "UTCID08", new(null, "A", 0), false },
        { "UTCID09", new(null, "A", 1), true },
        { "UTCID10", new(null, "A", 20), true },
        { "UTCID11", new(null, "A", 21), false },
        { "UTCID12", new(null, "A", 3, Names: ["B", "C"]), true },
        { "UTCID13", new(null, "A", 2, Names: ["B", "C"]), false }, // the recipient is one of the two
        { "UTCID14", new(Duc, null, 2, Names: ["B", "C"]), true },
        { "UTCID15", new(null, "A", 1, Side: "LEFT"), false },
        { "UTCID16", new(null, new string('a', 151), 1), false }
    };

    [Theory, MemberData(nameof(WalkIns))]
    public async Task WalkInInputIsValidated(string utcid, AddWalkIn input, bool valid)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        var act = () => Handler(store, [WeddingPermission.WALK_IN_MANAGE, WeddingPermission.CHECKIN_MANAGE]).WalkInAsync(Wedding, Key, input, default);
        if (valid) await act();
        else await Assert.ThrowsAsync<ValidationException>(act);
        Assert.Equal(valid, store.Actor is not null);
    }

    [Theory]
    [InlineData("UTCID18", WeddingPermission.CHECKIN_MANAGE, false)] // an uninvited guest needs WALK_IN_MANAGE
    [InlineData("UTCID19", WeddingPermission.WALK_IN_MANAGE, true)]  // a companion of an invitation needs CHECKIN_MANAGE
    public async Task EachKindOfExtraPersonNeedsItsOwnPermission(string utcid, WeddingPermission granted, bool companion)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        await Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", () => Handler(store, [granted])
            .WalkInAsync(Wedding, Key, companion ? new(Duc, null, 1) : new(null, "A", 1), default));
        Assert.Null(store.Actor);
    }

    [Theory]
    [InlineData("UTCID20", "CAPACITY_EXCEEDED")] // a reason does not override the capacity
    [InlineData("UTCID21", "WALK_INS_DISABLED")]
    [InlineData("UTCID22", "WALK_IN_DUPLICATE_GUEST")]
    public async Task ARefusedWalkInIsPassedOnWithoutAnEvent(string utcid, string code)
    {
        Assert.NotEmpty(utcid);
        var events = new RecordingChanges();
        await Problem(ProblemKind.BusinessRule, code, () => Handler(new Store { Refusal = code }, [WeddingPermission.WALK_IN_MANAGE], events)
            .WalkInAsync(Wedding, Key, new(null, "A", 1), default));
        Assert.Empty(events.Types);
    }

    // ---------------- 09. Undo Check-in ----------------

    [Theory]
    [InlineData("UTCID01", 10)]
    [InlineData("UTCID03", 500)]
    public async Task UndoKeepsTheReasonAndTellsTheOtherCounters(string utcid, int length)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        var events = new RecordingChanges();
        var reason = new string('n', length);
        var result = await Handler(store, events: events).VoidAsync(Wedding, store.Place, new(" " + reason + " "), default);
        Assert.Equal((Duc, store.Place, 1), (result.ReceptionInvitationId, result.GuestId, result.Seats.Count)); // seats are read again
        Assert.Equal((reason, User), (store.Reason, store.Actor!.Value));
        Assert.Equal(["GuestCheckInVoided"], events.Types);
    }

    [Theory]
    [InlineData("UTCID02", 0)]
    [InlineData("UTCID04", 501)]
    public async Task UndoReasonIsOneToFiveHundredCharacters(string utcid, int length)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        var error = await Assert.ThrowsAsync<ValidationException>(() => Handler(store).VoidAsync(Wedding, store.Place, new(new string('x', length)), default));
        Assert.Equal("Reason is 1 to 500 characters.", Assert.Single(error.Errors).ErrorMessage);
        Assert.Null(store.Actor);
    }

    [Theory]
    [InlineData("UTCID05", false, 0)] // not checked in
    [InlineData("UTCID06", true, 1)]  // undone by another counter meanwhile
    public async Task UndoOfAPlaceThatIsNotCheckedInIsNotFound(string utcid, bool known, int voidCalls)
    {
        Assert.NotEmpty(utcid);
        var store = new Store { Known = known, Voidable = false };
        var events = new RecordingChanges();
        await Problem(ProblemKind.NotFound, "CHECK_IN_NOT_FOUND", () => Handler(store, events: events).VoidAsync(Wedding, store.Place, new("x"), default));
        Assert.Equal((voidCalls, 0), (store.VoidCalls, events.Types.Count));
    }

    [Fact] // UTCID07
    public Task UndoNeedsCheckInManage() => Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
        () => Handler(new Store(), [WeddingPermission.RSVP_VIEW]).VoidAsync(Wedding, Guid.NewGuid(), new("x"), default));

    // ---------------- 10. Attendance Summary ----------------

    private static CheckInPlaceStats Stat(string side, string status, bool checkedIn, string? kind = null, string? method = null,
        string? original = null, bool assigned = true, bool legacyReason = false) =>
        new(side, status, checkedIn, kind == CheckInKind.WalkIn, kind, method, original, assigned, legacyReason);

    private static readonly IReadOnlyList<CheckInPlaceStats> Mixed =
    [
        Stat("BRIDE", RsvpPlaceStatus.Used, true, CheckInKind.Invited, CheckInMethod.Normal, "ATTENDING"),
        Stat("BRIDE", RsvpPlaceStatus.Used, false),
        Stat("BRIDE", RsvpPlaceStatus.Unused, true, CheckInKind.Invited, legacyReason: true), // recorded before check-in v2
        Stat("GROOM", RsvpPlaceStatus.Pending, true, CheckInKind.Invited, CheckInMethod.CounterVerified, "NOT_RESPONDED", assigned: false),
        Stat("UNSPECIFIED", RsvpPlaceStatus.Used, true, CheckInKind.WalkIn, CheckInMethod.Normal, assigned: false)
    ];

    [Fact] // UTCID01
    public async Task SummarySplitsArrivalsBySource()
    {
        var store = new Store { Stats = Mixed };
        var s = await Handler(store).SummaryAsync(Wedding, default);
        Assert.Equal((2, 4, 1, 1, 1, 1), (s.ConfirmedGuestCount, s.CheckedIn, s.CheckedInConfirmed, s.CheckedInWithoutRsvp, s.CheckedInExceptions, s.CheckedInWalkIns));
        Assert.Equal((1, 0, 2), (s.CheckedInCounterVerified, s.CheckedInInvitedCompanions, s.CheckedInUnassigned));
        Assert.Null(store.AskedGroups); // every group
    }

    [Fact] // UTCID02
    public async Task AGroupScopedRsvpViewerCountsOnlyThatGroup()
    {
        var store = new Store { Stats = Mixed };
        await Handler(store, [WeddingPermission.RSVP_VIEW], group: GuestGroupKind.RELATIVES).SummaryAsync(Wedding, default);
        Assert.Equal([GuestGroupKind.RELATIVES], store.AskedGroups!);
    }

    [Fact] // UTCID03
    public Task SummaryNeedsCheckInManageOrRsvpView() => Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
        () => Handler(new Store(), [WeddingPermission.GUEST_VIEW]).SummaryAsync(Wedding, default));

    [Fact] // UTCID04
    public async Task SummaryOfAnEmptyWeddingIsZero()
    {
        var s = await Handler(new Store { Stats = [] }).SummaryAsync(Wedding, default);
        Assert.Equal((0, 0, 0, 0), (s.ConfirmedGuestCount, s.CheckedIn, s.CheckedInWalkIns, s.CheckedInUnassigned));
        Assert.Empty(s.BySide);
    }

    [Fact] // UTCID05
    public async Task SummaryListsTheSidesInOrder()
    {
        var s = await Handler(new Store { Stats = Mixed }).SummaryAsync(Wedding, default);
        Assert.Equal([("BRIDE", 2, 2), ("GROOM", 0, 1), ("UNSPECIFIED", 0, 1)], s.BySide.Select(x => (x.Side, x.ConfirmedGuestCount, x.CheckedIn)));
    }

    [Fact]
    public async Task ProgressCountsOnlyArrivalsAmongConfirmedGuestsOnEachSide()
    {
        var summary = await Handler(new Store { Stats = [
            Stat("BRIDE", RsvpPlaceStatus.Used, true, CheckInKind.Invited),
            Stat("BRIDE", RsvpPlaceStatus.Used, true, CheckInKind.Invited),
            Stat("BRIDE", RsvpPlaceStatus.Pending, true, CheckInKind.Invited),
            Stat("GROOM", RsvpPlaceStatus.Used, true, CheckInKind.InvitedCompanion)
        ] }).SummaryAsync(Wedding, default);
        Assert.Equal((2, 2, 4), (summary.ConfirmedGuestCount, summary.ConfirmedGuestsCheckedIn, summary.CheckedIn));
        Assert.Equal([("BRIDE", 2, 2, 3), ("GROOM", 0, 0, 1)], summary.BySide.Select(x =>
            (x.Side, x.ConfirmedGuestCount, x.ConfirmedGuestsCheckedIn, x.CheckedIn)));
    }

    [Fact] // UTCID06
    public async Task AnAnswerChangedAfterArrivalDoesNotMoveTheGuestToAnotherGroup()
    {
        var s = await Handler(new Store { Stats = [Stat("BRIDE", RsvpPlaceStatus.Unused, true, CheckInKind.Invited, CheckInMethod.Normal, "ATTENDING")] })
            .SummaryAsync(Wedding, default);
        Assert.Equal((1, 0, 0), (s.CheckedInConfirmed, s.CheckedInWithoutRsvp, s.CheckedInExceptions));
    }

    // ---------------- helpers ----------------

    private static ReceptionCandidate Candidate(Guid id, string name) => new(id, name, null, "UNSPECIFIED", null, [name], 1, 0, []);

    private static ReceptionHandler Handler(Store store, WeddingPermission[]? granted = null, RecordingChanges? events = null,
        GuestGroupKind? group = null, IWeddingEntitlements? plans = null) => Handler(store, User, granted, events, group, plans);

    private static ReceptionHandler Handler(Store store, Guid? user, WeddingPermission[]? granted = null, RecordingChanges? events = null,
        GuestGroupKind? group = null, IWeddingEntitlements? plans = null) =>
        new(store, store, new GrantedPermissions(granted ?? [WeddingPermission.CHECKIN_MANAGE], group), new TestUser(user), events ?? new(),
            new([new ReceptionSearchQueryValidator()]), new([new CheckInGuestsValidator()]), new([new AddWalkInValidator()]),
            new([new VoidCheckInValidator()]), new([new ReleaseSeatsValidator()]), plans ?? new AllowAllEntitlements());

    private static async Task Problem(ProblemKind kind, string code, Func<Task> act)
    {
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(act);
        Assert.Equal((kind, code), (error.Kind, error.Code));
    }

    private sealed class Store : IReceptionStore, IGuestAccessStore
    {
        public Guid Place { get; } = Guid.NewGuid();
        public IReadOnlyList<Guid>? Places { get; init; }
        public bool Inserted { get; init; } = true;
        public bool Replayed { get; init; }
        public bool Known { get; init; } = true;
        public bool Voidable { get; init; } = true;
        public string? Refusal { get; init; }
        public string Status { get; init; } = RsvpPlaceStatus.Used;
        public string? Table { get; init; } = "Bàn 1";
        public string Kind { get; init; } = CheckInKind.Invited;
        public string Method { get; init; } = CheckInMethod.Normal;
        public string Original { get; init; } = "ATTENDING";
        public IReadOnlyList<CheckInPlaceStats> Stats { get; init; } = [];
        public IReadOnlyList<ReceptionCandidate> Candidates { get; init; } =
        [
            new(Duc, "Nguyễn Văn Đức", "Bác", "BRIDE", "0901 234 567", ["Nguyễn Văn Đức", "Bé Na"], 3, 1, ["Bàn 1"]),
            new(Binh, "Trần Thị Bình", "Chị", "GROOM", null, ["Trần Thị Bình"], 1, 0, [])
        ];
        public Guid? Actor { get; private set; }
        public string? Reason { get; private set; }
        public int VoidCalls { get; private set; }
        public IReadOnlySet<GuestGroupKind>? AskedGroups { get; private set; }

        private void Write(Guid actor)
        {
            Actor = actor;
            if (Refusal is not null) throw new ApplicationProblemException(ProblemKind.BusinessRule, Refusal, "Refused.");
        }

        public Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>
            Task.FromResult(guestId == Duc ? new ReceptionGuest(Duc, "Nguyễn Văn Đức", "Bác") : null);
        public Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(Candidates);
        public Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid guestId, IReadOnlyList<Guid> placeIds, Guid actor, CancellationToken ct)
        {
            Write(actor);
            return Task.FromResult<IReadOnlyCollection<Guid>>(Inserted ? placeIds.ToList() : []);
        }
        public Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(Stats);
        public Task<IReadOnlyList<CheckInPlaceStats>> PlaceStatsScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<GuestGroupKind>? groupScope)
        {
            AskedGroups = groupScope;
            return Task.FromResult(Stats);
        }
        public Task<Guid?> FindReceptionInvitationIdByGuestAsync(Guid weddingId, Guid placeId, CancellationToken ct) => Task.FromResult<Guid?>(Known ? Duc : null);
        public Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct)
        {
            Write(actor);
            return Task.FromResult(new WalkInOutcome(Duc, input.RecipientName ?? "Nguyễn Văn Đức", input.Honorific, [Place], input.ReceptionInvitationId is null, false, Replayed));
        }
        public Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid placeId, Guid actor, string reason, CancellationToken ct)
        {
            VoidCalls++;
            Write(actor);
            Reason = reason;
            return Task.FromResult(Voidable ? new VoidedCheckIn(Duc, Now) : null);
        }

        public Task<GuestAccessTarget?> FindAsync(string token, Guid? weddingId, CancellationToken ct) =>
            Task.FromResult(token == Token && weddingId == Wedding ? new GuestAccessTarget(Duc, Wedding, "Nguyễn Văn Đức", "Bác") : null);
        public Task<IReadOnlyList<ReceptionSeatDto>> SeatsAsync(Guid guestId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReceptionSeatDto>>((Places ?? [Place]).Select((id, i) => new ReceptionSeatDto(id, i + 1,
                "Nguyễn Văn Đức", Status, Table, Table is null ? null : i + 1, Now, Kind, Method, Original)).ToList());
        public Task<ReceptionPolicyDto> CheckInPolicyAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(new ReceptionPolicyDto("REQUIRED", false));
        public Task<SeatingPublicationDto> PublicationAsync(Guid weddingId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SeatingPublicationDto> SetPublishedAsync(Guid weddingId, Guid? actor, bool published, CancellationToken ct) => throw new NotSupportedException();
    }
}
