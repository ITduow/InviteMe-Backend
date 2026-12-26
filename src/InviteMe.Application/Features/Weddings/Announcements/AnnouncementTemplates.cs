using System.Text.Json;
using System.Text.RegularExpressions;
using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Announcements;

public sealed record AnnouncementTemplateConfig(
    string BgCanvas,
    string BgCanvasEnd,
    string SurfaceCanvas,
    string BorderCanvas,
    string AccentCanvas,
    string InkCanvas,
    string MutedInkCanvas,
    string EnvelopeBodyBg,
    string EnvelopeFlapBg,
    string ParticleColor,
    string OrnamentStyle = "botanical",
    string DefaultFontPreset = "script",
    string DefaultPhotoFrame = "rounded",
    bool IsDark = false);

public sealed record AnnouncementTemplateDto(
    string Key,
    string Name,
    string Tagline,
    string Badge,
    int SortOrder,
    AnnouncementTemplateConfig Config);

public sealed record AdminAnnouncementTemplateDto(
    Guid Id,
    string Key,
    string Name,
    string Tagline,
    string Badge,
    string Status,
    int SortOrder,
    AnnouncementTemplateConfig Config,
    int Version,
    int UsageCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateAnnouncementTemplateInput(
    string Key,
    string Name,
    string Tagline,
    string Badge,
    int SortOrder,
    AnnouncementTemplateConfig Config);

public sealed record UpdateAnnouncementTemplateInput(
    string Name,
    string Tagline,
    string Badge,
    int SortOrder,
    AnnouncementTemplateConfig Config,
    int ExpectedVersion);

public sealed record AnnouncementTemplateVersionInput(int ExpectedVersion);
public sealed record AdminForceUnpublishAnnouncementInput(string Reason);

public interface IAnnouncementTemplateStore
{
    Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct);
    Task<AdminAnnouncementTemplateDto?> GetAdminAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct);
    Task<AnnouncementTemplateDto?> GetByKeyAsync(string key, CancellationToken ct) => Task.FromResult<AnnouncementTemplateDto?>(null);
    Task<bool> IsSelectableForWeddingAsync(string key, string? currentWeddingTemplateKey, CancellationToken ct);
    Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct);
    Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct);
    Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct);
    Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct);
}

