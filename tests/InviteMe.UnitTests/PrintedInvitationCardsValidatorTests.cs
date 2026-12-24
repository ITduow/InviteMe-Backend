using System.Text.Json;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations;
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
    [InlineData("NOT_EXPORTED")]
    [InlineData("EXPORTED_NOT_DELIVERED")]
    [InlineData("PREFER_PRINTED")]
    [InlineData("PREFER_ONLINE")]
    public void ExportPrintedInvitationCardsAcceptsValidDeliveryFilters(string? filter)
    {
        var result = _exportValidator.Validate(new ExportPrintedInvitationCards(
            Group: GuestGroupKind.FRIENDS,
            DeliveryFilter: filter));
        Assert.True(result.IsValid);
    }

    [Fact]
    public void DeliveryPreferenceValidatorAcceptsValidPreferencesAndRejectsInvalidOnes()
    {
        var validator = new SetInvitationDeliveryPreferenceValidator();
        var validId = Guid.NewGuid();

        foreach (var pref in new[] { "UNASSIGNED", "ONLINE", "PRINTED", "BOTH", "online", "printed" })
        {
            Assert.True(validator.Validate(new SetInvitationDeliveryPreference([validId], pref)).IsValid);
        }

        Assert.False(validator.Validate(new SetInvitationDeliveryPreference([], "ONLINE")).IsValid);
        Assert.False(validator.Validate(new SetInvitationDeliveryPreference([Guid.Empty], "ONLINE")).IsValid);
        Assert.False(validator.Validate(new SetInvitationDeliveryPreference([validId], "")).IsValid);
        Assert.False(validator.Validate(new SetInvitationDeliveryPreference([validId], "PAPER_ONLY")).IsValid);
    }

    [Fact]
    public void LinkSharedValidatorValidatesGuestIds()
    {
        var validator = new SetInvitationLinkSharedValidator();
        Assert.True(validator.Validate(new SetInvitationLinkShared([Guid.NewGuid()], true)).IsValid);
        Assert.True(validator.Validate(new SetInvitationLinkShared([Guid.NewGuid()], false)).IsValid);
        Assert.False(validator.Validate(new SetInvitationLinkShared([], true)).IsValid);
        Assert.False(validator.Validate(new SetInvitationLinkShared([Guid.Empty], true)).IsValid);
        var overLimit = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray();
        Assert.False(validator.Validate(new SetInvitationLinkShared(overLimit, true)).IsValid);
    }

    [Fact]
    public async Task HandlerDeliverySummaryAndPreferencesEnforcePermissionsAndScope()
    {
        var actorId = Guid.NewGuid();
        var weddingId = Guid.NewGuid();
        var receptionId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var store = new RecordingPrintedCardStore();
        var permissions = new StubPermissionService();

        var handler = CreateHandler(store, permissions, actorId);

        // Delivery summary requires GUEST_VIEW or INVITATION_SEND
        var deniedSummary = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.GetDeliverySummaryAsync(weddingId, receptionId, CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, deniedSummary.Kind);

        permissions.Grant(WeddingPermission.GUEST_VIEW, weddingWide: false, GuestGroupKind.FAMILY);
        var summary = await handler.GetDeliverySummaryAsync(weddingId, receptionId, CancellationToken.None);
        Assert.Equal(10, summary.TotalInvitations);
        Assert.Equal([GuestGroupKind.FAMILY], store.LastGroupScope);

        // Preference & LinkShared require INVITATION_SEND or GUEST_EDIT
        var deniedPref = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.SetDeliveryPreferenceAsync(weddingId, receptionId, new SetInvitationDeliveryPreference([guestId], "PRINTED"), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, deniedPref.Kind);

        permissions.Grant(WeddingPermission.GUEST_EDIT, weddingWide: false, GuestGroupKind.FRIENDS);
        var prefResult = await handler.SetDeliveryPreferenceAsync(weddingId, receptionId, new SetInvitationDeliveryPreference([guestId], "printed"), CancellationToken.None);
        Assert.Equal("PRINTED", prefResult.Preference);
        Assert.Equal([GuestGroupKind.FRIENDS], store.LastGroupScope);

        var linkResult = await handler.SetLinkSharedAsync(weddingId, receptionId, new SetInvitationLinkShared([guestId], true), CancellationToken.None);
        Assert.True(linkResult.Shared);
        Assert.Equal(1, linkResult.UpdatedCount);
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

    [Fact]
    public async Task HandlerGetDesignPreviewEnforcesAuthenticationAndReceptionScope()
    {
        var actorId = Guid.NewGuid();
        var weddingId = Guid.NewGuid();
        var allowedReceptionId = Guid.NewGuid();
        var deniedReceptionId = Guid.NewGuid();
        var store = new RecordingPrintedCardStore();
        var permissions = new StubPermissionService();

        // 1. Unauthenticated caller -> 401 AUTHENTICATION_REQUIRED
        var unauthenticatedHandler = CreateHandler(store, permissions, null);
        var unauth = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            unauthenticatedHandler.GetDesignPreviewAsync(weddingId, allowedReceptionId, CancellationToken.None));
        Assert.Equal(ProblemKind.Unauthenticated, unauth.Kind);
        Assert.Equal("AUTHENTICATION_REQUIRED", unauth.Code);

        // 2. Missing INVITATION_SEND -> 403 WEDDING_ACCESS_DENIED
        permissions.Grant(WeddingPermission.GUEST_EDIT, weddingWide: true);
        var handler = CreateHandler(store, permissions, actorId);
        var missingSend = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.GetDesignPreviewAsync(weddingId, allowedReceptionId, CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, missingSend.Kind);
        Assert.Equal("WEDDING_ACCESS_DENIED", missingSend.Code);

        // 3. Reception-scoped INVITATION_SEND allows allowedReceptionId and denies deniedReceptionId
        permissions.GrantForReceptions(
            WeddingPermission.INVITATION_SEND,
            weddingWide: true,
            new HashSet<Guid> { allowedReceptionId });

        var deniedScope = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.GetDesignPreviewAsync(weddingId, deniedReceptionId, CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, deniedScope.Kind);
        Assert.Equal("WEDDING_ACCESS_DENIED", deniedScope.Code);

        var preview = await handler.GetDesignPreviewAsync(weddingId, allowedReceptionId, CancellationToken.None);
        Assert.Equal(weddingId, preview.WeddingId);
        Assert.Equal(allowedReceptionId, preview.ReceptionId);
        Assert.True(preview.Published);
        Assert.Equal(allowedReceptionId, store.LastPreviewReceptionId);
    }

    private static PrintedInvitationCardHandler CreateHandler(
        RecordingPrintedCardStore store,
        StubPermissionService permissions,
        Guid? actorId) =>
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

        public void GrantForReceptions(
            WeddingPermission permission,
            bool weddingWide,
            IReadOnlySet<Guid> receptionIds,
            params GuestGroupKind[] groups) =>
            _scopes[permission] = new WeddingPermissionScope(weddingWide, groups.ToHashSet(), receptionIds);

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
        private static readonly JsonElement SampleDocument =
            JsonDocument.Parse("{\"schemaVersion\":1,\"nodes\":{}}").RootElement.Clone();

        public IReadOnlySet<GuestGroupKind>? LastGroupScope { get; private set; }
        public Guid? LastPreviewReceptionId { get; private set; }

        public Task<PrintedInvitationDesignPreviewDto> GetDesignPreviewAsync(
            Guid weddingId,
            Guid receptionId,
            CancellationToken ct)
        {
            LastPreviewReceptionId = receptionId;
            return Task.FromResult(new PrintedInvitationDesignPreviewDto(
                weddingId,
                receptionId,
                true,
                SampleDocument,
                InvitationWording.Defaults()));
        }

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
                "Tiệc nhà trai",
                null,
                null,
                "Asia/Ho_Chi_Minh",
                null,
                null,
                SampleDocument,
                [],
                ReceptionName: "Tiệc nhà trai",
                InvitationTitle: "Tiệc nhà trai"));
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

        public Task<InvitationDeliverySummaryDto> GetDeliverySummaryAsync(
            Guid weddingId,
            Guid receptionId,
            IReadOnlySet<GuestGroupKind>? groupScope,
            CancellationToken ct)
        {
            LastGroupScope = groupScope;
            return Task.FromResult(new InvitationDeliverySummaryDto(weddingId, receptionId, 10, 4, 1, 5, 3, 2, 1, 4, 2, 3, 1, 4));
        }

        public Task<InvitationDeliveryPreferenceResultDto> SetDeliveryPreferenceAsync(
            Guid weddingId,
            Guid receptionId,
            SetInvitationDeliveryPreference input,
            Guid actorId,
            IReadOnlySet<GuestGroupKind>? groupScope,
            CancellationToken ct)
        {
            LastGroupScope = groupScope;
            return Task.FromResult(new InvitationDeliveryPreferenceResultDto(input.GuestIds.Count, InvitationDeliveryPreference.Normalize(input.Preference)));
        }

        public Task<InvitationLinkSharedResultDto> SetLinkSharedAsync(
            Guid weddingId,
            Guid receptionId,
            SetInvitationLinkShared input,
            Guid actorId,
            IReadOnlySet<GuestGroupKind>? groupScope,
            CancellationToken ct)
        {
            LastGroupScope = groupScope;
            return Task.FromResult(new InvitationLinkSharedResultDto(input.GuestIds.Count, input.Shared, input.Shared ? DateTimeOffset.UtcNow : null));
        }
    }
}
