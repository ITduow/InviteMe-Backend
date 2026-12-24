using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class WeddingListReader(InviteMeDbContext db) : IWeddingListReader
{
    public async Task<PagedResult<WeddingSummaryDto>> ListAsync(Guid userId, WeddingListQuery query, CancellationToken ct)
    {
        var accessible = db.Weddings.AsNoTracking().Where(w => w.Status != "ARCHIVED" &&
            db.Users.Any(u => u.Id == userId && u.Status == "ACTIVE") &&
            // Same rule as WeddingAccess: an active co-host always sees the wedding (WEDDING_VIEW comes with the membership).
            (w.OwnerUserId == userId || db.WeddingMembers.Any(member =>
                member.WeddingId == w.Id && member.UserId == userId && member.MemberRole == "CO_HOST" && member.Status == "ACTIVE")));

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            var pattern = $"%{term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
            accessible = accessible.Where(w => EF.Functions.ILike(w.Title, pattern, "\\") || EF.Functions.ILike(w.Slug, pattern, "\\"));
        }

        var total = await accessible.CountAsync(ct);
        var rows = from wedding in accessible
                   join settings in db.WeddingSettings.AsNoTracking()
                       on wedding.Id equals settings.WeddingId into weddingSettings
                   from settings in weddingSettings.DefaultIfEmpty()
                   select new
                   {
                       Wedding = wedding,
                       EventStart = settings != null && settings.MainEventAt.HasValue
                           ? settings.MainEventAt
                           : db.Set<WeddingReception>().AsNoTracking()
                               .Where(reception => reception.WeddingId == wedding.Id &&
                                   reception.Status == WeddingReceptionStatus.ACTIVE && reception.StartsAt.HasValue)
                               .OrderBy(reception => reception.StartsAt)
                               .Select(reception => reception.StartsAt)
                               .FirstOrDefault(),
                       TimeZone = settings == null ? "Asia/Ho_Chi_Minh" : settings.Timezone,
                       SettingsJson = settings == null ? null : settings.SettingsJson,
                       HasWebsiteDraft = settings != null && settings.WebsiteDraftJson != null,
                       HasReception = db.Set<WeddingReception>().AsNoTracking()
                           .Any(reception => reception.WeddingId == wedding.Id && reception.Status != WeddingReceptionStatus.DELETING),
                       ActivePlanName = wedding.OwnerUserId != userId ? null :
                           (from subscription in db.Set<Subscription>().AsNoTracking()
                            join plan in db.Set<Plan>().AsNoTracking() on subscription.PlanId equals plan.Id
                            where subscription.WeddingId == wedding.Id && subscription.Status == Subscription.Active
                            select plan.Name).FirstOrDefault(),
                       // Confirmed people of active Guest Planning v2 invitations (walk-ins included), the same count RSVP uses for capacity.
                       ParticipantCount = db.Set<Guest>().LongCount(participant =>
                           participant.ArchivedAt == null && participant.AttendanceStatus == "ATTENDING" &&
                           db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(guest =>
                               guest.Id == participant.ReceptionInvitationId && guest.WeddingId == wedding.Id && guest.ArchivedAt == null &&
                               !db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(guest, "ReceptionId") && r.Status != WeddingReceptionStatus.ACTIVE)))
                   };

        var ordered = query.Sort switch
        {
            "title" => rows.OrderBy(x => x.Wedding.Title.ToLower()).ThenBy(x => x.Wedding.Id),
            "createdAt" => rows.OrderByDescending(x => x.Wedding.CreatedAt).ThenBy(x => x.Wedding.Id),
            _ => rows.OrderBy(x => x.EventStart == null).ThenBy(x => x.EventStart)
                .ThenByDescending(x => x.Wedding.CreatedAt).ThenBy(x => x.Wedding.Id)
        };

        var page = await ordered.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        var items = page.Select(x => new WeddingSummaryDto(x.Wedding.Id, x.Wedding.Title,
            ToLocalDate(x.EventStart, x.TimeZone), x.ParticipantCount, x.Wedding.MaxCapacity ?? 0,
            x.Wedding.Version, x.Wedding.CoverImageUrl, x.Wedding.Slug,
            x.Wedding.OwnerUserId == userId, x.ActivePlanName,
            WeddingProfileJson.IsSetupCompleted(x.Wedding.Slug, WeddingProfileJson.Read(x.SettingsJson), x.HasReception, x.HasWebsiteDraft))).ToArray();
        return new PagedResult<WeddingSummaryDto>(items, query.Page, query.PageSize, total);
    }

    private static DateOnly? ToLocalDate(DateTimeOffset? start, string timeZoneId)
    {
        if (start is null) return null;
        try { return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start.Value, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId)).DateTime); }
        catch (TimeZoneNotFoundException) { return DateOnly.FromDateTime(start.Value.UtcDateTime); }
        catch (InvalidTimeZoneException) { return DateOnly.FromDateTime(start.Value.UtcDateTime); }
    }
}
