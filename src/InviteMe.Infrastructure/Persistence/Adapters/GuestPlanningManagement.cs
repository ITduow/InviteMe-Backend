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

    private Task<bool> AllMembersInScope(Guid invitationId, GuestGroupKind[] allowed, CancellationToken ct) =>
        db.Set<Guest>().Where(g => g.ReceptionInvitationId == invitationId && g.ArchivedAt == null).AllAsync(g => allowed.Contains(g.Group), ct);

    private async Task VerifyPartyScope(ReceptionInvitation inv, IReadOnlySet<GuestGroupKind>? groupScope, IReadOnlySet<Guid>? receptionScope, CancellationToken ct)
    {
        var invReceptionId = db.Entry(inv).Property<Guid?>("ReceptionId").CurrentValue;
        if (db.CurrentReceptionId.HasValue && invReceptionId != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        if (receptionScope is not null)
        {
            if (!invReceptionId.HasValue || !receptionScope.Contains(invReceptionId.Value))
                throw Missing("GUEST_NOT_FOUND");
        }
        if (groupScope is not null && (groupScope.Count == 0 || !await AllMembersInScope(inv.Id, groupScope.ToArray(), ct)))
            throw Missing("GUEST_NOT_FOUND");
    }

    public async Task<WeddingGuestRowDto> RenamePartyAsync(Guid weddingId, Guid partyId, RenameParty input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(party, groupScope, receptionScope, ct);
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        party.PartyName = string.IsNullOrWhiteSpace(input.Name) ? null : PlanningText.Clean(input.Name);
        party.Version++;
        party.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", partyId, "PARTY_RENAMED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await PartyRow(weddingId, partyId, ct, groupScope, receptionScope);
    }

    public async Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(party, groupScope, receptionScope, ct);
        if (groupScope is not null && !groupScope.Contains(input.Group))
            throw Missing("GROUP_NOT_FOUND");
        if (party.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var invReceptionId = db.Entry(party).Property<Guid?>("ReceptionId").CurrentValue;
        Guest? member = null;
        if (input.MemberId is { } memberId)
        {
            member = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == memberId && g.ReceptionInvitationId == partyId
                && g.WeddingId == weddingId && g.ArchivedAt == null, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
            var name = PlanningText.Clean(input.RecipientName!);
            var title = Optional(input.Honorific);
            if (name != member.FullName || title != member.Honorific)
                await GuestLifecyclePersistence.RequirePartyNameEdit(db, weddingId, partyId, ct);
            if (member.FullName != name || member.Email != Optional(input.Email) || member.Phone != Optional(input.Phone))
                await EnsureLocalDuplicateConfirmedAsync(weddingId, invReceptionId ?? db.CurrentReceptionId, name,
                    input.Phone, input.Email, partyId, input.ConfirmDuplicate, groupScope, ct);
            if (member.Side != input.Side && await (from seat in db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters()
                join slot in db.Set<Guest>() on seat.GuestId equals slot.Id
                where slot.ReceptionInvitationId == partyId && slot.WeddingId == weddingId && slot.Id == memberId select seat).AnyAsync(ct))
                throw Rule("SEATED_SIDE_LOCKED", "Gỡ ghế đã xếp của khách trước khi đổi phía.");
            member.Side = input.Side;
            member.Group = input.Group;
            member.Note = Optional(input.Note);
            member.DietaryNote = Optional(input.DietaryNote);
            member.FullName = name;
            member.Honorific = title;
            member.Phone = Optional(input.Phone);
            member.Email = Optional(input.Email);
            member.Version++;
        }
        else throw Rule("MEMBER_REQUIRED", "Chọn thành viên cần chỉnh sửa.");
        party.Version++;
        party.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", partyId, "PARTY_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { input.MemberId })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await PartyRow(weddingId, partyId, ct, groupScope, receptionScope);
    }

    public async Task RemovePartyMemberAsync(Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null, string? remainingPlusOneAction = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(party, groupScope, receptionScope, ct);
        if (party.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        var activeMembers = await db.Set<Guest>().Where(g => g.WeddingId == weddingId && g.ReceptionInvitationId == partyId && g.ArchivedAt == null).ToListAsync(ct);
        var person = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == memberId && g.ReceptionInvitationId == partyId && g.WeddingId == weddingId, ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
        if (person.ArchivedAt is not null) return;
        var remaining = activeMembers.Where(g => g.Id != memberId).ToList();
        if (remaining.Count == 0)
            throw Rule("PARTY_LAST_MEMBER", "Hãy lưu trữ nhóm nếu không còn người nào được mời.");
        if (await GuestLifecyclePersistence.Phase(db, party, ct) == "CLOSED")
            throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc. Không thể xóa thành viên khỏi nhóm.");
        if (await db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters().AnyAsync(s => s.GuestId == memberId, ct))
            throw Rule("SEATED_PLACE_LOCKED", "Thành viên đang được xếp ghế. Hãy gỡ ghế trên sơ đồ trước khi xóa khỏi nhóm.");

        var action = string.IsNullOrWhiteSpace(remainingPlusOneAction) ? null : remainingPlusOneAction.Trim().ToUpperInvariant();
        if (action is not (null or "PROMOTE" or "ARCHIVE_INVITATION"))
            throw Rule("INVALID_REMAINING_PLUS_ONE_ACTION", "Lựa chọn xử lý người đi cùng không hợp lệ.");

        var removingLastHostInvited = person.Origin == GuestOrigin.HostInvited && remaining.All(g => g.Origin != GuestOrigin.HostInvited);
        if (removingLastHostInvited && action is null)
            throw Rule("LAST_HOST_INVITED_HAS_PLUS_ONES", "Đây là khách mời gốc cuối cùng trong thiệp nhưng vẫn còn người đi cùng. Hãy chọn giữ họ làm khách chính thức hoặc lưu trữ cả thiệp.");

        var now = DateTimeOffset.UtcNow;
        if (removingLastHostInvited && action == "ARCHIVE_INVITATION")
        {
            if (await db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().IgnoreQueryFilters().AnyAsync(c => c.Guest.ReceptionInvitationId == partyId, ct))
                throw Rule("GUEST_ALREADY_CHECKED_IN", "Không thể lưu trữ thiệp khi đã có khách check-in.");
            var allIds = activeMembers.Select(g => g.Id).ToArray();
            var seats = await db.Set<InviteMe.Domain.Seating.SeatAssignment>().IgnoreQueryFilters().Where(s => allIds.Contains(s.GuestId)).ToListAsync(ct);
            if (seats.Count > 0) db.RemoveRange(seats);
            foreach (var m in activeMembers) { m.ArchivedAt = now; m.Version++; }
            party.ArchivedAt = now;
            party.InvitationToken = null;
            party.Version++;
            party.UpdatedAt = now;
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", partyId, "PARTY_ARCHIVED_WITH_PLUS_ONES", actorId,
                metadata: JsonSerializer.Serialize(new { triggerMemberId = memberId, archivedCount = activeMembers.Count })));
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
            return;
        }

        if (person.AttendanceStatus != "PENDING" && !(removingLastHostInvited && action == "PROMOTE"))
            throw Rule("MEMBER_ALREADY_RESPONDED", "Thành viên đã phản hồi RSVP. Hãy bỏ mời người này trước khi xóa khỏi nhóm.");

        if (removingLastHostInvited && action == "PROMOTE")
        {
            foreach (var plusOne in remaining)
            {
                plusOne.Origin = GuestOrigin.HostInvited;
                plusOne.Version++;
            }
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", partyId, "PLUS_ONES_PROMOTED_TO_HOST_INVITED", actorId,
                metadata: JsonSerializer.Serialize(new { promotedGuestIds = remaining.Select(x => x.Id).ToArray() })));
        }

        person.ArchivedAt = now; person.Version++; party.Version++; party.UpdatedAt = now;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", memberId, "PARTY_MEMBER_ARCHIVED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
