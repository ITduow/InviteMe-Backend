using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Receptions;

public sealed record ReceptionDto(Guid Id, Guid WeddingId, WeddingReceptionType Type, WeddingReceptionStatus Status,
    DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string Timezone, string? VenueName, string? VenueAddress,
    DateTimeOffset? RsvpDeadline, int? MaxCapacity, int Version);
public sealed record CreateReception(WeddingReceptionType Type, DateTimeOffset? StartsAt = null,
    DateTimeOffset? EndsAt = null, string Timezone = "Asia/Ho_Chi_Minh", string? VenueName = null,
    string? VenueAddress = null, DateTimeOffset? RsvpDeadline = null, int? MaxCapacity = null)
{
    public UpdateReception Information() => new(1, StartsAt, EndsAt, Timezone, VenueName, VenueAddress, RsvpDeadline, MaxCapacity);
}
public sealed record UpdateReception(int ExpectedVersion, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt,
    string Timezone, string? VenueName, string? VenueAddress, DateTimeOffset? RsvpDeadline, int? MaxCapacity);

public interface IReceptionManagementStore
{
    Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct);
    Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct);
    Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, Guid actorId, CancellationToken ct);
    Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, Guid actorId, CancellationToken ct);
}

public sealed class CreateReceptionValidator : AbstractValidator<CreateReception>
{
    public CreateReceptionValidator() => RuleFor(x => x.Type).Must(x =>
        x is WeddingReceptionType.GROOM or WeddingReceptionType.BRIDE or WeddingReceptionType.JOINT);
}

public sealed class UpdateReceptionValidator : AbstractValidator<UpdateReception>
{
    public UpdateReceptionValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        RuleFor(x => x.Timezone).Must(ValidTimezone).WithMessage("Choose a valid timezone.");
        RuleFor(x => x.VenueName).MaximumLength(200);
        RuleFor(x => x.VenueAddress).MaximumLength(2000);
        RuleFor(x => x.MaxCapacity).GreaterThan(0).When(x => x.MaxCapacity.HasValue);
        RuleFor(x => x.EndsAt).Must((x, end) => end is null || x.StartsAt.HasValue && end > x.StartsAt)
            .WithMessage("End must follow start.");
        RuleFor(x => x.RsvpDeadline).Must((x, deadline) => deadline is null || x.StartsAt is null || deadline <= x.StartsAt)
            .WithMessage("RSVP deadline must not follow the reception start.");
    }
    private static bool ValidTimezone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100) return false;
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(value); return true; }
        catch (TimeZoneNotFoundException) { return false; }
        catch (InvalidTimeZoneException) { return false; }
    }
}

public sealed class ReceptionManagementHandler(IReceptionManagementStore store, IWeddingPermissionService permissions,
    IWeddingAccessReader access, ICurrentUser current, RequestValidation<CreateReception> creates,
    RequestValidation<UpdateReception> updates)
{
    public async Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, ct);
        var grant = await access.FindAsync(weddingId, current.UserId!.Value, ct);
        var receptions = await store.ListAsync(weddingId, ct);
        return grant?.ReceptionIds is null ? receptions : receptions.Where(r => grant.AllowsReception(r.Id)).ToArray();
    }
    public async Task<ReceptionDto> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, ct);
        var grant = await access.FindAsync(weddingId, current.UserId!.Value, ct);
        if (grant is null || !grant.AllowsReception(receptionId)) throw Missing();
        return await store.GetAsync(weddingId, receptionId, ct) ?? throw Missing();
    }
    public async Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        await creates.ValidateAsync(input, ct);
        await updates.ValidateAsync(input.Information(), ct);
        return await store.CreateAsync(weddingId, input, actor, ct);
    }
    public async Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        await updates.ValidateAsync(input, ct);
        return await store.UpdateAsync(weddingId, receptionId, input, actor, ct);
    }
    // No deletion admission is implemented until all downstream cleanup and recovery checks pass.
    public async Task RejectDeletionAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await RequireOwner(weddingId, ct);
        _ = await store.GetAsync(weddingId, receptionId, ct) ?? throw Missing();
        throw new ApplicationProblemException(ProblemKind.Unavailable, "RECEPTION_DELETION_DISABLED",
            "Permanent reception deletion is not available yet.");
    }
    private async Task<Guid> RequireOwner(Guid weddingId, CancellationToken ct)
    {
        var actor = current.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated,
            "AUTHENTICATION_REQUIRED", "Sign in first.");
        var scope = await access.FindAsync(weddingId, actor, ct);
        if (scope is null || !scope.IsOwner(actor))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
                "Only the wedding owner can manage receptions.");
        return actor;
    }
    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
}
