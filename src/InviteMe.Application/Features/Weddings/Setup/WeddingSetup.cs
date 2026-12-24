using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Setup;

public sealed record WeddingProfileDto(
    string? GroomName = null,
    string? BrideName = null,
    string? WelcomeMessage = null,
    string? GroomParents = null,
    string? BrideParents = null,
    string? ContactPhone = null,
    DateTimeOffset? SetupCompletedAt = null);

public sealed record OnboardingReceptionInput(
    string Name,
    DateTimeOffset? StartsAt = null,
    DateTimeOffset? WelcomeAt = null,
    string? VenueName = null,
    string? VenueAddress = null,
    int? MaxCapacity = null);

public sealed record CompleteWeddingSetupInput(
    string Name,
    string Slug,
    string GroomName,
    string BrideName,
    DateTimeOffset? EventDateTime = null,
    string? WelcomeMessage = null,
    string? GroomParents = null,
    string? BrideParents = null,
    string? ContactPhone = null,
    string? CoverImageUrl = null,
    int ExpectedVersion = 1,
    IReadOnlyList<OnboardingReceptionInput>? Receptions = null);

public sealed record CreateWeddingInput(string? Name, string? Slug, DateTimeOffset? EventDateTime,
    string? VenueName, string? VenueAddress, int? Capacity, DateTimeOffset? RsvpDeadline, string? CoverImageUrl = null,
    WeddingProfileDto? Profile = null);
public sealed record UpdateWeddingInput(string? Name, string? Slug, DateTimeOffset? EventDateTime,
    string? VenueName, string? VenueAddress, int? Capacity, DateTimeOffset? RsvpDeadline,
    int ExpectedVersion, string? CoverImageUrl = null, WeddingProfileDto? Profile = null);
public sealed record WeddingSetupDto(Guid Id, string Name, string Slug, DateTimeOffset? EventDateTime,
    string? VenueName, string? VenueAddress, int? Capacity, DateTimeOffset? RsvpDeadline,
    string? CoverImageUrl, string TimeZoneId, string Status, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    bool SetupCompleted = true, bool CanEditSlugInitially = false, WeddingProfileDto? Profile = null);
public sealed record WeddingSlugAvailability(string Slug, bool Available);
public sealed record WeddingCoverImageResult(string CoverImageUrl, int Version);
public sealed record WeddingCoverUpdateResult(string? PreviousCoverImageUrl, int Version);
public sealed record StoredWeddingImage(string Key, string PublicUrl);
public sealed record ResolveWorkspaceInput(Guid? PreferredWeddingId = null, bool CoHostInviteFlow = false);
public sealed record WeddingWorkspaceResolutionDto(
    WeddingSummaryDto? PrimaryWedding,
    IReadOnlyList<WeddingSummaryDto> Workspaces,
    bool Created,
    bool RequiresSelection);

public interface IWeddingMediaStorage
{
    Task<StoredWeddingImage> SaveAsync(Guid weddingId, Stream content, string extension, CancellationToken ct);
    Task<Stream?> OpenReadAsync(Guid weddingId, string fileName, CancellationToken ct);
    Task DeleteAsync(Guid weddingId, string fileName, CancellationToken ct);
    Task DeleteWeddingAsync(Guid weddingId, CancellationToken ct);
    bool TryGetOwnedFileName(Guid weddingId, string? reference, out string fileName);
}

