using InviteMe.Domain.Guests;

namespace InviteMe.Application.Features.Rsvps;

public sealed record StartDemoRsvp(double DelaySeconds = 0.02, bool RecordGifts = true,
    Dictionary<GuestGroupKind, long>? GiftAmounts = null, long DefaultGiftAmount = 500_000,
    double GiftRate = 0.6);

public sealed record DemoRsvpProgress(Guid WeddingId, Guid ReceptionId, string Status, int Total,
    int DeclinedTarget, int Processed, int Failed, string? ErrorCode = null, long? ElapsedMilliseconds = null,
    int MaybeTarget = 0, int RsvpSucceeded = 0, int GiftTarget = 0, int GiftSucceeded = 0, int PartialFailures = 0,
    int Skipped = 0);

public interface IDemoRsvpRunner
{
    Task<DemoRsvpProgress> StartAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, StartDemoRsvp input, CancellationToken ct);
    Task<DemoRsvpProgress> GetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
    Task<DemoRsvpProgress> ResetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct);
}
