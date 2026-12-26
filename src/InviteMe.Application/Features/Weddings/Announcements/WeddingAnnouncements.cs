using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Announcements;

public sealed record AnnouncementContent(
    string Headline,
    string CoupleNames,
    string Message,
    string? CeremonyDateText = null,
    string? CoverImageUrl = null,
    IReadOnlyList<string>? GalleryImageUrls = null,
    bool ShowCeremonyDate = true,
    bool AllowWishes = true,
    bool ShowWebsiteLink = false,
    string FontPreset = "default",
    string PhotoFrame = "default",
    string? PhotoCaption = null,
    bool ShowFamilyInfo = false,
    string? GroomFamilyLabel = null,
    string? BrideFamilyLabel = null,
    bool AmbientEffect = true);

public sealed record AnnouncementDto(
    Guid WeddingId,
    string Slug,
    string PublicUrl,
    string QrSvg,
    string Status,
    string TemplateKey,
    AnnouncementContent Content,
    int Version,
    bool HasUnpublishedChanges,
    bool WebsitePublished,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? UpdatedAt,
    AnnouncementTemplateDto? Template = null,
    bool AdminLocked = false,
    string? AdminLockReason = null,
    DateTimeOffset? AdminLockedAt = null);

public sealed record PublicAnnouncementDto(
    string Slug,
    string WeddingTitle,
    string TemplateKey,
    AnnouncementContent Content,
    bool BrandingBadge,
    bool WebsitePublished,
    DateTimeOffset? PublishedAt,
    AnnouncementTemplateDto? Template = null);

public sealed record SaveAnnouncementInput(string TemplateKey, AnnouncementContent Content, int ExpectedVersion);
public sealed record AnnouncementVersionInput(int ExpectedVersion);
public sealed record GenerateAnnouncementCopyInput(string Tone = "WARM", string? AdditionalInstructions = null);
public sealed record GeneratedAnnouncementCopyDto(string Message, bool UsedFallback, string Model);

public sealed record StoredAnnouncement(
    Guid WeddingId,
    string Slug,
    string WeddingTitle,
    string CoupleNames,
    string? CoverImageUrl,
    string? DefaultCeremonyDateText,
    bool WebsitePublished,
    AnnouncementPublicationStatus Status,
    string TemplateKey,
    string? DraftJson,
    string? PublishedSnapshotJson,
    int Version,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? UpdatedAt,
    bool AdminLocked = false,
    string? AdminLockReason = null,
    DateTimeOffset? AdminLockedAt = null);

public interface IWeddingAnnouncementStore
{
    Task<StoredAnnouncement?> GetAsync(Guid weddingId, CancellationToken ct);
    Task<StoredAnnouncement?> GetBySlugAsync(string slug, CancellationToken ct);
    Task<StoredAnnouncement> SaveDraftAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string templateKey, string draftJson, CancellationToken ct);
    Task<StoredAnnouncement> PublishAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string templateKey, string draftJson, string snapshotJson, CancellationToken ct);
    Task<StoredAnnouncement> UnpublishAsync(Guid weddingId, Guid actorId, int expectedVersion, CancellationToken ct);
    Task<StoredAnnouncement> ForceUnpublishByAdminAsync(Guid weddingId, Guid adminId, string reason, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<StoredAnnouncement> UnlockByAdminAsync(Guid weddingId, Guid adminId, CancellationToken ct) =>
        throw new NotSupportedException();
}

