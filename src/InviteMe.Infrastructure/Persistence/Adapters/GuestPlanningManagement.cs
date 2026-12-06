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
    public Task<WeddingGuestRowDto> GetPartyAsync(Guid weddingId, Guid partyId, CancellationToken ct) => PartyRow(weddingId, partyId, ct);
    private async Task<WeddingGuestRowDto> PartyRow(Guid weddingId, Guid partyId, CancellationToken ct)
        => (await ListWeddingGuestsAsync(weddingId, 1, int.MaxValue, null, null, null, null, null, ct)).Items.SingleOrDefault(p => p.Id == partyId) ?? throw Missing("GUEST_NOT_FOUND");

    public async Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var identityChanged = party.LeaderGuestId != input.LeaderGuestId || party.RecipientName != input.RecipientName.Trim() || party.Honorific != Optional(input.Honorific);
        if (identityChanged && await GuestLifecyclePersistence.Published(db, weddingId, partyId, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        if (input.LeaderGuestId is null || !await db.Set<Guest>().AnyAsync(g => g.Id == input.LeaderGuestId && g.PartyId == partyId && g.WeddingId == weddingId && g.ArchivedAt == null, ct)) throw Missing("PARTICIPANT_NOT_FOUND");
        if (party.Side != input.Side && await (from seat in db.Set<InviteMe.Domain.Seating.PlanningSeatAssignment>().IgnoreQueryFilters()
            join slot in db.Set<InvitationSlot>().IgnoreQueryFilters() on seat.PlaceId equals slot.Id where slot.PartyId == partyId && slot.WeddingId == weddingId select seat).AnyAsync(ct))
            throw Rule("SEATED_SIDE_LOCKED", "Nhóm đã được xếp bàn. Hãy kiểm tra và gỡ các chỗ đã xếp trước khi đổi phía khách mời.");
        await RequireUniqueContacts(weddingId, PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(party.Phone) ? input.Phone : null,
            PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(party.Email) ? input.Email : null, party.Id, ct);
        party.RecipientName = input.RecipientName.Trim(); party.Honorific = Optional(input.Honorific); party.Side = input.Side; party.Group = input.Group;
        party.Phone = Optional(input.Phone); party.Email = Optional(input.Email); party.Note = Optional(input.Note); party.LeaderGuestId = input.LeaderGuestId;
        party.Version++; party.UpdatedAt = DateTimeOffset.UtcNow;
        if (identityChanged)
            foreach (var slot in await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(s => s.PartyId == partyId && s.WeddingId == weddingId && s.ArchivedAt == null && s.PersonGuestId != null).ToListAsync(ct))
                slot.Role = slot.PersonGuestId == party.LeaderGuestId ? "PRIMARY" : "COMPANION";
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "parties", partyId, "PARTY_UPDATED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await PartyRow(weddingId, partyId, ct);
    }

    public async Task<WeddingGuestRowDto> PublishPartyAsync(Guid weddingId, Guid partyId, PublishParty input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var invitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == weddingId && g.WeddingGuestId == partyId && g.ArchivedAt == null).ToListAsync(ct);
        if (input.ReceptionId is { } recId) invitations = invitations.Where(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue == recId).ToList();
        if (invitations.Count == 0) throw Rule("RECEPTION_REQUIRED", "Hãy cấp suất ở ít nhất một tiệc trước khi phát hành lời mời.");
        foreach (var invitation in invitations)
        {
            if (await GuestLifecyclePersistence.Phase(db, invitation, ct) == "CLOSED") throw Rule("RECEPTION_CLOSED", "Không thể phát hành lời mời cho tiệc đã kết thúc.");
            if (invitation.PublishedAt is null) { invitation.PublishedAt = DateTimeOffset.UtcNow; invitation.Version++; }
        }
        party.Version++; party.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "parties", partyId, "INVITATION_PUBLISHED", actorId, metadata: JsonSerializer.Serialize(new { input.ReceptionId })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await PartyRow(weddingId, partyId, ct);
    }

    public async Task RemovePartyMemberAsync(Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (party.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (await GuestLifecyclePersistence.Published(db, weddingId, partyId, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        if (party.LeaderGuestId == memberId) throw Rule("PARTY_LEADER_REQUIRED", "Hãy chọn người đại diện khác trước khi xóa thành viên này.");
        if (await db.Set<InvitationSlot>().IgnoreQueryFilters().AnyAsync(s => s.WeddingId == weddingId && s.PartyId == partyId && s.PersonGuestId == memberId && s.ArchivedAt == null, ct))
            throw Rule("MEMBER_HAS_SLOTS", "Thành viên đang được gắn suất. Hãy bỏ chọn người này ở các tiệc trước khi xóa khỏi nhóm.");
        var person = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == memberId && g.PartyId == partyId && g.WeddingId == weddingId && g.ArchivedAt == null, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
        person.ArchivedAt = DateTimeOffset.UtcNow; person.Version++; party.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", memberId, "PARTY_MEMBER_ARCHIVED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
