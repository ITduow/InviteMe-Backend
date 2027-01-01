using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Ports.AI;
using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

// Thank-you recipients are reception invitations; personal identities live in Guest.
public sealed class ThankYouGuestReader(InviteMeDbContext db) : IThankYouGuestReader
{
    public async Task<string?> NameAsync(Guid weddingId, Guid weddingGuestId, CancellationToken ct) =>
        (await db.Set<ReceptionInvitation>().Include(x => x.Members).IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == weddingGuestId && x.WeddingId == weddingId, ct))?.RecipientName;

    public async Task<ThankYouGuestPreview?> PreviewAsync(Guid weddingId, Guid weddingGuestId, Guid? receptionId, CancellationToken ct)
    {
        if (receptionId.HasValue && !await db.Set<WeddingReception>().AnyAsync(x => x.WeddingId == weddingId &&
                x.Id == receptionId && (x.Status == WeddingReceptionStatus.ACTIVE || x.Status == WeddingReceptionStatus.FINALIZED), ct)) return null;
        var query = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == weddingGuestId && x.WeddingId == weddingId && x.ArchivedAt == null);
        if (receptionId.HasValue) query = query.Where(x => EF.Property<Guid?>(x, "ReceptionId") == receptionId);
        var guest = await query
            .Select(x => new { x.Id, x.ThankYouIdentityId }).SingleOrDefaultAsync(ct);
        if (guest is null) return null;
        var siblingIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && (x.Id == guest.Id || (guest.ThankYouIdentityId.HasValue && x.ThankYouIdentityId == guest.ThankYouIdentityId)))
            .Select(x => x.Id)
            .ToArrayAsync(ct);
        var paid = await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ReceptionInvitationId != null && siblingIds.Contains(x.ReceptionInvitationId.Value) && x.Status == Gift.Paid)
            .SumAsync(x => (long?)(x.AmountReceived ?? 0), ct);
        var voices = await ThankYouVoicePersistence.LoadAsync(db, weddingId, [weddingGuestId], ct);
        return new ThankYouGuestPreview(voices[weddingGuestId], paid is > 0 ? paid : null);
    }

    public async Task<ThankYouAudienceSummary?> AudienceAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, Guid? receptionId, CancellationToken ct)
    {
        if (receptionId.HasValue && !await db.Set<WeddingReception>().AnyAsync(x => x.WeddingId == weddingId &&
                x.Id == receptionId && (x.Status == WeddingReceptionStatus.ACTIVE || x.Status == WeddingReceptionStatus.FINALIZED), ct)) return null;
        var query = db.Set<ReceptionInvitation>().Include(x => x.Members).IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && guestIds.Contains(x.Id));
        if (receptionId.HasValue) query = query.Where(x => EF.Property<Guid?>(x, "ReceptionId") == receptionId);
        var guestRows = await query.ToListAsync(ct);
        var guests = guestRows.Select(x => new { x.Id, Group = (GuestGroupKind?)InvitationProfile.SharedGroup(x.Members), x.Side }).ToList();
        if (guests.Count != guestIds.Count) return null;
        var rsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && guestIds.Contains(x.ReceptionInvitationId))
            .ToDictionaryAsync(x => x.ReceptionInvitationId, x => x.Status, ct);
        var wishes = await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ReceptionInvitationId != null && guestIds.Contains(x.ReceptionInvitationId.Value) && x.MessagePublic && x.Message != null && x.Message != "")
            .Select(x => x.ReceptionInvitationId!.Value).Distinct().CountAsync(ct);
        var attendance = guests.GroupBy(x => rsvps.GetValueOrDefault(x.Id) ?? "PENDING")
            .ToDictionary(x => x.Key, x => x.Count());
        var groups = guests.GroupBy(x => x.Group?.Vietnamese() ?? x.Side)
            .ToDictionary(x => x.Key, x => x.Count());
        return new ThankYouAudienceSummary(guests.Count, wishes, attendance, groups);
    }
}