public interface IWeddingSetupStore
{
    Task<WeddingWorkspaceResolutionDto> ResolveWorkspaceAsync(Guid userId, ResolveWorkspaceInput input, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<WeddingSetupDto> CreateAsync(Guid ownerId, CreateWeddingInput input, string normalizedSlug, CancellationToken ct);
    Task<WeddingSetupDto?> GetAsync(Guid weddingId, CancellationToken ct);
    Task<WeddingSetupDto> UpdateAsync(Guid weddingId, UpdateWeddingInput input, string normalizedSlug, CancellationToken ct);
    Task<WeddingSetupDto> CompleteSetupAsync(Guid weddingId, CompleteWeddingSetupInput input, string normalizedSlug, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<bool> SlugAvailableAsync(string normalizedSlug, Guid? exceptWeddingId, CancellationToken ct);
    Task<WeddingCoverUpdateResult> SetCoverImageAsync(Guid weddingId, string imageUrl, int expectedVersion, Guid actorId, CancellationToken ct);
    Task<WeddingCoverUpdateResult> RemoveCoverImageAsync(Guid weddingId, int expectedVersion, Guid actorId, CancellationToken ct);
}

public static partial class WeddingSlug
{
    public const string TemporaryPrefix = "khong-gian-cuoi-";
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    { "admin", "api", "auth", "guest-invitations", "health", "hubs", "login", "register", "rsvp", "swagger", "weddings", "www" };

    public static string Normalize(string? slug) => slug?.Trim().ToLowerInvariant() ?? "";

    public static bool IsValid(string? slug)
    {
        var normalized = Normalize(slug);
        return normalized.Length is >= 3 and <= 80 && SlugPattern().IsMatch(normalized) && !Reserved.Contains(normalized);
    }

    public static string GenerateTemporary() =>
        $"{TemporaryPrefix}{Convert.ToHexStringLower(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(6))}";

    public static bool IsGeneratedTemporary(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && TemporarySlugPattern().IsMatch(Normalize(slug));

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^khong-gian-cuoi-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex TemporarySlugPattern();
}

public static class WeddingProfileJson
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static WeddingProfileDto? Read(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("profile", out var profileEl) ||
                profileEl.ValueKind != JsonValueKind.Object)
                return null;
            return Normalize(profileEl.Deserialize<WeddingProfileDto>(Json));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Write(string? existingSettingsJson, WeddingProfileDto profile)
    {
        JsonObject root;
        if (!string.IsNullOrWhiteSpace(existingSettingsJson))
        {
            try { root = JsonNode.Parse(existingSettingsJson) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { root = new JsonObject(); }
        }
        else
        {
            root = new JsonObject();
        }

        var normalized = Normalize(profile) ?? new WeddingProfileDto();
        root["profile"] = JsonSerializer.SerializeToNode(normalized, Json);
        return root.ToJsonString(Json);
    }

    public static WeddingProfileDto? Normalize(WeddingProfileDto? profile)
    {
        if (profile is null) return null;
        var normalized = new WeddingProfileDto(
            Clean(profile.GroomName),
            Clean(profile.BrideName),
            Clean(profile.WelcomeMessage),
            Clean(profile.GroomParents),
            Clean(profile.BrideParents),
            Clean(profile.ContactPhone),
            profile.SetupCompletedAt?.ToUniversalTime());
        return normalized.GroomName is null && normalized.BrideName is null &&
               normalized.WelcomeMessage is null && normalized.GroomParents is null &&
               normalized.BrideParents is null && normalized.ContactPhone is null &&
               normalized.SetupCompletedAt is null
            ? null
            : normalized;
    }

    public static bool IsSetupCompleted(string? slug, WeddingProfileDto? profile, bool hasAnyReception, bool hasWebsiteDraft) =>
        profile?.SetupCompletedAt is not null ||
        !WeddingSlug.IsGeneratedTemporary(slug) ||
        hasAnyReception ||
        hasWebsiteDraft;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class CreateWeddingInputValidator : AbstractValidator<CreateWeddingInput>
{
    public CreateWeddingInputValidator()
    {
        RuleFor(x => x.Name).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Wedding name is required.").MaximumLength(200);
        RuleFor(x => x.Slug).Must(WeddingSlug.IsValid).WithMessage("Slug must be 3–80 lowercase ASCII letters, numbers or single hyphens, and cannot be reserved.");
        RuleFor(x => x.VenueName).MaximumLength(200);
        RuleFor(x => x.VenueAddress).MaximumLength(2000);
        RuleFor(x => x.Capacity).GreaterThan(0).When(x => x.Capacity.HasValue);
        RuleFor(x => x.RsvpDeadline).Must((model, deadline) => deadline is null || model.EventDateTime is null || deadline <= model.EventDateTime)
            .WithMessage("RSVP deadline must not be after the wedding date.");
        RuleFor(x => x.CoverImageUrl).Must(IsAllowedCoverUrl).WithMessage("Cover image must be an absolute HTTPS URL.");
    }

    internal static bool IsAllowedCoverUrl(string? value) => string.IsNullOrWhiteSpace(value) ||
        value.Length <= 2048 && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    internal static bool IsGeneratedRelativeCoverPath(string? value)
    {
        const string prefix = "/media/wedding-covers/";
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var segments = value[prefix.Length..].Split('/');
        if (segments.Length != 2 || !Guid.TryParseExact(segments[0], "N", out _))
            return false;

        var fileName = segments[1];
        var extension = Path.GetExtension(fileName);
        if (extension is not (".jpg" or ".png" or ".webp"))
            return false;

        var stem = fileName[..^extension.Length];
        return stem.Length == 48 && stem.All(Uri.IsHexDigit);
    }
}

public sealed class UpdateWeddingInputValidator : AbstractValidator<UpdateWeddingInput>
{
    public UpdateWeddingInputValidator()
    {
        RuleFor(x => x.Name).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Wedding name is required.").MaximumLength(200);
        RuleFor(x => x.Slug).Must(WeddingSlug.IsValid).WithMessage("Slug must be 3–80 lowercase ASCII letters, numbers or single hyphens, and cannot be reserved.");
        RuleFor(x => x.VenueName).MaximumLength(200);
        RuleFor(x => x.VenueAddress).MaximumLength(2000);
        RuleFor(x => x.Capacity).GreaterThan(0).When(x => x.Capacity.HasValue);
        RuleFor(x => x.RsvpDeadline).Must((model, deadline) => deadline is null || model.EventDateTime is null || deadline <= model.EventDateTime)
            .WithMessage("RSVP deadline must not be after the wedding date.");
        RuleFor(x => x.CoverImageUrl)
            .Must(value => CreateWeddingInputValidator.IsAllowedCoverUrl(value) ||
                CreateWeddingInputValidator.IsGeneratedRelativeCoverPath(value))
            .WithMessage("Cover image must be an absolute HTTPS URL or a generated wedding media path.");
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        When(x => x.Profile is not null, () =>
        {
            RuleFor(x => x.Profile!.GroomName).MaximumLength(120);
            RuleFor(x => x.Profile!.BrideName).MaximumLength(120);
            RuleFor(x => x.Profile!.WelcomeMessage).MaximumLength(1000);
            RuleFor(x => x.Profile!.GroomParents).MaximumLength(200);
            RuleFor(x => x.Profile!.BrideParents).MaximumLength(200);
            RuleFor(x => x.Profile!.ContactPhone).MaximumLength(40);
        });
    }
}

public sealed class CompleteWeddingSetupInputValidator : AbstractValidator<CompleteWeddingSetupInput>
{
    public CompleteWeddingSetupInputValidator()
    {
        RuleFor(x => x.Name).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Wedding name is required.").MaximumLength(200);
        RuleFor(x => x.Slug)
            .Must(WeddingSlug.IsValid).WithMessage("Slug must be 3–80 lowercase ASCII letters, numbers or single hyphens, and cannot be reserved.")
            .Must(slug => !WeddingSlug.IsGeneratedTemporary(slug)).WithMessage("Please choose a custom wedding URL.");
        RuleFor(x => x.GroomName).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Groom name is required.").MaximumLength(120);
        RuleFor(x => x.BrideName).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Bride name is required.").MaximumLength(120);
        RuleFor(x => x.WelcomeMessage).MaximumLength(1000);
        RuleFor(x => x.GroomParents).MaximumLength(200);
        RuleFor(x => x.BrideParents).MaximumLength(200);
        RuleFor(x => x.ContactPhone).MaximumLength(40);
        RuleFor(x => x.CoverImageUrl)
            .Must(value => CreateWeddingInputValidator.IsAllowedCoverUrl(value) ||
                CreateWeddingInputValidator.IsGeneratedRelativeCoverPath(value))
            .WithMessage("Cover image must be an absolute HTTPS URL or a generated wedding media path.");
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        When(x => x.Receptions is not null, () =>
        {
            RuleFor(x => x.Receptions!.Count).LessThanOrEqualTo(3).WithMessage("You can create up to 3 starter receptions during onboarding.");
            RuleForEach(x => x.Receptions!).ChildRules(rec =>
            {
                rec.RuleFor(r => r.Name).Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("Reception name is required.")
                    .MaximumLength(LegacyReceptionLabel.MaxNameLength);
                rec.RuleFor(r => r.VenueName).MaximumLength(200);
                rec.RuleFor(r => r.VenueAddress).MaximumLength(2000);
                rec.RuleFor(r => r.MaxCapacity).GreaterThan(0).When(r => r.MaxCapacity.HasValue);
                rec.RuleFor(r => r.WelcomeAt)
                    .Must((model, welcomeAt) => welcomeAt is null || model.StartsAt is null || welcomeAt <= model.StartsAt)
                    .WithMessage("Welcome time must not be after the reception start time.");
            });
        });
    }
}

public sealed class CheckWeddingSlugValidator : AbstractValidator<string>
{
    public CheckWeddingSlugValidator() => RuleFor(x => x).Must(WeddingSlug.IsValid)
        .WithMessage("Slug must be 3–80 lowercase ASCII letters, numbers or single hyphens, and cannot be reserved.");
}

public sealed class WeddingSetupHandler(IWeddingSetupStore store, IWeddingMediaStorage mediaStorage, IWeddingPermissionService permissions,
    IWeddingAccessReader accessReader, ICurrentUser currentUser,
    RequestValidation<CreateWeddingInput> createValidation, RequestValidation<UpdateWeddingInput> updateValidation,
    RequestValidation<string> slugValidation, InviteMe.Application.Features.Guests.Planning.IPlanningChangePublisher changes,
    RequestValidation<CompleteWeddingSetupInput>? completeValidation = null)
{
    private readonly RequestValidation<CompleteWeddingSetupInput> _completeValidation =
        completeValidation ?? new RequestValidation<CompleteWeddingSetupInput>([new CompleteWeddingSetupInputValidator()]);
    public async Task<WeddingWorkspaceResolutionDto> ResolveWorkspaceAsync(ResolveWorkspaceInput? input, CancellationToken ct)
    {
        var userId = RequireUser();
        return await store.ResolveWorkspaceAsync(userId, input ?? new(), ct);
    }

    public async Task<WeddingSetupDto> CreateAsync(CreateWeddingInput input, CancellationToken ct)
    {
        await createValidation.ValidateAsync(input, ct);
        var ownerId = RequireUser();
        return await store.CreateAsync(ownerId, input, WeddingSlug.Normalize(input.Slug), ct);
    }

    public async Task<WeddingSetupDto> GetAsync(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, ct);
        return await store.GetAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
    }

    public async Task<WeddingSetupDto> UpdateAsync(Guid weddingId, UpdateWeddingInput input, CancellationToken ct)
    {
        var ownerId = RequireUser();
        var access = await accessReader.FindAsync(weddingId, ownerId, ct);
        if (access is null || !access.IsOwner(ownerId))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the wedding owner can update setup.");
        await updateValidation.ValidateAsync(input, ct);
        if (CreateWeddingInputValidator.IsGeneratedRelativeCoverPath(input.CoverImageUrl) &&
            !mediaStorage.TryGetOwnedFileName(weddingId, input.CoverImageUrl, out _))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEDDING_COVER_INVALID",
                "A relative cover image path must belong to this wedding.");
        var result = await store.UpdateAsync(weddingId, input, WeddingSlug.Normalize(input.Slug), ct);
        await changes.PublishAsync(weddingId, new("WeddingSetupChanged", weddingId, result.Version), ct);
        return result;
    }

    public async Task<WeddingSetupDto> CompleteSetupAsync(Guid weddingId, CompleteWeddingSetupInput input, CancellationToken ct)
    {
        var ownerId = RequireUser();
        var access = await accessReader.FindAsync(weddingId, ownerId, ct);
        if (access is null || !access.IsOwner(ownerId))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the wedding owner can complete initial setup.");
        await _completeValidation.ValidateAsync(input, ct);
        if (CreateWeddingInputValidator.IsGeneratedRelativeCoverPath(input.CoverImageUrl) &&
            !mediaStorage.TryGetOwnedFileName(weddingId, input.CoverImageUrl, out _))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEDDING_COVER_INVALID",
                "A relative cover image path must belong to this wedding.");
        var result = await store.CompleteSetupAsync(weddingId, input, WeddingSlug.Normalize(input.Slug), ct);
        await changes.PublishAsync(weddingId, new("WeddingSetupChanged", weddingId, result.Version), ct);
        return result;
    }

    public async Task<WeddingSlugAvailability> CheckSlugAsync(string slug, Guid? weddingId, CancellationToken ct)
    {
        await slugValidation.ValidateAsync(slug, ct);
        if (weddingId is { } id) await permissions.RequireAsync(id, WeddingPermission.WEDDING_EDIT, ct);
        var normalized = WeddingSlug.Normalize(slug);
        return new(normalized, await store.SlugAvailableAsync(normalized, weddingId, ct));
    }

    public async Task<WeddingCoverImageResult> UploadCoverImageAsync(Guid weddingId, Stream content, long length,
        int expectedVersion, long maxFileSizeBytes, string[] allowedFormats, CancellationToken ct)
    {
        var ownerId = await RequireOwner(weddingId, ct);
        if (expectedVersion <= 0) throw BadCoverRequest("EXPECTED_VERSION_REQUIRED", "A valid expectedVersion is required.");
        if (length <= 0) throw BadCoverRequest("WEDDING_COVER_EMPTY", "The image file is empty.");
        if (length > Math.Min(WeddingCoverImage.MaxBytes, maxFileSizeBytes))
            throw new ApplicationProblemException(ProblemKind.PayloadTooLarge, "WEDDING_COVER_TOO_LARGE", "The image must be 5 MB or smaller.");

        var image = await WeddingCoverImage.DetectAsync(content, ct);
        var format = image.Extension == ".jpg" ? "jpeg" : image.Extension.TrimStart('.');
        if (!allowedFormats.Contains(format, StringComparer.OrdinalIgnoreCase) &&
            !(format == "jpeg" && allowedFormats.Contains("jpg", StringComparer.OrdinalIgnoreCase)))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "WEDDING_COVER_UNSUPPORTED", "This image format is not enabled.");
        var stored = await mediaStorage.SaveAsync(weddingId, image.Content, image.Extension, ct);
        WeddingCoverUpdateResult update;
        try
        {
            update = await store.SetCoverImageAsync(weddingId, stored.PublicUrl, expectedVersion, ownerId, ct);
        }
        catch
        {
            try { await mediaStorage.DeleteAsync(weddingId, stored.Key, CancellationToken.None); }
            catch { /* Preserve the original database failure; storage reconciliation can remove this orphan. */ }
            throw;
        }

        // Media URLs are immutable. Replacing a cover unlinks it; existing published snapshots may still use the file.
        await changes.PublishAsync(weddingId, new("WeddingSetupChanged", weddingId, update.Version), ct);
        return new(stored.PublicUrl, update.Version);
    }

