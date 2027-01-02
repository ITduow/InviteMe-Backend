namespace InviteMe.Domain.Rsvps;

public sealed class ReceptionRsvpPolicy
{
    public const int MaxAutoApproveExtraLimit = 20, MaxPartySize = 50;
    public const string CheckInRequired = "REQUIRED", CheckInOptional = "OPTIONAL";

    public Guid ReceptionId { get; set; }
    public Guid WeddingId { get; set; }
    public int AutoApproveExtraLimit { get; private set; }
    public int Version { get; private set; }
    public bool AutoRemindersEnabled { get; set; } = true;
    public string RsvpCheckInPolicy { get; private set; } = ReceptionRsvpPolicy.CheckInRequired;
    public bool AllowWalkIns { get; private set; }
    public bool CheckInPolicyLocked { get; private set; }
    public void LockCheckInPolicy() => CheckInPolicyLocked = true;

    public void Update(string policy, bool allowWalkIns, int? autoApproveExtraLimit = null)
    {
        var nextAutoApprove = autoApproveExtraLimit ?? AutoApproveExtraLimit;
        if (nextAutoApprove is < 0 or > MaxAutoApproveExtraLimit) throw new ArgumentOutOfRangeException(nameof(autoApproveExtraLimit));
        if (policy is not (CheckInRequired or CheckInOptional)) throw new ArgumentOutOfRangeException(nameof(policy));
        AutoApproveExtraLimit = nextAutoApprove;
        RsvpCheckInPolicy = policy;
        AllowWalkIns = allowWalkIns;
        Version++;
    }
}
