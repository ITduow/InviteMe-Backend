using System.Globalization;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class WeddingAnnouncementStore(InviteMeDbContext db, TimeProvider clock) : IWeddingAnnouncementStore
{
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");

    public Task<StoredAnnouncement?> GetAsync(Guid weddingId, CancellationToken ct) =>
        ReadAsync(db.Weddings.AsNoTracking().Where(w => w.Id == weddingId), ct);

    public Task<StoredAnnouncement?> GetBySlugAsync(string slug, CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return ReadAsync(db.Weddings.AsNoTracking().Where(w => w.Slug.ToLower() == normalized), ct);
    }

    public async Task<StoredAnnouncement> SaveDraftAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string templateKey, string draftJson, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWeddingAsync(weddingId, ct);
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Đám cưới đã đóng, không thể chỉnh sửa.");

        var row = await db.WeddingAnnouncements.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        var currentVersion = row?.Version ?? 0;
        if (currentVersion != expectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT",
                "Thông báo hỷ đã thay đổi ở nơi khác. Vui lòng tải lại trước khi lưu.");

        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = WeddingAnnouncement.Create(weddingId, templateKey, draftJson, now);
            db.WeddingAnnouncements.Add(row);
        }
        else
        {
            row.SaveDraft(templateKey, draftJson, now);
        }

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_announcements", weddingId,
            "WEDDING_ANNOUNCEMENT_SAVED", actorId,
            metadata: JsonSerializer.Serialize(new { row.Version, row.TemplateKey })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    public async Task<StoredAnnouncement> PublishAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string templateKey, string draftJson, string snapshotJson, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWeddingAsync(weddingId, ct);
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Đám cưới đã đóng, không thể xuất bản.");

        var row = await db.WeddingAnnouncements.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        var currentVersion = row?.Version ?? 0;
        if (currentVersion != expectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT",
                "Thông báo hỷ đã thay đổi ở nơi khác. Vui lòng tải lại trước khi xuất bản.");
        if (row is { IsAdminLocked: true })
        {
            var reasonDetail = string.IsNullOrWhiteSpace(row.AdminLockReason) ? "" : $": {row.AdminLockReason}";
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ANNOUNCEMENT_ADMIN_LOCKED",
                $"Trang thông báo hỷ đang bị quản trị viên tạm khóa{reasonDetail}. Vui lòng chỉnh sửa nội dung và liên hệ hỗ trợ để được mở khóa.");
        }

        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = WeddingAnnouncement.Create(weddingId, templateKey, draftJson, now);
            db.WeddingAnnouncements.Add(row);
        }
        else
        {
            row.SaveDraft(templateKey, draftJson, now);
        }
        row.Publish(snapshotJson, now);

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_announcements", weddingId,
            "WEDDING_ANNOUNCEMENT_PUBLISHED", actorId,
            metadata: JsonSerializer.Serialize(new { row.Version, row.TemplateKey })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    public async Task<StoredAnnouncement> UnpublishAsync(Guid weddingId, Guid actorId, int expectedVersion, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWeddingAsync(weddingId, ct);
        var row = await db.WeddingAnnouncements.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "ANNOUNCEMENT_NOT_FOUND", "Thông báo hỷ chưa được tạo.");
        if (row.Version != expectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT",
                "Thông báo hỷ đã thay đổi ở nơi khác. Vui lòng tải lại trước khi ẩn.");
        if (row.Status != AnnouncementPublicationStatus.PUBLISHED)
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_NOT_PUBLISHED",
                "Thông báo hỷ hiện chưa được xuất bản.");

        row.Unpublish(clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_announcements", weddingId,
            "WEDDING_ANNOUNCEMENT_UNPUBLISHED", actorId,
            metadata: JsonSerializer.Serialize(new { row.Version })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    public async Task<StoredAnnouncement> ForceUnpublishByAdminAsync(Guid weddingId, Guid adminId, string reason, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWeddingAsync(weddingId, ct);
        var row = await db.WeddingAnnouncements.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "ANNOUNCEMENT_NOT_FOUND", "Đám cưới này chưa tạo thông báo hỷ.");
        if (row.Status != AnnouncementPublicationStatus.PUBLISHED)
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_NOT_PUBLISHED",
                "Thông báo hỷ hiện không ở trạng thái công khai.");

        row.ForceUnpublishByAdmin(adminId, reason, clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_announcements", weddingId,
            "WEDDING_ANNOUNCEMENT_ADMIN_UNPUBLISHED", adminId,
            metadata: JsonSerializer.Serialize(new { row.Version, reason })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    public async Task<StoredAnnouncement> UnlockByAdminAsync(Guid weddingId, Guid adminId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWeddingAsync(weddingId, ct);
        var row = await db.WeddingAnnouncements.SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "ANNOUNCEMENT_NOT_FOUND", "Đám cưới này chưa tạo thông báo hỷ.");
        if (!row.IsAdminLocked)
            throw new ApplicationProblemException(ProblemKind.Conflict, "ANNOUNCEMENT_NOT_LOCKED",
                "Thông báo hỷ hiện không bị khóa kiểm duyệt.");

        row.UnlockByAdmin(clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_announcements", weddingId,
            "WEDDING_ANNOUNCEMENT_ADMIN_UNLOCKED", adminId,
            metadata: JsonSerializer.Serialize(new { row.Version })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    private async Task<Wedding> LockWeddingAsync(Guid weddingId, CancellationToken ct) =>
        await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct)
        ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Không tìm thấy đám cưới.");

    private async Task<StoredAnnouncement?> ReadAsync(IQueryable<Wedding> weddingQuery, CancellationToken ct)
    {
        var wedding = await weddingQuery
            .Select(w => new { w.Id, w.Slug, w.Title, w.CoverImageUrl })
            .SingleOrDefaultAsync(ct);
        if (wedding is null) return null;

        var settings = await db.WeddingSettings.AsNoTracking()
            .Where(s => s.WeddingId == wedding.Id)
            .Select(s => new { s.MainEventAt, s.Timezone, s.WebsiteStatus, s.SettingsJson })
            .SingleOrDefaultAsync(ct);

        DateTimeOffset? dateSource = settings?.MainEventAt;
        if (dateSource is null)
        {
            dateSource = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == wedding.Id && r.Status == WeddingReceptionStatus.ACTIVE && r.StartsAt != null)
                .OrderBy(r => r.StartsAt)
                .Select(r => r.StartsAt)
                .FirstOrDefaultAsync(ct);
        }

        var row = await db.WeddingAnnouncements.AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == wedding.Id, ct);

        var coupleNames = ExtractCoupleNames(settings?.SettingsJson, wedding.Title);
        var defaultDateText = FormatCeremonyDate(dateSource, settings?.Timezone ?? "Asia/Ho_Chi_Minh");

        return new StoredAnnouncement(
            wedding.Id,
            wedding.Slug,
            wedding.Title,
            coupleNames,
            wedding.CoverImageUrl,
            defaultDateText,
            settings?.WebsiteStatus == WebsitePublicationStatus.PUBLISHED,
            row?.Status ?? AnnouncementPublicationStatus.DRAFT,
            row?.TemplateKey ?? "classic-red",
            row?.DraftJson,
            row?.PublishedSnapshotJson,
            row?.Version ?? 0,
            row?.PublishedAt,
            row?.UpdatedAt,
            row?.IsAdminLocked ?? false,
            row?.AdminLockReason,
            row?.AdminLockedAt);
    }

    private static string ExtractCoupleNames(string? settingsJson, string fallbackTitle)
    {
        if (!string.IsNullOrWhiteSpace(settingsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(settingsJson);
                var root = doc.RootElement;
                var groom = root.TryGetProperty("groomName", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString()?.Trim() : null;
                var bride = root.TryGetProperty("brideName", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(groom) && !string.IsNullOrWhiteSpace(bride)) return $"{groom} & {bride}";
                if (root.TryGetProperty("coupleNames", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                    return c.GetString()!.Trim();
            }
            catch (JsonException) { }
        }
        return fallbackTitle;
    }

    private static string? FormatCeremonyDate(DateTimeOffset? date, string timeZoneId)
    {
        if (date is null) return null;
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            var local = TimeZoneInfo.ConvertTime(date.Value, tz);
            return local.ToString("dddd, dd 'tháng' MM 'năm' yyyy", ViCulture);
        }
        catch (TimeZoneNotFoundException)
        {
            return date.Value.ToOffset(TimeSpan.FromHours(7)).ToString("dddd, dd 'tháng' MM 'năm' yyyy", ViCulture);
        }
    }
}
