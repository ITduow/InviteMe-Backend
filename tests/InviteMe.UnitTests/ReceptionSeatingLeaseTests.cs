using InviteMe.Application.Common.Errors;
using InviteMe.Infrastructure.Persistence.Adapters;

namespace InviteMe.UnitTests;

public sealed class ReceptionSeatingLeaseTests
{
    [Fact]
    public void DeletionFenceClearsOnlyTargetLeasesAndPermanentlyRejectsNewWrites()
    {
        var service = new SeatingDragLeaseService(TimeProvider.System);
        var w = Guid.NewGuid(); var a = Guid.NewGuid(); var b = Guid.NewGuid(); var user = Guid.NewGuid(); var place = Guid.NewGuid();
        var target = service.Acquire(w, user, "target", "Owner", [place], a);
        var other = service.Acquire(w, user, "other", "Owner", [place], b);
        service.QueuePointer(w, target.Token, user, "target", "board", .2, .3, 1, receptionId: a);
        service.QueuePointer(w, other.Token, user, "other", "board", .4, .5, 1, receptionId: b);
        service.FenceReception(w, a); service.FenceReception(w, a);
        Assert.Empty(service.Snapshot(w, a).Leases); Assert.Single(service.Snapshot(w, b).Leases);
        Assert.Equal(b, Assert.Single(service.DrainPointers()).ReceptionId);
        Assert.Equal("RECEPTION_UNAVAILABLE", Assert.Throws<ApplicationProblemException>(() => service.Acquire(w, user, "late", "Owner", [place], a)).Code);
        Assert.Throws<ApplicationProblemException>(() => service.BeginWrite(w, user, target.Token, [place], receptionId: a));
        using var write = service.BeginWrite(w, user, other.Token, [place], receptionId: b);
    }

    [Fact]
    public void LeasesWritersSnapshotsAndPointersAreIsolatedByReception()
    {
        var service = new SeatingDragLeaseService(TimeProvider.System);
        var weddingId = Guid.NewGuid();
        var groomId = Guid.NewGuid();
        var brideId = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var placeId = Guid.NewGuid();

        var groomLease = service.Acquire(weddingId, userA, "conn-a", "Groom Host", [placeId], groomId);
        var brideLease = service.Acquire(weddingId, userB, "conn-b", "Bride Host", [placeId], brideId);

        Assert.Equal(groomId, groomLease.ReceptionId);
        Assert.Equal(brideId, brideLease.ReceptionId);

        var groomSnapshot = service.Snapshot(weddingId, groomId);
        var brideSnapshot = service.Snapshot(weddingId, brideId);
        Assert.Single(groomSnapshot.Leases);
        Assert.Equal("conn-a", groomSnapshot.Leases[0].ConnectionId);
        Assert.Single(brideSnapshot.Leases);
        Assert.Equal("conn-b", brideSnapshot.Leases[0].ConnectionId);
        Assert.Empty(service.Snapshot(weddingId, null).Leases);

        var ex = Assert.Throws<ApplicationProblemException>(() =>
            service.Renew(weddingId, groomLease.Token, userA, "conn-a", brideId));
        Assert.Equal("SEATING_DRAG_EXPIRED", ex.Code);

        service.QueuePointer(weddingId, groomLease.Token, userA, "conn-a", "board", 0.5, 0.5, 1, receptionId: groomId);
        var pointers = service.DrainPointers();
        var pointer = Assert.Single(pointers);
        Assert.Equal(groomId, pointer.ReceptionId);

        using (var groomWrite = service.BeginWrite(weddingId, userA, groomLease.Token, [placeId], receptionId: groomId))
        using (var brideWrite = service.BeginWrite(weddingId, userB, brideLease.Token, [placeId], receptionId: brideId))
        {
            Assert.NotNull(groomWrite);
            Assert.NotNull(brideWrite);
        }

        service.Release(weddingId, groomLease.Token, userA, "conn-a", groomId);
        Assert.Empty(service.Snapshot(weddingId, groomId).Leases);
        Assert.Single(service.Snapshot(weddingId, brideId).Leases);

        service.Disconnect("conn-b", weddingId, brideId);
        Assert.Empty(service.Snapshot(weddingId, brideId).Leases);
    }
}
