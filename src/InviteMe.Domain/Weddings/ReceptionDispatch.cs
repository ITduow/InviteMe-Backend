namespace InviteMe.Domain.Weddings;

// Historical dispatch identity deliberately has no live Reception/job FK.
public sealed class ReceptionDispatch
{
    public Guid JobId { get; set; }
    public string Kind { get; set; } = "";
    public Guid WeddingId { get; set; }
    public Guid ReceptionId { get; set; }
    public Guid AttemptId { get; set; }
    public Guid LeaseId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
    public DateTimeOffset? AdmittedAt { get; set; }
    public string? Resolution { get; set; }
    public string? ProofDigest { get; set; }
    public Guid? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public sealed class RetainedReminderRound
{
    public Guid WeddingId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
