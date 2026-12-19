namespace InviteMe.Domain.Guests;

/// <summary>
/// Immutable reconciliation ledger written during Sprint 3 legacy-to-A+ Party migration
/// to account for single-reception assignments, multi-reception splits, isolated unallocated
/// members, and legacy null-scope parties.
/// </summary>
public sealed class PartyMigrationReconciliation
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid OriginalPartyId { get; set; }
    public Guid? LocalPartyId { get; set; }
    public Guid? ReceptionId { get; set; }
    public Guid? ReceptionInvitationId { get; set; }
    public string Kind { get; set; } = "";
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
