using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private sealed record PlannedMemberUpdate(Guest Member, IReadOnlyList<string> SelectedFields, string? FullName, string? Phone, string? Email);
    private sealed record ReusedAllocation(int Row, Party Party, Guid ReceptionId, int Count, ReceptionInvitation? Existing, IReadOnlyList<Guest> People, IReadOnlyList<Guest> NewMembers, IReadOnlyList<string>? SelectedFields = null, PlanningRow? UpdateValues = null, IReadOnlyList<PlannedMemberUpdate>? MemberUpdates = null)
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
                var selectedFromRows = selectedLines.Where(byLine.ContainsKey).Select(n => byLine[n]);
                var selectedFromExisting = decision.IncludeExistingMemberIds is { Count: > 0 }
                    ? roster.Where(g => decision.IncludeExistingMemberIds.Contains(g.Id))
                    : [];
                var selected = selectedFromRows.Concat(selectedFromExisting).DistinctBy(p => p.Id).ToArray();
                if (existing is null && selected.Length > allocation.ExpectedPeople)
                    throw Rule("INVALID_IMPORT_MEMBER_ALLOCATION", "Số người được chọn vượt số suất của tiệc.");
                if (decision.SelectedFields is { Count: > 0 } && decision.SelectedFields.Any(f => f is "recipientName" or "honorific")
                    && await GuestLifecyclePersistence.Published(db, weddingId, party.Id, ct))
                    throw GuestLifecyclePersistence.IdentityLocked();
                var plannedMemberUpdates = new List<PlannedMemberUpdate>();
                if (decision.MemberUpdates is { Count: > 0 })
                {
                    var published = await GuestLifecyclePersistence.Published(db, weddingId, party.Id, ct);
                    foreach (var mu in decision.MemberUpdates)
                    {
                        if (mu.SelectedFields is not { Count: > 0 }) continue;
                        var targetMember = roster.FirstOrDefault(g => g.Id == mu.GuestId)
                            ?? throw Rule("INVALID_UPDATE_TARGET", "Thành viên không thuộc nhóm đã chọn.");
                        if (mu.SelectedFields.Contains("fullName"))
                        {
                            if (published) throw GuestLifecyclePersistence.IdentityLocked();
                            if (!PlanningText.Valid(mu.FullName, 150, required: true))
                                throw Rule("INVALID_TEXT", "Họ và tên thành viên không hợp lệ.");
                        }
                        if (mu.SelectedFields.Contains("phone") && !PlanningText.ValidPhone(mu.Phone))
                            throw Rule("INVALID_PHONE", "SĐT cần 7–15 chữ số.");
                        if (mu.SelectedFields.Contains("email") && !string.IsNullOrWhiteSpace(mu.Email) &&
                            (!PlanningText.Valid(mu.Email, 254) || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(mu.Email)))
                            throw Rule("INVALID_EMAIL", "Email không đúng định dạng.");
                        plannedMemberUpdates.Add(new(targetMember, mu.SelectedFields, mu.FullName, mu.Phone, mu.Email));
                    }
                }
                result.Add(new(row.RowNumber, party, allocation.ReceptionId, existing?.ExpectedPeople ?? allocation.ExpectedPeople, existing, selected, newMembers, decision.SelectedFields, decision.UpdateValues, plannedMemberUpdates));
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
        var fieldsUpdated = false;
        if (plan.SelectedFields is { Count: > 0 } && plan.UpdateValues is { } values)
        {
            foreach (var field in plan.SelectedFields)
                switch (field)
                {
                    case "recipientName" when !string.IsNullOrWhiteSpace(values.RecipientName):
                        plan.Party.RecipientName = PlanningText.Clean(values.RecipientName); fieldsUpdated = true; break;
                    case "honorific":
                        plan.Party.Honorific = Optional(values.Honorific); fieldsUpdated = true; break;
                    case "phone":
                        plan.Party.Phone = Optional(values.Phone); fieldsUpdated = true; break;
                    case "email":
                        plan.Party.Email = Optional(values.Email); fieldsUpdated = true; break;
                    case "note":
                        plan.Party.Note = Optional(values.Note); fieldsUpdated = true; break;
                    case "group" when values.Group.HasValue:
                        plan.Party.Group = values.Group.Value; fieldsUpdated = true; break;
                    case "side" when !string.IsNullOrWhiteSpace(values.Side):
                        plan.Party.Side = values.Side; fieldsUpdated = true; break;
                }
            if (fieldsUpdated)
            {
                plan.Party.Version++;
                plan.Party.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        if (plan.MemberUpdates is { Count: > 0 })
        {
            foreach (var mu in plan.MemberUpdates)
            {
                var updatedAny = false;
                foreach (var field in mu.SelectedFields)
                    switch (field)
                    {
                        case "fullName" when !string.IsNullOrWhiteSpace(mu.FullName):
                            mu.Member.FullName = PlanningText.Clean(mu.FullName); updatedAny = true; break;
                        case "phone":
                            mu.Member.Phone = Optional(mu.Phone); updatedAny = true; break;
                        case "email":
                            mu.Member.Email = Optional(mu.Email); updatedAny = true; break;
                    }
                if (updatedAny)
                {
                    mu.Member.Version++;
                    fieldsUpdated = true;
                }
            }
            if (fieldsUpdated)
            {
                plan.Party.Version++;
                plan.Party.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        var invitation = plan.Existing;
        if (invitation is null)
        {
            invitation = AddGuest(weddingId, new CreatePlanningGuest(plan.Party.RecipientName, plan.Party.Honorific,
                plan.Count, plan.Party.Side, plan.Party.Group, plan.Party.Phone, plan.Party.Note, plan.Party.Email), plan.Party.Id);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = plan.ReceptionId == Guid.Empty ? null : plan.ReceptionId;
            if (plan.People.Count > 0 || plan.Party.LeaderGuestId.HasValue) AssignImportSlots(invitation, plan.People);
        }
        return new(plan.Row, invitation.Id, invitation.ExpectedPeople, plan.Existing is null || identities.Length > 0 || fieldsUpdated ? "UPDATE" : "NO_CHANGE");
    }
}
