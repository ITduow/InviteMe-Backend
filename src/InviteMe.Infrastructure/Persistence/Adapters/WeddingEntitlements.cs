using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Domain.AI;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

/// <summary>
/// Reads the ACTIVE subscription of a wedding. New weddings get a FREE row when created; a wedding without any row
/// predates plans and is treated as unlimited (legacy) so nobody loses features they already used.
/// Usage is counted from the data itself (no counters to drift): guests, media, sent invitations, reminder rounds,
/// co-hosts, tables and AI runs.
/// </summary>
public sealed class WeddingEntitlements(InviteMeDbContext db, TimeProvider clock) : IWeddingEntitlements
{
    private const string LegacyName = "Đám cưới trước khi có gói";

    public async Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) =>
        (await db.Set<Plan>().AsNoTracking().Where(x => x.Status == Plan.Active).OrderBy(x => x.Price).ToListAsync(ct))
        .Select(x => new PlanDto(x.Code, x.Name, x.Price, x.Currency, PlanLimits.Parse(x.LimitsJson))).ToList();

    public async Task<WeddingPlanDto> GetAsync(Guid weddingId, CancellationToken ct)
    {
        var (code, name, _, legacy, limits) = await Current(weddingId, ct);
        var weddingAt = await WeddingAt(weddingId, ct);
        var usage = new WeddingPlanUsage(await Used(weddingId, PlanQuota.GuestPlaces, ct), await Used(weddingId, PlanQuota.MediaImages, ct),
            await Used(weddingId, PlanQuota.EmailInvites, ct), await Used(weddingId, PlanQuota.SmsInvites, ct),
            await Used(weddingId, PlanQuota.ReminderRounds, ct), await Used(weddingId, PlanQuota.CoHosts, ct),
            await Used(weddingId, PlanQuota.SeatingTables, ct), await Used(weddingId, PlanQuota.AiThankYouRuns, ct),
            await Used(weddingId, PlanQuota.Receptions, ct));
        var breakdown = await ReceptionBreakdownAsync(weddingId, ct);
        return new(weddingId, code, name, legacy, limits, usage, PlanRules.PublicLinkUntil(limits, weddingAt), breakdown);
    }

    private async Task<IReadOnlyList<ReceptionPlanUsageDto>> ReceptionBreakdownAsync(Guid weddingId, CancellationToken ct)
    {
        var receptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.WeddingId == weddingId)
            .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Name, r.Status })
            .ToListAsync(ct);
        if (receptions.Count == 0) return [];
        var allocations = await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true);
        var invReceptions = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") != null)
            .Select(g => new { g.Id, ReceptionId = EF.Property<Guid>(g, "ReceptionId") })
            .ToListAsync(ct);
        var placesByReception = invReceptions
            .GroupBy(x => x.ReceptionId)
            .ToDictionary(g => g.Key, g => g.Sum(x => allocations.GetValueOrDefault(x.Id)));
        var tablesByReception = await db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && EF.Property<Guid?>(t, "ReceptionId") != null)
            .GroupBy(t => EF.Property<Guid>(t, "ReceptionId"))
            .Select(g => new { ReceptionId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ReceptionId, x => x.Count, ct);
        return receptions.Select(r => new ReceptionPlanUsageDto(
            r.Id,
            r.Name,
            r.Status.ToString(),
            placesByReception.GetValueOrDefault(r.Id),
            tablesByReception.GetValueOrDefault(r.Id))).ToList();
    }

    public async Task<PlanLimits> LimitsAsync(Guid weddingId, CancellationToken ct) => (await Current(weddingId, ct)).Limits;

    public async Task RequireQuotaAsync(Guid weddingId, PlanQuota quota, int adding, CancellationToken ct)
    {
        if (adding <= 0) return;
        var current = await Current(weddingId, ct);
        var planLimit = PlanRules.Limit(current.Limits, quota);
        if (quota == PlanQuota.GuestPlaces)
        {
            var usedGuests = await Used(weddingId, PlanQuota.GuestPlaces, ct);
            if (usedGuests + adding > SystemSafetyLimits.MaxGuestsPerWedding)
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "SYSTEM_GUEST_LIMIT_REACHED",
                    $"Hệ thống giới hạn kỹ thuật tối đa {SystemSafetyLimits.MaxGuestsPerWedding:N0} khách mỗi đám cưới (hiện có {usedGuests:N0}, không thể thêm {adding:N0}).");
            if (planLimit is not { } limit || usedGuests + adding <= limit) return;
            var requiredPlan = PlanRules.RequiredPlan(await PlansAsync(ct),
                x => PlanRules.Limit(x, quota) is not { } other || other >= usedGuests + adding, current.Price);
            throw PlanRules.Limit(PlanRules.Name(quota), limit, usedGuests, adding, requiredPlan, limit == 0
                ? $"Gói hiện tại chưa có {PlanRules.Label(quota)}. Nâng cấp gói để dùng tính năng này."
                : $"Gói hiện tại cho tối đa {limit} {PlanRules.Label(quota)} (đã dùng {usedGuests}). Nâng cấp gói để thêm {adding}.");
        }
        if (planLimit is not { } otherLimit) return;
        var used = await Used(weddingId, quota, ct);
        if (used + adding <= otherLimit) return;
        var required = PlanRules.RequiredPlan(await PlansAsync(ct),
            x => PlanRules.Limit(x, quota) is not { } other || other >= used + adding, current.Price);
        throw PlanRules.Limit(PlanRules.Name(quota), otherLimit, used, adding, required, otherLimit == 0
            ? $"Gói hiện tại chưa có {PlanRules.Label(quota)}. Nâng cấp gói để dùng tính năng này."
            : $"Gói hiện tại cho tối đa {otherLimit} {PlanRules.Label(quota)} (đã dùng {used}). Nâng cấp gói để thêm {adding}.");
    }

    public async Task RequireFeatureAsync(Guid weddingId, PlanFeature feature, CancellationToken ct)
    {
        var current = await Current(weddingId, ct);
        if (PlanRules.Allows(current.Limits, feature)) return;
        var required = PlanRules.RequiredPlan(await PlansAsync(ct), x => PlanRules.Allows(x, feature), current.Price);
        throw PlanRules.Limit(PlanRules.Name(feature), null, 0, 1, required,
            $"Gói hiện tại không có {PlanRules.Label(feature)}. Nâng cấp gói để dùng tính năng này.");
    }

    public async Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) =>
        await db.Weddings.AsNoTracking().Where(x => x.Slug.ToLower() == slug.ToLower()).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct) is { } id
        && (await LimitsAsync(id, ct)).BrandingBadge;

    public async Task<bool> BrandingBadgeForGuestAsync(string invitationToken, CancellationToken ct)
    {
        var weddingId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.InvitationToken == invitationToken && x.ArchivedAt == null)
            .Select(x => (Guid?)x.WeddingId).SingleOrDefaultAsync(ct);
        return weddingId is { } id && (await LimitsAsync(id, ct)).BrandingBadge;
    }

    public async Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct)
    {
        var weddingId = await db.Weddings.AsNoTracking().Where(x => x.Slug.ToLower() == slug.ToLower()).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (weddingId is not { } id) return null;
        return PlanRules.PublicLinkOpen((await Current(id, ct)).Limits, await WeddingAt(id, ct), clock.GetUtcNow());
    }

    private async Task<(string Code, string Name, decimal Price, bool Legacy, PlanLimits Limits)> Current(Guid weddingId, CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct))
            throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        var plan = await (from s in db.Set<Subscription>().AsNoTracking()
                          join p in db.Set<Plan>().AsNoTracking() on s.PlanId equals p.Id
                          where s.WeddingId == weddingId && s.Status == Subscription.Active
                          select new { p.Code, p.Name, p.Price, p.LimitsJson }).SingleOrDefaultAsync(ct);
        if (plan is not null) return (plan.Code, plan.Name, plan.Price, false, PlanLimits.Parse(plan.LimitsJson));
        if (await db.Set<Subscription>().AnyAsync(x => x.WeddingId == weddingId, ct))
        {
            // Had a plan that is no longer active (cancelled/suspended): back to FREE, never back to legacy.
            var free = await db.Set<Plan>().AsNoTracking().SingleAsync(x => x.Code == Plan.Free, ct);
            return (free.Code, free.Name, free.Price, false, PlanLimits.Parse(free.LimitsJson));
        }
        return (Plan.Premium, LegacyName, decimal.MaxValue, true, PlanLimits.Unlimited);
    }

    private async Task<int> Used(Guid weddingId, PlanQuota quota, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return quota switch
        {
            // Pure count of active guests belonging to active invitations across the wedding (no check-in flag exclusion).
            PlanQuota.GuestPlaces => await (
                from person in db.Set<Guest>().IgnoreQueryFilters()
                join inv in db.Set<ReceptionInvitation>().IgnoreQueryFilters() on person.ReceptionInvitationId equals inv.Id
                where inv.WeddingId == weddingId && inv.ArchivedAt == null && person.ArchivedAt == null
                select person.Id).CountAsync(ct),
            PlanQuota.MediaImages => await MediaCount(weddingId, ct),
            // Every queued delivery counts, also failed ones: the provider may already have been paid for them.
            PlanQuota.EmailInvites => await DeliveryUsage(weddingId, "EMAIL", ct),
            PlanQuota.SmsInvites => await DeliveryUsage(weddingId, "SMS", ct),
            // One manual "send reminders" action queues all its reminders with the same creation time.
            PlanQuota.ReminderRounds => await db.Set<RsvpReminder>().IgnoreQueryFilters().Where(x => x.WeddingId == weddingId && x.Kind == RsvpReminder.Manual)
                .Select(x => x.CreatedAt).Union(db.Set<InviteMe.Domain.Weddings.RetainedReminderRound>().Where(x => x.WeddingId == weddingId).Select(x => x.CreatedAt)).Distinct().CountAsync(ct),
            PlanQuota.CoHosts => await db.WeddingMembers.CountAsync(x => x.WeddingId == weddingId && x.Status == "ACTIVE" && x.MemberRole == "CO_HOST", ct)
                + await db.CoHostInvitations.CountAsync(x => x.WeddingId == weddingId && (x.Status == "PENDING" || x.Status == "SENT") && x.RevokedAt == null && x.ExpiresAt > now, ct),
            PlanQuota.SeatingTables => await db.Set<SeatingTable>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == weddingId, ct),
            // Each AI thank-you run (template batch or AI SMS suggestion) is recorded durably so deleting a draft does not reset quota.
            PlanQuota.AiThankYouRuns => await AiThankYouRunCount(weddingId, ct),
            // Every reception row counts until its deletion purges it; data without a reception (legacy scope) is not one.
            PlanQuota.Receptions => await db.Set<InviteMe.Domain.Weddings.WeddingReception>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == weddingId, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(quota))
        };
    }

    private async Task<int> AiThankYouRunCount(Guid weddingId, CancellationToken ct)
    {
        var recorded = await db.AuditLogs.AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Action == "AI_THANK_YOU_RUN")
            .Select(x => new { x.EntityId, x.Metadata })
            .ToListAsync(ct);
        var recordedTemplateIds = new HashSet<Guid>();
        foreach (var run in recorded)
        {
            if (run.EntityId is { } id) recordedTemplateIds.Add(id);
            if (string.IsNullOrWhiteSpace(run.Metadata)) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(run.Metadata);
                if (doc.RootElement.TryGetProperty("templateIds", out var ids) && ids.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var item in ids.EnumerateArray())
                        if (item.ValueKind == System.Text.Json.JsonValueKind.String && Guid.TryParse(item.GetString(), out var templateId))
                            recordedTemplateIds.Add(templateId);
            }
            catch (System.Text.Json.JsonException) { }
        }
        // Keep counting legacy template batches that existed before AI_THANK_YOU_RUN recording.
        var templates = await db.Set<ThankYouTemplate>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.Id, x.CreatedAt })
            .ToListAsync(ct);
        var legacyBatches = templates.GroupBy(x => x.CreatedAt)
            .Count(group => !group.Any(t => recordedTemplateIds.Contains(t.Id)));
        return recorded.Count + legacyBatches;
    }

    private Task<int> DeliveryUsage(Guid weddingId, string channel, CancellationToken ct) =>
        db.InvitationSendJobs.IgnoreQueryFilters().Where(x => x.WeddingId == weddingId && x.Channel == channel).Select(x => x.Id)
            .Union(db.Set<InviteMe.Domain.Weddings.InvitationDeliveryConsumption>().Where(x => x.WeddingId == weddingId && x.Channel == channel).Select(x => x.JobId)).CountAsync(ct);

    private async Task<DateTimeOffset?> WeddingAt(Guid weddingId, CancellationToken ct)
    {
        var lastReception = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
            .MaxAsync(x => x.EndsAt ?? x.StartsAt, ct);
        var settings = await db.WeddingSettings.AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.MainEventAt, x.WebsiteStatus })
            .SingleOrDefaultAsync(ct);
        var eventAnchor = lastReception is { } reception && settings?.MainEventAt is { } main
            ? (reception >= main ? reception : main)
            : lastReception ?? settings?.MainEventAt;
        if (eventAnchor is not null) return eventAnchor;

        // Cách A: when neither receptions nor MainEventAt carry a date, anchor to first website publication
        // (never resets on unpublish/republish); stay null while still an unpublished DRAFT.
        var firstPublished = await db.AuditLogs.AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.EntityType == "wedding_website" && x.Action == "WEBSITE_PUBLISHED")
            .MinAsync(x => (DateTimeOffset?)x.CreatedAt, ct);
        if (firstPublished is not null) return firstPublished;
        if (settings?.WebsiteStatus is InviteMe.Domain.Weddings.WebsitePublicationStatus.PUBLISHED
            or InviteMe.Domain.Weddings.WebsitePublicationStatus.UNPUBLISHED)
            return await db.Weddings.AsNoTracking()
                .Where(x => x.Id == weddingId)
                .Select(x => (DateTimeOffset?)x.CreatedAt)
                .SingleOrDefaultAsync(ct);
        return null;
    }

    private async Task<int> MediaCount(Guid weddingId, CancellationToken ct)
    {
        var json = await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => x.MediaCatalogJson).SingleOrDefaultAsync(ct);
        try { return System.Text.Json.JsonSerializer.Deserialize<List<WeddingMediaItem>>(json ?? "[]")?.Count ?? 0; }
        catch (System.Text.Json.JsonException) { return 0; }
    }

    private sealed record WeddingMediaItem(Guid Id, string Url, string StorageKey, string MediaType, DateTimeOffset CreatedAt);
}
