using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using InviteMe.Application.Common.Errors;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class GuestLifecyclePersistence
{
    // Global identity protection survives closing a window; email delivery is independent.
    public static Task<bool> Published(InviteMeDbContext db, Guid weddingId, Guid partyId, CancellationToken ct) =>
        db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.WeddingId == weddingId && g.PartyId == partyId &&
            (db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") && r.RsvpOpensAt <= DateTimeOffset.UtcNow)
             || db.Set<RsvpResponse>().IgnoreQueryFilters().Any(r => r.GuestId == g.Id)
             || db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().IgnoreQueryFilters().Any(c => c.GuestId == g.Id)), ct);

    public static async Task<string> Phase(InviteMeDbContext db, ReceptionInvitation invitation, CancellationToken ct)
    {
        var recId = db.Entry(invitation).State == EntityState.Detached
            ? await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == invitation.Id && g.WeddingId == invitation.WeddingId).Select(g => EF.Property<Guid?>(g, "ReceptionId")).SingleOrDefaultAsync(ct)
            : db.Entry(invitation).Property<Guid?>("ReceptionId").CurrentValue;
        var rec = recId is { } id ? await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id && r.WeddingId == invitation.WeddingId, ct) : null;
        var now = DateTimeOffset.UtcNow;
        var common = await db.WeddingSettings.Where(w => w.WeddingId == invitation.WeddingId).Select(w => w.RsvpDeadline).SingleOrDefaultAsync(ct);
        var phase = rec?.RsvpPhase(now, common) ?? (common <= now ? "EXPIRED" : "OPEN");
        return phase == "OPEN" && await db.Set<InvitationRsvpLock>().IgnoreQueryFilters().AnyAsync(l => l.GuestId == invitation.Id, ct) ? "LOCKED" : phase;
    }

    public static async Task RequireMemberEdit(InviteMeDbContext db, ReceptionInvitation invitation, CancellationToken ct, bool response = false)
    {
        var phase = await Phase(db, invitation, ct);
        if (response && phase == "NOT_OPEN") throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_NOT_OPEN", "Tiệc chưa mở nhận RSVP. Bạn chỉ có thể phân bổ người vào suất trước giờ mở.");
        if (phase == "OPEN") throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_OPEN_EDIT_BLOCKED",
            "Tiệc đang nhận RSVP. Hãy khóa riêng nhóm hoặc khóa toàn tiệc trước khi chỉnh thay khách. Các tiệc khác không bị ảnh hưởng.");
        if (phase == "CLOSED") throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CLOSED", "Tiệc đã kết thúc hoặc đang được xóa; không thể chỉnh phân bổ tại tiệc này.");
    }

    public static async Task RequirePartyNameEdit(InviteMeDbContext db, Guid weddingId, Guid partyId, CancellationToken ct)
    {
        var invitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.PartyId == partyId && g.ArchivedAt == null)
            .ToListAsync(ct);
        foreach (var invitation in invitations)
            if (await Phase(db, invitation, ct) == "OPEN")
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "PARTY_NAME_RSVP_OPEN",
                    "Hãy khóa RSVP của nhóm hoặc toàn tiệc ở tất cả các tiệc đang nhận RSVP trước khi sửa tên hoặc xưng hô.");
    }

    public static ApplicationProblemException IdentityLocked() => new(ProblemKind.BusinessRule, "PARTY_IDENTITY_LOCKED",
        "Nhóm đã có tiệc mở nhận RSVP hoặc đã có phản hồi. Không thể đổi người đại diện hoặc gỡ tiệc đã mời. Khóa RSVP không mở quyền này.");
}
