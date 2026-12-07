using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private sealed record ReusedAllocation(int Row, Party Party, Guid ReceptionId, int Count, ReceptionInvitation? Existing, IReadOnlyList<Guest> People, IReadOnlyList<Guest> NewMembers)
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
            var candidate = checks.Single(c => c.RowNumber == row.RowNumber).Matches.FirstOrDefault(m => m.GuestId == decision.TargetGuestId && m.MatchedMemberId == decision.TargetMemberId);
            if (decision.TargetGuestId is not { } target || candidate is null)
                throw Rule("INVALID_UPDATE_TARGET", "Select an existing party from the matching candidates.");
            var partyId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == target && g.WeddingId == weddingId)
                .Select(g => (Guid?)g.PartyId).SingleOrDefaultAsync(ct) ?? target;
            var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            var roster = await db.Set<Guest>().Where(g => g.WeddingId == weddingId && g.PartyId == party.Id && g.ArchivedAt == null).ToListAsync(ct);
            var representative = roster.FirstOrDefault(g => g.Id == (candidate.MatchedMemberId ?? party.LeaderGuestId));
            var byLine = new Dictionary<int, Guest>();
            var newMembers = new List<Guest>();
            if (representative is not null) byLine.Add(row.RowNumber, representative);
            var names = roster.ToLookup(g => PlanningImportMatching.NameKey(g.FullName));
            foreach (var member in row.Members ?? [])
            {
                var matches = names[PlanningImportMatching.NameKey(member.FullName)].ToArray();
                if (matches.Length == 1) { byLine.Add(member.RowNumber, matches[0]); continue; }
                if (matches.Length > 1) throw Rule("AMBIGUOUS_IMPORT_MEMBER", $"Có nhiều người tên {member.FullName} trong nhóm đã chọn.");
                if (!decision.AddMissingMembers && decision.AddMissingMemberRowNumbers?.Contains(member.RowNumber) != true) continue;
                var person = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                    FullName = PlanningText.Clean(member.FullName), Phone = Optional(member.Phone), Email = Optional(member.Email) };
                byLine.Add(member.RowNumber, person);
                newMembers.Add(person);
            }
            var allocations = ResolveAllocations(row, input.DefaultReceptionIds);
            if (allocations.Count == 0) throw Rule("RECEPTION_REQUIRED", "Choose at least one reception for the existing party.");
            foreach (var allocation in allocations)
            {
                if (!targets.Add((party.Id, allocation.ReceptionId))) throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                if (allocation.ReceptionId != Guid.Empty && !await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(r => r.Id == allocation.ReceptionId
                    && r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)) throw Missing("RECEPTION_NOT_FOUND");
                Guid? receptionId = allocation.ReceptionId == Guid.Empty ? null : allocation.ReceptionId;
                var existing = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(g => g.WeddingId == weddingId
                    && g.PartyId == party.Id && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId, ct);
                if (existing is not null && input.Decisions!.Any(d => d.Action == "UPDATE" && d.TargetGuestId == existing.Id))
                    throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                if (existing is null && await GuestLifecyclePersistence.Published(db, weddingId, party.Id, ct))
                    throw Rule("IMPORT_NEW_RECEPTION_LOCKED", "Nhóm đã phát hành lời mời. Không thể bổ sung tiệc qua import.");
                var selectedLines = allocation.MemberRowNumbers ?? byLine.Keys.ToArray();
                var selected = selectedLines.Where(byLine.ContainsKey).Select(n => byLine[n]).DistinctBy(p => p.Id).ToArray();
                if (existing is null && selected.Length > allocation.ExpectedPeople)
                    throw Rule("INVALID_IMPORT_MEMBER_ALLOCATION", "Số người được chọn vượt số suất của tiệc.");
                result.Add(new(row.RowNumber, party, allocation.ReceptionId, existing?.ExpectedPeople ?? allocation.ExpectedPeople, existing, selected, newMembers));
            }
        }
        return result;
    }

    private PlanningImportedRow ApplyReusedAllocation(Guid weddingId, ReusedAllocation plan)
    {
        var identities = plan.NewMembers.Where(person => db.Entry(person).State == EntityState.Detached).ToArray();
        if (identities.Length > 0)
        {
            db.AddRange(identities);
            plan.Party.Version++;
            plan.Party.UpdatedAt = DateTimeOffset.UtcNow;
        }
        var invitation = plan.Existing;
        if (invitation is null)
        {
            invitation = AddGuest(weddingId, new CreatePlanningGuest(plan.Party.RecipientName, plan.Party.Honorific,
                plan.Count, plan.Party.Side, plan.Party.Group, plan.Party.Phone, plan.Party.Note, plan.Party.Email), plan.Party.Id);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = plan.ReceptionId == Guid.Empty ? null : plan.ReceptionId;
            if (plan.People.Count > 0 || plan.Party.LeaderGuestId.HasValue) AssignImportSlots(invitation, plan.People);
        }
        return new(plan.Row, invitation.Id, invitation.ExpectedPeople, plan.Existing is null || identities.Length > 0 ? "UPDATE" : "NO_CHANGE");
    }
}