public static class AnnouncementRules
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly IReadOnlySet<string> AllowedTemplates = new HashSet<string>(StringComparer.Ordinal)
    {
        "classic-red",
        "elegant-ivory",
        "minimal-editorial",
        "photo-story",
        "botanical-sage",
        "midnight-gold"
    };

    public static readonly IReadOnlySet<string> AllowedFontPresets = new HashSet<string>(StringComparer.Ordinal)
    {
        "default",
        "script",
        "classic",
        "modern"
    };

    public static readonly IReadOnlySet<string> AllowedPhotoFrames = new HashSet<string>(StringComparer.Ordinal)
    {
        "default",
        "arch",
        "rounded",
        "polaroid",
        "cinematic"
    };

    public static readonly IReadOnlySet<string> AllowedTones = new HashSet<string>(StringComparer.Ordinal)
    {
        "FORMAL",
        "WARM",
        "MODERN"
    };

    private static readonly Regex HtmlOrPlaceholderPattern = new(
        @"<[^>]+>|\{\{|\}\}|https?://|vietqr|chuyển khoản|số tài khoản|tiền mừng|phong bì|rsvp|xác nhận tham dự",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static AnnouncementContent DefaultContent(StoredAnnouncement source)
    {
        var couple = string.IsNullOrWhiteSpace(source.CoupleNames) ? source.WeddingTitle : source.CoupleNames;
        return new AnnouncementContent(
            Headline: "Trân trọng báo tin vui",
            CoupleNames: couple.Trim(),
            Message: FallbackMessage("WARM"),
            CeremonyDateText: source.DefaultCeremonyDateText,
            CoverImageUrl: source.CoverImageUrl,
            GalleryImageUrls: [],
            ShowCeremonyDate: !string.IsNullOrWhiteSpace(source.DefaultCeremonyDateText),
            AllowWishes: true,
            ShowWebsiteLink: false);
    }

    public static AnnouncementContent ParseOrDefault(string? json, StoredAnnouncement source)
    {
        if (string.IsNullOrWhiteSpace(json)) return DefaultContent(source);
        try
        {
            var parsed = JsonSerializer.Deserialize<AnnouncementContent>(json, Json);
            return parsed is null ? DefaultContent(source) : parsed with
            {
                GalleryImageUrls = parsed.GalleryImageUrls ?? [],
                FontPreset = AllowedFontPresets.Contains(parsed.FontPreset ?? "") ? parsed.FontPreset! : "default",
                PhotoFrame = AllowedPhotoFrames.Contains(parsed.PhotoFrame ?? "") ? parsed.PhotoFrame! : "default"
            };
        }
        catch (JsonException)
        {
            return DefaultContent(source);
        }
    }

    public static (string TemplateKey, AnnouncementContent Content) NormalizeAndValidate(string? templateKey, AnnouncementContent? content, bool allowCustomTemplateKey = false)
    {
        var normalizedTemplate = (templateKey ?? "").Trim().ToLowerInvariant();
        if (allowCustomTemplateKey)
        {
            if (normalizedTemplate.Length is < 2 or > 60)
                throw Invalid("ANNOUNCEMENT_TEMPLATE_INVALID", "Mẫu thông báo hỷ không hợp lệ.");
        }
        else if (!AllowedTemplates.Contains(normalizedTemplate))
            throw Invalid("ANNOUNCEMENT_TEMPLATE_INVALID", "Mẫu thông báo hỷ không hợp lệ.");
        if (content is null)
            throw Invalid("ANNOUNCEMENT_CONTENT_REQUIRED", "Nội dung thông báo hỷ không được để trống.");

        var headline = NormalizeSingleLine(content.Headline);
        if (headline.Length is < 2 or > 120)
            throw Invalid("ANNOUNCEMENT_HEADLINE_INVALID", "Tiêu đề báo hỷ phải dài từ 2 đến 120 ký tự.");

        var coupleNames = NormalizeSingleLine(content.CoupleNames);
        if (coupleNames.Length is < 2 or > 120)
            throw Invalid("ANNOUNCEMENT_COUPLE_INVALID", "Tên cô dâu chú rể phải dài từ 2 đến 120 ký tự.");

        var message = (content.Message ?? "").Trim();
        if (message.Length is < 10 or > 1200 || message.Contains('<') || message.Contains('>'))
            throw Invalid("ANNOUNCEMENT_MESSAGE_INVALID", "Lời báo hỷ phải là văn bản thuần từ 10 đến 1200 ký tự.");

        var ceremonyDate = string.IsNullOrWhiteSpace(content.CeremonyDateText)
            ? null
            : NormalizeSingleLine(content.CeremonyDateText);
        if (ceremonyDate is { Length: > 120 })
            throw Invalid("ANNOUNCEMENT_DATE_INVALID", "Thông tin ngày hỷ tối đa 120 ký tự.");

        var coverUrl = NormalizeImageUrl(content.CoverImageUrl);
        var gallery = (content.GalleryImageUrls ?? [])
            .Select(NormalizeImageUrl)
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (gallery.Length > 6)
            throw Invalid("ANNOUNCEMENT_GALLERY_LIMIT", "Thông báo hỷ hỗ trợ tối đa 6 ảnh kỷ niệm.");

        var fontPreset = string.IsNullOrWhiteSpace(content.FontPreset) ? "default" : content.FontPreset.Trim().ToLowerInvariant();
        if (!AllowedFontPresets.Contains(fontPreset))
            throw Invalid("ANNOUNCEMENT_FONT_INVALID", "Bộ font chữ không hợp lệ.");

        var photoFrame = string.IsNullOrWhiteSpace(content.PhotoFrame) ? "default" : content.PhotoFrame.Trim().ToLowerInvariant();
        if (!AllowedPhotoFrames.Contains(photoFrame))
            throw Invalid("ANNOUNCEMENT_FRAME_INVALID", "Kiểu khung ảnh không hợp lệ.");

        var photoCaption = string.IsNullOrWhiteSpace(content.PhotoCaption) ? null : NormalizeSingleLine(content.PhotoCaption);
        if (photoCaption is { Length: > 80 } || (photoCaption is not null && (photoCaption.Contains('<') || photoCaption.Contains('>'))))
            throw Invalid("ANNOUNCEMENT_CAPTION_INVALID", "Chú thích ảnh tối đa 80 ký tự và không chứa mã HTML.");

        var groomFamily = string.IsNullOrWhiteSpace(content.GroomFamilyLabel) ? null : NormalizeSingleLine(content.GroomFamilyLabel);
        if (groomFamily is { Length: > 120 } || (groomFamily is not null && (groomFamily.Contains('<') || groomFamily.Contains('>'))))
            throw Invalid("ANNOUNCEMENT_FAMILY_INVALID", "Thông tin nhà trai tối đa 120 ký tự.");

        var brideFamily = string.IsNullOrWhiteSpace(content.BrideFamilyLabel) ? null : NormalizeSingleLine(content.BrideFamilyLabel);
        if (brideFamily is { Length: > 120 } || (brideFamily is not null && (brideFamily.Contains('<') || brideFamily.Contains('>'))))
            throw Invalid("ANNOUNCEMENT_FAMILY_INVALID", "Thông tin nhà gái tối đa 120 ký tự.");

        var normalized = new AnnouncementContent(
            headline,
            coupleNames,
            message,
            ceremonyDate,
            coverUrl,
            gallery,
            content.ShowCeremonyDate,
            content.AllowWishes,
            content.ShowWebsiteLink,
            fontPreset,
            photoFrame,
            photoCaption,
            content.ShowFamilyInfo,
            groomFamily,
            brideFamily,
            content.AmbientEffect);
        return (normalizedTemplate, normalized);
    }

    public static string NormalizeTone(string? tone)
    {
        var normalized = (tone ?? "WARM").Trim().ToUpperInvariant();
        if (!AllowedTones.Contains(normalized))
            throw Invalid("ANNOUNCEMENT_TONE_INVALID", "Giọng điệu phải là FORMAL, WARM hoặc MODERN.");
        return normalized;
    }

    public static bool IsSafeAiCopy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        return trimmed.Length is >= 30 and <= 900 && !HtmlOrPlaceholderPattern.IsMatch(trimmed);
    }

    public static string FallbackMessage(string tone) => tone switch
    {
        "FORMAL" => "Trong niềm hân hoan của hai bên gia đình, chúng tôi trân trọng báo tin vui lễ thành hôn của chúng tôi. Dù khoảng cách địa lý hay điều kiện công việc chưa thể sum họp đông đủ, sự quan tâm và lời chúc phúc từ quý vị luôn là món quà tinh thần vô giá cho chặng đường mới của gia đình nhỏ.",
        "MODERN" => "Sau bao ngày đồng hành cùng nhau, tụi mình chính thức về chung một nhà! Xin gửi tấm thiệp báo hỷ nhỏ xinh này để chia sẻ niềm hạnh phúc với bạn. Chỉ cần một lời chúc thật vui từ bạn là tụi mình đã thấy ngày cưới trọn vẹn hơn rất nhiều rồi.",
        _ => "Trong niềm hạnh phúc trọn vẹn khi chính thức nên duyên vợ chồng, chúng mình xin gửi lời báo hỷ chân thành đến những người thân thương. Tuy chưa có dịp mời chung vui trực tiếp, nhưng những lời chúc phúc ấm áp từ bạn sẽ luôn là kỷ niệm đẹp nhất trong hành trình mới của chúng mình."
    };

    public static string Serialize(AnnouncementContent content) => JsonSerializer.Serialize(content, Json);

    public static bool SnapshotsEqual(string? publishedSnapshotJson, string templateKey, AnnouncementContent content)
    {
        if (string.IsNullOrWhiteSpace(publishedSnapshotJson)) return false;
        try
        {
            // PostgreSQL jsonb reorders object keys and inserts whitespace, so compare structurally instead of raw strings.
            var publishedNode = JsonNode.Parse(publishedSnapshotJson);
            var currentJson = JsonSerializer.Serialize(new { templateKey, content }, Json);
            var currentNode = JsonNode.Parse(currentJson);
            return JsonNode.DeepEquals(publishedNode, currentNode);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string NormalizeSingleLine(string? value) =>
        Regex.Replace((value ?? "").Trim(), @"[\r\n]+", " ");

    private static string? NormalizeImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        if (trimmed.Length > 2048)
            throw Invalid("ANNOUNCEMENT_IMAGE_INVALID", "Đường dẫn ảnh không hợp lệ.");
        if (trimmed.StartsWith("/", StringComparison.Ordinal) && !trimmed.StartsWith("//", StringComparison.Ordinal))
            return trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return trimmed;
        throw Invalid("ANNOUNCEMENT_IMAGE_INVALID", "Đường dẫn ảnh phải là HTTP(S) hoặc đường dẫn nội bộ hợp lệ.");
    }

    private static ApplicationProblemException Invalid(string code, string message) =>
        new(ProblemKind.BadRequest, code, message);
}

