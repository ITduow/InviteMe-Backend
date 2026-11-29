namespace InviteMe.Domain.Rsvps;

// Side-by-side storage preserves the populated Wedding-keyed legacy settings table.
public sealed class ReceptionRsvpPolicy
{
    public Guid ReceptionId { get; set; }
    public Guid WeddingId { get; set; }
    public int PlusOneLimit { get; private set; }
    public int Version { get; private set; }
    public bool AutoRemindersEnabled { get; set; } = true;
    public string RsvpCheckInPolicy { get; private set; } = PlanningRsvpSettings.CheckInRequired;
    public bool AllowWalkIns { get; private set; }
    public bool CheckInPolicyLocked { get; private set; }
    public void LockCheckInPolicy() => CheckInPolicyLocked = true;

    public void Update(int plusOneLimit, string policy, bool allowWalkIns)
    {
        var validated = PlanningRsvpSettings.Create(WeddingId);
        validated.Update(plusOneLimit, policy, allowWalkIns);
        PlusOneLimit = validated.PlusOneLimit;
        RsvpCheckInPolicy = validated.RsvpCheckInPolicy;
        AllowWalkIns = validated.AllowWalkIns;
        Version++;
    }
}
