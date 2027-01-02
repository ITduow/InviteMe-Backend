using System.Text;
using FluentValidation;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

// Report5 Unit Test sheets 01 - 05. The UTCID of each case is its first argument or the comment above it.
public sealed class GuestAccessTests
{
    private const string Token = "ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34";
    private static readonly string Unknown = new('f', 64);
    private static readonly Guid Wedding = Guid.NewGuid(), Guest = Guid.NewGuid(), User = Guid.NewGuid();

    // ---------------- 01. Read QR Token ----------------

    public static TheoryData<string, string?, bool> Codes => new()
    {
        { "UTCID01", Token, true },
        { "UTCID02", Token.ToUpperInvariant(), true },
        { "UTCID03", "https://inviteme.app/invite/" + Token.ToUpperInvariant(), true },
        { "UTCID04", "http://localhost:3000/invite/" + Token + "/", true },
        { "UTCID05", "  " + Token + "  ", true },
        { "UTCID06", null, false },
        { "UTCID07", "   ", false },
        { "UTCID08", Token[..63], false },
        { "UTCID09", Token + "a", false },
        { "UTCID10", "https://inviteme.app/invite/not-a-token", false },
        { "UTCID11", "javascript:alert(1)", false },
        { "UTCID12", "https://inviteme.app/" + new string('x', 2048) + "/" + Token, false },
        { "UTCID13", new string('g', 64), false }
    };

    [Theory, MemberData(nameof(Codes))]
    public void ScannedCodeAcceptsOnlyInvitationTokens(string utcid, string? code, bool valid)
    {
        Assert.NotEmpty(utcid);
        Assert.Equal(valid, GuestAccessHandler.TryReadToken(code, out var token));
        Assert.Equal(valid ? Token : "", token);
    }

    // ---------------- 02. Personal QR Image ----------------

    [Theory]
    [InlineData("UTCID01", "svg", false, "image/svg+xml", null)]
    [InlineData("UTCID02", "png", false, "image/png", null)]
    [InlineData("UTCID03", "svg", true, "image/svg+xml", "inviteme-qr.svg")]
    [InlineData("UTCID04", "png", true, "image/png", "inviteme-qr.png")]
    public async Task QrEncodesTheInvitationLinkInTheRequestedFormat(string utcid, string format, bool download, string contentType, string? fileName)
    {
        Assert.NotEmpty(utcid);
        var image = await Handler(new Store()).QrAsync(Token, new(format, download), default);
        Assert.Equal((contentType, fileName), (image.ContentType, image.DownloadName));
        Assert.Equal("http://localhost:3000/invite/" + Token, Encoding.UTF8.GetString(image.Content));
    }

