using InviteMe.Application.Features.Seating.Planning;

namespace InviteMe.UnitTests;

public sealed class RestoredSeatingContractTests
{
    [Theory]
    [InlineData("APPLY_SUGGESTION")]
    [InlineData("MOVE_PARTY")]
    [InlineData("SWAP_PLACES")]
    [InlineData("SWAP_UNATTENDED")]
    [InlineData("OPERATIONAL_MOVE")]
    [InlineData("AUTO_PLACE_TABLES")]
    [InlineData("TAG_TABLES")]
    [InlineData("RENUMBER_TABLES")]
    [InlineData("START_EVENT")]
    [InlineData("LOCK_PLAN")]
    [InlineData("UNLOCK_PLAN")]
    [InlineData("RELEASE_DECLINED_SEATS")]
    public void RemovedActionsAreRejectedBeforeReachingTheStore(string action)
    {
        var result = new ChangePlanningSeatingValidator().Validate(new ChangePlanningSeating(0, action));
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(ChangePlanningSeating.Action));
    }
}
