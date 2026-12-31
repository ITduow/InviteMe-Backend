using FluentValidation;
using System.Text.Json.Serialization;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Guests;

namespace InviteMe.Application.Features.Guests.Planning;

public sealed record PlanningImportReceptionAllocation(Guid ReceptionId, int ExpectedPeople, IReadOnlyList<int>? MemberRowNumbers = null);
public sealed record PlanningImportMember(int RowNumber, string FullName, string? Phone = null, string? Email = null, string? Honorific = null, string? Side = null, GuestGroupKind? Group = null, string? Note = null);
public sealed record PlanningRow(int RowNumber, string? RecipientName, string? Honorific = null,
    int? ExpectedPeople = null, string? Side = null,
    GuestGroupKind? Group = null, string? Phone = null, string? Note = null, string? Email = null,
    IReadOnlyList<PlanningImportReceptionAllocation>? ReceptionAllocations = null,
    IReadOnlyList<PlanningImportMember>? Members = null);
public sealed record PlanningImport(IReadOnlyList<PlanningRow?>? Rows, string? PreviewToken = null,
    IReadOnlyList<PlanningImportDecision>? Decisions = null,
    IReadOnlyList<Guid>? DefaultReceptionIds = null);
public sealed record PlanningImportMemberUpdate(Guid GuestId, IReadOnlyList<string> SelectedFields, string? FullName = null, string? Phone = null, string? Email = null);
public sealed record PlanningImportDecision(int RowNumber, string Action, Guid? TargetGuestId = null,
    int? ExpectedVersion = null, IReadOnlyList<string>? SelectedFields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PlanningRow? UpdateValues = null, bool AllowSharedContact = false, bool AddMissingMembers = false, Guid? TargetMemberId = null,
    IReadOnlyList<int>? AddMissingMemberRowNumbers = null, IReadOnlyList<Guid>? IncludeExistingMemberIds = null,
    IReadOnlyList<PlanningImportMemberUpdate>? MemberUpdates = null);
public sealed record PlanningSkippedRow(int RowNumber, string Action = "SKIP");
public sealed record ImportIssue(int RowNumber, string Field, string Code, string Message);
public sealed record PlanningImportedRow(int RowNumber, Guid GuestId, int ExpectedPeople, string Action = "CREATE_SEPARATE");
public sealed record PlanningImportResult(Guid ImportId, int CreatedGuestCount, int CreatedPlaceCount,
    IReadOnlyList<PlanningImportedRow> Items, IReadOnlyList<ImportIssue> Warnings,
    int SkippedCount = 0, IReadOnlyList<PlanningSkippedRow>? Skipped = null,
    int UpdatedGuestCount = 0, int NoChangeCount = 0, IReadOnlyList<PlanningImportedRow>? Updated = null,
    IReadOnlyList<PlanningImportedRow>? NoChange = null, IReadOnlyList<PlanningImportTaskDto>? Tasks = null);
public sealed record PlanningImportTaskDto(Guid Id, Guid GuestId, string RecipientName, string Kind,
    string Reason, string Path, DateTimeOffset? ResolvedAt);
public sealed record PlanningImportOutcome(PlanningImportResult? Result, IReadOnlyList<ImportIssue> Errors, bool Replayed = false);
public sealed record PlanningPersonDto(Guid Id, string FullName, string Role, string AttendanceStatus);
public sealed record PlanningPlaceDto(Guid Id, PlanningPersonDto? Person);
public sealed record PlanningGuestDto(Guid Id, int Version, string RecipientName, string? Honorific,
    int ExpectedPeople, string Side, GuestGroupKind Group, string? Phone, string? Note, string? Email = null,
    string? InvitationPath = null, DateTimeOffset? ArchivedAt = null, bool PossibleDuplicate = false, string? RsvpStatus = null,
    Guid? ReceptionId = null, Guid? ThankYouIdentityId = null, string? ThankYouSendStatus = null, Guid? PartyId = null,
    bool InvitationSent = false, bool HandDelivered = false, DateTimeOffset? HandDeliveredAt = null,
    string DeliveryPreference = "UNASSIGNED", DateTimeOffset? PrintedExportedAt = null, DateTimeOffset? LinkSharedAt = null);
public sealed record PlanningGuestDetail(PlanningGuestDto Guest, IReadOnlyList<PlanningPlaceDto> Places);
public sealed record LocalDuplicateCandidateDto(Guid PartyId, Guid? GuestId, string RecipientName, string? Phone,
    string? Email, GuestGroupKind Group, IReadOnlyList<string> MatchedFields, IReadOnlyList<string> ConflictingFields);
public sealed record UpdatePlanningGuest(int ExpectedVersion, string RecipientName, string? Honorific, string Side,
    GuestGroupKind Group, string? Phone, string? Note, string? Email, bool ConfirmDuplicate = false);
public static class GuestPlanningLimits
{
    public const int MaxPartyPlacesPerReception = 12;
    public const int DietaryNoteMaxLength = 200;
    public const string DietaryNoteLimitMessage = "Ghi chú ăn uống / dị ứng tối đa 200 ký tự.";
    public const string PartyPlacesLimitMessage = "Mỗi nhóm chỉ được tối đa 12 khách tại một tiệc.";
}

public sealed record CreatePlanningGuest(string RecipientName, string? Honorific = null, 
    int ExpectedPeople = 0, string Side = "UNSPECIFIED", GuestGroupKind Group = GuestGroupKind.OTHER, string? Phone = null,
    string? Note = null, string? Email = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManualGuestInvitations? Invitations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Companions = null,
    bool ConfirmDuplicate = false, IReadOnlyList<GuestContactInput>? MemberDetails = null, string? DietaryNote = null);
