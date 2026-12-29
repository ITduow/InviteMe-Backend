using System.Text.Json;
using FluentValidation;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Invitations;

public sealed record InvitationDesignDto(
    int Version,
    JsonElement? Document,
    string Status = "DRAFT",
    bool HasUnpublishedChanges = false,
    int WordingVersion = 0,
    IReadOnlyList<string>? Warnings = null,
    InviteMe.Application.Features.Music.InvitationMusic? Music = null,
    bool EffectivePublished = false,
    string DesignMode = ReceptionInvitationDesign.ModeShared,
    int? PinnedSharedVersion = null,
    int LatestSharedVersion = 0,
    bool HasSavedCustomDraft = false,
    InvitationBindingContext? BindingContext = null,
    JsonElement? SharedDocument = null);

public sealed record ReceptionDesignStatusDto(
    Guid ReceptionId,
    string Name,
    string InvitationTitle,
    DateTimeOffset? StartsAt,
    string? VenueName,
    string DesignMode,
    bool EffectivePublished,
    bool HasSavedCustomDraft,
    int? PinnedSharedVersion,
    int LatestSharedVersion,
    bool ReadyForPublish);

public sealed record WeddingInvitationDesignOverviewDto(
    int SharedVersion,
    string SharedStatus,
    bool HasUnpublishedSharedChanges,
    IReadOnlyList<ReceptionDesignStatusDto> Receptions);

public sealed record SaveInvitationDesign(int ExpectedVersion, JsonElement Document);
public sealed record PublishInvitationDesign(int ExpectedVersion, int ExpectedWordingVersion, IReadOnlyList<Guid>? TargetReceptionIds = null);
public sealed record UnpublishInvitationDesign(int ExpectedVersion);
public sealed record CopyReceptionInvitation(Guid SourceReceptionId, int ExpectedVersion);
public sealed record SetReceptionDesignMode(string Mode, int ExpectedVersion, bool ConfirmSwitch = false);

public sealed record ResolvedInvitationPreviewDto(
    JsonElement? Document,
    string Content,
    string? RecipientLabel,
    InvitationBindingContext BindingContext,
    InviteMe.Application.Features.Music.InvitationMusic? Music = null);

public sealed record PublicInvitationDto(
    JsonElement Document,
    string Content,
    bool BrandingBadge = false,
    InviteMe.Application.Features.Music.InvitationMusic? Music = null,
    string? RecipientLabel = null,
    InvitationBindingContext? BindingContext = null);

