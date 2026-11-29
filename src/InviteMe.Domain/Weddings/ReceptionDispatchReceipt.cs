namespace InviteMe.Domain.Weddings;

// One stable provider-correlation record per attempt; older attempts are never overwritten by a retry.
public sealed class ReceptionDispatchReceipt
{
    public Guid AttemptId { get; set; }
    public Guid JobId { get; set; }
    public string Kind { get; set; } = "";
    public Guid WeddingId { get; set; }
    public Guid ReceptionId { get; set; }
    public Guid LeaseId { get; set; }
    public string RecipientCorrelation { get; set; } = "";
    public string? ProviderName { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = "CLAIMED";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StatusUpdatedAt { get; set; }
}
