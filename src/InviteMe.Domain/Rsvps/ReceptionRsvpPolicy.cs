namespace InviteMe.Domain.Rsvps;

public sealed class ReceptionRsvpPolicy
{
    public const int MaxDefaultAdditionalGuestLimit = 9, MaxPartySize = 10;
    public const string CheckInRequired = "REQUIRED", CheckInOptional = "OPTIONAL";

    public Guid ReceptionId { get; set; }
    public Guid WeddingId { get; set; }
    public int DefaultAdditionalGuestLimit { get; private set; }
    public int Version { get; private set; }
    public bool AutoRemindersEnabled { get; set; } = true;
    public string RsvpCheckInPolicy { get; private set; } = ReceptionRsvpPolicy.CheckInRequired;
    public bool AllowWalkIns { get; private set; }
    public bool CheckInPolicyLocked { get; private set; }
    public void LockCheckInPolicy() => CheckInPolicyLocked = true;

    public void Update(string policy, bool allowWalkIns, int? defaultAdditionalGuestLimit = null)
    {
        var nextDefaultLimit = defaultAdditionalGuestLimit ?? DefaultAdditionalGuestLimit;
        if (nextDefaultLimit is < 0 or > MaxDefaultAdditionalGuestLimit) throw new ArgumentOutOfRangeException(nameof(defaultAdditionalGuestLimit));
        if (policy is not (CheckInRequired or CheckInOptional)) throw new ArgumentOutOfRangeException(nameof(policy));
        DefaultAdditionalGuestLimit = nextDefaultLimit;
        RsvpCheckInPolicy = policy;
        AllowWalkIns = allowWalkIns;
        Version++;
    }
}
