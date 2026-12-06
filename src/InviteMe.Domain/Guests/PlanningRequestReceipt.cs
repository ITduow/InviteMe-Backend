namespace InviteMe.Domain.Guests;

public sealed class PlanningRequestReceipt
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid Key { get; set; }
    public string RequestHash { get; set; } = "";
    public string ResultJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
