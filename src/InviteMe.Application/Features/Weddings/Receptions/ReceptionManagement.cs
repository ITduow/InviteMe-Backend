using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Receptions;

public sealed record ReceptionDto(Guid Id, Guid WeddingId, string Name, WeddingReceptionStatus Status,
    DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string Timezone, string? VenueName, string? VenueAddress,
    DateTimeOffset? RsvpDeadline, int? MaxCapacity, int Version, int DefaultPartySlots = 1, bool AllowExtraSlotRequests = true,
    DateTimeOffset? RsvpOpensAt = null, bool RsvpLocked = false, string RsvpPhase = "NOT_OPEN",
    DateTimeOffset? FinalizedAt = null, Guid? FinalizedBy = null, string? FinalizedByName = null, DateTimeOffset? ReceptionStartedAt = null,
    string? InvitationTitle = null, DateTimeOffset? WelcomeAt = null, string? MapUrl = null, bool UsesNameAsInvitationTitle = true,
    bool ReadyForGuests = false, bool ReadyForPublish = false,
    bool NotifyOnReceptionStart = true, bool NotifyOnVipArrival = true, bool NotifyOnCheckInExceptions = true);
public sealed record ReceptionOperationalMetricsDto(
    Guid ReceptionId,
    string Name,
    string? InvitationTitle,
    WeddingReceptionStatus Status,
    DateTimeOffset? StartsAt,
    DateTimeOffset? WelcomeAt,
    DateTimeOffset? EndsAt,
    string Timezone,
    string? VenueName,
    string? VenueAddress,
    int? MaxCapacity,
    bool ReadyForGuests,
    bool ReadyForPublish,
    bool CanViewGuests,
    bool CanViewRsvp,
    bool CanViewCheckIn,
    int? InvitedParties,
    int? InvitedPlaces,
    int? NamedGuests,
    int? AttendingRegistrations,
    int? MaybeRegistrations,
    int? DeclinedRegistrations,
    int? UnrespondedParties,
    int? UnrespondedPlaces,
    int? CheckedInCount);
public sealed record WeddingOperationalOverviewDto(
    IReadOnlyList<ReceptionOperationalMetricsDto> Receptions,
    int TotalInvitedPartiesAcrossReceptions,
    int TotalInvitedPlacesAcrossReceptions,
    int TotalNamedRegistrationsAcrossReceptions,
    int TotalAttendingRegistrations,
    int TotalMaybeRegistrations,
    int TotalDeclinedRegistrations,
    int TotalUnrespondedParties,
    int TotalUnrespondedPlaces,
    int TotalCheckedInRegistrations);
public sealed record StartReception(int ExpectedVersion, bool EnableWalkIns = false, string? RsvpCheckInPolicy = null);
public sealed record SetReceptionRsvp(int ExpectedVersion, DateTimeOffset? OpensAt, DateTimeOffset? Deadline, bool Locked, bool? AllowExtraSlotRequests = null);
public sealed record CreateReception(string Name, DateTimeOffset? StartsAt = null,
    DateTimeOffset? EndsAt = null, string Timezone = "Asia/Ho_Chi_Minh", string? VenueName = null,
    string? VenueAddress = null, DateTimeOffset? RsvpDeadline = null, int? MaxCapacity = null, int? DefaultPartySlots = null, bool? AllowExtraSlotRequests = null,
    string? InvitationTitle = null, DateTimeOffset? WelcomeAt = null, string? MapUrl = null,
    bool? NotifyOnReceptionStart = null, bool? NotifyOnVipArrival = null, bool? NotifyOnCheckInExceptions = null)
{
    public UpdateReception Information() => new(1, Name, StartsAt, EndsAt, Timezone, VenueName, VenueAddress, RsvpDeadline, MaxCapacity, DefaultPartySlots, AllowExtraSlotRequests, InvitationTitle, WelcomeAt, MapUrl, null, NotifyOnReceptionStart, NotifyOnVipArrival, NotifyOnCheckInExceptions);
}
public sealed record ReceptionFieldChangeDto(
    string Field,
    string Label,
    string? Before,
    string? After);

