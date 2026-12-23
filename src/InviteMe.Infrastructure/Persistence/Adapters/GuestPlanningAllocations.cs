using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private sealed record PlannedMemberUpdate(Guest Member, IReadOnlyList<string> SelectedFields, string? FullName, string? Phone, string? Email);
    private sealed record ReusedAllocation(int Row, Party Party, Guid ReceptionId, int Count, ReceptionInvitation? Existing, IReadOnlyList<Guest> People, IReadOnlyList<Guest> NewMembers, IReadOnlyList<string>? SelectedFields = null, PlanningRow? UpdateValues = null, IReadOnlyList<PlannedMemberUpdate>? MemberUpdates = null, bool HasEntityUpdates = false)
    {
        public int Delta => Count - (Existing?.ExpectedPeople ?? 0);
    }

    private async Task<List<ReusedAllocation>> PlanReusedAllocations(Guid weddingId, PlanningImport input,
        IReadOnlyList<PlanningImportRowCheck> checks, CancellationToken ct,
        HashSet<(Guid, Guid)>? sharedTargets = null,
        Dictionary<Guid, (IReadOnlyList<string> Fields, PlanningRow Values)>? sharedPartyEdits = null,
        Dictionary<Guid, List<Guest>>? sharedNewMembers = null,
        IReadOnlyList<PlanningImportDecision>? allDecisions = null)
    {
        var result = new List<ReusedAllocation>();
        var targets = sharedTargets ?? [];
        var partyEdits = sharedPartyEdits ?? [];
        var plannedMembersByParty = sharedNewMembers ?? [];
        var decisionsToCheck = allDecisions ?? input.Decisions ?? [];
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
            var effectiveValues = (decision.UpdateValues ?? row) with { RowNumber = row.RowNumber };
            if (decision.SelectedFields is { Count: > 0 } && decision.UpdateValues is not null)
            {
                var validation = new PlanningRowValidator().Validate(effectiveValues);
                if (!validation.IsValid)
                {
                    var first = validation.Errors[0];
                    throw Rule(string.IsNullOrWhiteSpace(first.ErrorCode) ? "INVALID_UPDATE_VALUES" : first.ErrorCode, first.ErrorMessage);
                }
            }
            if (decision.SelectedFields is { Count: > 0 } && decision.SelectedFields.Contains("side") &&
                !string.IsNullOrWhiteSpace(effectiveValues.Side) && effectiveValues.Side != party.Side &&
                await (from seat in db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters()
                       join slot in db.Set<Guest>() on seat.PersonGuestId equals (Guid?)slot.Id
                       where slot.PartyId == party.Id && slot.WeddingId == weddingId
                       select seat).AnyAsync(ct))
            {
                throw Rule("SIDE_LOCKED_BY_SEATING", "Nhóm đã được xếp bàn. Hãy kiểm tra và gỡ các chỗ đã xếp trước khi đổi phía khách mời.");
            }
            var roster = await db.Set<Guest>().Where(g => g.WeddingId == weddingId && g.PartyId == party.Id && g.ArchivedAt == null).ToListAsync(ct);
            if (!plannedMembersByParty.TryGetValue(party.Id, out var partyPlannedMembers))
                plannedMembersByParty[party.Id] = partyPlannedMembers = [];
            var combinedRoster = roster.Concat(partyPlannedMembers).ToList();
            var possible = combinedRoster.Where(g => candidate.MatchedMemberId is { } id ? g.Id == id :
                PlanningImportMatching.NameKey(g.FullName) == PlanningImportMatching.NameKey(row.RecipientName)).ToList();
            if (possible.Count > 1) throw Rule("AMBIGUOUS_IMPORT_MEMBER", "Nhiều thành viên trùng tên trong nhóm đã chọn.");
            var byLine = new Dictionary<int, Guest>();
            var newMembers = new List<Guest>();
            if (possible.Count == 1) byLine.Add(row.RowNumber, possible.Single());
            var names = combinedRoster.ToLookup(g => PlanningImportMatching.NameKey(g.FullName));
            foreach (var member in row.Members ?? [])
            {
                var matches = names[PlanningImportMatching.NameKey(member.FullName)].ToArray();
                if (matches.Length == 1) { byLine.Add(member.RowNumber, matches[0]); continue; }
                if (matches.Length > 1) throw Rule("AMBIGUOUS_IMPORT_MEMBER", $"Có nhiều người tên {member.FullName} trong nhóm đã chọn.");
                if (!decision.AddMissingMembers && decision.AddMissingMemberRowNumbers?.Contains(member.RowNumber) != true) continue;
                var person = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                    FullName = PlanningText.Clean(member.FullName), Honorific = Optional(member.Honorific), Phone = Optional(member.Phone), Email = Optional(member.Email) };
                byLine.Add(member.RowNumber, person);
                newMembers.Add(person);
                partyPlannedMembers.Add(person);
            }
            var allocations = ResolveAllocations(row, input.DefaultReceptionIds);
            if (allocations.Count == 0) throw Rule("RECEPTION_REQUIRED", "Choose at least one reception for the existing party.");
            var hasPartyDiff = decision.SelectedFields is { Count: > 0 } && decision.SelectedFields.Any(field => field switch
            {
                "recipientName" => !string.IsNullOrWhiteSpace(effectiveValues.RecipientName) && PlanningText.Clean(effectiveValues.RecipientName) != party.RecipientName,
                "honorific" => Optional(effectiveValues.Honorific) != party.Honorific,
                "phone" => PlanningImportMatching.PhoneKey(effectiveValues.Phone) != PlanningImportMatching.PhoneKey(PartyContacts.UniquePhone(party.Members)),
                "email" => PlanningImportMatching.EmailKey(effectiveValues.Email) != PlanningImportMatching.EmailKey(PartyContacts.UniqueEmail(party.Members)),
                "note" => Optional(effectiveValues.Note) != party.Note,
                "group" => effectiveValues.Group.HasValue && effectiveValues.Group.Value != party.Group,
                "side" => !string.IsNullOrWhiteSpace(effectiveValues.Side) && effectiveValues.Side != party.Side,
                _ => false
            });
            if (hasPartyDiff)
            {
                if (partyEdits.TryGetValue(party.Id, out var priorEdit))
                {
                    var conflicts = decision.SelectedFields!.Any(field => priorEdit.Fields.Contains(field) && field switch
                    {
                        "recipientName" => PlanningText.Clean(effectiveValues.RecipientName) != PlanningText.Clean(priorEdit.Values.RecipientName),
                        "honorific" => Optional(effectiveValues.Honorific) != Optional(priorEdit.Values.Honorific),
                        "phone" => PlanningImportMatching.PhoneKey(effectiveValues.Phone) != PlanningImportMatching.PhoneKey(priorEdit.Values.Phone),
                        "email" => PlanningImportMatching.EmailKey(effectiveValues.Email) != PlanningImportMatching.EmailKey(priorEdit.Values.Email),
                        "note" => Optional(effectiveValues.Note) != Optional(priorEdit.Values.Note),
                        "group" => effectiveValues.Group != priorEdit.Values.Group,
                        "side" => effectiveValues.Side != priorEdit.Values.Side,
                        _ => false
                    });
                    if (conflicts)
                        throw Rule("DUPLICATE_UPDATE_TARGET", "Không thể cập nhật thông tin chung khác nhau cho cùng một nhóm khách trong một lần import.");
                }
                else
                {
                    partyEdits[party.Id] = (decision.SelectedFields!, effectiveValues);
                }
            }
            foreach (var allocation in allocations)
            {
                if (!targets.Add((party.Id, allocation.ReceptionId))) throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                if (allocation.ReceptionId != Guid.Empty && !await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(r => r.Id == allocation.ReceptionId
                    && r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)) throw Missing("RECEPTION_NOT_FOUND");
                Guid? receptionId = allocation.ReceptionId == Guid.Empty ? null : allocation.ReceptionId;
                if (party.ReceptionId.HasValue && party.ReceptionId != receptionId)
                    throw Rule("CROSS_RECEPTION_PARTY_FORBIDDEN", "Nhóm khách của từng buổi tiệc là độc lập; không thể phân bổ nhóm khách sang tiệc khác.");
                var existing = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(g => g.WeddingId == weddingId
                    && g.PartyId == party.Id && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId, ct);
                if (existing is not null && decisionsToCheck.Any(d => d.Action == "UPDATE" && d.TargetGuestId == existing.Id))
                    throw Rule("DUPLICATE_UPDATE_TARGET", "One party/reception allocation may be changed once per import.");
                if (existing is null && receptionId is { } targetRecId && await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(r =>
                    r.Id == targetRecId && r.WeddingId == weddingId && r.EndsAt <= DateTimeOffset.UtcNow, ct))
                    throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc; không thể bổ sung khách vào tiệc này.");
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
                var hasMemberDiff = false;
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
                            if (PlanningText.Clean(mu.FullName) != targetMember.FullName) hasMemberDiff = true;
                        }
                        if (mu.SelectedFields.Contains("phone"))
                        {
                            if (!PlanningText.ValidPhone(mu.Phone))
                                throw Rule("INVALID_PHONE", "SĐT cần 7–15 chữ số.");
                            if (Optional(mu.Phone) != targetMember.Phone) hasMemberDiff = true;
                        }
                        if (mu.SelectedFields.Contains("email"))
                        {
                            if (!string.IsNullOrWhiteSpace(mu.Email) &&
                                (!PlanningText.Valid(mu.Email, 254) || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(mu.Email)))
                                throw Rule("INVALID_EMAIL", "Email không đúng định dạng.");
                            if (Optional(mu.Email) != targetMember.Email) hasMemberDiff = true;
                        }
                        plannedMemberUpdates.Add(new(targetMember, mu.SelectedFields, mu.FullName, mu.Phone, mu.Email));
                    }
                }
                result.Add(new(row.RowNumber, party, allocation.ReceptionId, existing?.ExpectedPeople ?? allocation.ExpectedPeople, existing, selected, newMembers, decision.SelectedFields, effectiveValues, plannedMemberUpdates, hasPartyDiff || hasMemberDiff));
            }
        }
        return result;
    }

    private async Task<PlanningImportedRow> ApplyReusedAllocationAsync(Guid weddingId, ReusedAllocation plan, HashSet<int> appliedPartyRows, HashSet<Guid> appliedPartyUpdates, CancellationToken ct)
    {
        var rowUpdated = false;
        if (appliedPartyRows.Add(plan.Row))
        {
            var identities = plan.NewMembers.Where(person => db.Entry(person).State == EntityState.Detached).ToArray();
            if (identities.Length > 0)
            {
                db.AddRange(identities);
                rowUpdated = true;
            }
            var editPerson = false;
            if (plan.SelectedFields is { Count: > 0 } && plan.UpdateValues is { } values && appliedPartyUpdates.Add(plan.Party.Id))
            {
                foreach (var field in plan.SelectedFields)
                    switch (field)
                    {
                        case "recipientName" when !string.IsNullOrWhiteSpace(values.RecipientName):
                            var cleaned = PlanningText.Clean(values.RecipientName);
                            if (cleaned != plan.Party.RecipientName) { plan.Party.RecipientName = cleaned; rowUpdated = true; editPerson = true; }
                            break;
                        case "honorific":
                            if (Optional(values.Honorific) != plan.Party.Honorific) { plan.Party.Honorific = Optional(values.Honorific); rowUpdated = true; editPerson = true; }
                            break;
                        case "phone":
                            if (Optional(values.Phone) != PartyContacts.UniquePhone(plan.Party.Members)) { rowUpdated = true; editPerson = true; }
                            break;
                        case "email":
                            if (Optional(values.Email) != PartyContacts.UniqueEmail(plan.Party.Members)) { rowUpdated = true; editPerson = true; }
                            break;
                        case "note":
                            if (Optional(values.Note) != plan.Party.Note) { plan.Party.Note = Optional(values.Note); rowUpdated = true; }
                            break;
                        case "group" when values.Group.HasValue:
                            if (values.Group.Value != plan.Party.Group) { plan.Party.Group = values.Group.Value; rowUpdated = true; }
                            break;
                        case "side" when !string.IsNullOrWhiteSpace(values.Side):
                            if (values.Side != plan.Party.Side) { plan.Party.Side = values.Side; rowUpdated = true; }
                            break;
                    }
            }
            if (editPerson) await UpdateSoloMemberAsync(plan.Party,
                plan.SelectedFields?.Contains("phone") == true ? Optional(plan.UpdateValues?.Phone) : null,
                plan.SelectedFields?.Contains("email") == true ? Optional(plan.UpdateValues?.Email) : null,
                plan.SelectedFields?.Contains("phone") == true,
                plan.SelectedFields?.Contains("email") == true, ct);
            if (plan.MemberUpdates is { Count: > 0 })
            {
                foreach (var mu in plan.MemberUpdates)
                {
                    var updatedAny = false;
                    foreach (var field in mu.SelectedFields)
                        switch (field)
                        {
                            case "fullName" when !string.IsNullOrWhiteSpace(mu.FullName):
                                var cleanedMember = PlanningText.Clean(mu.FullName);
                                if (cleanedMember != mu.Member.FullName) { mu.Member.FullName = cleanedMember; updatedAny = true; }
                                break;
                            case "phone":
                                if (Optional(mu.Phone) != mu.Member.Phone) { mu.Member.Phone = Optional(mu.Phone); updatedAny = true; }
                                break;
                            case "email":
                                if (Optional(mu.Email) != mu.Member.Email) { mu.Member.Email = Optional(mu.Email); updatedAny = true; }
                                break;
                        }
                    if (updatedAny)
                    {
                        mu.Member.Version++;
                        rowUpdated = true;
                    }
                }
            }
            if (rowUpdated)
            {
                plan.Party.Version++;
                plan.Party.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        else
        {
            rowUpdated = plan.HasEntityUpdates || plan.NewMembers.Count > 0;
        }
        var invitation = plan.Existing;
        if (invitation is null)
        {
            var named = db.ReceptionContext?.Enabled == true ? plan.People.Count : plan.Count;
            invitation = AddGuest(weddingId, new CreatePlanningGuest(plan.Party.RecipientName, plan.Party.Honorific,
                named, plan.Party.Side, plan.Party.Group, PartyContacts.FirstPhone(plan.People), plan.Party.Note, PartyContacts.FirstEmail(plan.People)), plan.Party.Id);
            invitation.AdditionalGuestAllowance = Math.Max(0, plan.Count - named);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = plan.ReceptionId == Guid.Empty ? null : plan.ReceptionId;
            AssignNamedMembers(invitation, plan.People);
        }
        return new(plan.Row, invitation.Id, invitation.ExpectedPeople, plan.Existing is null || rowUpdated ? "UPDATE" : "NO_CHANGE");
    }
}