public sealed record GuestContactInput(string FullName, string? Honorific = null, string? Phone = null, string? Email = null, string? Side = null, GuestGroupKind? Group = null, string? Note = null, string? DietaryNote = null);
public sealed record ManualGuestInvitations(IReadOnlyList<string> Companions, IReadOnlyList<ManualReceptionInvitation> Receptions);
public sealed record ManualReceptionInvitation(Guid ReceptionId, IReadOnlyList<int> CompanionIndexes, int UnnamedPlaces)
{
    public int Places => 1 + CompanionIndexes.Count + UnnamedPlaces;
}
public sealed record CreatePlanningGuestOutcome(PlanningGuestDto Guest, bool Replayed = false);
public sealed record ArchivePlanningGuestResult(Guid Id, int Version, DateTimeOffset ArchivedAt);
public sealed record RevokeGuestInvitationToken(int ExpectedVersion);
public sealed record RevokeGuestInvitationTokenResultDto(Guid GuestId, int Version, string InvitationPath, DateTimeOffset RevokedAt,
    bool HadPrintedCard = false);
public sealed record PlanningGroupList(bool IsWeddingWide, IReadOnlyList<GuestGroupKind> Items);
public sealed record PlanningGuestQuery(int Page = 1, int PageSize = 20, string? Search = null, string? Side = null,
    GuestGroupKind? Group = null, bool ArchivedOnly = false);
public sealed class UpdatePlanningGuestValidator : AbstractValidator<UpdatePlanningGuest>
{
    public UpdatePlanningGuestValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(1);
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150, required: true));
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50));
        RuleFor(x => x.Side).Must(PlanningText.ValidSide);
        RuleFor(x => x.Group).IsInEnum();
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000));
        RuleFor(x => x.Email).Must(x => PlanningText.Valid(x, 254) && (string.IsNullOrWhiteSpace(x) || new global::System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(x)));
    }
}
public sealed record PlanningGuestPage(IReadOnlyList<PlanningGuestDto> Items, int Page, int PageSize, int TotalItems);
public sealed record PlanningCapacityDto(int? Remaining, int? Limit, int Allocated = 0);
public sealed record ManualGuestCapacityDto(int? WeddingRemaining, int? PlanRemaining, IReadOnlyDictionary<Guid, int?> ReceptionRemaining);

public sealed record WeddingGuestReceptionStatusDto(Guid ReceptionId, string ReceptionType, Guid? ReceptionInvitationId,
    int ExpectedPeople, string? RsvpStatus, int ConfirmedPartySize, int MaybePartySize, string? InvitationPath,
    bool InvitationSent = false, string Phase = "NOT_OPEN", DateTimeOffset? RsvpDeadline = null, int UnnamedSlots = 0, int UnnamedConfirmed = 0, int Version = 0, bool LockedSeparately = false, int DeclinedPartySize = 0, int UnregisteredSlots = 0,
    bool HandDelivered = false, DateTimeOffset? HandDeliveredAt = null, int AdditionalGuestAllowance = 0,
    string DeliveryPreference = "UNASSIGNED", DateTimeOffset? PrintedExportedAt = null, DateTimeOffset? LinkSharedAt = null);
public sealed record WeddingGuestMemberDto(string Key, string FullName, string Role, IReadOnlyDictionary<Guid, string> StatusByReception,
    string? Phone = null, string? Email = null, string? Honorific = null, string? Side = null, GuestGroupKind? Group = null, string? Note = null, string? DietaryNote = null);
public sealed record WeddingGuestRowDto(Guid Id, int Version, string RecipientName, string? Honorific,
    string Side, GuestGroupKind Group, string? Phone, string? Email, string? Note,
    int TotalSlots, int TotalConfirmed,
    IReadOnlyList<WeddingGuestReceptionStatusDto> Receptions,
    IReadOnlyList<WeddingGuestMemberDto> Members,
    string? InvitationPath = null, bool Published = false, string? PartyName = null);
public sealed record WeddingGuestListSummaryDto(int TotalGuests, int TotalInvitations, int TotalSlots,
    int TotalConfirmed, int AttendingCount, int MaybeCount, int DeclinedCount, int PendingCount, int NamedGuests = 0,
    int IncompleteRsvpParties = 0, int IncompleteRsvpSlots = 0, int UniqueAttendingGuests = 0,
    int FilteredSlots = 0, int ArchivedParties = 0);
public sealed record WeddingGuestListPage(WeddingGuestListSummaryDto Summary,
    IReadOnlyList<WeddingGuestRowDto> Items, int Page, int PageSize, int TotalItems);
public sealed record SetWeddingGuestReceptions(IReadOnlyList<PlanningImportReceptionAllocation> Allocations, int? ExpectedVersion = null, IReadOnlyDictionary<Guid, int>? ReceptionVersions = null);
public sealed record ToggleMemberReception(string MemberKey, Guid ReceptionId, bool Invited, string? AttendanceStatus = null, int? ExpectedVersion = null);

public sealed record RenameParty(int ExpectedVersion, string? Name);
public sealed record UpdateParty(int ExpectedVersion, string? RecipientName, string? Honorific, string Side, GuestGroupKind Group, string? Phone, string? Email, string? Note, Guid? MemberId = null, bool ConfirmDuplicate = false, string? DietaryNote = null);

public sealed record CopyGuestDecision(Guid SourcePartyId, string Action);
public sealed record CopyGuestsRequest(
    Guid SourceReceptionId,
    IReadOnlyList<Guid>? PartyIds = null,
    bool CopyContacts = true,
    bool CopyMembers = false,
    bool KeepExpectedPeople = false,
    GuestGroupKind? TargetGroupOverride = null,
    IReadOnlyList<CopyGuestDecision>? Decisions = null);