public interface IInvitationDesignStore
{
    Task<InvitationDesignDto> GetAsync(Guid weddingId, CancellationToken ct);
    Task<InvitationDesignDto> SaveAsync(Guid weddingId, SaveInvitationDesign input, CancellationToken ct);
    Task<InvitationDesignDto> PublishAsync(Guid weddingId, PublishInvitationDesign input, Guid actorId, CancellationToken ct);
    Task<InvitationDesignDto> UnpublishAsync(Guid weddingId, UnpublishInvitationDesign input, Guid actorId, CancellationToken ct);
    Task<bool> IsPublishedAsync(Guid weddingId, CancellationToken ct);
    Task<InvitationDesignDto> CopyAsync(Guid weddingId, CopyReceptionInvitation input, CancellationToken ct);
    Task<PublicInvitationDto?> FindPublicAsync(string token, CancellationToken ct);
    Task<PublicInvitationDto?> FindPublicAsync(string token, Guid? forGuestId, CancellationToken ct) =>
        FindPublicAsync(token, ct);
    Task<WeddingInvitationDesignOverviewDto> GetOverviewAsync(Guid weddingId, CancellationToken ct) =>
        Task.FromResult(new WeddingInvitationDesignOverviewDto(0, "DRAFT", false, []));
    Task<InvitationDesignDto> SetModeAsync(Guid weddingId, SetReceptionDesignMode input, Guid actorId, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<ResolvedInvitationPreviewDto> GetResolvedPreviewAsync(
        Guid weddingId,
        Guid? receptionId,
        Guid? guestId,
        IReadOnlySet<GuestGroupKind>? guestGroupScope,
        CancellationToken ct) =>
        throw new NotSupportedException();
}

public sealed class InvitationDesignHandler(IInvitationDesignStore store, IWeddingPermissionService permissions,
    IWeddingAccessReader access, ICurrentUser user, IPlanningChangePublisher changes, IWeddingMediaStorage media, IWeddingMediaCatalog catalog,
    InviteMe.Application.Features.Billing.IWeddingEntitlements plans)
{
    public async Task<InvitationDesignDto> GetAsync(Guid id, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(id, WeddingPermission.WEDDING_EDIT, ct))
            await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);
        return await store.GetAsync(id, ct);
    }

    public async Task<WeddingInvitationDesignOverviewDto> GetOverviewAsync(Guid id, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(id, WeddingPermission.WEDDING_EDIT, ct))
            await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);
        var overview = await store.GetOverviewAsync(id, ct);
        if (user.UserId is { } actorId && await access.FindAsync(id, actorId, ct) is { ReceptionIds: not null } grant)
        {
            return overview with
            {
                Receptions = overview.Receptions.Where(r => grant.AllowsReception(r.ReceptionId)).ToArray()
            };
        }
        return overview;
    }

    public async Task<ResolvedInvitationPreviewDto> GetResolvedPreviewAsync(
        Guid id,
        Guid? receptionId,
        Guid? guestId,
        CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(id, WeddingPermission.WEDDING_EDIT, ct))
            await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);

        IReadOnlySet<GuestGroupKind>? groupScope = null;
        var actorId = user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var grant = await access.FindAsync(id, actorId, ct);
        if (grant is null || (receptionId.HasValue && !grant.AllowsReception(receptionId.Value)))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Access denied for this reception.");

        if (guestId.HasValue)
        {
            await permissions.RequireAsync(id, WeddingPermission.GUEST_VIEW, ct);
            if (!grant.IsWeddingWide(actorId, WeddingPermission.GUEST_VIEW))
                groupScope = grant.GroupsFor(WeddingPermission.GUEST_VIEW);
        }

        return await store.GetResolvedPreviewAsync(id, receptionId, guestId, groupScope, ct);
    }

    public async Task<InvitationDesignDto> SaveAsync(Guid id, SaveInvitationDesign input, CancellationToken ct)
    {
        await permissions.RequireAsync(id, WeddingPermission.WEDDING_EDIT, ct);
        await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);
        if (input.ExpectedVersion < 0 || !ValidDocument(input.Document))
            throw new ValidationException("Invalid invitation document or version.");
        if (InvitationGiftSettings.ConfigurationError(input.Document) is { } giftError)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_GIFT_CONFIGURATION_REQUIRED", giftError);
        await ValidateMedia(id, input.Document, ct);
        var result = await store.SaveAsync(id, input, ct);
        await changes.PublishAsync(id, new("InvitationDesignChanged", id, result.Version), ct);
        return result;
    }

    public async Task<InvitationDesignDto> SetModeAsync(Guid id, SetReceptionDesignMode input, CancellationToken ct)
    {
        await permissions.RequireAsync(id, WeddingPermission.WEDDING_EDIT, ct);
        await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);
        var actor = user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var normalized = input.Mode?.Trim().ToUpperInvariant();
        if (normalized is not (ReceptionInvitationDesign.ModeShared or ReceptionInvitationDesign.ModeCustom) || input.ExpectedVersion < 0)
            throw new ValidationException("Chế độ thiết kế không hợp lệ.");
        var result = await store.SetModeAsync(id, input with { Mode = normalized }, actor, ct);
        await changes.PublishAsync(id, new("InvitationDesignChanged", id, result.Version), ct);
        return result;
    }

    public async Task<InvitationDesignDto> PublishAsync(Guid id, PublishInvitationDesign input, CancellationToken ct)
    {
        var actor = user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in to publish.");
        if (await access.FindAsync(id, actor, ct) is not { } grant || !grant.IsOwner(actor))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "INVITATION_OWNER_REQUIRED", "Only the wedding owner can publish the invitation.");
        if (input.ExpectedVersion < 0 || input.ExpectedWordingVersion < 0) throw new ValidationException("Invalid publication version.");
        var draft = await store.GetAsync(id, ct);
        if (draft.Document is { } document) await ValidateMedia(id, document, ct);
        var result = await store.PublishAsync(id, input, actor, ct);
        await changes.PublishAsync(id, new("InvitationDesignPublished", id, result.Version), ct);
        return result;
    }

    public async Task<InvitationDesignDto> UnpublishAsync(Guid id, UnpublishInvitationDesign input, CancellationToken ct)
    {
        var actor = user.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in to unpublish.");
        if (await access.FindAsync(id, actor, ct) is not { } grant || !grant.IsOwner(actor))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "INVITATION_OWNER_REQUIRED", "Only the wedding owner can unpublish the invitation.");
        if (input.ExpectedVersion < 0) throw new ValidationException("Invalid publication version.");
        var result = await store.UnpublishAsync(id, input, actor, ct);
        await changes.PublishAsync(id, new("InvitationDesignChanged", id, result.Version), ct);
        return result;
    }

    public async Task<InvitationDesignDto> CopyAsync(Guid id, CopyReceptionInvitation input, CancellationToken ct)
    {
        await permissions.RequireAsync(id, WeddingPermission.WEDDING_EDIT, ct);
        await permissions.RequireAsync(id, WeddingPermission.INVITATION_SEND, ct);
        if (input.SourceReceptionId == Guid.Empty || input.ExpectedVersion < 0)
            throw new ValidationException("Choose a source reception and a valid target version.");
        var result = await store.CopyAsync(id, input, ct);
        await changes.PublishAsync(id, new("InvitationDesignChanged", id, result.Version), ct);
        return result;
    }

    private async Task ValidateMedia(Guid id, JsonElement document, CancellationToken ct)
    {
        foreach (var reference in InvitationDocumentValidator.MediaReferences(document).DistinctBy(x => x.Source))
        {
            var source = reference.Source;
            // Do not echo query strings (potential signed credentials) in errors.
            var path = source.Split('?', '#')[0];
            var location = $"Node '{reference.NodeId[..Math.Min(reference.NodeId.Length, 100)]}', image '{path[..Math.Min(path.Length, 200)]}'.";
            if (source.StartsWith("/api/template-studio/assets", StringComparison.Ordinal))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_MEDIA_TEMPORARY", $"Upload this temporary image to the wedding library before saving. {location}");
            if (!media.TryGetOwnedFileName(id, source, out var fileName) ||
                !await catalog.ContainsAsync(id, fileName, ct))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_MEDIA_NOT_OWNED", $"Invitation image must belong to this wedding's media library. {location}");
            if (reference.NodeId.StartsWith("gift:", StringComparison.Ordinal) && Path.GetExtension(fileName) is not (".png" or ".jpg" or ".jpeg"))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_GIFT_QR_FORMAT", "Ảnh QR mừng cưới chỉ chấp nhận JPG/JPEG/PNG, tối đa 5 MB.");
            await using var stream = await media.OpenReadAsync(id, fileName, ct);
            if (stream is null) throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_MEDIA_MISSING", $"Invitation image is no longer available. {location}");
        }
    }

    public async Task<PublicInvitationDto> PublicAsync(string token, CancellationToken ct, Guid? forGuestId = null)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigitLower(c))) throw Missing();
        var invitation = await store.FindPublicAsync(token, forGuestId, ct) ?? throw Missing();
        // Free plans show "made with InviteMe" on the invitation.
        return invitation with { BrandingBadge = await plans.BrandingBadgeForGuestAsync(token, ct) };
    }

    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound,
        "INVITATION_UNAVAILABLE", "Thiệp chưa được xuất bản hoặc liên kết không còn khả dụng.");
    public static bool ValidDocument(JsonElement doc) => InvitationDocumentValidator.Valid(doc);
    public static bool UsesTemporaryMedia(JsonElement doc) => ValidDocument(doc) &&
        InvitationDocumentValidator.MediaSources(doc).Any(x => x.StartsWith("/api/template-studio/assets", StringComparison.Ordinal));
}
