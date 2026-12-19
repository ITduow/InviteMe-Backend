using System.Text.Json;
using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Invitations.PrintedCards;

public static class PrintedInvitationCardLimits
{
    public const int MaxCards = 500;
}

/// <summary>Filter criteria for exporting a batch of printed QR invitation cards for a reception.</summary>
public sealed record ExportPrintedInvitationCards(
    IReadOnlyList<Guid>? GuestIds = null,
    GuestGroupKind? Group = null,
    string? DeliveryFilter = null);

/// <summary>Read-only effective published Studio invitation design and wording presets for live printed-card preview.</summary>
public sealed record PrintedInvitationDesignPreviewDto(
    Guid WeddingId,
    Guid ReceptionId,
    bool Published,
    JsonElement? Document,
    IReadOnlyList<WordingPreset> WordingPresets);

/// <summary>One guest party's printed invitation card payload with personal RSVP/check-in QR SVG.</summary>
public sealed record PrintedInvitationCardDto(
    Guid GuestId,
    string? Honorific,
    string RecipientName,
    GuestGroupKind Group,
    int ExpectedPeople,
    bool OnlineSent,
    DateTimeOffset? HandDeliveredAt,
    string InvitationUrl,
    string QrSvg,
    string WordingContent = "",
    string RecipientLabel = "");

/// <summary>Reception metadata and exported printed QR cards.</summary>
public sealed record PrintedInvitationCardBatchDto(
    Guid WeddingId,
    string WeddingTitle,
    Guid ReceptionId,
    string ReceptionType,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    string Timezone,
    string? VenueName,
    string? VenueAddress,
    JsonElement Document,
    IReadOnlyList<PrintedInvitationCardDto> Cards,
    string? ReceptionName = null,
    string? InvitationTitle = null,
    DateTimeOffset? WelcomeAt = null,
    string? MapUrl = null);

/// <summary>Payload to mark or unmark physical hand-delivery on one or more reception invitations.</summary>
public sealed record SetInvitationHandDelivery(
    IReadOnlyList<Guid> GuestIds,
    bool Delivered);

/// <summary>Result of updating manual hand-delivery state for reception invitations.</summary>
public sealed record InvitationHandDeliveryResultDto(
    int UpdatedCount,
    bool Delivered,
    DateTimeOffset? HandDeliveredAt);

public interface IPrintedInvitationCardStore
{
    Task<PrintedInvitationDesignPreviewDto> GetDesignPreviewAsync(
        Guid weddingId,
        Guid receptionId,
        CancellationToken ct);

    Task<PrintedInvitationCardBatchDto> ExportAsync(
        Guid weddingId,
        Guid receptionId,
        ExportPrintedInvitationCards input,
        Guid actorId,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct);

    Task<InvitationHandDeliveryResultDto> SetHandDeliveryAsync(
        Guid weddingId,
        Guid receptionId,
        SetInvitationHandDelivery input,
        Guid actorId,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct);
}

public sealed class ExportPrintedInvitationCardsValidator : AbstractValidator<ExportPrintedInvitationCards>
{
    private static readonly HashSet<string> AllowedDeliveryFilters = new(StringComparer.Ordinal)
    {
        "ALL",
        "NOT_DELIVERED",
        "HAND_DELIVERED",
        "NOT_SENT_ANY"
    };

    public ExportPrintedInvitationCardsValidator()
    {
        RuleFor(x => x.GuestIds)
            .Must(ids => ids is null || (ids.Count <= PrintedInvitationCardLimits.MaxCards && ids.All(id => id != Guid.Empty)))
            .WithMessage($"GuestIds may contain at most {PrintedInvitationCardLimits.MaxCards} non-empty IDs.");

        RuleFor(x => x.Group)
            .IsInEnum()
            .When(x => x.Group.HasValue);

        RuleFor(x => x.DeliveryFilter)
            .Must(filter => string.IsNullOrEmpty(filter) || AllowedDeliveryFilters.Contains(filter))
            .WithMessage("DeliveryFilter must be ALL, NOT_DELIVERED, HAND_DELIVERED, or NOT_SENT_ANY.");
    }
}

public sealed class SetInvitationHandDeliveryValidator : AbstractValidator<SetInvitationHandDelivery>
{
    public SetInvitationHandDeliveryValidator()
    {
        RuleFor(x => x.GuestIds)
            .NotNull()
            .Must(ids => ids is { Count: >= 1 and <= PrintedInvitationCardLimits.MaxCards } && ids.All(id => id != Guid.Empty))
            .WithMessage($"GuestIds must contain between 1 and {PrintedInvitationCardLimits.MaxCards} non-empty IDs.");
    }
}

public sealed class PrintedInvitationCardHandler(
    IPrintedInvitationCardStore store,
    IWeddingPermissionService permissions,
    ICurrentUser currentUser,
    RequestValidation<ExportPrintedInvitationCards> exportValidation,
    RequestValidation<SetInvitationHandDelivery> handDeliveryValidation)
{
    private Guid Actor => currentUser.UserId is { } id && id != Guid.Empty
        ? id
        : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");

    public async Task<PrintedInvitationDesignPreviewDto> GetDesignPreviewAsync(
        Guid weddingId,
        Guid receptionId,
        CancellationToken ct)
    {
        _ = Actor;
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        if (!scope.AllowsReception(receptionId))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");

        return await store.GetDesignPreviewAsync(weddingId, receptionId, ct);
    }

    public async Task<PrintedInvitationCardBatchDto> ExportAsync(
        Guid weddingId,
        Guid receptionId,
        ExportPrintedInvitationCards? input,
        CancellationToken ct)
    {
        var actor = Actor;
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        if (!scope.AllowsReception(receptionId))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");

        var normalizedInput = input ?? new ExportPrintedInvitationCards();
        await exportValidation.ValidateAsync(normalizedInput, ct);

        if (!scope.IsWeddingWide && normalizedInput.Group is { } requestedGroup && !scope.GroupIds.Contains(requestedGroup))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required for this guest group.");

        return await store.ExportAsync(
            weddingId,
            receptionId,
            normalizedInput,
            actor,
            scope.IsWeddingWide ? null : scope.GroupIds,
            ct);
    }

    public async Task<InvitationHandDeliveryResultDto> SetHandDeliveryAsync(
        Guid weddingId,
        Guid receptionId,
        SetInvitationHandDelivery input,
        CancellationToken ct)
    {
        var actor = Actor;
        var hasSend = await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        var hasEdit = await permissions.HasPermissionAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        if (!hasSend && !hasEdit)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");

        var isWeddingWide = false;
        var allowsReception = false;
        var allowedGroups = new HashSet<GuestGroupKind>();

        if (hasSend)
        {
            var sendScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
            if (sendScope.AllowsReception(receptionId))
            {
                allowsReception = true;
                if (sendScope.IsWeddingWide) isWeddingWide = true;
                else allowedGroups.UnionWith(sendScope.GroupIds);
            }
        }

        if (hasEdit)
        {
            var editScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            if (editScope.AllowsReception(receptionId))
            {
                allowsReception = true;
                if (editScope.IsWeddingWide) isWeddingWide = true;
                else if (!isWeddingWide) allowedGroups.UnionWith(editScope.GroupIds);
            }
        }

        if (!allowsReception)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");

        await handDeliveryValidation.ValidateAsync(input, ct);

        return await store.SetHandDeliveryAsync(
            weddingId,
            receptionId,
            input,
            actor,
            isWeddingWide ? null : allowedGroups,
            ct);
    }
}
