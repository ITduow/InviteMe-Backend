using InviteMe.Domain.Guests;

namespace InviteMe.Application.Features.Rsvps;

public sealed record StartDemoRsvp(double DelaySeconds = 0.02);

public sealed record DemoRsvpProgress(
    Guid WeddingId,
    Guid ReceptionId,
    string Status,
    int Total,
    int DeclinedTarget,
    int Processed,
    int Failed,
    string? ErrorCode = null,
    long? ElapsedMilliseconds = null,
    int MaybeTarget = 0,
    int RsvpSucceeded = 0,
    int Skipped = 0);

public sealed record StartDemoGifts(
    double DelaySeconds = 0.02,
    double GiftRate = 0.65,
    long DefaultGiftAmount = 500_000,
    IReadOnlyDictionary<GuestGroupKind, long>? GiftAmounts = null);

public sealed record DemoGiftProgress(
    Guid WeddingId,
    Guid ReceptionId,
    string Status,
    int Total,
    int GiftTarget,
    int Processed,
    int GiftSucceeded,
    int Failed,
    int Skipped = 0,
    string? ErrorCode = null,
    long? ElapsedMilliseconds = null);

public sealed record StartDemoCheckIn(
    double DelaySeconds = 0.02,
    double ArrivalRate = 0.85);

public sealed record DemoCheckInProgress(
    Guid WeddingId,
    Guid ReceptionId,
    string Status,
    int Total,
    int CheckedInPlaces,
    int Processed,
    int Failed,
    int Skipped = 0,
    string? ErrorCode = null,
    long? ElapsedMilliseconds = null);

public interface IDemoRsvpRunner
{
    Task<DemoRsvpProgress> StartAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, StartDemoRsvp input, CancellationToken ct);
    Task<DemoRsvpProgress> GetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
    Task<DemoRsvpProgress> ResetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
}

public interface IDemoGiftRunner
{
    Task<DemoGiftProgress> StartAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, StartDemoGifts input, CancellationToken ct);
    Task<DemoGiftProgress> GetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
    Task<DemoGiftProgress> ResetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
}

public interface IDemoCheckInRunner
{
    Task<DemoCheckInProgress> StartAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, StartDemoCheckIn input, CancellationToken ct);
    Task<DemoCheckInProgress> GetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
    Task<DemoCheckInProgress> ResetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
}
