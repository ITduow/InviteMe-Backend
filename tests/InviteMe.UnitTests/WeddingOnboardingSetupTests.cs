using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class WeddingOnboardingSetupTests
{
    [Fact]
    public void WeddingProfileJson_RoundTripsAndPreservesOtherSettingsKeys()
    {
        var existing = """{"customTheme":"rose","version":2}""";
        var completedAt = new DateTimeOffset(2026, 12, 24, 10, 30, 0, TimeSpan.Zero);
        var written = WeddingProfileJson.Write(existing, new WeddingProfileDto(
            GroomName: "  Minh Khôi  ",
            BrideName: "  Bảo Ngọc  ",
            WelcomeMessage: "  Hân hạnh đón tiếp!  ",
            GroomParents: "Ông Trần Văn A & Bà Lê Thị B",
            BrideParents: "   ",
            ContactPhone: "0909123456",
            SetupCompletedAt: completedAt));

        Assert.Contains("\"customTheme\":\"rose\"", written);
        var read = WeddingProfileJson.Read(written);
        Assert.NotNull(read);
        Assert.Equal("Minh Khôi", read.GroomName);
        Assert.Equal("Bảo Ngọc", read.BrideName);
        Assert.Equal("Hân hạnh đón tiếp!", read.WelcomeMessage);
        Assert.Equal("Ông Trần Văn A & Bà Lê Thị B", read.GroomParents);
        Assert.Null(read.BrideParents);
        Assert.Equal("0909123456", read.ContactPhone);
        Assert.Equal(completedAt, read.SetupCompletedAt);
    }

    [Fact]
    public void IsSetupCompleted_DistinguishesFreshDraftFromCompletedAndLegacyWeddings()
    {
        var tempSlug = WeddingSlug.GenerateTemporary();
        Assert.False(WeddingProfileJson.IsSetupCompleted(tempSlug, null, hasAnyReception: false, hasWebsiteDraft: false));
        Assert.True(WeddingProfileJson.IsSetupCompleted(tempSlug, new WeddingProfileDto(SetupCompletedAt: DateTimeOffset.UtcNow), false, false));
        Assert.True(WeddingProfileJson.IsSetupCompleted("minh-khoi-bao-ngoc", null, false, false));
        Assert.True(WeddingProfileJson.IsSetupCompleted(tempSlug, null, hasAnyReception: true, hasWebsiteDraft: false));
        Assert.True(WeddingProfileJson.IsSetupCompleted(tempSlug, null, hasAnyReception: false, hasWebsiteDraft: true));
    }

    [Fact]
    public void CompleteWeddingSetupValidator_RejectsTempSlugMissingCoupleAndInvalidReception()
    {
        var validator = new CompleteWeddingSetupInputValidator();
        var tempSlug = WeddingSlug.GenerateTemporary();
        var invalid = validator.Validate(new CompleteWeddingSetupInput(
            Name: "Lễ cưới Minh & Lan",
            Slug: tempSlug,
            GroomName: "",
            BrideName: " ",
            ExpectedVersion: 1,
            Receptions:
            [
                new OnboardingReceptionInput(
                    "Tiệc chung",
                    StartsAt: new DateTimeOffset(2027, 5, 1, 18, 0, 0, TimeSpan.FromHours(7)),
                    WelcomeAt: new DateTimeOffset(2027, 5, 1, 19, 0, 0, TimeSpan.FromHours(7)))
            ]));

        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Errors, e => e.PropertyName == nameof(CompleteWeddingSetupInput.Slug));
        Assert.Contains(invalid.Errors, e => e.PropertyName == nameof(CompleteWeddingSetupInput.GroomName));
        Assert.Contains(invalid.Errors, e => e.PropertyName == nameof(CompleteWeddingSetupInput.BrideName));
        Assert.Contains(invalid.Errors, e => e.PropertyName.Contains("WelcomeAt"));

        var valid = validator.Validate(new CompleteWeddingSetupInput(
            Name: "Lễ cưới Minh Khôi & Bảo Ngọc",
            Slug: "minh-khoi-bao-ngoc",
            GroomName: "Minh Khôi",
            BrideName: "Bảo Ngọc",
            ExpectedVersion: 1,
            Receptions:
            [
                new OnboardingReceptionInput("Tiệc nhà trai", MaxCapacity: 200),
                new OnboardingReceptionInput("Tiệc nhà gái", MaxCapacity: 150)
            ]));

        Assert.True(valid.IsValid);
    }

    [Fact]
    public void InvitationDynamicResolver_UsesProfileCoupleNamesWhenWebsiteDraftIsMissing()
    {
        var settingsJson = WeddingProfileJson.Write(null, new WeddingProfileDto(GroomName: "Minh Khôi", BrideName: "Bảo Ngọc"));
        var (groom, bride, couple) = InvitationDynamicResolver.ExtractCoupleNames(
            weddingTitle: "Không gian cưới mùa thu",
            websiteJson: null,
            fallbackIllustrative: false,
            settingsJson: settingsJson);

        Assert.Equal("Minh Khôi", groom);
        Assert.Equal("Bảo Ngọc", bride);
        Assert.Equal("Minh Khôi & Bảo Ngọc", couple);
    }

    [Fact]
    public async Task CompleteSetupAsync_ForbidsNonOwnerAndPublishesChangeForOwner()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var coHostId = Guid.NewGuid();
        var store = new StubStore(weddingId);
        var publisher = new StubPublisher();

        var coHostHandler = CreateHandler(store, new StubAccessReader(weddingId, ownerId, isOwner: false), new StubUser(coHostId), publisher);
        var input = new CompleteWeddingSetupInput("Lễ cưới A & B", "le-cuoi-a-b", "A", "B", ExpectedVersion: 1);
        var ex = await Assert.ThrowsAsync<ApplicationProblemException>(() => coHostHandler.CompleteSetupAsync(weddingId, input, CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, ex.Kind);
        Assert.Equal("WEDDING_ACCESS_DENIED", ex.Code);
        Assert.Empty(publisher.Events);

        var ownerHandler = CreateHandler(store, new StubAccessReader(weddingId, ownerId, isOwner: true), new StubUser(ownerId), publisher);
        var dto = await ownerHandler.CompleteSetupAsync(weddingId, input, CancellationToken.None);
        Assert.True(dto.SetupCompleted);
        Assert.Equal("le-cuoi-a-b", dto.Slug);
        Assert.Single(publisher.Events);
        Assert.Equal("WeddingSetupChanged", publisher.Events[0].Type);
    }

    private static WeddingSetupHandler CreateHandler(StubStore store, IWeddingAccessReader accessReader, ICurrentUser user, IPlanningChangePublisher publisher) =>
        new(store, new StubMedia(), new StubPermissions(), accessReader, user,
            new RequestValidation<CreateWeddingInput>([new CreateWeddingInputValidator()]),
            new RequestValidation<UpdateWeddingInput>([new UpdateWeddingInputValidator()]),
            new RequestValidation<string>([new CheckWeddingSlugValidator()]),
            publisher,
            new RequestValidation<CompleteWeddingSetupInput>([new CompleteWeddingSetupInputValidator()]));

    private sealed class StubUser(Guid id) : ICurrentUser
    {
        public Guid? UserId => id;
        public string? Email => "owner@test.local";
        public bool IsAuthenticated => true;
    }

    private sealed class StubPermissions : IWeddingPermissionService
    {
        public Task<bool> HasPermissionAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => Task.FromResult(true);
        public Task RequireAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => Task.CompletedTask;
        public Task RequireAnyAsync(Guid weddingId, IReadOnlyCollection<WeddingPermission> permissions, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubAccessReader(Guid weddingId, Guid ownerId, bool isOwner) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid id, Guid userId, CancellationToken ct) =>
            Task.FromResult<WeddingAccess?>(id != weddingId
                ? null
                : isOwner
                    ? new WeddingAccess(ownerId, false, new HashSet<WeddingPermission>())
                    : new WeddingAccess(ownerId, true, new HashSet<WeddingPermission> { WeddingPermission.WEDDING_VIEW }));
    }

    private sealed class StubMedia : IWeddingMediaStorage
    {
        public Task<StoredWeddingImage> SaveAsync(Guid weddingId, Stream content, string extension, CancellationToken ct) => throw new NotImplementedException();
        public Task<Stream?> OpenReadAsync(Guid weddingId, string fileName, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(Guid weddingId, string fileName, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteWeddingAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public bool TryGetOwnedFileName(Guid weddingId, string? reference, out string fileName) { fileName = ""; return false; }
    }

    private sealed class StubPublisher : IPlanningChangePublisher
    {
        public List<PlanningChange> Events { get; } = [];
        public Task PublishAsync(Guid weddingId, PlanningChange change, CancellationToken ct) { Events.Add(change); return Task.CompletedTask; }
    }

    private sealed class StubStore(Guid weddingId) : IWeddingSetupStore
    {
        public Task<WeddingSetupDto> CreateAsync(Guid ownerId, CreateWeddingInput input, string normalizedSlug, CancellationToken ct) => throw new NotImplementedException();
        public Task<WeddingSetupDto?> GetAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
        public Task<WeddingSetupDto> UpdateAsync(Guid id, UpdateWeddingInput input, string normalizedSlug, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> SlugAvailableAsync(string normalizedSlug, Guid? exceptWeddingId, CancellationToken ct) => Task.FromResult(true);
        public Task<WeddingCoverUpdateResult> SetCoverImageAsync(Guid id, string imageUrl, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<WeddingCoverUpdateResult> RemoveCoverImageAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<WeddingSetupDto> CompleteSetupAsync(Guid id, CompleteWeddingSetupInput input, string normalizedSlug, CancellationToken ct) =>
            Task.FromResult(new WeddingSetupDto(
                weddingId, input.Name, normalizedSlug, input.EventDateTime, null, null, null, null,
                input.CoverImageUrl, "Asia/Ho_Chi_Minh", "DRAFT", input.ExpectedVersion + 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                SetupCompleted: true, CanEditSlugInitially: false,
                Profile: new WeddingProfileDto(input.GroomName, input.BrideName, input.WelcomeMessage, input.GroomParents, input.BrideParents, input.ContactPhone, DateTimeOffset.UtcNow)));
    }
}
