using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;

namespace InviteMe.Application.Features.Weddings.Website;

public sealed record SaveWebsite(int ExpectedVersion, JsonElement Document);
public sealed record WebsiteDto(int Version, JsonElement? Document, string Status,
    bool HasUnpublishedChanges, IReadOnlyList<string> Warnings);
public sealed record WeddingWebsiteVersionDto(Guid Id, int Version, string Kind, DateTimeOffset CreatedAt);
public sealed record WeddingWebsiteVersionDetailDto(Guid Id, int Version, string Kind, DateTimeOffset CreatedAt, JsonElement Document);
public sealed record PublicWebsiteDto(string Slug, JsonElement Document, bool BrandingBadge = false);

public interface IWeddingWebsiteStore
{
    Task<WebsiteDto> GetAsync(Guid id, CancellationToken ct);
    Task<WebsiteDto> SaveAsync(Guid id, SaveWebsite input, CancellationToken ct);
    Task<WebsiteDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<bool> GiftAccountsBelongToWeddingAsync(Guid weddingId, IReadOnlyCollection<Guid> accountIds, CancellationToken ct);
    Task<WebsiteDto> UnpublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<IReadOnlyList<WeddingWebsiteVersionDto>> ListVersionsAsync(Guid id, CancellationToken ct);
    Task<WeddingWebsiteVersionDetailDto?> GetVersionAsync(Guid id, Guid versionId, CancellationToken ct);
    Task<WebsiteDto> RestoreVersionAsync(Guid id, Guid versionId, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<PublicWebsiteDto?> PublicAsync(string slug, CancellationToken ct);
}

public sealed class WeddingWebsiteHandler(IWeddingWebsiteStore store, IWeddingAccessReader access,
    ICurrentUser user, IWeddingMediaStorage media, IPlanningChangePublisher changes,
    IStoryTemplateStore templates,
    InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements,
    IWeddingMediaCatalog mediaCatalog)
{
    private async Task<Guid> Owner(Guid id, CancellationToken ct)
    {
        var actor = user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated,
            "AUTHENTICATION_REQUIRED", "Sign in to manage this website.");
        if (await access.FindAsync(id, actor, ct) is not { } grant || !grant.IsOwner(actor))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEBSITE_OWNER_REQUIRED", "Only the wedding owner can manage this website.");
        return actor;
    }

    public async Task<WebsiteDto> GetAsync(Guid id, CancellationToken ct)
    {
        await Owner(id, ct);
        return await store.GetAsync(id, ct);
    }

    public async Task<WebsiteDto> SaveAsync(Guid id, SaveWebsite input, CancellationToken ct)
    {
        await Owner(id, ct);
        if (input.ExpectedVersion < 0)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_DOCUMENT_INVALID", "Website content is invalid.");
        await EnsureTemplateAvailable(input.Document, ct);
        if (!await ValidForSave(input.Document, ct))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_DOCUMENT_INVALID", "Website content is invalid.");
        await ValidateGiftAccounts(id, input.Document, ct);
        var currentWebsite = await store.GetAsync(id, ct);
        await ValidateMedia(id, input.Document, MediaSources(currentWebsite.Document), ct);
        var result = await store.SaveAsync(id, input, ct);
        await changes.PublishAsync(id, new("WeddingWebsiteChanged", id, result.Version), ct);
        return result;
    }

    public async Task<WebsiteDto> PublishAsync(Guid id, int version, CancellationToken ct)
    {
        var actor = await Owner(id, ct);
        if (version < 0) throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_VERSION_INVALID", "Invalid publication version.");
        var draft = await store.GetAsync(id, ct);
        if (draft.Document is { } doc)
        {
            await EnsureTemplateAvailable(doc, ct);
            if (!await ValidForSave(doc, ct)) throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_DRAFT_INVALID", "Save valid website content before publishing.");
            await ValidateGiftAccounts(id, doc, ct);
            await ValidateMedia(id, doc, MediaSources(doc), ct);
        }
        var result = await store.PublishAsync(id, version, actor, ct);
        await changes.PublishAsync(id, new("WeddingWebsitePublished", id, result.Version), ct);
        return result;
    }

    public async Task<WebsiteDto> UnpublishAsync(Guid id, int version, CancellationToken ct)
    {
        if (version < 0) throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_VERSION_INVALID", "Invalid publication version.");
        var result = await store.UnpublishAsync(id, version, await Owner(id, ct), ct);
        await changes.PublishAsync(id, new("WeddingWebsiteUnpublished", id, result.Version), ct);
        return result;
    }

