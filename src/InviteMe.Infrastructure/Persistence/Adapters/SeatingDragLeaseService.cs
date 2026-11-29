using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Seating.Planning;

namespace InviteMe.Infrastructure.Persistence.Adapters;

// One process only. All group members are checked and acquired under the same short lock.
public sealed class SeatingDragLeaseService(TimeProvider clock) : ISeatingDragLeaseService
{
    private readonly record struct SeatingScope(Guid WeddingId, Guid? ReceptionId);
    private readonly object gate = new();
    private readonly Dictionary<Guid, SeatingDragLease> leases = [];
    private readonly Dictionary<SeatingScope, long> revisions = [];
    private readonly HashSet<SeatingScope> dirty = [];
    private readonly HashSet<SeatingScope> writers = [];
    private readonly HashSet<SeatingScope> closed = [];
    private readonly Dictionary<Guid, SeatingDragPointer> pointers = [];
    private readonly Dictionary<Guid, long> pointerSequences = [];
    private long revision;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    public void FenceReception(Guid weddingId, Guid receptionId)
    {
        lock (gate)
        {
            var scope = new SeatingScope(weddingId, receptionId); closed.Add(scope);
            foreach (var lease in leases.Values.Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId).ToArray())
            { leases.Remove(lease.Token); ForgetPointer(lease.Token); }
            Changed(scope);
        }
    }

    public SeatingDragLease Acquire(Guid weddingId, Guid userId, string connectionId, string displayName, IReadOnlyList<Guid> placeIds, Guid? receptionId = null)
    {
        var scope = new SeatingScope(weddingId, receptionId);
        lock (gate)
        {
            Expire();
            if (closed.Contains(scope)) throw Conflict("RECEPTION_UNAVAILABLE");
            if (writers.Contains(scope)) throw Conflict("SEATING_WRITE_IN_PROGRESS");
            if (placeIds.Count is < 1 or > 500 || placeIds.Any(x => x == Guid.Empty) || placeIds.Distinct().Count() != placeIds.Count)
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_DRAG_PLACES", "Chọn các chỗ hợp lệ.");
            if (leases.Values.Any(x => x.WeddingId == weddingId && x.ReceptionId == receptionId && x.PlaceIds.Intersect(placeIds).Any()))
                throw Conflict("SEATING_PLACE_LOCKED");
            if (leases.Values.Any(x => x.ConnectionId == connectionId)) throw Conflict("SEATING_DRAG_ALREADY_ACTIVE");
            var lease = new SeatingDragLease(Guid.NewGuid(), weddingId, userId, connectionId,
                displayName, placeIds.ToArray(), clock.GetUtcNow() + Lifetime, DragId: Guid.NewGuid(), ReceptionId: receptionId);
            leases.Add(lease.Token, lease);
            Changed(scope);
            return lease;
        }
    }

    public SeatingDragLease Renew(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null)
    {
        lock (gate)
        {
            var lease = Owned(weddingId, receptionId, token, userId, connectionId) with { ExpiresAt = clock.GetUtcNow() + Lifetime };
            leases[token] = lease;
            Changed(new(weddingId, receptionId));
            return lease;
        }
    }

    public SeatingDragLease RequireOwned(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null)
    {
        lock (gate) return Owned(weddingId, receptionId, token, userId, connectionId);
    }

    public void QueuePointer(Guid weddingId, Guid token, Guid userId, string connectionId, string anchor, double x, double y, long sequence,
        Guid? tableId = null, int? seatNumber = null, bool hasTarget = false, Guid? receptionId = null)
    {
        lock (gate)
        {
            var lease = Owned(weddingId, receptionId, token, userId, connectionId);
            if (pointerSequences.TryGetValue(token, out var last) && sequence <= last) return;
            pointerSequences[token] = sequence;
            if (hasTarget && (lease.TableId != tableId || lease.SeatNumber != seatNumber))
            {
                leases[token] = lease with { TableId = tableId, SeatNumber = seatNumber, TargetSequence = sequence };
                Changed(new(weddingId, receptionId));
            }
            pointers[token] = new(weddingId, connectionId, lease.DragId, anchor, x, y, sequence, tableId, seatNumber, hasTarget, receptionId);
        }
    }

    public IReadOnlyList<SeatingDragPointer> DrainPointers()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var result = pointers.Where(pair => leases.TryGetValue(pair.Key, out var lease) && lease.ExpiresAt > now)
                .Select(pair => pair.Value).ToArray();
            pointers.Clear();
            return result;
        }
    }

    public void Target(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? tableId, int? seatNumber, Guid? receptionId = null)
    {
        lock (gate)
        {
            var lease = Owned(weddingId, receptionId, token, userId, connectionId);
            if (lease.TableId == tableId && lease.SeatNumber == seatNumber) return;
            leases[token] = lease with { TableId = tableId, SeatNumber = seatNumber };
            Changed(new(weddingId, receptionId));
        }
    }

    public void Release(Guid weddingId, Guid token, Guid userId, string connectionId, Guid? receptionId = null)
    {
        lock (gate)
        {
            Expire();
            if (!leases.ContainsKey(token)) return;
            Owned(weddingId, receptionId, token, userId, connectionId);
            leases.Remove(token);
            ForgetPointer(token);
            Changed(new(weddingId, receptionId));
        }
    }

    public void Disconnect(string connectionId, Guid? weddingId = null, Guid? receptionId = null)
    {
        lock (gate)
            foreach (var lease in leases.Values.Where(x => x.ConnectionId == connectionId &&
                         (weddingId == null || x.WeddingId == weddingId) &&
                         (receptionId == null || x.ReceptionId == receptionId)).ToArray())
            {
                leases.Remove(lease.Token);
                ForgetPointer(lease.Token);
                Changed(new(lease.WeddingId, lease.ReceptionId));
            }
    }

    public SeatingDragSnapshot Snapshot(Guid weddingId, Guid? receptionId = null)
    {
        lock (gate) { Expire(); return Read(new(weddingId, receptionId)); }
    }

    public IReadOnlyList<SeatingDragSnapshot> DrainChanges()
    {
        lock (gate)
        {
            Expire();
            var result = dirty.Select(Read).ToArray();
            dirty.Clear();
            return result;
        }
    }

    public IDisposable BeginWrite(Guid weddingId, Guid userId, Guid? token, IReadOnlyList<Guid>? placeIds, Guid? tableId = null, Guid? receptionId = null)
    {
        var scope = new SeatingScope(weddingId, receptionId);
        lock (gate)
        {
            Expire();
            if (closed.Contains(scope)) throw Conflict("RECEPTION_UNAVAILABLE");
            if (writers.Contains(scope)) throw Conflict("SEATING_WRITE_IN_PROGRESS");
            if (token.HasValue)
            {
                if (!leases.TryGetValue(token.Value, out var own) || own.WeddingId != weddingId || own.ReceptionId != receptionId || own.UserId != userId ||
                    placeIds == null || !own.PlaceIds.ToHashSet().SetEquals(placeIds)) throw Conflict("SEATING_DRAG_EXPIRED");
            }
            var conflicts = leases.Values.Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId && x.Token != token &&
                (placeIds == null || x.PlaceIds.Intersect(placeIds).Any() || (tableId != null && x.TableId == tableId)));
            if (conflicts.Any()) throw Conflict("SEATING_PLACE_LOCKED");
            writers.Add(scope);
            return new WriteScope(() => { lock (gate) writers.Remove(scope); });
        }
    }

    private sealed class WriteScope(Action release) : IDisposable
    {
        private Action? cleanup = release;
        public void Dispose() => Interlocked.Exchange(ref cleanup, null)?.Invoke();
    }

    private SeatingDragLease Owned(Guid weddingId, Guid? receptionId, Guid token, Guid userId, string connectionId)
    {
        if (!leases.TryGetValue(token, out var lease) || lease.WeddingId != weddingId || lease.ReceptionId != receptionId ||
            lease.UserId != userId || lease.ConnectionId != connectionId) throw Conflict("SEATING_DRAG_EXPIRED");
        // Hot path for pointer packets: inspect only this lease. DrainChanges still
        // sweeps all expired leases in the background for authoritative snapshots.
        if (lease.ExpiresAt <= clock.GetUtcNow())
        {
            leases.Remove(token);
            ForgetPointer(token);
            Changed(new(weddingId, receptionId));
            throw Conflict("SEATING_DRAG_EXPIRED");
        }
        return lease;
    }
    private void Expire()
    {
        foreach (var lease in leases.Values.Where(x => x.ExpiresAt <= clock.GetUtcNow()).ToArray())
        {
            leases.Remove(lease.Token);
            ForgetPointer(lease.Token);
            Changed(new(lease.WeddingId, lease.ReceptionId));
        }
    }
    private void ForgetPointer(Guid token) { pointers.Remove(token); pointerSequences.Remove(token); }
    private void Changed(SeatingScope scope) { revisions[scope] = ++revision; dirty.Add(scope); }
    private SeatingDragSnapshot Read(SeatingScope scope) =>
        new(scope.WeddingId, revisions.GetValueOrDefault(scope), leases.Values.Where(x => x.WeddingId == scope.WeddingId && x.ReceptionId == scope.ReceptionId)
            .Select(x => new SeatingDragPresence(x.UserId, x.ConnectionId, x.DisplayName, x.PlaceIds, x.ExpiresAt, x.TableId, x.SeatNumber, x.DragId, x.TargetSequence)).ToArray(),
            scope.ReceptionId);
    private static ApplicationProblemException Conflict(string code) =>
        new(ProblemKind.Conflict, code, "Chỗ đang được thao tác hoặc quyền kéo đã hết hạn.");
}