public sealed record CopyGuestPreviewRowDto(
    Guid SourcePartyId,
    Guid SourceInvitationId,
    string RecipientName,
    string? Honorific,
    string Side,
    GuestGroupKind SourceGroup,
    GuestGroupKind EffectiveTargetGroup,
    string? Phone,
    string? Email,
    int SourceExpectedPeople,
    int TargetExpectedPeople,
    IReadOnlyList<string> CopiedMembers,
    string Status,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<LocalDuplicateCandidateDto> TargetDuplicates,
    string? ErrorCode = null,
    string? ErrorMessage = null);
public sealed record CopyGuestsPreviewDto(
    Guid SourceReceptionId,
    string SourceReceptionName,
    Guid TargetReceptionId,
    string TargetReceptionName,
    int TotalParties,
    int ProposedPlaces,
    int? QuotaRemaining,
    int? TargetCapacityRemaining,
    int? WeddingCapacityRemaining,
    IReadOnlyList<CopyGuestPreviewRowDto> Rows);
public sealed record CopyGuestsResultDto(
    Guid CopyBatchId,
    Guid SourceReceptionId,
    Guid TargetReceptionId,
    int CreatedPartyCount,
    int CreatedPlaceCount,
    int SkippedCount,
    IReadOnlyList<Guid> CreatedInvitationIds);
public sealed record CopyGuestsOutcome(CopyGuestsResultDto Result, bool Replayed = false);

