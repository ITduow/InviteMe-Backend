using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class AnnouncementTemplateStore(InviteMeDbContext db, TimeProvider clock) : IAnnouncementTemplateStore
{
    public async Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct)
    {
        var usageCounts = await db.WeddingAnnouncements.AsNoTracking()
            .GroupBy(x => x.TemplateKey)
            .Select(g => new { Key = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var rows = await db.AnnouncementTemplates.AsNoTracking()
            .OrderBy(x => x.SortOrder).ThenBy(x => x.CreatedAt)
            .ToListAsync(ct);

        return rows.Select(row => ToAdminDto(row, usageCounts.GetValueOrDefault(row.Key))).ToArray();
    }

    public async Task<AdminAnnouncementTemplateDto?> GetAdminAsync(Guid id, CancellationToken ct)
    {
        var row = await db.AnnouncementTemplates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return null;
        var usage = await db.WeddingAnnouncements.AsNoTracking().CountAsync(x => x.TemplateKey == row.Key, ct);
        return ToAdminDto(row, usage);
    }

    public async Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct)
    {
        var rows = await db.AnnouncementTemplates.AsNoTracking()
            .Where(x => x.Status == AnnouncementTemplateStatus.PUBLISHED)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.CreatedAt)
            .ToListAsync(ct);

        return rows.Select(row => new AnnouncementTemplateDto(
            row.Key, row.Name, row.Tagline, row.Badge, row.SortOrder,
            AnnouncementTemplateRules.ParseConfig(row.ConfigJson))).ToArray();
    }

    public async Task<AnnouncementTemplateDto?> GetByKeyAsync(string key, CancellationToken ct)
    {
        var normalized = (key ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0) return null;
        var row = await db.AnnouncementTemplates.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Key == normalized, ct);
        if (row is null) return null;
        return new AnnouncementTemplateDto(
            row.Key, row.Name, row.Tagline, row.Badge, row.SortOrder,
            AnnouncementTemplateRules.ParseConfig(row.ConfigJson));
    }

    public async Task<bool> IsSelectableForWeddingAsync(string key, string? currentWeddingTemplateKey, CancellationToken ct)
    {
        if (string.Equals(key, currentWeddingTemplateKey, StringComparison.Ordinal))
            return await db.AnnouncementTemplates.AsNoTracking().AnyAsync(x => x.Key == key, ct)
                || AnnouncementRules.AllowedTemplates.Contains(key);

        var existsPublished = await db.AnnouncementTemplates.AsNoTracking()
            .AnyAsync(x => x.Key == key && x.Status == AnnouncementTemplateStatus.PUBLISHED, ct);
        if (existsPublished) return true;

        var tableHasRows = await db.AnnouncementTemplates.AsNoTracking().AnyAsync(ct);
        return !tableHasRows && AnnouncementRules.AllowedTemplates.Contains(key);
    }

    public async Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct)
    {
        if (await db.AnnouncementTemplates.AsNoTracking().AnyAsync(x => x.Key == input.Key, ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_TEMPLATE_KEY_EXISTS",
                $"Mã mẫu '{input.Key}' đã tồn tại.");

        var entity = AnnouncementTemplate.Create(
            Guid.NewGuid(), input.Key, input.Name, input.Tagline, input.Badge,
            input.SortOrder, AnnouncementTemplateRules.SerializeConfig(input.Config), clock.GetUtcNow());

        db.AnnouncementTemplates.Add(entity);
        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "announcement_templates", entity.Id,
            "ADMIN_ANNOUNCEMENT_TEMPLATE_CREATED",
            JsonSerializer.Serialize(new { entity.Key, entity.Name })));
        await db.SaveChangesAsync(ct);
        return ToAdminDto(entity, 0);
    }

    public async Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct)
    {
        var entity = await db.AnnouncementTemplates.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Missing();
        if (entity.Version != input.ExpectedVersion)
            throw Conflict();

        entity.Update(input.Name, input.Tagline, input.Badge, input.SortOrder,
            AnnouncementTemplateRules.SerializeConfig(input.Config), clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "announcement_templates", entity.Id,
            "ADMIN_ANNOUNCEMENT_TEMPLATE_UPDATED",
            JsonSerializer.Serialize(new { entity.Key, entity.Version })));
        await db.SaveChangesAsync(ct);
        var usage = await db.WeddingAnnouncements.AsNoTracking().CountAsync(x => x.TemplateKey == entity.Key, ct);
        return ToAdminDto(entity, usage);
    }

    public async Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct)
    {
        var entity = await db.AnnouncementTemplates.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Missing();
        if (entity.Version != expectedVersion) throw Conflict();
        if (entity.Status == AnnouncementTemplateStatus.ARCHIVED)
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_TEMPLATE_ARCHIVED",
                "Hãy khôi phục mẫu trước khi xuất bản.");

        entity.Publish(clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "announcement_templates", entity.Id,
            "ADMIN_ANNOUNCEMENT_TEMPLATE_PUBLISHED",
            JsonSerializer.Serialize(new { entity.Key, entity.Version })));
        await db.SaveChangesAsync(ct);
        var usage = await db.WeddingAnnouncements.AsNoTracking().CountAsync(x => x.TemplateKey == entity.Key, ct);
        return ToAdminDto(entity, usage);
    }

    public async Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct)
    {
        var entity = await db.AnnouncementTemplates.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Missing();
        if (entity.Version != expectedVersion) throw Conflict();
        if (archive) entity.Archive(clock.GetUtcNow());
        else
        {
            if (entity.Status != AnnouncementTemplateStatus.ARCHIVED)
                throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_TEMPLATE_NOT_ARCHIVED",
                    "Mẫu hiện không ở trạng thái lưu trữ.");
            entity.Unarchive(clock.GetUtcNow());
        }

        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "announcement_templates", entity.Id,
            archive ? "ADMIN_ANNOUNCEMENT_TEMPLATE_ARCHIVED" : "ADMIN_ANNOUNCEMENT_TEMPLATE_UNARCHIVED",
            JsonSerializer.Serialize(new { entity.Key, entity.Version })));
        await db.SaveChangesAsync(ct);
        var usage = await db.WeddingAnnouncements.AsNoTracking().CountAsync(x => x.TemplateKey == entity.Key, ct);
        return ToAdminDto(entity, usage);
    }

    public async Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct)
    {
        var entity = await db.AnnouncementTemplates.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Missing();
        if (entity.Version != expectedVersion) throw Conflict();
        var usage = await db.WeddingAnnouncements.AsNoTracking().CountAsync(x => x.TemplateKey == entity.Key, ct);
        if (usage > 0)
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_TEMPLATE_IN_USE",
                $"Mẫu đang được {usage} đám cưới sử dụng. Hãy lưu trữ (Archive) thay vì xóa.");

        db.AnnouncementTemplates.Remove(entity);
        db.AuditLogs.Add(AuditLog.ForPlatform(actorId, "announcement_templates", entity.Id,
            "ADMIN_ANNOUNCEMENT_TEMPLATE_DELETED",
            JsonSerializer.Serialize(new { entity.Key })));
        await db.SaveChangesAsync(ct);
    }

    private static AdminAnnouncementTemplateDto ToAdminDto(AnnouncementTemplate row, int usageCount) =>
        new(row.Id, row.Key, row.Name, row.Tagline, row.Badge, row.Status.ToString(), row.SortOrder,
            AnnouncementTemplateRules.ParseConfig(row.ConfigJson), row.Version, usageCount, row.CreatedAt, row.UpdatedAt);

    private static ApplicationProblemException Missing() =>
        new(ProblemKind.NotFound, "ANNOUNCEMENT_TEMPLATE_NOT_FOUND", "Không tìm thấy mẫu thông báo hỷ.");

    private static ApplicationProblemException Conflict() =>
        new(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Mẫu đã thay đổi ở nơi khác. Vui lòng tải lại trước khi lưu.");
}
