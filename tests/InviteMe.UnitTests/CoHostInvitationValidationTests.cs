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
            new("GUEST_VIEW", [PlanningGroupKind.RELATIVES]),
            new("CHECKIN_MANAGE", [], WeddingWide: true)
        ]);

        Assert.True(validator.Validate(input).IsValid);
    }

    [Fact]
    public void RejectsUnsupportedPermissionAndEmptyGroupScope()
    {
        bool Valid(CoHostPermissionScopeInput grant) => validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [grant])).IsValid;

        Assert.True(Valid(new("GUEST_EDIT", [PlanningGroupKind.RELATIVES])));
        Assert.False(Valid(new("WEDDING_EDIT", [PlanningGroupKind.RELATIVES])));
        Assert.False(Valid(new("GUEST_EDIT", [])));
    }

    [Theory]
    [InlineData("CHECKIN_MANAGE")]
    [InlineData("WALK_IN_MANAGE")]
    [InlineData("GIFT_RECORD")]
    public void ReceptionPermissionsAreNeverLimitedToAGuestGroup(string permission)
    {
        Assert.False(validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [new(permission, [PlanningGroupKind.RELATIVES])])).IsValid);
        Assert.True(validator.Validate(new CreateCoHostInvitationInput("cohost@example.com", [new(permission, [], WeddingWide: true)])).IsValid);
        Assert.False(updateValidator.Validate(new UpdateCoHostScopesInput([new(permission, [PlanningGroupKind.RELATIVES])])).IsValid);
        Assert.True(updateValidator.Validate(new UpdateCoHostScopesInput([new(permission, [], WeddingWide: true)])).IsValid);
    }

    [Fact]
    public void RejectsDuplicatePermissionGrant()
    {
        var input = new CreateCoHostInvitationInput("cohost@example.com", [
            new("GUEST_VIEW", [PlanningGroupKind.RELATIVES]),
            new("GUEST_VIEW", [PlanningGroupKind.FRIENDS])
        ]);

        Assert.False(validator.Validate(input).IsValid);
    }
}