    public async Task<int> RemoveCoverImageAsync(Guid weddingId, int expectedVersion, CancellationToken ct)
    {
        var ownerId = await RequireOwner(weddingId, ct);
        if (expectedVersion <= 0) throw BadCoverRequest("EXPECTED_VERSION_REQUIRED", "A valid expectedVersion is required.");
        var update = await store.RemoveCoverImageAsync(weddingId, expectedVersion, ownerId, ct);
        // Removing the cover unlinks the reference without deleting snapshot media.
        await changes.PublishAsync(weddingId, new("WeddingSetupChanged", weddingId, update.Version), ct);
        return update.Version;
    }

    public async Task<Stream?> OpenCoverImageAsync(Guid weddingId, string fileName, CancellationToken ct)
    {
        var wedding = await store.GetAsync(weddingId, ct);
        if (wedding is null || wedding.Status == "ARCHIVED") return null;
        return await mediaStorage.OpenReadAsync(weddingId, fileName, ct);
    }

    private async Task<Guid> RequireOwner(Guid weddingId, CancellationToken ct)
    {
        var userId = RequireUser();
        var access = await accessReader.FindAsync(weddingId, userId, ct);
        if (access is null) throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (!access.IsOwner(userId))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the wedding owner can manage its cover image.");
        return userId;
    }

    private static ApplicationProblemException BadCoverRequest(string code, string detail) =>
        new(ProblemKind.BadRequest, code, detail);

    private Guid RequireUser() => currentUser.UserId is { } id && id != Guid.Empty ? id :
        throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");
}
