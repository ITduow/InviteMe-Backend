using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using InviteMe.Application.Common.Errors;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class GuestLifecyclePersistence
{
    public static Task<bool> Published(InviteMeDbContext db, Guid weddingId, Guid partyId, CancellationToken ct) =>
        db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.WeddingId == weddingId && g.WeddingGuestId == partyId &&
            (g.PublishedAt != null || db.Set<PlanningRsvp>().IgnoreQueryFilters().Any(r => r.GuestId == g.Id) || db.Set<InviteMe.Domain.CheckIn.PlanningCheckIn>().IgnoreQueryFilters().Any(c => c.GuestId == g.Id) ||
             db.InvitationSendJobs.IgnoreQueryFilters().Any(j => j.PlanningGuestId == g.Id &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))), ct);

    public static string Phase(bool invited, bool published, bool locked, DateTimeOffset? deadline, DateTimeOffset? endsAt, DateTimeOffset now)
        => !invited ? "NOT_INVITED" : endsAt <= now ? "CLOSED" : !published ? "UNPUBLISHED"
            : deadline <= now ? "EXPIRED" : locked ? "LOCKED" : "OPEN";

    public static async Task<string> Phase(InviteMeDbContext db, ReceptionInvitation invitation, CancellationToken ct)
    {
        var recId = db.Entry(invitation).Property<Guid?>("ReceptionId").CurrentValue;
        var rec = recId is { } id ? await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id && r.WeddingId == invitation.WeddingId, ct) : null;
        var deadline = rec?.RsvpDeadline ?? (recId is null ? await db.WeddingSettings.Where(w => w.WeddingId == invitation.WeddingId).Select(w => w.RsvpDeadline).SingleOrDefaultAsync(ct) : null);
        var published = invitation.PublishedAt != null || await db.Set<PlanningRsvp>().IgnoreQueryFilters().AnyAsync(r => r.GuestId == invitation.Id, ct)
            || await db.Set<InviteMe.Domain.CheckIn.PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(c => c.GuestId == invitation.Id, ct)
            || await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(j => j.PlanningGuestId == invitation.Id && (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"), ct);
        if (rec is { Status: not WeddingReceptionStatus.ACTIVE }) return "CLOSED";
        return Phase(true, published, await db.Set<PlanningRsvpLock>().IgnoreQueryFilters().AnyAsync(l => l.GuestId == invitation.Id, ct), deadline, rec?.EndsAt, DateTimeOffset.UtcNow);
    }

    public static async Task RequireMemberEdit(InviteMeDbContext db, ReceptionInvitation invitation, CancellationToken ct, bool response = false)
    {
        var phase = await Phase(db, invitation, ct);
        if (response && phase == "UNPUBLISHED") throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_NOT_PUBLISHED", "Hãy phát hành lời mời trước khi ghi nhận RSVP thay khách.");
        if (phase == "OPEN") throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_OPEN_EDIT_BLOCKED",
            "RSVP của tiệc này đang mở. Hãy khóa RSVP trước khi chỉnh phản hồi hoặc phân bổ người. Các tiệc khác không bị ảnh hưởng.");
        if (phase == "CLOSED") throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CLOSED", "Tiệc đã kết thúc hoặc đang được xóa; không thể chỉnh phân bổ tại tiệc này.");
    }

    public static ApplicationProblemException IdentityLocked() => new(ProblemKind.BusinessRule, "PARTY_ALREADY_PUBLISHED",
        "Nhóm đã phát hành lời mời. Không thể đổi người đại diện, xóa thành viên hoặc thay đổi các tiệc được mời. Khóa RSVP một tiệc không mở quyền sửa danh tính chung.");
}
