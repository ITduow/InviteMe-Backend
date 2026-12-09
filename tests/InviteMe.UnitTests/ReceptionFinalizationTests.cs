using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class ReceptionFinalizationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 16, 15, 0, TimeSpan.Zero);

    [Fact]
    public void FinalizeMarksReceptionFinalizedAndLocksDomainMutations()
    {
        var weddingId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var reception = WeddingReception.Create(weddingId, WeddingReceptionType.GROOM, Now.AddDays(-10));
        var initialVersion = reception.Version;

        reception.Finalize(actorId, Now);

        Assert.Equal(WeddingReceptionStatus.FINALIZED, reception.Status);
        Assert.Equal(Now, reception.FinalizedAt);
        Assert.Equal(actorId, reception.FinalizedBy);
        Assert.Equal(initialVersion + 1, reception.Version);

        var err = Assert.Throws<InvalidOperationException>(() => reception.Configure(null, null, "UTC", null, null, null, null, Now));
        Assert.Contains("kết thúc", err.Message);
        Assert.Throws<InvalidOperationException>(() => reception.Finalize(actorId, Now.AddMinutes(5)));
        Assert.Throws<InvalidOperationException>(() => reception.ConfigureRsvp(Now, null, false, Now));
    }

    [Fact]
    public void DeletingReceptionCannotBeFinalized()
    {
        var reception = WeddingReception.Create(Guid.NewGuid(), WeddingReceptionType.BRIDE, Now.AddDays(-5));
        reception.BeginDeletion(Now);

        Assert.Throws<InvalidOperationException>(() => reception.Finalize(Guid.NewGuid(), Now));
    }

    [Fact]
    public async Task NonOwnerCannotPreviewOrFinalizeReception()
    {
        var weddingId = Guid.NewGuid();
        var receptionId = Guid.NewGuid();
        var coHostId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var handler = BuildHandler(
            new FakeStore(),
            new FakePermissions(),
            new FakeAccessReader(new WeddingAccess(ownerId, true, new HashSet<WeddingPermission> { WeddingPermission.WEDDING_VIEW, WeddingPermission.GUEST_VIEW })),
            coHostId);

        var previewErr = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.PreviewFinalizeAsync(weddingId, receptionId, default));
        Assert.Equal("WEDDING_ACCESS_DENIED", previewErr.Code);

        var finalizeErr = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.FinalizeAsync(weddingId, receptionId, new FinalizeReception(1), default));
        Assert.Equal("WEDDING_ACCESS_DENIED", finalizeErr.Code);
    }

    [Fact]
    public async Task OwnerCanPreviewFinalizeAndViewSummary()
    {
        var weddingId = Guid.NewGuid();
        var receptionId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var store = new FakeStore
        {
            PreviewResult = new ReceptionFinalizationPreviewDto(receptionId, WeddingReceptionType.GROOM, 2, 1, 2, 1, 3, 0),
            FinalizeResult = new ReceptionDto(
                receptionId, weddingId, WeddingReceptionType.GROOM, WeddingReceptionStatus.FINALIZED,
                Now.AddHours(-5), Now, "Asia/Ho_Chi_Minh", "White Palace", null, null, 200, 3, 2, true,
                null, false, "CLOSED", null, null, true, Now, ownerId, "Nguyễn Minh Tuấn"),
        };
        var handler = BuildHandler(
            store,
            new FakePermissions(),
            new FakeAccessReader(new WeddingAccess(ownerId, false, new HashSet<WeddingPermission>())),
            ownerId);

        var preview = await handler.PreviewFinalizeAsync(weddingId, receptionId, default);
        Assert.Equal((1, 2, 1, 3), (preview.PendingRsvpChangeRequests, preview.PendingRsvpExtraPlaces, preview.PendingArrivalRecords, preview.PendingArrivalPeople));

        var finalized = await handler.FinalizeAsync(weddingId, receptionId, new FinalizeReception(2), default);
        Assert.Equal(WeddingReceptionStatus.FINALIZED, finalized.Status);
        Assert.Equal("Nguyễn Minh Tuấn", finalized.FinalizedByName);
    }

    private static ReceptionManagementHandler BuildHandler(
        IReceptionManagementStore store,
        IWeddingPermissionService permissions,
        IWeddingAccessReader access,
        Guid userId) => new(
            store,
            permissions,
            access,
            new FakeCurrentUser(userId),
            new RequestValidation<CreateReception>([]),
            new RequestValidation<UpdateReception>([]),
            new FakePublisher());

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public string? Email => "host@example.com";
        public bool IsAuthenticated => true;
        public bool EmailConfirmed => true;
    }

    private sealed class FakePermissions : IWeddingPermissionService
    {
        public Task RequireAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> HasPermissionAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class FakeAccessReader(WeddingAccess? grant) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid weddingId, Guid userId, CancellationToken ct) => Task.FromResult(grant);
    }

    private sealed class FakePublisher : IPlanningChangePublisher
    {
        public Task PublishAsync(Guid weddingId, PlanningChange change, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeStore : IReceptionManagementStore
    {
        public ReceptionFinalizationPreviewDto? PreviewResult { get; init; }
        public ReceptionDto? FinalizeResult { get; init; }

        public Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReceptionDto>>([]);
        public Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct) => Task.FromResult<ReceptionDto?>(null);
        public Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReceptionDto> SetRsvpAsync(Guid weddingId, Guid receptionId, SetReceptionRsvp input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReceptionFinalizationPreviewDto?> PreviewFinalizeAsync(Guid weddingId, Guid receptionId, CancellationToken ct) => Task.FromResult(PreviewResult);
        public Task<ReceptionDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizeReception input, Guid actorId, CancellationToken ct) => Task.FromResult(FinalizeResult!);
        public Task<PostReceptionSummaryDto?> GetSummaryAsync(Guid weddingId, Guid receptionId, CancellationToken ct) => Task.FromResult<PostReceptionSummaryDto?>(null);
    }
}
