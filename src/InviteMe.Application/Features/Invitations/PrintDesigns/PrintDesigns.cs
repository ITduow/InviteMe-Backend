using System.Text.Json;
using FluentValidation;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Invitations.PrintDesigns;

public sealed record SavePrintDesign(JsonElement Document, int ExpectedVersion);
public sealed record FinalizePrintDesign(string CardType, string Size, int ExpectedVersion);
public sealed record CopyPrintDesign(Guid SourceReceptionId, string CardType, string Size, int ExpectedVersion);

/// <summary>One saved card (type + size). <paramref name="Outdated"/>: time, venue or receiving account changed after finalising.</summary>
public sealed record PrintDesignDto(Guid Id, string CardType, string Size, int Version, JsonElement Document,
    bool IsActive, int FinalizedVersion, DateTimeOffset? FinalizedAt, bool HasUnfinalizedChanges, bool Outdated, DateTimeOffset UpdatedAt);

/// <summary>A gift code the couple can print. Only LINKED accounts tell who sent the money.</summary>
public sealed record PrintGiftOptionDto(string Role, string Mode, string? BankName, string? AccountNumber, string? AccountName,
    string? ImageUrl, string? SampleQrSvg, bool Available, string? UnavailableReason);

public sealed record PrintPreviewGuestDto(Guid Id, string RecipientName, string? Honorific, string RecipientLabel, string WordingContent,
    bool MissingHonorific = false);

public sealed record PrintDesignWorkspaceDto(IReadOnlyList<PrintDesignDto> Designs, bool OnlinePublished,
    string? CoupleNames, string InvitationTitle, DateTimeOffset? StartsAt, string Timezone, string? VenueName, string? VenueAddress,
    string SampleQrSvg, IReadOnlyList<PrintGiftOptionDto> GiftOptions, IReadOnlyList<PrintPreviewGuestDto> Guests,
    IReadOnlyList<Guid> ReprintGuestIds);

/// <summary>The finalised design that goes with an export.</summary>
public sealed record PrintDesignExportDto(Guid Id, int FinalizedVersion, JsonElement Document, string? CoupleNames);

/// <summary>One guest's gift code. Code is null when the bank cannot tell who sent the money.</summary>
public sealed record PrintedGiftQrDto(string Role, string Mode, string? BankName, string? AccountNumber, string? AccountName,
    string? ImageUrl, string? QrSvg, string? Code);

public interface IPrintDesignStore
{
    Task<PrintDesignWorkspaceDto> GetAsync(Guid weddingId, Guid receptionId, bool includeGuests, IReadOnlySet<GuestGroupKind>? groupScope, bool includeAccounts, CancellationToken ct);
    Task<PrintDesignDto> SaveAsync(Guid weddingId, Guid receptionId, PrintCardDocument document, int expectedVersion, CancellationToken ct);
    Task<PrintDesignDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizePrintDesign input, Guid actorId, CancellationToken ct);
    Task<PrintDesignDto> CopyAsync(Guid weddingId, Guid receptionId, CopyPrintDesign input, CancellationToken ct);
}

public sealed class PrintDesignHandler(IPrintDesignStore store, IWeddingPermissionService permissions, IWeddingAccessReader access,
    ICurrentUser user, IWeddingMediaStorage media, IWeddingMediaCatalog catalog, IPlanningChangePublisher changes)
{
    private Guid Actor => user.UserId is { } id && id != Guid.Empty
        ? id : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");

    public async Task<PrintDesignWorkspaceDto> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        _ = Actor;
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.WEDDING_EDIT, ct))
            await permissions.RequireAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        // Accounts guests cannot see yet are only for people who may open the gift book.
        var accounts = await permissions.HasPermissionAsync(weddingId, WeddingPermission.GIFT_VIEW, ct);
        // Guest names are only for people who may see the guest list, within their guest groups.
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.GUEST_VIEW, ct))
            return await store.GetAsync(weddingId, receptionId, false, null, accounts, ct);
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        return await store.GetAsync(weddingId, receptionId, scope.AllowsReception(receptionId), scope.IsWeddingWide ? null : scope.GroupIds, accounts, ct);
    }

    public async Task<PrintDesignDto> SaveAsync(Guid weddingId, Guid receptionId, SavePrintDesign input, CancellationToken ct)
    {
        await RequireEdit(weddingId, ct);
        if (input.ExpectedVersion < 0 || !PrintCardDocument.TryParse(input.Document, out var document))
            throw new ValidationException("Bản thiết kế thiệp giấy không hợp lệ.");
        await ValidateMedia(weddingId, document!, ct);
        return await Changed(weddingId, receptionId, await store.SaveAsync(weddingId, receptionId, document!, input.ExpectedVersion, ct), ct);
    }

    public async Task<PrintDesignDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizePrintDesign input, CancellationToken ct)
    {
        await RequireEdit(weddingId, ct);
        RequireFormat(input.CardType, input.Size, input.ExpectedVersion);
        return await Changed(weddingId, receptionId, await store.FinalizeAsync(weddingId, receptionId, input, Actor, ct), ct);
    }

    public async Task<PrintDesignDto> CopyAsync(Guid weddingId, Guid receptionId, CopyPrintDesign input, CancellationToken ct)
    {
        await RequireEdit(weddingId, ct);
        RequireFormat(input.CardType, input.Size, input.ExpectedVersion);
        if (input.SourceReceptionId == Guid.Empty || input.SourceReceptionId == receptionId)
            throw new ValidationException("Chọn một tiệc khác để sao chép.");
        if (await access.FindAsync(weddingId, Actor, ct) is not { } grant || !grant.AllowsReception(input.SourceReceptionId))
            throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        return await Changed(weddingId, receptionId, await store.CopyAsync(weddingId, receptionId, input, ct), ct);
    }

    private async Task RequireEdit(Guid weddingId, CancellationToken ct)
    {
        _ = Actor;
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_EDIT, ct);
        await permissions.RequireAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
    }

    private static void RequireFormat(string? cardType, string? size, int expectedVersion)
    {
        if (expectedVersion < 0 || PrintCardFormat.Find(cardType, size) is null)
            throw new ValidationException("Loại hoặc khổ thiệp không hợp lệ.");
    }

    private async Task<PrintDesignDto> Changed(Guid weddingId, Guid receptionId, PrintDesignDto saved, CancellationToken ct)
    {
        await changes.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);
        return saved;
    }

    private async Task ValidateMedia(Guid weddingId, PrintCardDocument document, CancellationToken ct)
    {
        foreach (var source in document.MediaSources)
        {
            if (InvitationDocumentValidator.IsSharedAsset(source)) continue;
            if (!media.TryGetOwnedFileName(weddingId, source, out var fileName) || !await catalog.ContainsAsync(weddingId, fileName, ct))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_MEDIA_NOT_OWNED",
                    "Ảnh trên thiệp phải nằm trong thư viện ảnh của đám cưới này.");
        }
    }
}
