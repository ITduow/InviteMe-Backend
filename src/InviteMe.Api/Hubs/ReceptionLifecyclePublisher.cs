using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using Microsoft.AspNetCore.SignalR;

namespace InviteMe.Api.Hubs;

public sealed class ReceptionLifecyclePublisher(IHubContext<WeddingHub> weddingHub, IHubContext<PublicWeddingHub> publicHub,
    ISeatingDragLeaseService leases, ReceptionRealtimeRegistry registry) : IReceptionLifecyclePublisher
{
    public Task FencedAsync(Guid w, Guid r, Guid operation, CancellationToken ct) => Publish(w, r, operation, "ReceptionDeleting", ct);
    public Task DeletedAsync(Guid w, Guid r, Guid operation, CancellationToken ct) => Publish(w, r, operation, "ReceptionDeleted", ct);
    private async Task Publish(Guid w, Guid r, Guid operation, string type, CancellationToken ct)
    {
        leases.FenceReception(w, r);
        var seatingGroup = WeddingHub.SeatingGroupName(w, r); var invitationGroup = PublicWeddingHub.InvitationGroup(w, r);
        var seats = registry.Close(seatingGroup); var invitations = registry.Close(invitationGroup);
        await weddingHub.Clients.Group(seatingGroup).SendAsync("receptionClosed", new { weddingId = w, receptionId = r, operationId = operation }, ct);
        await publicHub.Clients.Group(invitationGroup).SendAsync("contentChanged", ct);
        foreach (var connection in seats) await weddingHub.Groups.RemoveFromGroupAsync(connection, seatingGroup, ct);
        foreach (var connection in invitations) await publicHub.Groups.RemoveFromGroupAsync(connection, invitationGroup, ct);
        await weddingHub.Clients.Group(WeddingHub.GroupName(w)).SendAsync("weddingChanged",
            new InviteMe.Application.Features.Guests.Planning.PlanningChange(type, r), ct);
    }
}