public static class AnnouncementTemplateRules
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly IReadOnlySet<string> AllowedOrnaments = new HashSet<string>(StringComparer.Ordinal)
    {
        "palace", "botanical", "sage", "starlight", "editorial", "cinematic"
    };

    private static readonly Regex KeyPattern = new("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex HexPattern = new("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);

    public static string NormalizeKey(string? key)
    {
        var normalized = (key ?? "").Trim().ToLowerInvariant();
        if (normalized.Length is < 2 or > 60 || !KeyPattern.IsMatch(normalized))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_KEY_INVALID",
                "Mã mẫu phải dài 2–60 ký tự gồm chữ thường không dấu, số và dấu gạch ngang.");
        return normalized;
    }

    public static (string Name, string Tagline, string Badge, int SortOrder, AnnouncementTemplateConfig Config) ValidatePayload(
        string? name, string? tagline, string? badge, int sortOrder, AnnouncementTemplateConfig? config)
    {
        var n = (name ?? "").Trim();
        if (n.Length is < 2 or > 100 || n.Contains('<') || n.Contains('>'))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_NAME_INVALID", "Tên mẫu phải dài từ 2 đến 100 ký tự.");

        var t = (tagline ?? "").Trim();
        if (t.Length is < 2 or > 200 || t.Contains('<') || t.Contains('>'))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_TAGLINE_INVALID", "Mô tả ngắn phải dài từ 2 đến 200 ký tự.");

        var b = (badge ?? "").Trim();
        if (b.Length > 40 || b.Contains('<') || b.Contains('>'))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_BADGE_INVALID", "Nhãn hiển thị tối đa 40 ký tự.");

        if (sortOrder is < 0 or > 9999)
            throw Invalid("ANNOUNCEMENT_TEMPLATE_ORDER_INVALID", "Thứ tự hiển thị phải từ 0 đến 9999.");

        if (config is null)
            throw Invalid("ANNOUNCEMENT_TEMPLATE_CONFIG_REQUIRED", "Cấu hình giao diện mẫu không được để trống.");

        var normalizedConfig = new AnnouncementTemplateConfig(
            RequireHex(config.BgCanvas, "bgCanvas"),
            RequireHex(config.BgCanvasEnd, "bgCanvasEnd"),
            RequireHex(config.SurfaceCanvas, "surfaceCanvas"),
            RequireHex(config.BorderCanvas, "borderCanvas"),
            RequireHex(config.AccentCanvas, "accentCanvas"),
            RequireHex(config.InkCanvas, "inkCanvas"),
            RequireHex(config.MutedInkCanvas, "mutedInkCanvas"),
            RequireHex(config.EnvelopeBodyBg, "envelopeBodyBg"),
            RequireHex(config.EnvelopeFlapBg, "envelopeFlapBg"),
            RequireHex(config.ParticleColor, "particleColor"),
            RequireOrnament(config.OrnamentStyle),
            RequireDefaultFont(config.DefaultFontPreset),
            RequireDefaultFrame(config.DefaultPhotoFrame),
            config.IsDark);

        return (n, t, b, sortOrder, normalizedConfig);
    }

    public static string SerializeConfig(AnnouncementTemplateConfig config) => JsonSerializer.Serialize(config, Json);

    public static AnnouncementTemplateConfig ParseConfig(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AnnouncementTemplateConfig>(json, Json);
                if (parsed is not null) return parsed;
            }
            catch (JsonException) { }
        }
        return new("#6A111D", "#420912", "#FFF9F0", "#D4A359", "#A91D29", "#3A191D", "#7E595C", "#7D1623", "#62101B", "#EBC882", "palace", "classic", "arch", false);
    }

    private static string RequireHex(string? value, string field)
    {
        var trimmed = (value ?? "").Trim();
        if (!HexPattern.IsMatch(trimmed))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_COLOR_INVALID", $"Màu {field} phải có định dạng #RRGGBB.");
        return trimmed.ToUpperInvariant();
    }

    private static string RequireOrnament(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        if (!AllowedOrnaments.Contains(normalized))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_ORNAMENT_INVALID", "Kiểu họa tiết không hợp lệ.");
        return normalized;
    }

    private static string RequireDefaultFont(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        if (normalized is not ("script" or "classic" or "modern"))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_FONT_INVALID", "Font mặc định phải là script, classic hoặc modern.");
        return normalized;
    }

    private static string RequireDefaultFrame(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        if (normalized is not ("arch" or "rounded" or "polaroid" or "cinematic"))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_FRAME_INVALID", "Khung ảnh mặc định phải là arch, rounded, polaroid hoặc cinematic.");
        return normalized;
    }

    private static ApplicationProblemException Invalid(string code, string message) =>
        new(ProblemKind.BadRequest, code, message);
}

public sealed class AnnouncementTemplateHandler(IAnnouncementTemplateStore store)
{
    public Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct) =>
        store.ListAdminAsync(ct);

    public async Task<AdminAnnouncementTemplateDto> GetAdminAsync(Guid id, CancellationToken ct) =>
        await store.GetAdminAsync(id, ct) ?? throw Missing();

    public Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct) =>
        store.ListPublicAsync(ct);

    public Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct)
    {
        var key = AnnouncementTemplateRules.NormalizeKey(input.Key);
        var (name, tagline, badge, sortOrder, config) = AnnouncementTemplateRules.ValidatePayload(
            input.Name, input.Tagline, input.Badge, input.SortOrder, input.Config);
        return store.CreateAsync(new(key, name, tagline, badge, sortOrder, config), actorId, ct);
    }

    public Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct)
    {
        if (input.ExpectedVersion < 1)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_VERSION", "ExpectedVersion must be positive.");
        var (name, tagline, badge, sortOrder, config) = AnnouncementTemplateRules.ValidatePayload(
            input.Name, input.Tagline, input.Badge, input.SortOrder, input.Config);
        return store.UpdateAsync(id, new(name, tagline, badge, sortOrder, config, input.ExpectedVersion), actorId, ct);
    }

    public Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) =>
        store.PublishAsync(id, expectedVersion, actorId, ct);

    public Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct) =>
        store.ArchiveAsync(id, expectedVersion, archive, actorId, ct);

    public Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) =>
        store.DeleteAsync(id, expectedVersion, actorId, ct);

    private static ApplicationProblemException Missing() =>
        new(ProblemKind.NotFound, "ANNOUNCEMENT_TEMPLATE_NOT_FOUND", "Không tìm thấy mẫu thông báo hỷ.");
}