    [Fact] // UTCID05
    public async Task QrRefusesAnotherImageFormat()
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => Handler(new Store()).QrAsync(Token, new("gif"), default));
        Assert.Equal("Use svg or png.", Assert.Single(error.Errors).ErrorMessage);
    }

    [Theory]
    [InlineData("UTCID06", "unknown", 1)] // asked for, not found
    [InlineData("UTCID07", "upper", 0)]   // the link token is lower case: the store is not queried
    [InlineData("UTCID08", "short", 0)]
    public async Task QrOfAnUnknownOrMalformedTokenIsNotFound(string utcid, string kind, int queries)
    {
        Assert.NotEmpty(utcid);
        var store = new Store();
        var token = kind switch { "unknown" => Unknown, "upper" => Token.ToUpperInvariant(), _ => Token[..63] };
        await Problem(ProblemKind.NotFound, "INVITATION_UNAVAILABLE", () => Handler(store).QrAsync(token, new(), default));
        Assert.Equal(queries, store.Queries);
    }

    // ---------------- 03. Guest Seat View ----------------

    [Fact] // UTCID01
    public async Task GuestSeesNoSeatBeforeThePlanIsPublished()
    {
        var seats = await Handler(new Store { Published = false }).PublicSeatsAsync(Token, default);
        Assert.Equal(("Nguyễn Văn An", "Bác", false), (seats.RecipientName, seats.Honorific, seats.Published));
        Assert.Empty(seats.Seats);
    }

    [Theory]
    [InlineData("UTCID02", RsvpPlaceStatus.Used, "Bàn 1", 1, "Bàn 1", 1)]
    [InlineData("UTCID03", RsvpPlaceStatus.Unused, "Bàn 1", 1, null, null)] // a declined place hides its table
    [InlineData("UTCID04", RsvpPlaceStatus.Pending, null, null, null, null)]
    public async Task GuestSeesTheTableOfAPublishedPlan(string utcid, string status, string? table, int? seat, string? shownTable, int? shownSeat)
    {
        Assert.NotEmpty(utcid);
        var store = new Store { Seats = [Seat(1, status, table, seat)] };
        var shown = Assert.Single((await Handler(store).PublicSeatsAsync(Token, default)).Seats);
        Assert.Equal((status, shownTable, shownSeat), (shown.Status, shown.Table, shown.SeatNumber));
    }

    [Fact] // UTCID05
    public Task SeatsOfAnUnknownTokenAreNotFound() =>
        Problem(ProblemKind.NotFound, "INVITATION_UNAVAILABLE", () => Handler(new Store()).PublicSeatsAsync(Unknown, default));

    // ---------------- 04. Reception QR Lookup ----------------

    [Fact] // UTCID01
    public async Task ReceptionLookupReadsTheGuestFromTheScannedLink()
    {
        var store = new Store { Seats = [Seat(1, RsvpPlaceStatus.Used, "Bàn 1", 1), Seat(2, RsvpPlaceStatus.Unused, "Bàn 1", 2)] };
        var found = await Handler(store, WeddingPermission.CHECKIN_MANAGE).LookupAsync(Wedding, new("https://inviteme.app/invite/" + Token), default);
        Assert.Equal((Guest, true, 2), (found.ReceptionInvitationId, found.Published, found.Seats.Count));
        Assert.Equal((RsvpPlaceStatus.Unused, "Bàn 1"), (found.Seats[1].Status, found.Seats[1].Table)); // kept for reception
        Assert.Equal(("REQUIRED", false), (found.RsvpCheckInPolicy, found.AllowWalkIns));
        Assert.Equal(Wedding, store.AskedWedding); // the token must belong to this wedding
    }

    [Fact] // UTCID02
    public async Task ReceptionSeesTheTableBeforeThePlanIsPublished()
    {
        var found = await Handler(new Store { Published = false }, WeddingPermission.CHECKIN_MANAGE).LookupAsync(Wedding, new(Token), default);
        Assert.Equal((false, "Bàn 1"), (found.Published, found.Seats[0].Table));
    }

    [Fact] // UTCID03
    public Task ReceptionLookupNeedsCheckInManage() => Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
        () => Handler(new Store(), WeddingPermission.GUEST_VIEW).LookupAsync(Wedding, new(Token), default));

    [Theory]
    [InlineData("UTCID04", "hello")]
    [InlineData("UTCID06", "   ")]
    public async Task ReceptionLookupRefusesACodeThatIsNotAnInvitation(string utcid, string code)
    {
        Assert.NotEmpty(utcid);
        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            Handler(new Store(), WeddingPermission.CHECKIN_MANAGE).LookupAsync(Wedding, new(code), default));
        Assert.Equal("Scan the guest QR or paste the invitation link / token.", Assert.Single(error.Errors).ErrorMessage);
    }

    [Fact] // UTCID05
    public Task ReceptionLookupDoesNotFindAGuestOfAnotherWedding() => Problem(ProblemKind.NotFound, "INVITATION_UNAVAILABLE",
        () => Handler(new Store(), WeddingPermission.CHECKIN_MANAGE).LookupAsync(Guid.NewGuid(), new(Token), default));

    [Fact] // UTCID07
    public Task ReceptionLookupNeedsThePlanFeature() => Problem(ProblemKind.Forbidden, PlanRules.LimitReached,
        () => Handler(new Store(), WeddingPermission.CHECKIN_MANAGE, plans: new DenyFeature(PlanFeature.Checkin)).LookupAsync(Wedding, new(Token), default));

    // ---------------- 05. Publish Seating Plan ----------------

    [Theory]
    [InlineData("UTCID01", true, "PlanningSeatingPublished")]
    [InlineData("UTCID02", false, "PlanningSeatingUnpublished")]
    public async Task WeddingWideSeatingEditorPublishesAndUnpublishes(string utcid, bool published, string eventType)
    {
        Assert.NotEmpty(utcid);
        var store = new Store { Published = !published };
        var events = new RecordingChanges();
        var result = await Handler(store, WeddingPermission.SEATING_EDIT, events: events).SetPublishedAsync(Wedding, published, default);
        Assert.Equal((published, published ? User : null), (result.Published, result.PublishedBy));
        Assert.Equal([eventType], events.Types);
    }

    [Fact] // UTCID03
    public async Task GroupScopedCoHostCannotPublishThePlan()
    {
        var store = new Store();
        var events = new RecordingChanges();
        await Problem(ProblemKind.Forbidden, "WEDDING_SCOPE_REQUIRED", () => Handler(store, WeddingPermission.SEATING_EDIT, events: events,
            group: GuestGroupKind.RELATIVES).SetPublishedAsync(Wedding, true, default));
        Assert.Equal((0, 0), (store.PublishCalls, events.Types.Count));
    }

    [Fact] // UTCID04
    public async Task ViewingSeatsIsNotEnoughToPublish()
    {
        var store = new Store();
        await Problem(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
            () => Handler(store, WeddingPermission.SEATING_VIEW).SetPublishedAsync(Wedding, true, default));
        Assert.Equal(0, store.PublishCalls);
    }

    [Fact] // UTCID05
    public async Task PublishingNeedsThePlanFeature()
    {
        var store = new Store { Published = false };
        await Problem(ProblemKind.Forbidden, PlanRules.LimitReached, () => Handler(store, WeddingPermission.SEATING_EDIT,
            plans: new DenyFeature(PlanFeature.PublicSeatLookup)).SetPublishedAsync(Wedding, true, default));
        Assert.Equal(0, store.PublishCalls);
    }

    [Fact] // UTCID06
    public async Task UnpublishingIsAlwaysAllowedByThePlan() => Assert.False((await Handler(new Store(), WeddingPermission.SEATING_EDIT,
        plans: new DenyFeature(PlanFeature.PublicSeatLookup)).SetPublishedAsync(Wedding, false, default)).Published);

    // ---------------- helpers ----------------

    private static ReceptionSeatDto Seat(int position, string status, string? table, int? seat) =>
        new(Guid.NewGuid(), position, null, status, table, seat, null);

    private static GuestAccessHandler Handler(Store store, WeddingPermission? permission = null, RecordingChanges? events = null,
        GuestGroupKind? group = null, IWeddingEntitlements? plans = null) =>
        new(store, new LinkRenderer(), new("http://localhost:3000/"), new GrantedPermissions(permission is { } p ? [p] : [], group),
            new TestUser(User), events ?? new(), new([new PersonalQrQueryValidator()]), new([new SeatLookupQueryValidator()]),
            plans ?? new AllowAllEntitlements());

    private static async Task Problem(ProblemKind kind, string code, Func<Task> act)
    {
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(act);
        Assert.Equal((kind, code), (error.Kind, error.Code));
    }

    // Renders the link itself, so a test can read what the QR encodes.
    private sealed class LinkRenderer : IQrCodeRenderer
    {
        public byte[] RenderPng(string content) => Encoding.UTF8.GetBytes(content);
        public string RenderSvg(string content) => content;
    }

    private sealed class Store : IGuestAccessStore
    {
        public bool Published { get; set; } = true;
        public IReadOnlyList<ReceptionSeatDto> Seats { get; init; } = [Seat(1, RsvpPlaceStatus.Used, "Bàn 1", 1)];
        public int Queries { get; private set; }
        public int PublishCalls { get; private set; }
        public Guid? AskedWedding { get; private set; }

        public Task<GuestAccessTarget?> FindAsync(string token, Guid? weddingId, CancellationToken ct)
        {
            Queries++;
            AskedWedding = weddingId;
            return Task.FromResult(token == Token && (weddingId is null || weddingId == Wedding)
                ? new GuestAccessTarget(Guest, Wedding, "Nguyễn Văn An", "Bác") : null);
        }
        public Task<IReadOnlyList<ReceptionSeatDto>> SeatsAsync(Guid guestId, CancellationToken ct) => Task.FromResult(Seats);
        public Task<ReceptionPolicyDto> CheckInPolicyAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(new ReceptionPolicyDto("REQUIRED", false));
        public Task<SeatingPublicationDto> PublicationAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(new SeatingPublicationDto(Published, null, null));
        public Task<SeatingPublicationDto> SetPublishedAsync(Guid weddingId, Guid? actor, bool published, CancellationToken ct)
        {
            PublishCalls++;
            Published = published;
            return Task.FromResult(new SeatingPublicationDto(published, published ? DateTimeOffset.UtcNow : null, published ? actor : null));
        }
    }
}