public sealed record ReceptionUpdateImpactDto(
    bool RequiresConfirmation,
    IReadOnlyList<ReceptionFieldChangeDto> Changes,
    bool InvitationDesignPublished,
    int ActiveElectronicInvitationsCount,
    int SentOnlineMessagesCount,
    int HandDeliveredOrPrintedCount,
    int QueuedJobsCount,
    string StaticTextWarning,
    string SentArtifactNotice,
    string QueuedJobsNotice);

public sealed record UpdateReception(int ExpectedVersion, string Name, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt,
    string Timezone, string? VenueName, string? VenueAddress, DateTimeOffset? RsvpDeadline, int? MaxCapacity, int? DefaultPartySlots = null, bool? AllowExtraSlotRequests = null,
    string? InvitationTitle = null, DateTimeOffset? WelcomeAt = null, string? MapUrl = null, bool? ConfirmInvitationImpact = null,
    bool? NotifyOnReceptionStart = null, bool? NotifyOnVipArrival = null, bool? NotifyOnCheckInExceptions = null);

public interface IReceptionManagementStore
{
    Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct);
    Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct);
    Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, Guid actorId, CancellationToken ct);
    Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, Guid actorId, CancellationToken ct);
    Task<ReceptionUpdateImpactDto> PreviewUpdateImpactAsync(Guid weddingId, Guid receptionId, UpdateReception input, CancellationToken ct) => throw new NotSupportedException();
    Task<ReceptionDto> StartAsync(Guid weddingId, Guid receptionId, StartReception input, Guid actorId, CancellationToken ct) => throw new NotSupportedException();
    Task<ReceptionDto> SetRsvpAsync(Guid weddingId, Guid receptionId, SetReceptionRsvp input, Guid actorId, CancellationToken ct) => throw new NotSupportedException();
    Task<ReceptionFinalizationPreviewDto?> PreviewFinalizeAsync(Guid weddingId, Guid receptionId, CancellationToken ct) => throw new NotSupportedException();
    Task<ReceptionDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizeReception input, Guid actorId, CancellationToken ct) => throw new NotSupportedException();
    Task<PostReceptionSummaryDto?> GetSummaryAsync(Guid weddingId, Guid receptionId, CancellationToken ct) => throw new NotSupportedException();
    Task<WeddingOperationalOverviewDto> GetOverviewMetricsAsync(Guid weddingId, Guid actorId, IWeddingAccessReader accessReader, CancellationToken ct) => throw new NotSupportedException();
}

public sealed class CreateReceptionValidator : AbstractValidator<CreateReception>
{
    public CreateReceptionValidator()
    {
        RuleFor(x => x.Name)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Tên tiệc là bắt buộc.")
            .Must(x => x is null || x.Trim().Length <= LegacyReceptionLabel.MaxNameLength).WithMessage("Tên tiệc tối đa 120 ký tự.");
    }
}

