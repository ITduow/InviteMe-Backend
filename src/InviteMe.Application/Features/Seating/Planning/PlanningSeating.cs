using FluentValidation;
using InviteMe.Domain.Seating;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Seating.Planning;

public sealed record PlanningTableDto(Guid Id, string Name, int Capacity, InviteMe.Domain.Guests.GuestGroupKind? Group = null, string? Side = null, int? Row = null, int? Column = null, bool IsReserve = false, DateTimeOffset? ReserveOpenedAt = null, bool IsExtraEmergency = false, string? EmergencyReserveReason = null);
public sealed record PlanningArrivalSeatDto(Guid ArrivalId, Guid TableId, int SeatNumber, string GuestName);
public sealed record PlanningAssignmentDto(Guid GuestId, Guid TableId, int SeatNumber);
public sealed record PlanningSeatingPlace(Guid Id, Guid ReceptionInvitationId, int Position, PlanningPersonDto? Person,
    bool IsDeclined = false, bool IsCheckedIn = false, bool SeatReleased = false, bool IsWalkIn = false);
public sealed record PlanningSeatingDto(Guid WeddingId, int Version, IReadOnlyList<PlanningTableDto> Tables,
    IReadOnlyList<PlanningGuestDto> Guests, IReadOnlyList<PlanningSeatingPlace> Places, IReadOnlyList<PlanningAssignmentDto> Assignments, int BrideTablesPerRow = 2, int GroomTablesPerRow = 2, IReadOnlyList<InviteMe.Domain.Guests.GuestGroupKind>? PositionPriority = null, CanvasLayout? CanvasLayout = null, IReadOnlyList<PlanningArrivalSeatDto>? ArrivalSeats = null, int? MaxCapacity = null, SeatingBaselineMetaDto? Baseline = null);
public sealed record ChangePlanningSeating(int ExpectedVersion, string Action, Guid? TableId = null,
    string? Name = null, int? Capacity = null, IReadOnlyList<Guid>? GuestIds = null, int? SeatNumber = null,
    int? TableCount = null,
    Guid? DragToken = null, InviteMe.Domain.Guests.GuestGroupKind? Group = null, int? TargetRow = null, int? TargetColumn = null, int? BrideTablesPerRow = null, int? GroomTablesPerRow = null, string? Side = null, int? Row = null, int? Column = null, CanvasLayout? CanvasLayout = null, IReadOnlyList<Guid>? ReleaseGuestIds = null, Guid? TargetTableId = null, bool ArrivedOnly = false, bool OpenImmediately = false, string? Reason = null,
    IReadOnlyList<int>? SeatNumbers = null, string? ConflictResolution = null, bool ConfirmSwapCheckedIn = false);

