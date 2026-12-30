using InviteMe.Domain.Guests;

namespace InviteMe.Domain.Seating;

public sealed class SeatingPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WeddingId { get; set; }
    public System.Text.Json.JsonDocument? CanvasLayout { get; set; }
    public int Version { get; set; }
    public int BrideTablesPerRow { get; set; } = 2;
    public int GroomTablesPerRow { get; set; } = 2;
    public GuestGroupKind[]? PositionPriority { get; set; }
    // Guest07: when set, guests can see their table on the invitation page. Publishing never freezes the plan.
    public DateTimeOffset? PublishedAt { get; set; }
    public Guid? PublishedBy { get; set; }
}
public sealed class SeatingTable
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public string Name { get; set; } = "";
    public int Capacity { get; set; }
    public bool IsReserve { get; set; }
    public DateTimeOffset? ReserveOpenedAt { get; set; }
    public bool IsExtraEmergency { get; set; }
    public string? EmergencyReserveReason { get; set; }
    public string? Side { get; set; }
    public int? Row { get; set; }
    public int? Column { get; set; }
    public InviteMe.Domain.Guests.GuestGroupKind? Group { get; set; } = InviteMe.Domain.Guests.GuestGroupKind.OTHER;
}
public sealed class SeatAssignment
{
    public Guid PlaceId { get; set; }
    public Guid? PersonGuestId { get; set; }
    public Guid TableId { get; set; }
    public int SeatNumber { get; set; }
}
public sealed class SeatingPlanBaseline
{
    public const string TriggerAutoOnReceptionStart = "AUTO_ON_RECEPTION_START";
    public const string TriggerManual = "MANUAL";

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WeddingId { get; set; }
    public int SourcePlanVersion { get; set; }
    public string CapturedTrigger { get; set; } = TriggerManual;
    public DateTimeOffset CapturedAt { get; set; }
    public Guid? CapturedBy { get; set; }
    public System.Text.Json.JsonDocument SnapshotJson { get; set; } = null!;
}
