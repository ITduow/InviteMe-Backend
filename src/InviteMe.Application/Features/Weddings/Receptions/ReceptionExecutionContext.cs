namespace InviteMe.Application.Features.Weddings.Receptions;

// One immutable scope per HTTP request or background operation, never a browser-supplied ambient header.
public sealed class ReceptionExecutionContext(bool enabled)
{
    public bool Enabled { get; } = enabled;
    public Guid? WeddingId { get; private set; }
    public Guid? ReceptionId { get; private set; }
    public bool IsRestrictedCoHost { get; private set; }
    public void RestrictCoHost() => IsRestrictedCoHost = true;
    public void Bind(Guid weddingId, Guid receptionId)
    {
        if (!Enabled || weddingId == Guid.Empty || receptionId == Guid.Empty)
            throw new InvalidOperationException("A valid enabled reception scope is required.");
        if (ReceptionId.HasValue && (WeddingId != weddingId || ReceptionId != receptionId))
            throw new InvalidOperationException("An operation cannot switch reception scope.");
        WeddingId = weddingId;
        ReceptionId = receptionId;
    }
}
