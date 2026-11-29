using InviteMe.Application.Features.Seating.Planning;
using Microsoft.AspNetCore.SignalR;

namespace InviteMe.Api.Hubs;

public sealed class SeatingDragBroadcaster(ISeatingDragLeaseService leases, IHubContext<WeddingHub> hub,
    ILogger<SeatingDragBroadcaster> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pending = new Dictionary<(Guid WeddingId, Guid? ReceptionId), SeatingDragSnapshot>();
        var retryAfter = new Dictionary<(Guid WeddingId, Guid? ReceptionId), DateTimeOffset>();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var snapshot in leases.DrainChanges())
                pending[(snapshot.WeddingId, snapshot.ReceptionId)] = snapshot;
            foreach (var snapshot in pending.Values.ToArray())
            {
                var key = (snapshot.WeddingId, snapshot.ReceptionId);
                if (retryAfter.GetValueOrDefault(key) > DateTimeOffset.UtcNow) continue;
                try
                {
                    await hub.Clients.Group(WeddingHub.SeatingGroupName(snapshot.WeddingId, snapshot.ReceptionId))
                        .SendAsync("SeatingDragSnapshot", snapshot, stoppingToken);
                    pending.Remove(key);
                    retryAfter.Remove(key);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    retryAfter[key] = DateTimeOffset.UtcNow.AddSeconds(1);
                    logger.LogWarning("Seating drag broadcast failed. ExceptionType={ExceptionType}", error.GetType().Name);
                }
            }
        }
    }
}