public sealed class ThankYouTemplateStore(InviteMeDbContext db, TimeProvider clock,
    InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IThankYouTemplateStore
{
    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound, "THANK_YOU_TEMPLATE_NOT_FOUND", "Template is unavailable in this wedding.");
    private static void Editable(Wedding? wedding, Guid actor)
    {
        if (wedding is null || wedding.OwnerUserId != actor)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage thank-you templates.");
        if (!wedding.CanEdit) throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding is closed.");
    }
    public async Task EnsureEditableAsync(Guid weddingId, Guid actor, CancellationToken ct) =>
        Editable(await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct), actor);
    private async Task LockWedding(Guid weddingId, Guid actor, CancellationToken ct) => Editable(
        await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct), actor);
    private void Audit(ThankYouTemplate template, Guid actor, string action) => db.AuditLogs.Add(AuditLog.ForEntity(
        template.WeddingId, "thank_you_templates", template.Id, action, actor, metadata: JsonSerializer.Serialize(new
        { version = template.Version, model = template.Model, usedFallback = template.UsedFallback, inputTokens = template.InputTokens, outputTokens = template.OutputTokens })));
    public async Task<ThankYouTemplate> CreateAsync(ThankYouTemplate template, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(template.WeddingId, template.CreatedBy, ct);
        await entitlements.RequireQuotaAsync(template.WeddingId, InviteMe.Application.Features.Billing.PlanQuota.AiThankYouRuns, 1, ct);
        db.Add(template); Audit(template, template.CreatedBy, "THANK_YOU_TEMPLATE_GENERATED");
        db.AuditLogs.Add(AuditLog.ForEntity(template.WeddingId, "ai_thank_you_runs", template.Id, "AI_THANK_YOU_RUN", template.CreatedBy,
            metadata: JsonSerializer.Serialize(new { kind = "TEMPLATE", templateIds = new[] { template.Id } })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return template;
    }
    public async Task<IReadOnlyList<ThankYouTemplate>> CreateManyAsync(IReadOnlyList<ThankYouTemplate> templates, CancellationToken ct)
    {
        if (templates.Count is < 1 or > 3 || templates.Any(x => x.WeddingId != templates[0].WeddingId || x.CreatedBy != templates[0].CreatedBy))
            throw new ArgumentException("A template option batch must contain 1–3 drafts from one wedding and owner.", nameof(templates));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(templates[0].WeddingId, templates[0].CreatedBy, ct);
        await entitlements.RequireQuotaAsync(templates[0].WeddingId, InviteMe.Application.Features.Billing.PlanQuota.AiThankYouRuns, 1, ct);
        db.AddRange(templates);
        foreach (var template in templates) Audit(template, template.CreatedBy, "THANK_YOU_TEMPLATE_GENERATED");
        db.AuditLogs.Add(AuditLog.ForEntity(templates[0].WeddingId, "ai_thank_you_runs", templates[0].Id, "AI_THANK_YOU_RUN", templates[0].CreatedBy,
            metadata: JsonSerializer.Serialize(new { kind = "TEMPLATE_OPTIONS", templateIds = templates.Select(t => t.Id).ToArray() })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return templates;
    }
    public async Task<ThankYouTemplate> CopyAsync(Guid weddingId, Guid id, Guid actor, string content, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(weddingId, actor, ct);
        var copy = (await GetAsync(weddingId, id, ct)).Copy(actor, content, clock.GetUtcNow());
        db.Add(copy); Audit(copy, actor, "THANK_YOU_TEMPLATE_COPIED");
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return copy;
    }
    public async Task<PagedResult<ThankYouTemplate>> ListAsync(Guid weddingId, PageRequest page, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var query = db.Set<ThankYouTemplate>().AsNoTracking().Where(x => x.WeddingId == weddingId);
        var count = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.UpdatedAt).ThenByDescending(x => x.Id)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize).ToListAsync(ct);
        await tx.CommitAsync(ct); return new(items, page.Page, page.PageSize, count);
    }
    public async Task<ThankYouTemplate> GetAsync(Guid weddingId, Guid id, CancellationToken ct) =>
        await db.Set<ThankYouTemplate>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == id, ct) ?? throw Missing();
    private async Task<ThankYouTemplate> Draft(Guid weddingId, Guid id, int version, CancellationToken ct)
    {
        var template = await db.Set<ThankYouTemplate>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == id, ct) ?? throw Missing();
        if (!template.IsDraft) throw new ApplicationProblemException(ProblemKind.Conflict, "THANK_YOU_TEMPLATE_LOCKED", "Only drafts can change. Generate a new draft for revised content.");
        if (template.Version != version) throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Template changed. Refresh and retry.");
        return template;
    }
    public async Task<ThankYouTemplate> EditAsync(Guid weddingId, Guid id, Guid actor, string content, bool includesGiftAmount, int version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(weddingId, actor, ct);
        var template = await Draft(weddingId, id, version, ct);
        template.Edit(content, clock.GetUtcNow(), includesGiftAmount); Audit(template, actor, "THANK_YOU_TEMPLATE_EDITED");
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return template;
    }
    public async Task<ThankYouTemplate> ApproveAsync(Guid weddingId, Guid id, Guid actor, int version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(weddingId, actor, ct);
        var template = await Draft(weddingId, id, version, ct);
        template.Approve(actor, clock.GetUtcNow()); Audit(template, actor, "THANK_YOU_TEMPLATE_APPROVED");
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return template;
    }
    public async Task DeleteAsync(Guid weddingId, Guid id, Guid actor, int version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(weddingId, actor, ct);
        var template = await Draft(weddingId, id, version, ct);
        Audit(template, actor, "THANK_YOU_TEMPLATE_DELETED"); db.Remove(template);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
