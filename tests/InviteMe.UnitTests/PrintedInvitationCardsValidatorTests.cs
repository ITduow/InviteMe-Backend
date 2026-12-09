using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class PrintedInvitationCardsValidatorTests
{
    private readonly ExportPrintedInvitationCardsValidator _exportValidator = new();
    private readonly SetInvitationHandDeliveryValidator _handDeliveryValidator = new();

    [Fact]
    public void SetInvitationHandDeliveryRejectsNullOrEmptyGuestIds()
    {
        Assert.False(_handDeliveryValidator.Validate(new SetInvitationHandDelivery(null!, true)).IsValid);
        Assert.False(_handDeliveryValidator.Validate(new SetInvitationHandDelivery([], true)).IsValid);
    }

    [Fact]
    public void SetInvitationHandDeliveryRejectsEmptyGuidOrMoreThan500GuestIds()
    {
        Assert.False(_handDeliveryValidator.Validate(new SetInvitationHandDelivery([Guid.Empty], true)).IsValid);

        var overLimit = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray();
        Assert.False(_handDeliveryValidator.Validate(new SetInvitationHandDelivery(overLimit, true)).IsValid);

        var maxAllowed = Enumerable.Range(0, 500).Select(_ => Guid.NewGuid()).ToArray();
        Assert.True(_handDeliveryValidator.Validate(new SetInvitationHandDelivery(maxAllowed, false)).IsValid);
    }

    [Fact]
    public void ExportPrintedInvitationCardsRejectsMoreThan500GuestIdsOrEmptyGuid()
    {
        var overLimit = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray();
        Assert.False(_exportValidator.Validate(new ExportPrintedInvitationCards(GuestIds: overLimit)).IsValid);
        Assert.False(_exportValidator.Validate(new ExportPrintedInvitationCards(GuestIds: [Guid.NewGuid(), Guid.Empty])).IsValid);

        var maxAllowed = Enumerable.Range(0, 500).Select(_ => Guid.NewGuid()).ToArray();
        Assert.True(_exportValidator.Validate(new ExportPrintedInvitationCards(GuestIds: maxAllowed)).IsValid);
        Assert.True(_exportValidator.Validate(new ExportPrintedInvitationCards(GuestIds: [])).IsValid);
        Assert.True(_exportValidator.Validate(new ExportPrintedInvitationCards()).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ALL")]
    [InlineData("NOT_DELIVERED")]
    [InlineData("HAND_DELIVERED")]
    [InlineData("NOT_SENT_ANY")]
    public void ExportPrintedInvitationCardsAcceptsValidDeliveryFilters(string? filter)
    {
        var result = _exportValidator.Validate(new ExportPrintedInvitationCards(
            Group: GuestGroupKind.FRIENDS,
            DeliveryFilter: filter));
        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("not_delivered")]
    [InlineData("DELIVERY_HAND")]
    [InlineData("DELIVERY_NONE")]
    [InlineData("UNKNOWN")]
    [InlineData("   ")]
    public void ExportPrintedInvitationCardsRejectsInvalidDeliveryFilters(string filter)
    {
        var result = _exportValidator.Validate(new ExportPrintedInvitationCards(DeliveryFilter: filter));
        Assert.False(result.IsValid);
    }

    [Fact]
    public void ExportPrintedInvitationCardsRejectsOutOfRangeGroupEnum()
    {
        var result = _exportValidator.Validate(new ExportPrintedInvitationCards(Group: (GuestGroupKind)999));
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task HandlerExportRequiresInvitationSendAndPropagatesGroupScope()
    {
        var actorId = Guid.NewGuid();
        var weddingId = Guid.NewGuid();
        var receptionId = Guid.NewGuid();
        var store = new RecordingPrintedCardStore();
        var permissions = new StubPermissionService();
        permissions.Grant(WeddingPermission.GUEST_EDIT, weddingWide: true);

        var handler = CreateHandler(store, permissions, actorId);

        // GUEST_EDIT alone is insufficient for ExportAsync
        var denied = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.ExportAsync(weddingId, receptionId, new ExportPrintedInvitationCards(), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, denied.Kind);

        // Group-scoped INVITATION_SEND passes groupScope to store and blocks out-of-scope input.Group
        permissions.Grant(WeddingPermission.INVITATION_SEND, weddingWide: false, GuestGroupKind.FRIENDS);
        var outOfScopeGroup = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.ExportAsync(weddingId, receptionId, new ExportPrintedInvitationCards(Group: GuestGroupKind.RELATIVES), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, outOfScopeGroup.Kind);

        await handler.ExportAsync(weddingId, receptionId, new ExportPrintedInvitationCards(), CancellationToken.None);
        Assert.NotNull(store.LastGroupScope);
        Assert.Equal([GuestGroupKind.FRIENDS], store.LastGroupScope);
    }

    [Fact]
    public async Task HandlerSetHandDeliveryComputesEffectiveUnionOrWeddingWideScopeAcrossSendAndEdit()
    {
        var actorId = Guid.NewGuid();
        var weddingId = Guid.NewGuid();
        var receptionId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var store = new RecordingPrintedCardStore();
        var permissions = new StubPermissionService();
        permissions.Grant(WeddingPermission.GUEST_VIEW, weddingWide: true);

        var handler = CreateHandler(store, permissions, actorId);

        // Neither INVITATION_SEND nor GUEST_EDIT -> 403 Forbidden
        var denied = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.SetHandDeliveryAsync(weddingId, receptionId, new SetInvitationHandDelivery([guestId], true), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, denied.Kind);

        // Group-scoped INVITATION_SEND (FRIENDS) + group-scoped GUEST_EDIT (COLLEAGUES) -> union { FRIENDS, COLLEAGUES }
        permissions.Grant(WeddingPermission.INVITATION_SEND, weddingWide: false, GuestGroupKind.FRIENDS);
        permissions.Grant(WeddingPermission.GUEST_EDIT, weddingWide: false, GuestGroupKind.COLLEAGUES);
        await handler.SetHandDeliveryAsync(weddingId, receptionId, new SetInvitationHandDelivery([guestId], true), CancellationToken.None);
        Assert.NotNull(store.LastGroupScope);
        Assert.Equal(
            new[] { GuestGroupKind.FRIENDS, GuestGroupKind.COLLEAGUES }.Order(),
            store.LastGroupScope!.Order());

        // Wedding-wide on either permission -> groupScope is null (unrestricted in reception)
        permissions.Grant(WeddingPermission.GUEST_EDIT, weddingWide: true);
        await handler.SetHandDeliveryAsync(weddingId, receptionId, new SetInvitationHandDelivery([guestId], false), CancellationToken.None);
        Assert.Null(store.LastGroupScope);
    }

    private static PrintedInvitationCardHandler CreateHandler(
        RecordingPrintedCardStore store,
        StubPermissionService permissions,
        Guid actorId) =>
        new(
            store,
            permissions,
            new StubCurrentUser(actorId),
            new RequestValidation<ExportPrintedInvitationCards>([new ExportPrintedInvitationCardsValidator()]),
            new RequestValidation<SetInvitationHandDelivery>([new SetInvitationHandDeliveryValidator()]));

    private sealed record StubCurrentUser(Guid? UserId) : ICurrentUser;

    private sealed class StubPermissionService : IWeddingPermissionService
    {
        private readonly Dictionary<WeddingPermission, WeddingPermissionScope> _scopes = [];

        public void Grant(WeddingPermission permission, bool weddingWide, params GuestGroupKind[] groups) =>
            _scopes[permission] = new WeddingPermissionScope(weddingWide, groups.ToHashSet());

        public Task<bool> HasPermissionAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken) =>
            Task.FromResult(_scopes.ContainsKey(permission));

        public Task RequireAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken)
        {
            if (!_scopes.ContainsKey(permission))
                throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");
            return Task.CompletedTask;
        }

        public Task<WeddingPermissionScope> RequireScopeAsync(Guid weddingId, WeddingPermission permission, CancellationToken cancellationToken)
        {
            if (!_scopes.TryGetValue(permission, out var scope))
                throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");
            return Task.FromResult(scope);
        }
    }

    private sealed class RecordingPrintedCardStore : IPrintedInvitationCardStore
    {
        public IReadOnlySet<GuestGroupKind>? LastGroupScope { get; private set; }

        public Task<PrintedInvitationCardBatchDto> ExportAsync(
            Guid weddingId,
            Guid receptionId,
            ExportPrintedInvitationCards input,
            Guid actorId,
            IReadOnlySet<GuestGroupKind>? groupScope,
            CancellationToken ct)
        {
            LastGroupScope = groupScope;
            return Task.FromResult(new PrintedInvitationCardBatchDto(
                weddingId,
                "Test Wedding",
                receptionId,
                WeddingReceptionType.GROOM,
                null,
                null,
                "Asia/Ho_Chi_Minh",
                null,
                null,
                []));
        }

        public Task<InvitationHandDeliveryResultDto> SetHandDeliveryAsync(
            Guid weddingId,
            Guid receptionId,
            SetInvitationHandDelivery input,
            Guid actorId,
            IReadOnlySet<GuestGroupKind>? groupScope,
            CancellationToken ct)
        {
            LastGroupScope = groupScope;
            return Task.FromResult(new InvitationHandDeliveryResultDto(input.GuestIds.Count, input.Delivered, input.Delivered ? DateTimeOffset.UtcNow : null));
        }
    }
}