public sealed class UpdateReceptionValidator : AbstractValidator<UpdateReception>
{
    public UpdateReceptionValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        RuleFor(x => x.Name)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Tên tiệc là bắt buộc.")
            .Must(x => x is null || x.Trim().Length <= LegacyReceptionLabel.MaxNameLength).WithMessage("Tên tiệc tối đa 120 ký tự.");
        RuleFor(x => x.InvitationTitle)
            .Must(x => string.IsNullOrWhiteSpace(x) || x.Trim().Length <= LegacyReceptionLabel.MaxInvitationTitleLength)
            .WithMessage("Tiêu đề công khai tối đa 150 ký tự.");
        RuleFor(x => x.MapUrl)
            .Must(LegacyReceptionLabel.IsSafeMapUrl)
            .WithMessage("Đường dẫn bản đồ phải là URL http/https hợp lệ.");
        RuleFor(x => x.DefaultPartySlots).InclusiveBetween(1, 10).When(x => x.DefaultPartySlots.HasValue);
        RuleFor(x => x.Timezone).Must(ValidTimezone).WithMessage("Choose a valid timezone.");
        RuleFor(x => x.VenueName).Must(x => x is null || x.Trim().Length <= 200).WithMessage("Tên địa điểm tối đa 200 ký tự.");
        RuleFor(x => x.VenueAddress).Must(x => x is null || x.Trim().Length <= 2000).WithMessage("Địa chỉ địa điểm tối đa 2000 ký tự.");
        RuleFor(x => x.MaxCapacity).GreaterThan(0).When(x => x.MaxCapacity.HasValue);
        RuleFor(x => x.WelcomeAt).Must((x, welcome) => welcome is null || x.StartsAt is null || welcome <= x.StartsAt)
            .WithMessage("Giờ đón khách phải trước hoặc bằng giờ khai tiệc.");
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
    RequestValidation<UpdateReception> updates, IPlanningChangePublisher changes)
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
        var created = await store.CreateAsync(weddingId, input, actor, ct);
        await changes.PublishAsync(weddingId, new("ReceptionCreated", created.Id, created.Version), ct);
        return created;
    }
    public async Task<ReceptionUpdateImpactDto> PreviewUpdateImpactAsync(Guid weddingId, Guid receptionId, UpdateReception input, CancellationToken ct)
    {
        await RequireOwner(weddingId, ct);
        await updates.ValidateAsync(input, ct);
        return await store.PreviewUpdateImpactAsync(weddingId, receptionId, input, ct);
    }

    public async Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        await updates.ValidateAsync(input, ct);
        var updated = await store.UpdateAsync(weddingId, receptionId, input, actor, ct);
        await changes.PublishAsync(weddingId, new("ReceptionUpdated", updated.Id, updated.Version), ct);
        return updated;
    }
    public async Task<ReceptionDto> StartAsync(Guid weddingId, Guid receptionId, StartReception input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        if (input.RsvpCheckInPolicy is not (null or InviteMe.Domain.Rsvps.WeddingRsvpSettings.CheckInRequired or InviteMe.Domain.Rsvps.WeddingRsvpSettings.CheckInOptional))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_CHECKIN_POLICY", "Quy tắc cho khách chưa trả lời không hợp lệ.");
        var result = await store.StartAsync(weddingId, receptionId, input, actor, ct);
        await changes.PublishAsync(weddingId, new("ReceptionStarted", receptionId, result.Version), ct);
        return result;
    }
    public async Task<ReceptionDto> SetRsvpAsync(Guid weddingId, Guid receptionId, SetReceptionRsvp input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        if (input.ExpectedVersion <= 0) throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVALID_VERSION", "Hãy tải lại thông tin tiệc.");
        var updated = await store.SetRsvpAsync(weddingId, receptionId, input, actor, ct);
        await changes.PublishAsync(weddingId, new("ReceptionRsvpWindowChanged", updated.Id, updated.Version), ct);
        return updated;
    }
    public async Task<ReceptionFinalizationPreviewDto> PreviewFinalizeAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await RequireOwner(weddingId, ct);
        return await store.PreviewFinalizeAsync(weddingId, receptionId, ct) ?? throw Missing();
    }
    public async Task<ReceptionDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizeReception input, CancellationToken ct)
    {
        var actor = await RequireOwner(weddingId, ct);
        if (input.ExpectedVersion <= 0) throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVALID_VERSION", "Hãy tải lại thông tin tiệc.");
        var finalized = await store.FinalizeAsync(weddingId, receptionId, input, actor, ct);
        await changes.PublishAsync(weddingId, new("ReceptionFinalized", finalized.Id, finalized.Version), ct);
        return finalized;
    }
    public async Task<PostReceptionSummaryDto> GetSummaryAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, ct);
        var grant = await access.FindAsync(weddingId, current.UserId!.Value, ct);
        if (grant is null || !grant.AllowsReception(receptionId)) throw Missing();
        var summary = await store.GetSummaryAsync(weddingId, receptionId, ct) ?? throw Missing();
        // Desk staff open this page too: gift figures are only for people who may see the gift book.
        return await permissions.HasPermissionAsync(weddingId, WeddingPermission.GIFT_VIEW, ct) ? summary : summary with { GiftSummary = null };
    }
    public async Task<WeddingOperationalOverviewDto> GetOverviewMetricsAsync(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, ct);
        var actor = current.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated,
            "AUTHENTICATION_REQUIRED", "Sign in first.");
        return await store.GetOverviewMetricsAsync(weddingId, actor, access, ct);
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