public interface IGuestPlanningStore
{
    Task<PlanningCapacityDto> CapacityAsync(Guid weddingId, CancellationToken ct);
    Task<ManualGuestCapacityDto> ManualCapacityAsync(Guid weddingId, CancellationToken ct) => throw new NotSupportedException();
    Task<IReadOnlyList<PlanningImportTaskDto>> ImportTasksAsync(Guid weddingId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null) => throw new NotSupportedException();
    Task ResolveImportTaskAsync(Guid weddingId, Guid taskId, bool resolved, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null) => throw new NotSupportedException();
    Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null) => throw new NotSupportedException();
    Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, Guid key, CreatePlanningGuest input, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null);
    Task<ArchivePlanningGuestResult> ArchiveAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null);
    Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct);
    Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope) => ImportAsync(weddingId, key, input, actorId, ct);
    Task<PlanningGuestPage> ListAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.GuestGroupKind? group, CancellationToken ct);
    Task<PlanningGuestPage> ListScopedAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.GuestGroupKind? group, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) =>
        ListAsync(weddingId, page, pageSize, search, side, group, ct);
    Task<PlanningGuestPage> ListByArchiveStatusAsync(Guid weddingId, int page, int pageSize, string? search, string? side,
        InviteMe.Domain.Guests.GuestGroupKind? group, bool archivedOnly, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) =>
        ListScopedAsync(weddingId, page, pageSize, search, side, group, ct, groupScope);
    Task<IReadOnlyList<GuestGroupKind>> ListGroupsAsync(Guid weddingId, CancellationToken ct,
        IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null);
    Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct);
    Task<PlanningGuestDetail> DetailWithArchiveAsync(Guid weddingId, Guid guestId, bool includeArchived, CancellationToken ct) =>
        DetailAsync(weddingId, guestId, ct);
    Task<PlanningGuestDto> UpdateAsync(Guid weddingId, Guid guestId, UpdatePlanningGuest input, Guid actorId, CancellationToken ct,
        IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null, bool confirmDuplicate = false) => throw new NotSupportedException();
    Task<WeddingGuestRowDto> GetPartyAsync(Guid weddingId, Guid partyId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<WeddingGuestRowDto> RenamePartyAsync(Guid weddingId, Guid partyId, RenameParty input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task RemovePartyMemberAsync(Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<PartyMemberDto> CreatePartyMemberAsync(Guid weddingId, Guid partyId, CreatePartyMember input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<WeddingGuestListPage> ListWeddingGuestsAsync(Guid weddingId, int page, int pageSize, string? search,
        string? side, GuestGroupKind? group, Guid? receptionId, string? status, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null,
        string? delivery = null) => throw new NotSupportedException();
    Task<WeddingGuestRowDto> SetWeddingGuestReceptionsAsync(Guid weddingId, Guid weddingGuestId,
        SetWeddingGuestReceptions input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<WeddingGuestRowDto> ToggleMemberReceptionAsync(Guid weddingId, Guid weddingGuestId,
        ToggleMemberReception input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<string> ExportCsvAsync(Guid weddingId, PlanningGuestQuery query, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null) => throw new NotSupportedException();
    Task<CopyGuestsPreviewDto> PreviewCopyAsync(Guid weddingId, CopyGuestsRequest input, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? sourceGroupScope = null, IReadOnlySet<GuestGroupKind>? targetGroupScope = null,
        bool canViewTargetContacts = true) => throw new NotSupportedException();
    Task<CopyGuestsOutcome> CopyAsync(Guid weddingId, Guid key, CopyGuestsRequest input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? sourceGroupScope = null, IReadOnlySet<GuestGroupKind>? targetGroupScope = null) => throw new NotSupportedException();
    Task<RevokeGuestInvitationTokenResultDto> RevokeInvitationTokenAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<GuestGroupKind>? groupScope = null) => throw new NotSupportedException();
}

public sealed class GuestPlanningHandler(IGuestPlanningStore store, IWeddingPermissionService permissions,
    RequestValidation<PlanningImport> imports, RequestValidation<PlanningGuestQuery> queries,
    RequestValidation<UpdatePlanningGuest> updates, RequestValidation<CreatePlanningGuest> creates,
    ICurrentUser current, IPlanningChangePublisher changes,
    InviteMe.Application.Features.Weddings.Receptions.ReceptionExecutionContext? receptionContext = null)
{
    private async Task<WeddingGuestRowDto> VisibleParty(Guid weddingId, WeddingGuestRowDto row, CancellationToken ct)
        => await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct) ? row : row with { InvitationPath = null, Receptions = row.Receptions.Select(r => r with { InvitationPath = null }).ToArray() };
    public async Task<WeddingGuestRowDto> GetPartyAsync(Guid weddingId, Guid partyId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        var row = await store.GetPartyAsync(weddingId, partyId, ct, scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        if (!scope.IsWeddingWide && row.Members.Any(m => !scope.GroupIds.Contains(m.Group ?? row.Group))) throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GUEST_NOT_FOUND", "Không tìm thấy nhóm khách.");
        if (scope.IsReceptionRestricted)
        {
            var allowedReceptions = row.Receptions.Where(r => scope.AllowsReception(r.ReceptionId)).ToArray();
            if (!allowedReceptions.Any(r => r.ReceptionInvitationId.HasValue))
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GUEST_NOT_FOUND", "Không tìm thấy nhóm khách.");
            var allowedSet = allowedReceptions.Select(r => r.ReceptionId).ToHashSet();
            var members = row.Members.Select(m => m with
            {
                StatusByReception = m.StatusByReception.Where(kv => allowedSet.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
            }).ToArray();
            row = row with
            {
                InvitationPath = null,
                Receptions = allowedReceptions,
                Members = members,
                TotalSlots = allowedReceptions.Sum(r => r.ExpectedPeople),
                TotalConfirmed = allowedReceptions.Sum(r => r.ConfirmedPartySize)
            };
        }
        return await VisibleParty(weddingId, row, ct);
    }
    public async Task<WeddingGuestRowDto> RenamePartyAsync(Guid weddingId, Guid partyId, RenameParty input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        if (!PlanningText.Valid(input.Name, 150))
            throw new ValidationException([new("Name", "Tên nhóm tối đa 150 ký tự, không bắt đầu bằng =, +, @ hoặc -.")]);
        var result = await store.RenamePartyAsync(weddingId, partyId, input, current.UserId!.Value, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", partyId), ct);
        return await VisibleParty(weddingId, result, ct);
    }

    public async Task<WeddingGuestRowDto> UpdatePartyAsync(Guid weddingId, Guid partyId, UpdateParty input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        await updates.ValidateAsync(new(input.ExpectedVersion, input.MemberId.HasValue ? input.RecipientName ?? "" : "Group", input.Honorific, input.Side, input.Group, input.Phone, input.Note, input.Email, input.ConfirmDuplicate), ct);
        RequireDietaryNoteFits(input.DietaryNote);
        if (!scope.IsWeddingWide && !scope.GroupIds.Contains(input.Group))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GROUP_NOT_FOUND", "Nhóm khách nằm ngoài phạm vi được phân quyền.");
        var result = await store.UpdatePartyAsync(weddingId, partyId, input, current.UserId!.Value, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", partyId), ct);
        return await VisibleParty(weddingId, result, ct);
    }
    public async Task RemovePartyMemberAsync(Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        await store.RemovePartyMemberAsync(weddingId, partyId, memberId, expectedVersion, current.UserId!.Value, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", partyId), ct);
    }
    public async Task<PartyMemberDto> CreatePartyMemberAsync(Guid weddingId, Guid partyId, CreatePartyMember input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        if (input.RequestId == Guid.Empty || !PlanningText.Valid(input.FullName, 150, required: true))
            throw new ValidationException("Provide a request ID and a valid name of 1-150 characters.");
        await updates.ValidateAsync(new(1, input.FullName, input.Honorific, input.Side ?? "UNSPECIFIED", input.Group ?? GuestGroupKind.OTHER, input.Phone, input.Note, input.Email), ct);
        RequireDietaryNoteFits(input.DietaryNote);
        var result = await store.CreatePartyMemberAsync(weddingId, partyId, input with { FullName = PlanningText.Clean(input.FullName) }, current.UserId!.Value, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", partyId), ct);
        return result;
    }
    private static void RequireDietaryNoteFits(string? note)
    {
        if (!PlanningText.ValidDietaryNote(note))
            throw new ValidationException([new("DietaryNote", GuestPlanningLimits.DietaryNoteLimitMessage)]);
    }
    private async Task RequireImportAccess(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        if (!scope.IsWeddingWide || scope.IsReceptionRestricted) throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "GUEST_IMPORT_REQUIRES_WEDDING_SCOPE", "Requires wedding-wide guest edit access.");
        var view = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        if (!view.IsWeddingWide || view.IsReceptionRestricted) throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "GUEST_IMPORT_REQUIRES_WEDDING_SCOPE", "Requires wedding-wide guest view access.");
    }
    private void RequireScopedReceptionIfEnabled(string message)
    {
        if (receptionContext?.Enabled == true && !receptionContext.ReceptionId.HasValue)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule,
                "RECEPTION_SCOPE_REQUIRED",
                message);
    }

    private static IReadOnlyList<ImportIssue> ValidateSingleReceptionImportPayload(PlanningImport input, Guid targetReceptionId)
    {
        var issues = new List<ImportIssue>();
        if (input.DefaultReceptionIds is { Count: > 0 } defaults && defaults.Any(id => id != targetReceptionId))
            issues.Add(new(0, "defaultReceptionIds", "RECEPTION_SCOPE_MISMATCH", "Mỗi lần nhập Excel chỉ áp dụng cho đúng buổi tiệc đang chọn."));
        foreach (var row in input.Rows ?? [])
        {
            if (row?.ReceptionAllocations is { Count: > 0 } allocations && allocations.Any(a => a is null || a.ReceptionId != targetReceptionId))
                issues.Add(new(row.RowNumber, "receptionAllocations", "RECEPTION_SCOPE_MISMATCH", "Không hỗ trợ phân bổ nhiều tiệc trong một lần nhập Excel."));
        }
        foreach (var decision in input.Decisions ?? [])
        {
            if (decision is not null && decision.Action is not ("CREATE_SEPARATE" or "SKIP"))
                issues.Add(new(decision.RowNumber, "action", "IMPORT_ACTION_NOT_SUPPORTED", "Nhập Excel theo tiệc chỉ hỗ trợ Tạo mới hoặc Bỏ qua."));
        }
        return issues;
    }

    public async Task<IReadOnlyList<PlanningImportTaskDto>> ImportTasksAsync(Guid weddingId, CancellationToken ct)
    {
        if (receptionContext?.Enabled == true)
        {
            RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc để xem tác vụ nhập danh sách.");
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
            return await store.ImportTasksAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
        }
        await RequireImportAccess(weddingId, ct);
        return await store.ImportTasksAsync(weddingId, ct);
    }
    public async Task ResolveImportTaskAsync(Guid weddingId, Guid taskId, bool resolved, CancellationToken ct)
    {
        if (receptionContext?.Enabled == true)
        {
            RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc để cập nhật tác vụ nhập danh sách.");
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            await store.ResolveImportTaskAsync(weddingId, taskId, resolved, ct, scope.IsWeddingWide ? null : scope.GroupIds);
            return;
        }
        await RequireImportAccess(weddingId, ct);
        await store.ResolveImportTaskAsync(weddingId, taskId, resolved, ct);
    }
    public async Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct)
    {
        IReadOnlySet<GuestGroupKind>? groupScope = null;
        if (receptionContext?.Enabled == true)
        {
            RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc đích để kiểm tra file nhập khách mời.");
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            groupScope = scope.IsWeddingWide ? null : scope.GroupIds;
        }
        else
        {
            if (input.Decisions?.Any(x => x?.Action is "UPDATE" or "ALLOCATE_EXISTING") == true) await RequireImportAccess(weddingId, ct);
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            if (!scope.IsWeddingWide || scope.IsReceptionRestricted)
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden,
                    "GUEST_IMPORT_REQUIRES_WEDDING_SCOPE", "Guest import requires wedding-wide guest edit access.");
        }
        try { await imports.ValidateAsync(input, ct); }
        catch (ValidationException error)
        {
            return new(null, null, [], PlanningImportValidator.Issues(input, error.Errors), null, 0);
        }
        if (receptionContext?.Enabled == true && receptionContext.ReceptionId is { } scopedRecId)
        {
            var payloadIssues = ValidateSingleReceptionImportPayload(input, scopedRecId);
            if (payloadIssues.Count > 0)
                return new(null, null, [], payloadIssues, null, 0);
        }
        var preview = await store.CheckImportAsync(weddingId, input, ct, groupScope);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.GUEST_VIEW, ct))
            return preview with { Rows = preview.Rows.Select(row => row with {
                Matches = row.Matches.Select(match => match with {
                    Guest = match.Guest is null ? null : match.Guest with { Phone = null, Email = null, MemberDetails = null },
                    Differences = match.Differences.Select(diff => diff.Field is "phone" or "email"
                        ? diff with { Existing = null } : diff).ToArray()
                }).ToArray()
            }).ToArray() };
        return preview;
    }
    public async Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, string? idempotencyKey,
        CreatePlanningGuest input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        if (!Guid.TryParse(idempotencyKey, out var key) || key == Guid.Empty)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key must be a non-empty UUID.")]);
        await creates.ValidateAsync(input, ct);
        if (input.MemberDetails is { } details)
        {
            if (input.Companions is null || details.Count != input.Companions.Count || details.Any(m => m is null) ||
                !details.Select(m => m.FullName).SequenceEqual(input.Companions))
                throw new ValidationException([new("MemberDetails", "Danh sách thành viên không khớp.")]);
            foreach (var member in details)
                await updates.ValidateAsync(new(1, member.FullName, member.Honorific, member.Side ?? "UNSPECIFIED", member.Group ?? GuestGroupKind.OTHER, member.Phone, member.Note, member.Email), ct);
        }
        if (input.Invitations is { } invitations)
        {
            if (!scope.IsWeddingWide || scope.IsReceptionRestricted)
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                    InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "GUEST_RECEPTION_SCOPE_REQUIRED",
                    "Cần quyền quản lý khách toàn đám cưới để tạo nhóm cho nhiều tiệc.");
            if (invitations.Companions is null || invitations.Companions.Count >= InviteMe.Domain.Rsvps.WeddingRsvpSettings.MaxPartySize
                || invitations.Companions.Any(name => !PlanningText.Valid(name, 150, required: true)))
                throw new ValidationException([new("Invitations.Companions", "Nhóm có tối đa 50 thành viên và mỗi người cần họ tên.")]);
            if (invitations.Receptions is not { Count: > 0 and <= 3 } receptions
                || receptions.Any(r => r is null || r.ReceptionId == Guid.Empty || r.CompanionIndexes is null
                    || r.UnnamedPlaces is < 0 or >= GuestPlanningLimits.MaxPartyPlacesPerReception
                    || r.CompanionIndexes.Count >= GuestPlanningLimits.MaxPartyPlacesPerReception
                    || r.Places > GuestPlanningLimits.MaxPartyPlacesPerReception
                    || r.CompanionIndexes.Distinct().Count() != r.CompanionIndexes.Count
                    || r.CompanionIndexes.Any(i => i < 0 || i >= invitations.Companions.Count))
                || receptions.Select(r => r.ReceptionId).Distinct().Count() != receptions.Count)
                throw new ValidationException([new("Invitations.Receptions", "Chọn tiệc hợp lệ và thêm từ 1 đến 12 khách cho mỗi tiệc.")]);
        }
        if (input.Companions is { Count: > 0 } singleReceptionCompanions)
        {
            if (singleReceptionCompanions.Count >= GuestPlanningLimits.MaxPartyPlacesPerReception
                || singleReceptionCompanions.Any(name => !PlanningText.Valid(name, 150, required: true)))
                throw new ValidationException([new("Companions", "Mỗi nhóm tối đa 12 khách tại một tiệc và mỗi thành viên có tên cần 1–150 ký tự hợp lệ.")]);
            if (input.ExpectedPeople > 0 && 1 + singleReceptionCompanions.Count > input.ExpectedPeople)
                throw new ValidationException([new("ExpectedPeople", "Tổng số khách không được nhỏ hơn tổng số người có tên (gồm người đại diện và người đi cùng).")]);
        }
        if (!scope.IsWeddingWide && !scope.GroupIds.Contains(input.Group))
        {
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GROUP_NOT_FOUND",
                "A co-host can only create guests in an assigned guest group.");
        }
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.CreateAsync(weddingId, key, input, actorId, ct,
            scope.IsWeddingWide ? null : scope.GroupIds);
        if (!result.Replayed)
            await changes.PublishAsync(weddingId, new("PlanningGuestCreated", result.Guest.Id), ct);
        return await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct)
            ? result
            : result with { Guest = result.Guest with { InvitationPath = null } };
    }

    public async Task<ArchivePlanningGuestResult> ArchiveAsync(Guid weddingId, Guid guestId, int expectedVersion,
        CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_EDIT, guestId, ct);
        if (expectedVersion < 1)
            throw new ValidationException([new("ExpectedVersion", "ExpectedVersion must be positive.")]);
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.ArchiveAsync(weddingId, guestId, expectedVersion, actorId, ct,
            scope.IsWeddingWide ? null : scope.GroupIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestArchived", guestId), ct);
        return result;
    }

    public async Task<PlanningImportOutcome> ImportAsync(Guid weddingId, string? idempotencyKey, PlanningImport input, CancellationToken ct)
    {
        IReadOnlySet<GuestGroupKind>? groupScope = null;
        if (receptionContext?.Enabled == true)
        {
            RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc đích để nhập danh sách khách mời.");
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            groupScope = scope.IsWeddingWide ? null : scope.GroupIds;
        }
        else
        {
            if (input.Decisions?.Any(x => x?.Action is "UPDATE" or "ALLOCATE_EXISTING") == true) await RequireImportAccess(weddingId, ct);
            var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
            if (!scope.IsWeddingWide || scope.IsReceptionRestricted)
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden, "GUEST_IMPORT_REQUIRES_WEDDING_SCOPE", "Guest import requires wedding-wide guest edit access.");
        }
        if (!Guid.TryParse(idempotencyKey, out var key) || key == Guid.Empty)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key must be a non-empty UUID.")]);
        try { await imports.ValidateAsync(input, ct); }
        catch (ValidationException error)
        {
            return new(null, PlanningImportValidator.Issues(input, error.Errors));
        }
        if (receptionContext?.Enabled == true && receptionContext.ReceptionId is { } scopedRecId)
        {
            var payloadIssues = ValidateSingleReceptionImportPayload(input, scopedRecId);
            if (payloadIssues.Count > 0)
                return new(null, payloadIssues);
        }
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.ImportAsync(weddingId, key, input, actorId, ct, groupScope);
        if (result.Result is not null && !result.Replayed)
            await changes.PublishAsync(weddingId, new("PlanningGuestsImported", weddingId), ct);
        return result;
    }

    private async Task<(IReadOnlySet<GuestGroupKind>? SourceGroups, IReadOnlySet<GuestGroupKind>? TargetGroups, bool CanViewTargetContacts)> ResolveCopyScopesAsync(
        Guid weddingId, Guid sourceReceptionId, CancellationToken ct)
    {
        RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc đích để sao chép khách mời.");
        var targetReceptionId = receptionContext?.ReceptionId
            ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule,
                "RECEPTION_SCOPE_REQUIRED",
                "Vui lòng chọn buổi tiệc đích để sao chép khách mời.");
        if (sourceReceptionId == Guid.Empty || sourceReceptionId == targetReceptionId)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule,
                "INVALID_COPY_SOURCE",
                "Tiệc nguồn phải khác tiệc đích và thuộc cùng đám cưới.");

        var targetEditScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        var canViewTargetContacts = await permissions.HasPermissionAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);

        WeddingPermissionScope sourceViewScope;
        try
        {
            using (receptionContext!.EnterReadScope(weddingId, sourceReceptionId))
            {
                sourceViewScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
                if (!sourceViewScope.AllowsReception(sourceReceptionId))
                    throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                        InviteMe.Application.Common.Errors.ProblemKind.NotFound,
                        "RECEPTION_NOT_FOUND",
                        "Không tìm thấy buổi tiệc nguồn.");
            }
        }
        catch (InviteMe.Application.Common.Errors.ApplicationProblemException ex)
            when (ex.Code == "WEDDING_ACCESS_DENIED" && targetEditScope.IsReceptionRestricted && !targetEditScope.AllowsReception(sourceReceptionId))
        {
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound,
                "RECEPTION_NOT_FOUND",
                "Không tìm thấy buổi tiệc nguồn.");
        }

        return (
            sourceViewScope.IsWeddingWide ? null : sourceViewScope.GroupIds,
            targetEditScope.IsWeddingWide ? null : targetEditScope.GroupIds,
            canViewTargetContacts);
    }

    public async Task<CopyGuestsPreviewDto> PreviewCopyAsync(Guid weddingId, CopyGuestsRequest input, CancellationToken ct)
    {
        var (sourceGroups, targetGroups, canViewTargetContacts) = await ResolveCopyScopesAsync(weddingId, input.SourceReceptionId, ct);
        if (input.PartyIds is { Count: > 500 })
            throw new ValidationException([new("PartyIds", "Mỗi lần sao chép tối đa 500 nhóm khách.")]);
        if (input.TargetGroupOverride.HasValue && !Enum.IsDefined(input.TargetGroupOverride.Value))
            throw new ValidationException([new("TargetGroupOverride", "Nhóm khách đích không hợp lệ.")]);
        return await store.PreviewCopyAsync(weddingId, input, ct, sourceGroups, targetGroups, canViewTargetContacts);
    }

    public async Task<CopyGuestsOutcome> CopyAsync(Guid weddingId, string? idempotencyKey, CopyGuestsRequest input, CancellationToken ct)
    {
        if (!Guid.TryParse(idempotencyKey, out var key) || key == Guid.Empty)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key must be a non-empty UUID.")]);
        if (input.PartyIds is not { Count: >= 1 and <= 500 } || input.PartyIds.Any(id => id == Guid.Empty))
            throw new ValidationException([new("PartyIds", "Chọn từ 1 đến 500 nhóm khách hợp lệ để sao chép.")]);
        if (input.TargetGroupOverride.HasValue && !Enum.IsDefined(input.TargetGroupOverride.Value))
            throw new ValidationException([new("TargetGroupOverride", "Nhóm khách đích không hợp lệ.")]);
        if (input.Decisions is not null && input.Decisions.Any(d => d is null || d.SourcePartyId == Guid.Empty || d.Action is not ("CREATE_SEPARATE" or "SKIP")))
            throw new ValidationException([new("Decisions", "Quyết định sao chép chỉ hỗ trợ CREATE_SEPARATE hoặc SKIP.")]);
        var (sourceGroups, targetGroups, _) = await ResolveCopyScopesAsync(weddingId, input.SourceReceptionId, ct);
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var outcome = await store.CopyAsync(weddingId, key, input, actorId, ct, sourceGroups, targetGroups);
        if (!outcome.Replayed && outcome.Result.CreatedPartyCount > 0)
            await changes.PublishAsync(weddingId, new("PlanningGuestsImported", weddingId), ct);
        return outcome;
    }

    public async Task<PlanningGuestPage> ListAsync(Guid weddingId, PlanningGuestQuery query, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        await queries.ValidateAsync(query, ct);
        if (!scope.IsWeddingWide && query.Group.HasValue && !scope.GroupIds.Contains(query.Group.Value))
            return new([], query.Page, query.PageSize, 0);
        var effectiveGroup = scope.IsWeddingWide ? query.Group : query.Group ?? (scope.GroupIds.Count == 1 ? scope.GroupIds.Single() : null);
        var page = await store.ListByArchiveStatusAsync(weddingId, query.Page, query.PageSize, query.Search,
            query.Side, effectiveGroup, query.ArchivedOnly, ct, scope.IsWeddingWide ? null : scope.GroupIds);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return page with { Items = page.Items.Select(x => x with { InvitationPath = null }).ToArray() };
        return page;
    }

    public async Task<PlanningCapacityDto> CapacityAsync(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        return await store.CapacityAsync(weddingId, ct);
    }

    public async Task<ManualGuestCapacityDto> ManualCapacityAsync(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        var capacity = await store.ManualCapacityAsync(weddingId, ct);
        return capacity with
        {
            ReceptionRemaining = capacity.ReceptionRemaining.Where(entry => scope.AllowsReception(entry.Key)).ToDictionary()
        };
    }

    public async Task<PlanningGroupList> ListGroupsAsync(Guid weddingId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        return new(scope.IsWeddingWide, await store.ListGroupsAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds));
    }

    public async Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct, bool includeArchived = false)
    {
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_VIEW, guestId, ct);
        var detail = await store.DetailWithArchiveAsync(weddingId, guestId, includeArchived, ct);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return detail with { Guest = detail.Guest with { InvitationPath = null } };
        return detail;
    }

    public async Task<PlanningGuestDto> UpdateAsync(Guid weddingId, Guid guestId, UpdatePlanningGuest input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_EDIT, guestId, ct);
        await updates.ValidateAsync(input, ct);
        if (!scope.IsWeddingWide && !scope.GroupIds.Contains(input.Group))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not available in this wedding.");
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.UpdateAsync(weddingId, guestId, input, actorId, ct, scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", guestId), ct);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return result with { InvitationPath = null };
        return result;
    }

    public async Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, CancellationToken ct, bool confirmDuplicate = false)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_EDIT, guestId, ct);
        if (expectedVersion < 1)
            throw new ValidationException([new("ExpectedVersion", "ExpectedVersion must be positive.")]);
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var guest = await store.RestoreAsync(weddingId, guestId, expectedVersion, actorId, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, confirmDuplicate);
        await changes.PublishAsync(weddingId, new("PlanningGuestRestored", guestId), ct);
        return await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct)
            ? guest
            : guest with { InvitationPath = null };
    }

    public async Task<string> ExportCsvAsync(Guid weddingId, PlanningGuestQuery query, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        if (!scope.IsWeddingWide && query.Group.HasValue && !scope.GroupIds.Contains(query.Group.Value))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "GROUP_NOT_FOUND", "Nhóm khách nằm ngoài phạm vi được phân quyền.");
        var effectiveGroup = scope.IsWeddingWide ? query.Group : query.Group ?? (scope.GroupIds.Count == 1 ? scope.GroupIds.Single() : null);
        return await store.ExportCsvAsync(weddingId, query with { Group = effectiveGroup }, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
    }

    public async Task<WeddingGuestListPage> ListWeddingGuestsAsync(Guid weddingId, int page, int pageSize,
        string? search, string? side, GuestGroupKind? group, Guid? receptionId, string? status, CancellationToken ct,
        string? delivery = null)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        if (page < 1) page = 1;
        if (pageSize is < 1 or > 100) pageSize = 20;
        if (scope.IsReceptionRestricted && receptionId.HasValue && !scope.AllowsReception(receptionId.Value))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        if (!scope.IsWeddingWide && group.HasValue && !scope.GroupIds.Contains(group.Value))
            return new(new(0, 0, 0, 0, 0, 0, 0, 0), [], page, pageSize, 0);
        var effectiveGroup = scope.IsWeddingWide ? group : group ?? (scope.GroupIds.Count == 1 ? scope.GroupIds.Single() : null);
        var result = await store.ListWeddingGuestsAsync(weddingId, page, pageSize, search, side, effectiveGroup,
            receptionId, status, ct, scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds, delivery);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return result with
            {
                Items = result.Items.Select(item => item with
                {
                    InvitationPath = null,
                    Receptions = item.Receptions.Select(r => r with { InvitationPath = null }).ToArray()
                }).ToArray()
            };
        return result;
    }

    public async Task<WeddingGuestRowDto> SetWeddingGuestReceptionsAsync(Guid weddingId, Guid weddingGuestId,
        SetWeddingGuestReceptions input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        if (input.Allocations.Any(a => a is null || a.ReceptionId == Guid.Empty || a.ExpectedPeople is < 0 or > 500) ||
            input.Allocations.Select(a => a.ReceptionId).Distinct().Count() != input.Allocations.Count)
            throw new ValidationException([new("Allocations", "Phân bổ tiệc không hợp lệ (số khách từ 0 đến 500, không trùng tiệc).")]);
        if (scope.IsReceptionRestricted && input.Allocations.Any(a => !scope.AllowsReception(a.ReceptionId)))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.SetWeddingGuestReceptionsAsync(weddingId, weddingGuestId, input, actorId, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        if (scope.IsReceptionRestricted)
        {
            var allowedReceptions = result.Receptions.Where(r => scope.AllowsReception(r.ReceptionId)).ToArray();
            var members = result.Members.Select(m => m with
            {
                StatusByReception = m.StatusByReception.Where(kv => scope.AllowsReception(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
            }).ToArray();
            result = result with
            {
                InvitationPath = null,
                Receptions = allowedReceptions,
                Members = members,
                TotalSlots = allowedReceptions.Sum(r => r.ExpectedPeople),
                TotalConfirmed = allowedReceptions.Sum(r => r.ConfirmedPartySize)
            };
        }
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", weddingGuestId), ct);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return result with
            {
                InvitationPath = null,
                Receptions = result.Receptions.Select(r => r with { InvitationPath = null }).ToArray()
            };
        return result;
    }

    public async Task<WeddingGuestRowDto> ToggleMemberReceptionAsync(Guid weddingId, Guid weddingGuestId,
        ToggleMemberReception input, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        if (string.IsNullOrWhiteSpace(input.MemberKey) || input.ReceptionId == Guid.Empty)
            throw new ValidationException([new("MemberKey", "Thông tin thành viên hoặc tiệc không hợp lệ.")]);
        if (scope.IsReceptionRestricted && !scope.AllowsReception(input.ReceptionId))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.ToggleMemberReceptionAsync(weddingId, weddingGuestId, input, actorId, ct,
            scope.IsWeddingWide ? null : scope.GroupIds, scope.ReceptionIds);
        if (scope.IsReceptionRestricted)
        {
            var allowedReceptions = result.Receptions.Where(r => scope.AllowsReception(r.ReceptionId)).ToArray();
            var members = result.Members.Select(m => m with
            {
                StatusByReception = m.StatusByReception.Where(kv => scope.AllowsReception(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
            }).ToArray();
            result = result with
            {
                InvitationPath = null,
                Receptions = allowedReceptions,
                Members = members,
                TotalSlots = allowedReceptions.Sum(r => r.ExpectedPeople),
                TotalConfirmed = allowedReceptions.Sum(r => r.ConfirmedPartySize)
            };
        }
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", weddingGuestId), ct);
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.INVITATION_SEND, ct))
            return result with
            {
                InvitationPath = null,
                Receptions = result.Receptions.Select(r => r with { InvitationPath = null }).ToArray()
            };
        return result;
    }

    public async Task<RevokeGuestInvitationTokenResultDto> RevokeInvitationTokenAsync(Guid weddingId, Guid guestId, int expectedVersion, CancellationToken ct)
    {
        RequireScopedReceptionIfEnabled("Vui lòng chọn buổi tiệc cụ thể để thu hồi và cấp lại link thiệp.");
        if (expectedVersion < 1)
            throw new ValidationException([new("ExpectedVersion", "ExpectedVersion must be >= 1.")]);
        var sendScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        var viewScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        IReadOnlySet<GuestGroupKind>? groupScope = null;
        if (!sendScope.IsWeddingWide && !viewScope.IsWeddingWide)
            groupScope = sendScope.GroupIds.Intersect(viewScope.GroupIds).ToHashSet();
        else if (!sendScope.IsWeddingWide)
            groupScope = sendScope.GroupIds;
        else if (!viewScope.IsWeddingWide)
            groupScope = viewScope.GroupIds;

        var actorId = current.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");
        var result = await store.RevokeInvitationTokenAsync(weddingId, guestId, expectedVersion, actorId, ct, groupScope);
        await changes.PublishAsync(weddingId, new("PlanningGuestUpdated", guestId), ct);
        return result;
    }
}

public sealed record CreatePartyMember(Guid RequestId, string FullName, string? Honorific = null, string? Phone = null, string? Email = null, string? Side = null, GuestGroupKind? Group = null, string? Note = null, string? DietaryNote = null);
public sealed record PartyMemberDto(Guid Id, Guid PartyId, string FullName);
