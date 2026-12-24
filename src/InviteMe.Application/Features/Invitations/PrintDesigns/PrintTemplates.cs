using System.Globalization;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Application.Features.Invitations.PrintDesigns;

/// <summary>A published paper card for the card type and size the couple is working on.</summary>
public sealed record PublicPrintTemplateDto(Guid Id, string Name, string Slug, JsonElement Document);

/// <summary>One row of the administration list. <c>Preview</c> is the first layout of the draft.</summary>
public sealed record PrintTemplateSummaryDto(Guid Id, string Name, string Slug, bool IsVisible, int PublishedVersion,
    bool HasUnpublishedChanges, int LayoutCount, JsonElement? Preview, DateTimeOffset UpdatedAt);

public sealed record PrintTemplateDto(Guid Id, string Name, string Slug, bool IsVisible, int PublishedVersion,
    bool HasUnpublishedChanges, int Version, IReadOnlyList<JsonElement> Layouts, DateTimeOffset UpdatedAt);

/// <summary>Creates a hidden draft. Leave <c>SourceId</c> empty to start from the layouts sent.</summary>
public sealed record CreatePrintTemplate(string? Name, Guid? SourceId, IReadOnlyList<JsonElement>? Layouts);

/// <summary>Replaces the name and the layouts sent; layouts of other sizes are kept.</summary>
public sealed record SavePrintTemplate(string? Name, IReadOnlyList<JsonElement>? Layouts, int ExpectedVersion);

public sealed record SetPrintTemplateVisibility(bool Visible);

public interface IPrintTemplateStore
{
    Task<IReadOnlyList<PublicPrintTemplateDto>> ListPublishedAsync(string cardType, string size, CancellationToken ct);
    Task<IReadOnlyList<PrintTemplateSummaryDto>> ListAsync(CancellationToken ct);
    Task<PrintTemplateDto> GetAsync(Guid id, CancellationToken ct);
    Task<PrintTemplateDto> CreateAsync(string name, string slug, IReadOnlyList<PrintCardDocument> layouts, Guid actorId, CancellationToken ct);
    Task<PrintTemplateDto> SaveAsync(Guid id, string name, IReadOnlyList<PrintCardDocument> layouts, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<PrintTemplateDto> PublishAsync(Guid id, Guid actorId, CancellationToken ct);
    Task<PrintTemplateDto> SetVisibleAsync(Guid id, bool visible, Guid actorId, CancellationToken ct);
}

public sealed class PrintTemplateHandler(IPrintTemplateStore store, ICurrentUser user)
{
    private const int MaxNameLength = 150;

    private Guid Actor => user.UserId is { } id && id != Guid.Empty
        ? id : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");

    public Task<IReadOnlyList<PublicPrintTemplateDto>> ListPublishedAsync(string cardType, string size, CancellationToken ct) =>
        PrintCardFormat.Find(cardType, size) is null
            ? throw Invalid("Loại hoặc khổ thiệp không hợp lệ.")
            : store.ListPublishedAsync(cardType, size, ct);

    public Task<IReadOnlyList<PrintTemplateSummaryDto>> ListAsync(CancellationToken ct) => store.ListAsync(ct);
    public Task<PrintTemplateDto> GetAsync(Guid id, CancellationToken ct) => store.GetAsync(id, ct);

    public async Task<PrintTemplateDto> CreateAsync(CreatePrintTemplate input, CancellationToken ct)
    {
        var name = Name(input.Name);
        var layouts = input.SourceId is { } source ? (await store.GetAsync(source, ct)).Layouts : input.Layouts;
        return await store.CreateAsync(name, $"{Slug(name)}-{Guid.NewGuid().ToString("N")[..8]}", Parse(layouts), Actor, ct);
    }

    public Task<PrintTemplateDto> SaveAsync(Guid id, SavePrintTemplate input, CancellationToken ct) =>
        store.SaveAsync(id, Name(input.Name), Parse(input.Layouts), input.ExpectedVersion, Actor, ct);

    public Task<PrintTemplateDto> PublishAsync(Guid id, CancellationToken ct) => store.PublishAsync(id, Actor, ct);
    public Task<PrintTemplateDto> SetVisibleAsync(Guid id, bool visible, CancellationToken ct) => store.SetVisibleAsync(id, visible, Actor, ct);

    private static string Name(string? value) => value?.Trim() is { Length: > 0 and <= MaxNameLength } name
        ? name : throw Invalid("Tên mẫu cần có từ 1 đến 150 ký tự.");

    private static List<PrintCardDocument> Parse(IReadOnlyList<JsonElement>? layouts)
    {
        if (layouts is not { Count: > 0 } || layouts.Count > PrintCardFormat.All.Count)
            throw Invalid("Mẫu cần có ít nhất một khổ thiệp.");
        var documents = layouts.Select(layout => PrintCardDocument.TryParse(layout, out var document) ? document! : throw Invalid("Bố cục thiệp giấy không hợp lệ.")).ToList();
        if (documents.DistinctBy(d => (d.CardType, d.Size)).Count() != documents.Count)
            throw Invalid("Mỗi khổ thiệp chỉ có một bố cục.");
        // A picture from one couple's album must never reach every other couple.
        if (documents.SelectMany(d => d.MediaSources).Any(source => !InvitationDocumentValidator.IsSharedAsset(source)))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "PRINT_TEMPLATE_MEDIA_NOT_SHARED", "Ảnh trong mẫu phải là ảnh có sẵn hoặc ảnh tải lên cho mẫu.");
        return documents;
    }

    private static string Slug(string name)
    {
        var slug = new StringBuilder();
        foreach (var c in name.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        var value = slug.ToString();
        value = value[..Math.Min(value.Length, 120)].Trim('-');
        return value.Length > 0 ? value : "mau-thiep-giay";
    }

    private static ApplicationProblemException Invalid(string message) => new(ProblemKind.BadRequest, "PRINT_TEMPLATE_INVALID", message);
}
