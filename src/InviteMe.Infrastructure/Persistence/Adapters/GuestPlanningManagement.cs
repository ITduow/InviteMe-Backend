using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    public Task<WeddingGuestRowDto> GetPartyAsync(Guid weddingId, Guid partyId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) =>
        PartyRow(weddingId, partyId, ct, groupScope, receptionScope);
    private async Task<WeddingGuestRowDto> PartyRow(Guid weddingId, Guid partyId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
        => (await ListWeddingGuestsAsync(weddingId, 1, int.MaxValue, null, null, null, null, null, ct, groupScope, receptionScope)).Items.SingleOrDefault(p => p.Id == partyId) ?? throw Missing("GUEST_NOT_FOUND");

    private void VerifyPartyScope(Party party, IReadOnlySet<GuestGroupKind>? groupScope, IReadOnlySet<Guid>? receptionScope)
    {
        if (db.CurrentReceptionId.HasValue && party.ReceptionId != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        if (receptionScope is not null)
        {
            if (!party.ReceptionId.HasValue || !receptionScope.Contains(party.ReceptionId.Value))
                throw Missing("GUEST_NOT_FOUND");
        }
        if (groupScope is not null && (groupScope.Count == 0 || !groupScope.Contains(party.Group)))
            throw Missing("GUEST_NOT_FOUND");
    }

    public async Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        VerifyPartyScope(party, groupScope, receptionScope);
        if (groupScope is not null && !groupScope.Contains(input.Group))
            throw Missing("GROUP_NOT_FOUND");
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var cleanedName = PlanningText.Clean(input.RecipientName);
        var oldName = party.RecipientName;
        var oldHonorific = party.Honorific;
        var honorific = Optional(input.Honorific);
        var leaderChanged = party.LeaderGuestId != input.LeaderGuestId;
        if (leaderChanged && await GuestLifecyclePersistence.Published(db, weddingId, partyId, ct))
            throw GuestLifecyclePersistence.IdentityLocked();
        var leader = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == input.LeaderGuestId && g.PartyId == partyId
            && g.WeddingId == weddingId && g.ArchivedAt == null, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
        var leaderFullName = input.LeaderFullName is { } fullName ? PlanningText.Clean(fullName)
            : leaderChanged || leader.FullName == oldName ? cleanedName : leader.FullName;
        var oldLeaderFullName = leader.FullName;
        var nameChanged = oldName != cleanedName || oldHonorific != honorific || oldLeaderFullName != leaderFullName;
        if (nameChanged)
            await GuestLifecyclePersistence.RequirePartyNameEdit(db, weddingId, partyId, ct);
        if (party.Side != input.Side && await (from seat in db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters()
            join slot in db.Set<InvitationSlot>().IgnoreQueryFilters() on seat.PlaceId equals slot.Id where slot.PartyId == partyId && slot.WeddingId == weddingId select seat).AnyAsync(ct))
            throw Rule("SEATED_SIDE_LOCKED", "Nhóm đã được xếp bàn. Hãy kiểm tra và gỡ các chỗ đã xếp trước khi đổi phía khách mời.");
        var identityOrContactChanged =
            PlanningImportMatching.NameKey(cleanedName) != PlanningImportMatching.NameKey(party.RecipientName)
            || PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(party.Phone)
            || PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(party.Email)
            || input.Group != party.Group;
        if (db.ReceptionContext?.Enabled == true || party.ReceptionId.HasValue)
        {
            if (identityOrContactChanged)
            {
                await EnsureLocalDuplicateConfirmedAsync(
                    weddingId,
                    party.ReceptionId ?? db.CurrentReceptionId,
                    cleanedName,
                    input.Phone,
                    input.Email,
                    party.Id,
                    input.ConfirmDuplicate,
                    groupScope,
                    ct);
            }
        }
        else
        {
            await RequireUniqueContacts(weddingId, PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(party.Phone) ? input.Phone : null,
                PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(party.Email) ? input.Email : null, party.Id, ct);
        }
        party.RecipientName = cleanedName; party.Honorific = honorific; party.Side = input.Side; party.Group = input.Group;
        party.Phone = Optional(input.Phone); party.Email = Optional(input.Email); party.Note = Optional(input.Note); party.LeaderGuestId = input.LeaderGuestId;
        party.Version++; party.UpdatedAt = DateTimeOffset.UtcNow;
        await SyncLeaderIdentityAsync(party, oldName, ct, leaderFullName: leaderFullName);
        if (leaderChanged)
            foreach (var slot in await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(s => s.PartyId == partyId && s.WeddingId == weddingId && s.ArchivedAt == null && s.GuestId != null).ToListAsync(ct))
                slot.Role = slot.GuestId == party.LeaderGuestId ? "PRIMARY" : "COMPANION";
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "parties", partyId, "PARTY_UPDATED", actorId,
            metadata: nameChanged ? JsonSerializer.Serialize(new
            {
                previousRecipientName = oldName, recipientName = cleanedName,
                previousHonorific = oldHonorific, honorific,
                previousLeaderFullName = oldLeaderFullName, leaderFullName
            }) : null));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await PartyRow(weddingId, partyId, ct, groupScope, receptionScope);
    }

    public async Task RemovePartyMemberAsync(Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        VerifyPartyScope(party, groupScope, receptionScope);
        if (party.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (party.LeaderGuestId == memberId) throw Rule("PARTY_LEADER_REQUIRED", "Hãy chọn người đại diện khác trước khi xóa thành viên này.");
        if (await db.Set<InvitationSlot>().IgnoreQueryFilters().AnyAsync(s => s.WeddingId == weddingId && s.PartyId == partyId && s.GuestId == memberId && s.ArchivedAt == null, ct))
            throw Rule("MEMBER_HAS_SLOTS", "Thành viên đang được gắn suất. Hãy bỏ chọn người này ở các tiệc trước khi xóa khỏi nhóm.");
        var person = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == memberId && g.PartyId == partyId && g.WeddingId == weddingId && g.ArchivedAt == null, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
        person.ArchivedAt = DateTimeOffset.UtcNow; person.Version++; party.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", memberId, "PARTY_MEMBER_ARCHIVED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