    public async Task<IReadOnlyList<WeddingWebsiteVersionDto>> ListVersionsAsync(Guid id, CancellationToken ct)
    {
        await Owner(id, ct);
        return await store.ListVersionsAsync(id, ct);
    }

    public async Task<WeddingWebsiteVersionDetailDto> GetVersionAsync(Guid id, Guid versionId, CancellationToken ct)
    {
        await Owner(id, ct);
        return await store.GetVersionAsync(id, versionId, ct) ??
            throw new ApplicationProblemException(ProblemKind.NotFound, "WEBSITE_VERSION_NOT_FOUND", "Không tìm thấy phiên bản website này.");
    }

    public async Task<WebsiteDto> RestoreVersionAsync(Guid id, Guid versionId, int expectedVersion, CancellationToken ct)
    {
        var actor = await Owner(id, ct);
        if (expectedVersion < 0)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_VERSION_INVALID", "Invalid website version.");
        var snapshot = await store.GetVersionAsync(id, versionId, ct) ??
            throw new ApplicationProblemException(ProblemKind.NotFound, "WEBSITE_VERSION_NOT_FOUND", "Không tìm thấy phiên bản website này.");
        if (!StoryBuilderV4Contract.IsDocument(snapshot.Document))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_VERSION_RESTORE_UNSUPPORTED", "Phiên bản này không dùng định dạng Website Builder V4 nên không thể khôi phục từ màn hình này.");
        await EnsureTemplateAvailable(snapshot.Document, ct);
        if (!await ValidForSave(snapshot.Document, ct))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_DRAFT_INVALID", "Phiên bản cũ không còn hợp lệ với mẫu website hiện tại.");
        await ValidateGiftAccounts(id, snapshot.Document, ct);
        await ValidateMedia(id, snapshot.Document, MediaSources(snapshot.Document), ct);
        var result = await store.RestoreVersionAsync(id, versionId, expectedVersion, actor, ct);
        await changes.PublishAsync(id, new("WeddingWebsiteChanged", id, result.Version), ct);
        return result;
    }

