using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private sealed record ReusedAllocation(int Row, Party Party, Guid ReceptionId, int Count, ReceptionInvitation? Existing)
    {
        public int Delta => Count - (Existing?.ExpectedPeople ?? 0);
    }

    private async Task<List<ReusedAllocation>> PlanReusedAllocations(Guid weddingId, PlanningImport input,
        IReadOnlyList<PlanningImportRowCheck> checks, CancellationToken ct)
    {
        var result = new List<ReusedAllocation>();
        var targets = new HashSet<(Guid, Guid)>();
        foreach (var decision in input.Decisions?.Where(d => d.Action == "ALLOCATE_EXISTING") ?? [])
        {
            var row = input.Rows!.Single(r => r!.RowNumber == decision.RowNumber)!;
            if (decision.TargetGuestId is not { } target || !checks.Single(c => c.RowNumber == row.RowNumber).Matches.Any(m => m.GuestId == target))
                throw Rule("INVALID_UPDATE_TARGET", "Select an existing party from the matching candidates.");
            var partyId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == target && g.WeddingId == weddingId)
                .Select(g => (Guid?)g.WeddingGuestId).SingleOrDefaultAsync(ct) ?? target;
            var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            var allocations = ResolveAllocations(row, input.DefaultReceptionIds);
            if (allocations.Count == 0) throw Rule("RECEPTION_REQUIRED", "Choose at least one reception for the existing party.");
            foreach (var allocation in allocations)
            {
                if (!targets.Add((party.Id, allocation.ReceptionId))) throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                if (allocation.ReceptionId != Guid.Empty && !await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(r => r.Id == allocation.ReceptionId
                    && r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)) throw Missing("RECEPTION_NOT_FOUND");
                Guid? receptionId = allocation.ReceptionId == Guid.Empty ? null : allocation.ReceptionId;
                var existing = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(g => g.WeddingId == weddingId
                    && g.WeddingGuestId == party.Id && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId, ct);
                if (existing is not null && input.Decisions!.Any(d => d.Action == "UPDATE" && d.TargetGuestId == existing.Id))
                    throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                result.Add(new(row.RowNumber, party, allocation.ReceptionId, allocation.ExpectedPeople, existing));
            }
        }
        return result;
    }

    private async Task<PlanningImportedRow> ApplyReusedAllocation(Guid weddingId, ReusedAllocation plan, CancellationToken ct)
    {
        var invitation = plan.Existing;
        if (invitation is null && await GuestLifecyclePersistence.Published(db, weddingId, plan.Party.Id, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        if (invitation is not null && plan.Delta < 0) await GuestLifecyclePersistence.RequireMemberEdit(db, invitation, ct);
        if (invitation is null)
        {
            invitation = AddGuest(weddingId, new CreatePlanningGuest(plan.Party.RecipientName, plan.Party.Honorific,
                plan.Count, plan.Party.Side, plan.Party.Group, plan.Party.Phone, plan.Party.Note, plan.Party.Email), plan.Party.Id);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = plan.ReceptionId == Guid.Empty ? null : plan.ReceptionId;
        }
        else if (plan.Delta != 0)
        {
            if (plan.Delta < 0)
            {
                var slotIds = invitation.Slots.Select(s => s.Id).ToArray();
                var seated = await db.Set<PlanningSeatAssignment>().Where(a => slotIds.Contains(a.PlaceId)).Select(a => a.PlaceId).ToArrayAsync(ct);
                var removable = invitation.Slots.Where(s => s.ArchivedAt == null && s.ParticipantId == null && !seated.Contains(s.Id))
                    .OrderByDescending(s => s.Position).Take(-plan.Delta).ToArray();
                if (removable.Length != -plan.Delta) throw Rule("PEOPLE_CONFLICT", "Unregister or unseat protected reservations before reducing the allocation.");
                foreach (var slot in removable) slot.ArchivedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                var oldIds = invitation.Slots.Select(s => s.Id).ToHashSet();
                invitation.Resize(plan.Count);
                foreach (var slot in invitation.Slots.Where(s => !oldIds.Contains(s.Id))) db.Add(slot);
            }
            invitation.Version++;
        }
        return new(plan.Row, invitation.Id, invitation.ExpectedPeople, "UPDATE");
    }
}