public sealed class WeddingAnnouncementHandler(
    IWeddingAnnouncementStore store,
    IWeddingAccessReader access,
    ICurrentUser current,
    IWeddingEntitlements plans,
    IStoryWishStore wishes,
    IAiTextGenerator ai,
    IQrCodeRenderer qr,
    InvitationMessagingLinks links,
    IAnnouncementTemplateStore? templateStore = null)
{
    public async Task<AnnouncementDto> GetAsync(Guid weddingId, CancellationToken ct)
    {
        await RequireReadAsync(weddingId, ct);
        var row = await store.GetAsync(weddingId, ct) ?? throw MissingWedding();
        return await ToDtoAsync(row, ct);
    }

    public async Task<AnnouncementDto> SaveAsync(Guid weddingId, SaveAnnouncementInput input, CancellationToken ct)
    {
        var actor = await RequireOwnerAsync(weddingId, ct);
        if (input.ExpectedVersion < 0)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_VERSION", "ExpectedVersion must be non-negative.");
        var existing = await store.GetAsync(weddingId, ct) ?? throw MissingWedding();
        var (templateKey, content) = await ValidateTemplateAndContentAsync(input.TemplateKey, input.Content, existing.TemplateKey, ct);
        var saved = await store.SaveDraftAsync(weddingId, actor, input.ExpectedVersion, templateKey,
            AnnouncementRules.Serialize(content), ct);
        return await ToDtoAsync(saved, ct);
    }

    public async Task<AnnouncementDto> PublishAsync(Guid weddingId, int expectedVersion, CancellationToken ct)
    {
        var actor = await RequireOwnerAsync(weddingId, ct);
        if (expectedVersion < 0)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_VERSION", "ExpectedVersion must be non-negative.");
        var currentRow = await store.GetAsync(weddingId, ct) ?? throw MissingWedding();
        if (currentRow.AdminLocked)
        {
            var reasonDetail = string.IsNullOrWhiteSpace(currentRow.AdminLockReason) ? "" : $": {currentRow.AdminLockReason}";
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ANNOUNCEMENT_ADMIN_LOCKED",
                $"Trang thông báo hỷ đang bị quản trị viên tạm khóa{reasonDetail}. Vui lòng chỉnh sửa nội dung và liên hệ hỗ trợ để được mở khóa.");
        }
        var content = AnnouncementRules.ParseOrDefault(currentRow.DraftJson, currentRow);
        var (templateKey, normalized) = await ValidateTemplateAndContentAsync(currentRow.TemplateKey, content, currentRow.TemplateKey, ct);
        var serialized = AnnouncementRules.Serialize(normalized);
        var snapshot = JsonSerializer.Serialize(new PublishedSnapshot(templateKey, normalized), AnnouncementRules.Json);
        var published = await store.PublishAsync(weddingId, actor, expectedVersion, templateKey, serialized, snapshot, ct);
        return await ToDtoAsync(published, ct);
    }

    public async Task<AnnouncementDto> AdminForceUnpublishAsync(Guid weddingId, Guid adminId, string? reason, CancellationToken ct)
    {
        var trimmed = (reason ?? "").Trim();
        if (trimmed.Length is < 5 or > 300 || trimmed.Contains('<') || trimmed.Contains('>'))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "ADMIN_REASON_INVALID",
                "Vui lòng nhập lý do tạm ẩn từ 5 đến 300 ký tự.");
        var unpublished = await store.ForceUnpublishByAdminAsync(weddingId, adminId, trimmed, ct);
        return await ToDtoAsync(unpublished, ct);
    }

    public async Task<AnnouncementDto> AdminUnlockAsync(Guid weddingId, Guid adminId, CancellationToken ct)
    {
        var unlocked = await store.UnlockByAdminAsync(weddingId, adminId, ct);
        return await ToDtoAsync(unlocked, ct);
    }

    private async Task<(string TemplateKey, AnnouncementContent Content)> ValidateTemplateAndContentAsync(
        string? templateKey, AnnouncementContent? content, string? currentWeddingTemplateKey, CancellationToken ct)
    {
        if (templateStore is null)
            return AnnouncementRules.NormalizeAndValidate(templateKey, content);

        var (normalizedKey, normalizedContent) = AnnouncementRules.NormalizeAndValidate(templateKey, content, allowCustomTemplateKey: true);
        if (!await templateStore.IsSelectableForWeddingAsync(normalizedKey, currentWeddingTemplateKey, ct))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "ANNOUNCEMENT_TEMPLATE_INVALID",
                "Mẫu thông báo hỷ không khả dụng hoặc chưa được xuất bản.");
        return (normalizedKey, normalizedContent);
    }

    public async Task<AnnouncementDto> UnpublishAsync(Guid weddingId, int expectedVersion, CancellationToken ct)
    {
        var actor = await RequireOwnerAsync(weddingId, ct);
        if (expectedVersion < 0)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_VERSION", "ExpectedVersion must be non-negative.");
        var unpublished = await store.UnpublishAsync(weddingId, actor, expectedVersion, ct);
        return await ToDtoAsync(unpublished, ct);
    }

    public async Task<GeneratedAnnouncementCopyDto> GenerateCopyAsync(Guid weddingId, GenerateAnnouncementCopyInput input, CancellationToken ct)
    {
        await RequireOwnerAsync(weddingId, ct);
        var tone = AnnouncementRules.NormalizeTone(input.Tone);
        var instructions = input.AdditionalInstructions?.Trim();
        if (instructions is { Length: > 300 })
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INSTRUCTIONS_TOO_LONG", "Ghi chú bổ sung tối đa 300 ký tự.");
        var row = await store.GetAsync(weddingId, ct) ?? throw MissingWedding();
        var facts = JsonSerializer.Serialize(new
        {
            coupleNames = string.IsNullOrWhiteSpace(row.CoupleNames) ? row.WeddingTitle : row.CoupleNames,
            ceremonyDate = row.DefaultCeremonyDateText
        });
        try
        {
            var result = await ai.GenerateAsync(new(tone, "vi", instructions, "WEDDING_ANNOUNCEMENT", facts), ct);
            using var doc = JsonDocument.Parse(result.Text);
            if (doc.RootElement.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String &&
                AnnouncementRules.IsSafeAiCopy(msgEl.GetString()))
            {
                return new(msgEl.GetString()!.Trim(), false, result.Model);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApplicationProblemException) { }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }

        return new(AnnouncementRules.FallbackMessage(tone), true, "deterministic-fallback");
    }

    public async Task<PublicAnnouncementDto> GetPublicAsync(string slug, CancellationToken ct)
    {
        var (row, snapshot) = await RequirePublishedPublicAsync(slug, ct);
        var brandingBadge = await plans.BrandingBadgeForSlugAsync(row.Slug, ct);
        var template = templateStore is null ? null : await templateStore.GetByKeyAsync(snapshot.TemplateKey, ct);
        return new PublicAnnouncementDto(
            row.Slug,
            row.WeddingTitle,
            snapshot.TemplateKey,
            snapshot.Content,
            brandingBadge,
            row.WebsitePublished,
            row.PublishedAt,
            template);
    }

    public async Task<IReadOnlyList<StoryWishDto>> ListPublicWishesAsync(string slug, string? visitorKey, CancellationToken ct)
    {
        var (row, snapshot) = await RequirePublishedPublicAsync(slug, ct);
        if (!snapshot.Content.AllowWishes)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ANNOUNCEMENT_WISHES_DISABLED",
                "Sổ lời chúc trên trang báo hỷ hiện đang tắt.");
        return await wishes.ListAsync(row.Slug, HashVisitorKey(visitorKey), ct);
    }

    public async Task<StoryWishDto> AddPublicWishAsync(string slug, SubmitStoryWish input, CancellationToken ct)
    {
        var (row, snapshot) = await RequirePublishedPublicAsync(slug, ct);
        if (!snapshot.Content.AllowWishes)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ANNOUNCEMENT_WISHES_DISABLED",
                "Sổ lời chúc trên trang báo hỷ hiện đang tắt.");
        var name = (input.Name ?? "").Trim();
        var message = (input.Message ?? "").Trim();
        if (name.Length is < 1 or > 100 || message.Length is < 1 or > 1000 ||
            name.Contains('<') || name.Contains('>') || message.Contains('<') || message.Contains('>'))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "STORY_WISH_INVALID",
                "Tên tối đa 100 ký tự và lời chúc tối đa 1000 ký tự, không chứa mã HTML.");
        return await wishes.AddAsync(row.Slug, name, message, ct);
    }

    private async Task<(StoredAnnouncement Row, PublishedSnapshot Snapshot)> RequirePublishedPublicAsync(string slug, CancellationToken ct)
    {
        var trimmed = (slug ?? "").Trim().ToLowerInvariant();
        if (trimmed.Length == 0) throw MissingAnnouncement();
        if (await plans.PublicLinkOpenAsync(trimmed, ct) == false)
            throw new ApplicationProblemException(ProblemKind.Gone, PlanRules.PublicLinkExpired,
                "Trang thông báo hỷ này đã hết thời hạn hiển thị theo gói dịch vụ.");
        var row = await store.GetBySlugAsync(trimmed, ct);
        if (row is null || row.Status != AnnouncementPublicationStatus.PUBLISHED || string.IsNullOrWhiteSpace(row.PublishedSnapshotJson))
            throw MissingAnnouncement();
        var snapshot = JsonSerializer.Deserialize<PublishedSnapshot>(row.PublishedSnapshotJson, AnnouncementRules.Json)
            ?? throw MissingAnnouncement();
        return (row, snapshot);
    }

    private async Task<AnnouncementDto> ToDtoAsync(StoredAnnouncement row, CancellationToken ct)
    {
        var content = AnnouncementRules.ParseOrDefault(row.DraftJson, row);
        var publicUrl = $"{links.FrontendUrl.TrimEnd('/')}/wedding/{row.Slug}/announcement";
        var qrSvg = qr.RenderSvg(publicUrl);
        var hasUnpublishedChanges = row.Status != AnnouncementPublicationStatus.PUBLISHED ||
            !AnnouncementRules.SnapshotsEqual(row.PublishedSnapshotJson, row.TemplateKey, content);
        var template = templateStore is null ? null : await templateStore.GetByKeyAsync(row.TemplateKey, ct);
        return new AnnouncementDto(
            row.WeddingId,
            row.Slug,
            publicUrl,
            qrSvg,
            row.Status.ToString(),
            row.TemplateKey,
            content,
            row.Version,
            hasUnpublishedChanges,
            row.WebsitePublished,
            row.PublishedAt,
            row.UpdatedAt,
            template,
            row.AdminLocked,
            row.AdminLockReason,
            row.AdminLockedAt);
    }

    private async Task<Guid> RequireReadAsync(Guid weddingId, CancellationToken ct)
    {
        var actor = RequireActor();
        var grant = await access.FindAsync(weddingId, actor, ct);
        if (grant is null || (!grant.IsOwner(actor) && !grant.Allows(actor, WeddingPermission.WEDDING_VIEW)))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
                "Bạn không có quyền xem thông báo hỷ của đám cưới này.");
        return actor;
    }

    private async Task<Guid> RequireOwnerAsync(Guid weddingId, CancellationToken ct)
    {
        var actor = RequireActor();
        var grant = await access.FindAsync(weddingId, actor, ct);
        if (grant is null || !grant.IsOwner(actor))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY",
                "Chỉ chủ tiệc mới có thể chỉnh sửa hoặc xuất bản thông báo hỷ.");
        return actor;
    }

    private Guid RequireActor() => current.UserId is { } id && id != Guid.Empty
        ? id : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Vui lòng đăng nhập.");

    private static ApplicationProblemException MissingWedding() =>
        new(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Không tìm thấy đám cưới.");

    private static ApplicationProblemException MissingAnnouncement() =>
        new(ProblemKind.NotFound, "ANNOUNCEMENT_NOT_FOUND", "Thông báo hỷ chưa được xuất bản hoặc không tồn tại.");

    private static string? HashVisitorKey(string? visitorKey)
    {
        if (string.IsNullOrWhiteSpace(visitorKey)) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(visitorKey.Trim()))).ToLowerInvariant();
    }

    private sealed record PublishedSnapshot(string TemplateKey, AnnouncementContent Content);
}