    public async Task<PublicWebsiteDto> PublicAsync(string slug, CancellationToken ct)
    {
        var website = await store.PublicAsync(slug, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEBSITE_UNAVAILABLE", "Website is not published.");
        // The plan keeps the public link open until some days after the wedding; the data itself is never removed.
        if (await entitlements.PublicLinkOpenAsync(website.Slug, ct) == false)
            throw new ApplicationProblemException(ProblemKind.Gone, InviteMe.Application.Features.Billing.PlanRules.PublicLinkExpired,
                "Website cưới này đã hết thời gian hiển thị công khai.");
        return website with { BrandingBadge = await entitlements.BrandingBadgeForSlugAsync(website.Slug, ct) };
    }

    private async Task ValidateMedia(Guid id, JsonElement document, IReadOnlySet<string> previouslyAcceptedSources,
        CancellationToken ct)
    {
        var v4 = StoryBuilderV4Contract.IsDocument(document);
        var v3 = StoryV3Contract.IsDraft(document);
        var references = v4 ? StoryBuilderV4Contract.MediaReferences(document) : v3 ? StoryV3Contract.MediaReferences(document) : WeddingStoryDocumentValidator.IsStory(document)
            ? WeddingStoryDocumentValidator.MediaReferences(document)
            : InvitationDocumentValidator.MediaReferences(document);
        foreach (var reference in references.DistinctBy(x => x.Source))
        {
            var source = reference.Source;
            if ((v3 || v4 || WeddingStoryDocumentValidator.IsStory(document)) && WeddingStoryDocumentValidator.IsSharedAsset(source))
                continue;
            var path = source.Split('?', '#')[0];
            var location = $"Node '{reference.NodeId[..Math.Min(reference.NodeId.Length, 100)]}', image '{path[..Math.Min(path.Length, 200)]}'.";
            if (source.StartsWith("/api/template-studio/assets", StringComparison.Ordinal))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_MEDIA_TEMPORARY", $"Upload this temporary image to the wedding library before saving. {location}");
            if (!media.TryGetOwnedFileName(id, source, out var fileName))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_MEDIA_NOT_OWNED", $"Website image must belong to this wedding's media library. {location}");
            // Do not make an unchanged, previously accepted image depend on a live S3 read.
            // New media is still checked against the wedding catalog or storage below.
            if (previouslyAcceptedSources.Contains(source) || await mediaCatalog.ContainsAsync(id, fileName, ct))
                continue;
            await using var stream = await media.OpenReadAsync(id, fileName, ct);
            if (stream is null) throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_MEDIA_MISSING", $"Website image is no longer available. {location}");
        }
    }

    private static IReadOnlySet<string> MediaSources(JsonElement? document)
    {
        if (document is not { } value) return new HashSet<string>(StringComparer.Ordinal);
        var v4 = StoryBuilderV4Contract.IsDocument(value);
        var v3 = StoryV3Contract.IsDraft(value);
        var references = v4 ? StoryBuilderV4Contract.MediaReferences(value)
            : v3 ? StoryV3Contract.MediaReferences(value)
            : WeddingStoryDocumentValidator.IsStory(value) ? WeddingStoryDocumentValidator.MediaReferences(value)
            : InvitationDocumentValidator.MediaReferences(value);
        return references.Select(reference => reference.Source).ToHashSet(StringComparer.Ordinal);
    }

    public static bool Valid(JsonElement doc) => WeddingStoryDocumentValidator.IsStory(doc)
        ? WeddingStoryDocumentValidator.Valid(doc)
        : InvitationDocumentValidator.Valid(doc);

    private async Task<bool> ValidForSave(JsonElement doc, CancellationToken ct)
    {
        if (StoryBuilderV4Contract.IsDocument(doc))
        {
            if (!doc.TryGetProperty("templateKey", out var v4Key) || v4Key.ValueKind != JsonValueKind.String) return false;
            var v4Template = await templates.GetPublishedForStoryAsync(v4Key.GetString()!, ct);
            return v4Template is not null && StoryBuilderV4Contract.TryResolveTemplateVersion(doc, v4Template, out var resolvedTemplate) &&
                StoryBuilderV4Contract.ValidDraft(doc, resolvedTemplate.Config);
        }
        if (StoryV3Contract.IsDraft(doc))
        {
            if (!doc.TryGetProperty("templateKey", out var v3Key) || v3Key.ValueKind != JsonValueKind.String) return false;
            var v3Template = await templates.GetPublishedForStoryAsync(v3Key.GetString()!, ct);
            return v3Template is not null && StoryV3Contract.ValidDraft(doc, v3Template.Config);
        }
        if (!WeddingStoryDocumentValidator.IsStory(doc)) return InvitationDocumentValidator.Valid(doc);
        if (!doc.TryGetProperty("templateId", out var key) || key.ValueKind != JsonValueKind.String) return false;
        if (key.GetString() == "story-classic") return WeddingStoryDocumentValidator.Valid(doc);
        var template = await templates.GetPublishedForStoryAsync(key.GetString()!, ct);
        return template is not null && WeddingStoryDocumentValidator.Valid(doc, template.Config);
    }

    private async Task ValidateGiftAccounts(Guid weddingId, JsonElement document, CancellationToken ct)
    {
        var accountIds = StoryBuilderV4Contract.SelectedGiftAccountIds(document);
        if (accountIds.Count > 0 && !await store.GiftAccountsBelongToWeddingAsync(weddingId, accountIds, ct))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEBSITE_GIFT_ACCOUNT_NOT_OWNED",
                "Một tài khoản mừng cưới đã bị gỡ hoặc không thuộc đám cưới này. Hãy chọn lại tài khoản trước khi lưu.");
    }

    private async Task EnsureTemplateAvailable(JsonElement document, CancellationToken ct)
    {
        string? key = null;
        if (StoryBuilderV4Contract.IsDocument(document) || StoryV3Contract.IsDraft(document))
        {
            if (document.TryGetProperty("templateKey", out var templateKey) && templateKey.ValueKind == JsonValueKind.String)
                key = templateKey.GetString();
        }
        else if (WeddingStoryDocumentValidator.IsStory(document) &&
            document.TryGetProperty("templateId", out var templateId) && templateId.ValueKind == JsonValueKind.String)
        {
            key = templateId.GetString() == "story-classic" ? "romantic" : templateId.GetString();
        }

        if (key is not null && await templates.GetPublishedForStoryAsync(key, ct) is null)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "STORY_TEMPLATE_UNAVAILABLE",
                "This website template is no longer available. Choose an available template before saving or publishing.");
    }
}
