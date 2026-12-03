using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Guests.Reception;

public sealed record RecordArrival(Guid Id, string GuestName, int PeopleCount, string? Note = null, Guid? LinkedGuestId = null);
public sealed record ChangeArrival(int ExpectedVersion, string Status, string? Reason, string? GuestName = null, int? PeopleCount = null);
public sealed record AdmitArrival(int ExpectedVersion, Guid? ExistingGuestId = null, bool UseExistingPlaces = false);
public sealed record ArrivalDto(Guid Id, string GuestName, int PeopleCount, DateTimeOffset ArrivedAt, string Status,
    Guid RecordedBy, string? Note, Guid? LinkedGuestId, int OfficialCheckedIn, int Version, Guid? DecidedBy, DateTimeOffset? DecidedAt);
public sealed record ArrivalSummary(int RecordedPeople, int WaitingPeople, int NotAdmittedPeople, int ExceptionPeople,
    int OfficialCheckedIn, int ActualEntered);
public sealed record ArrivalPage(IReadOnlyList<ArrivalDto> Items, int TotalItems, int Page, ArrivalSummary Summary);
public interface IReceptionArrivalStore
{
    Task<ArrivalPage> ListAsync(Guid weddingId, int page, CancellationToken ct);
    Task<ArrivalDto> RecordAsync(Guid weddingId, RecordArrival input, Guid actor, CancellationToken ct);
    Task<ArrivalDto> ChangeAsync(Guid weddingId, Guid id, ChangeArrival input, Guid actor, CancellationToken ct);
    Task<ArrivalDto> AdmitAsync(Guid weddingId, Guid id, AdmitArrival input, Guid actor, CancellationToken ct);
    Task DeleteAsync(Guid weddingId, Guid id, int version, string reason, Guid actor, CancellationToken ct);
}

public sealed class ReceptionArrivalHandler(IReceptionArrivalStore store, IWeddingPermissionService permissions,
    IWeddingEntitlements plans, ICurrentUser user, IPlanningChangePublisher changes)
{
    private async Task Authorize(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, PlanFeature.Checkin, ct);
    }
    private static void Text(string? text, int max, bool required = false)
    {
        if ((required && string.IsNullOrWhiteSpace(text)) || !PlanningText.Valid(text, max))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "ARRIVAL_INVALID_INPUT", "Thông tin ghi nhận không hợp lệ hoặc vượt độ dài cho phép.");
    }
    public async Task<ArrivalPage> ListAsync(Guid weddingId, int page, CancellationToken ct)
    {
        await Authorize(weddingId, ct);
        if (page < 1 || page > 100000) throw new ApplicationProblemException(ProblemKind.BadRequest, "ARRIVAL_INVALID_PAGE", "Trang không hợp lệ.");
        return await store.ListAsync(weddingId, page, ct);
    }
    public async Task<ArrivalDto> RecordAsync(Guid weddingId, RecordArrival input, CancellationToken ct)
    {
        await Authorize(weddingId, ct); Text(input.GuestName, 150, true); Text(input.Note, 2000);
        if (input.Id == Guid.Empty || input.PeopleCount is < 1 or > 50)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "ARRIVAL_INVALID_INPUT", "Mỗi bản ghi cần từ 1 đến 50 người và mã thao tác hợp lệ.");
        var result = await store.RecordAsync(weddingId, input, user.UserId!.Value, ct);
        await changes.PublishAsync(weddingId, new("ReceptionArrivalChanged", result.Id), ct);
        return result;
    }
    public async Task<ArrivalDto> ChangeAsync(Guid weddingId, Guid id, ChangeArrival input, CancellationToken ct)
    {
        await Authorize(weddingId, ct); Text(input.Reason, 2000, true);
        if (input.GuestName is not null) Text(input.GuestName, 150, true);
        if (input.PeopleCount is < 1 or > 50) throw new ApplicationProblemException(ProblemKind.BadRequest, "ARRIVAL_INVALID_INPUT", "Số người phải từ 1 đến 50.");
        var result = await store.ChangeAsync(weddingId, id, input, user.UserId!.Value, ct);
        await changes.PublishAsync(weddingId, new("ReceptionArrivalChanged", id), ct);
        return result;
    }
    public async Task<ArrivalDto> AdmitAsync(Guid weddingId, Guid id, AdmitArrival input, CancellationToken ct)
    {
        await Authorize(weddingId, ct);
        var result = await store.AdmitAsync(weddingId, id, input, user.UserId!.Value, ct);
        await changes.PublishAsync(weddingId, new("GuestCheckedIn", result.LinkedGuestId!.Value), ct);
        await changes.PublishAsync(weddingId, new("PlanningWalkInAdded", result.LinkedGuestId.Value), ct);
        await changes.PublishAsync(weddingId, new("ReceptionArrivalChanged", id), ct);
        return result;
    }
    public async Task DeleteAsync(Guid weddingId, Guid id, int version, string reason, CancellationToken ct)
    {
        await Authorize(weddingId, ct); Text(reason, 2000, true);
        await store.DeleteAsync(weddingId, id, version, reason, user.UserId!.Value, ct);
        await changes.PublishAsync(weddingId, new("ReceptionArrivalChanged", id), ct);
    }
}
