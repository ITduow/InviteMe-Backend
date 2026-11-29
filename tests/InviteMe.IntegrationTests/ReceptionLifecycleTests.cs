using InviteMe.Api.Hubs;
using InviteMe.Infrastructure.Persistence.Adapters;
using Microsoft.AspNetCore.SignalR;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionLifecycleTests
{
    [Fact]
    public async Task ClosureRemovesOnlyTargetRoomsAndRetriesWithoutReopening()
    {
        var registry = new ReceptionRealtimeRegistry(); var leases = new SeatingDragLeaseService(TimeProvider.System);
        var w = Guid.NewGuid(); var a = Guid.NewGuid(); var b = Guid.NewGuid(); var user = Guid.NewGuid(); var place = Guid.NewGuid();
        var targetSeats = $"seating:{w:D}:{a:D}"; var otherSeats = $"seating:{w:D}:{b:D}";
        var targetPublic = PublicWeddingHub.InvitationGroup(w, a); var otherPublic = PublicWeddingHub.InvitationGroup(w, b);
        Assert.True(registry.Join(targetSeats, "target-host")); Assert.True(registry.Join(otherSeats, "other-host"));
        Assert.True(registry.Join(targetPublic, "target-guest")); Assert.True(registry.Join(otherPublic, "other-guest"));
        leases.Acquire(w, user, "target-host", "Owner", [place], a); leases.Acquire(w, user, "other-host", "Owner", [place], b);
        var hostGroups = new Groups(); var publicGroups = new Groups();
        var hosts = new PlanningRealtimeTests.RecordingClients(); var guests = new PlanningRealtimeTests.RecordingClients();
        var publisher = new ReceptionLifecyclePublisher(new Context<WeddingHub>(hosts, hostGroups), new Context<PublicWeddingHub>(guests, publicGroups), leases, registry);
        guests.Proxy.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.DeletedAsync(w, a, Guid.NewGuid(), default));
        Assert.True(registry.IsClosed(targetSeats)); Assert.True(registry.IsClosed(targetPublic));
        Assert.Empty(leases.Snapshot(w, a).Leases); Assert.Single(leases.Snapshot(w, b).Leases);
        guests.Proxy.Fail = false; await publisher.DeletedAsync(w, a, Guid.NewGuid(), default);
        Assert.Contains(("target-host", targetSeats), hostGroups.Removed); Assert.Contains(("target-guest", targetPublic), publicGroups.Removed);
        Assert.DoesNotContain(hostGroups.Removed, x => x.Connection == "other-host"); Assert.DoesNotContain(publicGroups.Removed, x => x.Connection == "other-guest");
        Assert.False(registry.Join(targetPublic, "stale-tab")); Assert.False(registry.Join(targetSeats, "stale-host"));
        Assert.True(registry.Join(otherPublic, "new-other-guest")); Assert.True(registry.Join(otherSeats, "new-other-host"));
        Assert.Equal($"wedding:{w:D}", hosts.GroupName); Assert.Equal("weddingChanged", hosts.Proxy.Method);
        registry.Forget("other-host"); Assert.Equal("new-other-host", Assert.Single(registry.Close(otherSeats)));
    }

    private sealed class Context<T>(IHubClients clients, IGroupManager groups) : IHubContext<T> where T : Hub
    { public IHubClients Clients => clients; public IGroupManager Groups => groups; }
    private sealed class Groups : IGroupManager
    {
        public List<(string Connection, string Group)> Removed { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        { Removed.Add((connectionId, groupName)); return Task.CompletedTask; }
    }
}
