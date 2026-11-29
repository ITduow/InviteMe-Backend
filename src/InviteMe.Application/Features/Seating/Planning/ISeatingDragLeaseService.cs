namespace InviteMe.Application.Features.Seating.Planning;

public sealed record SeatingDragLease(Guid Token, Guid WeddingId, Guid UserId, string ConnectionId,
    string DisplayName, IReadOnlyList<Guid> PlaceIds, DateTimeOffset ExpiresAt,
    Guid? TableId = null, int? SeatNumber = null, Guid DragId = default, long TargetSequence = 0, Guid? ReceptionId = null);
public sealed record SeatingDragPresence(Guid UserId, string ConnectionId, string DisplayName,
    IReadOnlyList<Guid> PlaceIds, DateTimeOffset ExpiresAt, Guid? TableId, int? SeatNumber, Guid DragId, long TargetSequence = 0);
public sealed record SeatingDragPointer(Guid WeddingId, string ConnectionId, Guid DragId, string Anchor, double X, double Y, long Sequence,
    Guid? TableId = null, int? SeatNumber = null, bool HasTarget = false, Guid? ReceptionId = null);
public sealed record SeatingDragSnapshot(Guid WeddingId, long Revision, IReadOnlyList<SeatingDragPresence> Leases, Guid? ReceptionId = null);

public interface ISeatingDragLeaseService
{
    void FenceReception(Guid weddingId, Guid receptionId);
    SeatingDragLease Acquire(Guid weddingId, Guid userId, string connectionId, string displayName, IReadOnlyList<Guid> placeIds, Guid? receptionId = null);
    SeatingDragLease Renew(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null);
    SeatingDragLease RequireOwned(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null);
    void QueuePointer(Guid weddingId, Guid token, Guid userId, string connectionId, string anchor, double x, double y, long sequence,
        Guid? tableId = null, int? seatNumber = null, bool hasTarget = false, Guid? receptionId = null);
    IReadOnlyList<SeatingDragPointer> DrainPointers();
    void Target(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? tableId, int? seatNumber, Guid? receptionId = null);
    void Release(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null);
    void Disconnect(string connectionId, Guid? weddingId = null, Guid? receptionId = null);
    SeatingDragSnapshot Snapshot(Guid weddingId, Guid? receptionId = null);
    IReadOnlyList<SeatingDragSnapshot> DrainChanges();
    IDisposable BeginWrite(Guid weddingId, Guid userId, Guid? token, IReadOnlyList<Guid>? placeIds, Guid? tableId = null, Guid? receptionId = null);
}
