using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;

public sealed class CoHostInvitationValidationTests
{
    private readonly CreateCoHostInvitationValidator validator = new();
    private readonly UpdateCoHostScopesInputValidator updateValidator = new();

    [Fact]
    public void AcceptsGroupScopedPermissionGrant()
    {
        var input = new CreateCoHostInvitationInput("cohost@example.com", [
            new("GUEST_VIEW", [GuestGroupKind.RELATIVES]),
            new("CHECKIN_MANAGE", [], WeddingWide: true)
        ]);

        Assert.True(validator.Validate(input).IsValid);
    }

    [Fact]
    public void RejectsUnsupportedPermissionAndEmptyGroupScope()
    {
        bool Valid(CoHostPermissionScopeInput grant) => validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [grant])).IsValid;

        Assert.True(Valid(new("GUEST_EDIT", [GuestGroupKind.RELATIVES])));
        Assert.False(Valid(new("WEDDING_EDIT", [GuestGroupKind.RELATIVES])));
        Assert.False(Valid(new("GUEST_EDIT", [])));
    }

    [Theory]
    [InlineData("CHECKIN_MANAGE")]
    [InlineData("WALK_IN_MANAGE")]
    [InlineData("GIFT_RECORD")]
    public void ReceptionPermissionsAreNeverLimitedToAGuestGroup(string permission)
    {
        Assert.False(validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [new(permission, [GuestGroupKind.RELATIVES])])).IsValid);
        Assert.True(validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [new(permission, [], WeddingWide: true)])).IsValid);
        Assert.False(updateValidator.Validate(new UpdateCoHostScopesInput([new(permission, [GuestGroupKind.RELATIVES])])).IsValid);
        Assert.True(updateValidator.Validate(new UpdateCoHostScopesInput([new(permission, [], WeddingWide: true)])).IsValid);
    }

    [Fact]
    public void RejectsDuplicatePermissionGrant()
    {
        var input = new CreateCoHostInvitationInput("cohost@example.com", [
            new("GUEST_VIEW", [GuestGroupKind.RELATIVES]),
            new("GUEST_VIEW", [GuestGroupKind.FRIENDS])
        ]);

        Assert.False(validator.Validate(input).IsValid);
    }
    [Fact]
    public void ReceptionScopedGrantsValidateReceptionIdsAndRejectMixedOrDuplicateScopes()
    {
        var groom = Guid.NewGuid();
        var bride = Guid.NewGuid();
        bool ValidInvite(params CoHostPermissionScopeInput[] grants) =>
            validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", grants)).IsValid;
        bool ValidUpdate(params CoHostPermissionScopeInput[] grants) =>
            updateValidator.Validate(new UpdateCoHostScopesInput(grants)).IsValid;

        Assert.False(ValidInvite(new CoHostPermissionScopeInput("GUEST_VIEW", [], WeddingWide: true, ReceptionId: Guid.Empty)));
        Assert.False(ValidUpdate(new CoHostPermissionScopeInput("GUEST_VIEW", [], WeddingWide: true, ReceptionId: Guid.Empty)));

        // Same permission on two different receptions is valid; duplicating the same (Permission, ReceptionId) or mixing with wedding-wide is rejected.
        Assert.True(ValidInvite(
            new("GUEST_VIEW", [GuestGroupKind.RELATIVES], ReceptionId: groom),
            new("GUEST_VIEW", [], WeddingWide: true, ReceptionId: bride),
            new("CHECKIN_MANAGE", [], WeddingWide: true, ReceptionId: groom)));
        Assert.True(ValidUpdate(
            new("GUEST_VIEW", [GuestGroupKind.RELATIVES], ReceptionId: groom),
            new("GUEST_VIEW", [], WeddingWide: true, ReceptionId: bride)));

        Assert.False(ValidInvite(
            new("GUEST_VIEW", [], WeddingWide: true, ReceptionId: groom),
            new("GUEST_VIEW", [GuestGroupKind.FRIENDS], ReceptionId: groom)));
        Assert.False(ValidUpdate(
            new("GUEST_VIEW", [], WeddingWide: true, ReceptionId: groom),
            new("GUEST_VIEW", [], WeddingWide: true)));
    }
}
