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
    {
        var row = (await ListWeddingGuestsAsync(weddingId, 1, int.MaxValue, null, null, null, null, null, ct, groupScope, receptionScope))
            .Items.SingleOrDefault(p => p.Id == partyId) ?? throw Missing("GUEST_NOT_FOUND");
        var visible = row.Receptions.Select(r => r.ReceptionId).ToArray();
        var slots = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.WeddingId == weddingId && s.PartyId == partyId && s.ArchivedAt == null
                && EF.Property<Guid?>(s, "ReceptionId") != null && visible.Contains(EF.Property<Guid?>(s, "ReceptionId")!.Value))
            .Select(s => new { s.Id, s.GuestId, s.ParticipantId, s.AttendanceStatus, ReceptionId = EF.Property<Guid?>(s, "ReceptionId")!.Value }).ToListAsync(ct);
        var ids = slots.Select(s => s.Id).ToArray();
        var seats = await (from a in db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters().AsNoTracking()
            join t in db.Set<InviteMe.Domain.Seating.SeatingTable>().IgnoreQueryFilters() on a.TableId equals t.Id
            where ids.Contains(a.PlaceId) && t.WeddingId == weddingId
            select new { a.PlaceId, t.Name, a.SeatNumber }).ToDictionaryAsync(s => s.PlaceId, ct);
        var checkedIds = await db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.WeddingId == weddingId && ids.Contains(c.PlaceId)).Select(c => c.PlaceId).ToHashSetAsync(ct);
        return row with
        {
            Receptions = row.Receptions.Select(r => r with { RemovableSlots = slots.Count(s => s.ReceptionId == r.ReceptionId
                && s.ParticipantId == null && s.GuestId == null && s.AttendanceStatus == "PENDING"
                && !seats.ContainsKey(s.Id) && !checkedIds.Contains(s.Id)) }).ToArray(),
            Members = row.Members.Select(m => m with { ReceptionLinks = slots.Where(s => s.GuestId?.ToString() == m.Key)
                .Select(s => new PartyMemberReceptionLink(s.ReceptionId, seats.GetValueOrDefault(s.Id)?.Name,
                    seats.GetValueOrDefault(s.Id)?.SeatNumber, checkedIds.Contains(s.Id))).ToArray() }).ToArray()
        };
    }

    public async Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var cleanedName = PlanningText.Clean(input.RecipientName);
        var oldName = party.RecipientName;
        var identityChanged = party.LeaderGuestId != input.LeaderGuestId || party.RecipientName != cleanedName || party.Honorific != Optional(input.Honorific);
        if (identityChanged && await GuestLifecyclePersistence.Published(db, weddingId, partyId, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        if (input.LeaderGuestId is null || !await db.Set<Guest>().AnyAsync(g => g.Id == input.LeaderGuestId && g.PartyId == partyId && g.WeddingId == weddingId && g.ArchivedAt == null, ct)) throw Missing("PARTICIPANT_NOT_FOUND");
        if (party.Side != input.Side && await (from seat in db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters()
            join slot in db.Set<InvitationSlot>().IgnoreQueryFilters() on seat.PlaceId equals slot.Id where slot.PartyId == partyId && slot.WeddingId == weddingId select seat).AnyAsync(ct))
            throw Rule("SEATED_SIDE_LOCKED", "Nhóm đã được xếp bàn. Hãy kiểm tra và gỡ các chỗ đã xếp trước khi đổi phía khách mời.");
        await RequireUniqueContacts(weddingId, PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(party.Phone) ? input.Phone : null,
            PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(party.Email) ? input.Email : null, party.Id, ct);
        party.RecipientName = cleanedName; party.Honorific = Optional(input.Honorific); party.Side = input.Side; party.Group = input.Group;
        party.Phone = Optional(input.Phone); party.Email = Optional(input.Email); party.Note = Optional(input.Note); party.LeaderGuestId = input.LeaderGuestId;
        party.Version++; party.UpdatedAt = DateTimeOffset.UtcNow;
        await SyncLeaderIdentityAsync(party, oldName, ct);
        if (identityChanged)
            foreach (var slot in await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(s => s.PartyId == partyId && s.WeddingId == weddingId && s.ArchivedAt == null && s.GuestId != null).ToListAsync(ct))
                slot.Role = slot.GuestId == party.LeaderGuestId ? "PRIMARY" : "COMPANION";
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "parties", partyId, "PARTY_UPDATED", actorId));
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
        if (await db.Set<InvitationSlot>().IgnoreQueryFilters().AnyAsync(s => s.WeddingId == weddingId && s.PartyId == partyId && s.GuestId == memberId && s.ArchivedAt == null, ct))
            throw Rule("MEMBER_HAS_SLOTS", "Thành viên đang được gắn suất. Hãy bỏ chọn người này ở các tiệc trước khi xóa khỏi nhóm.");
        var person = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == memberId && g.PartyId == partyId && g.WeddingId == weddingId && g.ArchivedAt == null, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
        person.ArchivedAt = DateTimeOffset.UtcNow; person.Version++; party.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", memberId, "PARTY_MEMBER_ARCHIVED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