public interface IPlanningSeatingStore
{
    Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct);
    Task<PlanningSeatingDto> ArrangeAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct);
    Task<PlanningSeatingDto> GenerateAsync(Guid weddingId, GenerateSeating input, CancellationToken ct);
    Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct);
    Task<PlanningSeatingDto> GetScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) => GetAsync(weddingId, ct);
    Task<PlanningSeatingDto> ChangeScopedAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) => ChangeAsync(weddingId, input, ct);
    Task<string?> GetReceptionLabelAsync(Guid weddingId, CancellationToken ct) => Task.FromResult<string?>(null);
    Task<SeatingBaselineDto?> GetBaselineScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) =>
        Task.FromResult<SeatingBaselineDto?>(null);
    Task<SeatingBaselineDto> CaptureBaselineAsync(Guid weddingId, CaptureSeatingBaseline input, CancellationToken ct) =>
        throw new NotSupportedException();
    async Task<SeatingComparisonDto> GetComparisonScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var current = await GetScopedAsync(weddingId, ct, groupScope);
        var baseline = await GetBaselineScopedAsync(weddingId, ct, groupScope);
        return SeatingComparisonEngine.Compare(baseline, current);
    }
}
public sealed class ChangePlanningSeatingValidator : AbstractValidator<ChangePlanningSeating>
{
    public ChangePlanningSeatingValidator()
    {
        When(x => x.Action == "MOVE_TABLE_SLOT", () => {
            RuleFor(x => x.TableId).NotNull();
            RuleFor(x => x.TargetRow).NotNull().InclusiveBetween(1, 100);
            RuleFor(x => x.TargetColumn).NotNull().InclusiveBetween(1, 4);
        });
        When(x => x.Action == "UPDATE_LAYOUT", () => {
            RuleFor(x => x.BrideTablesPerRow).NotNull().InclusiveBetween(1, 4);
            RuleFor(x => x.GroomTablesPerRow).NotNull().InclusiveBetween(1, 4);
        });
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Action).Must(x => x is "CREATE_TABLE" or "CREATE_TABLES" or "UPDATE_TABLE" or "DELETE_TABLE" or "MOVE_PLACES" or "SWAP_PLACES" or "MERGE_TABLES" or "MOVE_TABLE_SLOT" or "UPDATE_LAYOUT" or "UPDATE_CANVAS_LAYOUT" or "SET_RESERVE_TABLES" or "ADD_RESERVE_TABLE" or "OPEN_RESERVE_TABLE" or "REASSIGN_AT_COUNTER");
        RuleFor(x => x).Must(x => (x.Action == "UPDATE_CANVAS_LAYOUT") == (x.CanvasLayout is not null));
        RuleFor(x => x.TableId).NotEqual(Guid.Empty).When(x => x.TableId.HasValue);
        RuleFor(x => x.TargetTableId).NotEqual(Guid.Empty).When(x => x.TargetTableId.HasValue);
        RuleFor(x => x).Must(x => x.TargetTableId is null || x.Action == "MERGE_TABLES");
        RuleFor(x => x).Must(x => !x.ArrivedOnly || x.Action == "MERGE_TABLES");
        RuleFor(x => x).Must(x => !x.OpenImmediately || x.Action == "ADD_RESERVE_TABLE");
        RuleFor(x => x).Must(x => x.Reason is null || x.Action is "ADD_RESERVE_TABLE" or "REASSIGN_AT_COUNTER");
        RuleFor(x => x).Must(x => x.SeatNumbers is null || x.Action == "REASSIGN_AT_COUNTER");
        RuleFor(x => x).Must(x => x.ConflictResolution is null || x.Action == "REASSIGN_AT_COUNTER");
        RuleFor(x => x).Must(x => !x.ConfirmSwapCheckedIn || x.Action == "REASSIGN_AT_COUNTER");
        RuleFor(x => x).Must(x => x.Side is null || x.Action is "UPDATE_TABLE" or "CREATE_TABLE" or "CREATE_TABLES");
        RuleFor(x => x.Side).Must(x => x is null or "BRIDE" or "GROOM" || (x == "UNSPECIFIED"));
        RuleFor(x => x).Must(x => x.Side != "UNSPECIFIED" || x.Action == "UPDATE_TABLE");
        RuleFor(x => x).Must(x => x.Side is null or "UNSPECIFIED" ? x.Row is null && x.Column is null : (x.Row is null && x.Column is null) || (x.Row is >= 1 and <= 100 && x.Column is >= 1 and <= 4));
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value));
        RuleFor(x => x).Must(x => x.TableId.HasValue).When(x => x.Action is "UPDATE_TABLE" or "DELETE_TABLE" or "MERGE_TABLES" or "OPEN_RESERVE_TABLE" or "REASSIGN_AT_COUNTER");
        When(x => x.Action is "CREATE_TABLE" or "UPDATE_TABLE", () =>
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
            RuleFor(x => x.Capacity).NotNull().InclusiveBetween(1, 20);
        });
        RuleFor(x => x).Must(x => x.ReleaseGuestIds is null || x.Action == "MOVE_PLACES");
        When(x => x.Action == "MOVE_PLACES", () =>
        {
            RuleFor(x => x.GuestIds).Must(x => x is { Count: >= 1 and <= 500 } && x.All(id => id != Guid.Empty) && x.Distinct().Count() == x.Count);
            RuleFor(x => x.SeatNumber).GreaterThan(0).When(x => x.SeatNumber.HasValue);
            RuleFor(x => x).Must(x => x.SeatNumber is null || x.TableId.HasValue);
            When(x => x.ReleaseGuestIds is not null, () =>
            {
                RuleFor(x => x.TableId).NotNull();
                RuleFor(x => x.ReleaseGuestIds).Must(x => x is { Count: >= 1 and <= 50 } && x.All(id => id != Guid.Empty) && x.Distinct().Count() == x.Count);
                RuleFor(x => x).Must(x => x.GuestIds is null || !x.ReleaseGuestIds!.Any(id => x.GuestIds.Contains(id)));
            });
        });
        When(x => x.Action == "SWAP_PLACES", () =>
        {
            RuleFor(x => x.TableId).Null();
            RuleFor(x => x.GuestIds).Must(x => x is { Count: 2 } && x[0] != Guid.Empty && x[1] != Guid.Empty && x[0] != x[1]);
        });
        When(x => x.Action == "MERGE_TABLES", () =>
        {
            RuleFor(x => x.TargetTableId).NotNull().NotEqual(Guid.Empty);
            RuleFor(x => x).Must(x => x.TableId != x.TargetTableId);
        });
        When(x => x.Action == "SET_RESERVE_TABLES", () =>
        {
            RuleFor(x => x.TableCount).NotNull().InclusiveBetween(0, 100);
            RuleFor(x => x.Capacity).NotNull().Must(x => x is 8 or 10 or 12);
        });
        When(x => x.Action == "ADD_RESERVE_TABLE", () =>
        {
            RuleFor(x => x.TableCount).NotNull().InclusiveBetween(1, 10);
            RuleFor(x => x.Capacity).NotNull().Must(x => x is 8 or 10 or 12);
            RuleFor(x => x.Reason).MaximumLength(300).When(x => x.Reason is not null);
        });
        When(x => x.Action == "CREATE_TABLES", () =>
        {
            RuleFor(x => x.TableCount).NotNull().InclusiveBetween(1, 100);
            RuleFor(x => x.Capacity).NotNull().InclusiveBetween(1, 20);
        });
        When(x => x.Action == "REASSIGN_AT_COUNTER", () =>
        {
            RuleFor(x => x.TableId).NotNull().NotEqual(Guid.Empty);
            RuleFor(x => x.GuestIds).Must(x => x is { Count: >= 1 and <= 50 } && x.All(id => id != Guid.Empty) && x.Distinct().Count() == x.Count);
            RuleFor(x => x.SeatNumbers).Must((req, seats) =>
                seats is null ||
                (req.GuestIds is not null && seats.Count == req.GuestIds.Count && seats.Distinct().Count() == seats.Count && seats.All(n => n is >= 1 and <= 20)));
            RuleFor(x => x.ConflictResolution).Must(x => x is null || SeatConflictResolution.IsValid(x));
            RuleFor(x => x.Reason).MaximumLength(300).When(x => x.Reason is not null);
        });

    }
}
public sealed class PlanningSeatingHandler(IPlanningSeatingStore store, IWeddingPermissionService permissions,
    RequestValidation<ChangePlanningSeating> validation, IPlanningChangePublisher changes,
    InviteMe.Application.Features.Billing.IWeddingEntitlements plans)
{
    public async Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct)
    {
        if (await permissions.HasPermissionAsync(weddingId, WeddingPermission.SEATING_VIEW, ct))
        {
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
            return await store.GetScopedAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
        }
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        return await store.GetScopedAsync(weddingId, ct, null);
    }
    public async Task<SeatingExportFile> ExportExcelAsync(Guid weddingId, CancellationToken ct, bool includeComparison = true)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
        var groupScope = scope.IsWeddingWide ? null : scope.GroupIds;
        var plan = await store.GetScopedAsync(weddingId, ct, groupScope);
        var label = await store.GetReceptionLabelAsync(weddingId, ct);
        SeatingComparisonDto? comparison = null;
        if (includeComparison && plan.Baseline is not null)
            comparison = await store.GetComparisonScopedAsync(weddingId, ct, groupScope);
        var bytes = SeatingExcelExport.Build(plan, label, comparison);
        return new(bytes, $"so-do-cho-ngoi-{DateTimeOffset.UtcNow:yyyyMMdd}.xlsx");
    }
    public async Task<SeatingBaselineDto?> GetBaselineAsync(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
        return await store.GetBaselineScopedAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }
    public async Task<SeatingBaselineDto> CaptureBaselineAsync(Guid weddingId, CaptureSeatingBaseline input, CancellationToken ct)
    {
        await RequireGenerationAccess(weddingId, ct);
        var baseline = await store.CaptureBaselineAsync(weddingId, input, ct);
        await changes.PublishAsync(weddingId, new("PlanningSeatingChanged", weddingId, baseline.Meta.SourcePlanVersion), ct);
        return baseline;
    }
    public async Task<SeatingComparisonDto> GetComparisonAsync(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
        return await store.GetComparisonScopedAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }
    public async Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct)
    {
        IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null;
        if (input.Action == "REASSIGN_AT_COUNTER" &&
            !await permissions.HasPermissionAsync(weddingId, WeddingPermission.SEATING_EDIT, ct))
        {
            await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        }
        else
        {
            var editScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_EDIT, ct);
            var viewScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
            if (!viewScope.IsWeddingWide && (editScope.IsWeddingWide || !editScope.GroupIds.IsSubsetOf(viewScope.GroupIds)))
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "SEATING_SCOPE_MISMATCH", "Seating edit scope must be contained in the assigned view scope.");
            groupScope = editScope.IsWeddingWide ? null : editScope.GroupIds;
        }
        if (input.Action is "SET_RESERVE_TABLES" or "ADD_RESERVE_TABLE" or "OPEN_RESERVE_TABLE") await RequireGenerationAccess(weddingId, ct);
        if (groupScope is not null && input.Action is "MOVE_TABLE_SLOT" or "UPDATE_LAYOUT" or "UPDATE_CANVAS_LAYOUT")
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "SEATING_SUGGESTION_REQUIRES_WEDDING_SCOPE", "Automatic seating suggestions require wedding-wide seating access.");
        await validation.ValidateAsync(input, ct);
        var result = await store.ChangeScopedAsync(weddingId, input, ct, groupScope);
        await changes.PublishAsync(weddingId, new("PlanningSeatingChanged", weddingId, result.Version), ct);
        if (input.Action == "REASSIGN_AT_COUNTER")
            await changes.PublishAsync(weddingId, new("GuestCheckedIn", weddingId, result.Version), ct);
        if (input.Action is "ADD_RESERVE_TABLE" or "OPEN_RESERVE_TABLE" or "DELETE_TABLE")
            await changes.PublishAsync(weddingId, new("ReceptionArrivalChanged", weddingId, result.Version), ct);
        return result;
    }
    private async Task RequireGenerationAccess(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_EDIT, ct);
        var view = await permissions.RequireScopeAsync(weddingId, WeddingPermission.SEATING_VIEW, ct);
        if (!scope.IsWeddingWide || !view.IsWeddingWide)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "SEATING_GENERATION_REQUIRES_WEDDING_SCOPE", "Generation requires wedding-wide access.");
    }
    public async Task<SeatingArrangementPreview> ArrangePreviewAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct)
    {
        await RequireGenerationAccess(weddingId, ct);
        return SeatingArranger.Preview(await store.GetAsync(weddingId, ct), input);
    }
    public async Task<PlanningSeatingDto> ArrangeApplyAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct)
    {
        await RequireGenerationAccess(weddingId, ct);
        var result = await store.ArrangeAsync(weddingId, input, ct);
        if (result.Version != input.ExpectedVersion)
            await changes.PublishAsync(weddingId, new("PlanningSeatingChanged", weddingId, result.Version), ct);
        return result;
    }
    public async Task<SeatingGenerationPreview> GeneratePreviewAsync(Guid weddingId, GenerateSeating input, CancellationToken ct)
    {
        await RequireGenerationAccess(weddingId, ct);
        var proposal = SeatingPlanner.Generate(await store.GetAsync(weddingId, ct), input);
        await plans.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.SeatingTables, proposal.Tables.Count, ct);
        return proposal;
    }
    public async Task<PlanningSeatingDto> GenerateApplyAsync(Guid weddingId, GenerateSeating input, CancellationToken ct)
    {
        await RequireGenerationAccess(weddingId, ct);
        var result = await store.GenerateAsync(weddingId, input, ct);
        await changes.PublishAsync(weddingId, new("PlanningSeatingChanged", weddingId, result.Version), ct);
        return result;
    }
}
