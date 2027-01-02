using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.Receptions;

public sealed record FinalizeReception(int ExpectedVersion);

public sealed record ReceptionFinalizationPreviewDto(
    Guid ReceptionId,
    string Name,
    int Version,
    int PendingRsvpChangeRequests,
    int PendingRsvpExtraPlaces,
    int PendingArrivalRecords,
    int PendingArrivalPeople,
    int PendingInvitationJobs,
    string? InvitationTitle = null,
    int CheckedInWithoutSeat = 0,
    int DemoCheckInCount = 0,
    bool ReceptionHasStarted = true);

public sealed record PostReceptionHeaderDto(
    Guid Id,
    Guid WeddingId,
    string Name,
    WeddingReceptionStatus Status,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    string Timezone,
    string? VenueName,
    string? VenueAddress,
    DateTimeOffset? FinalizedAt,
    Guid? FinalizedBy,
    string? FinalizedByName,
    int Version,
    string? InvitationTitle = null,
    DateTimeOffset? WelcomeAt = null,
    string? MapUrl = null);

public sealed record PostReceptionOverviewDto(
    int? MaxCapacity,
    int InvitedParties,
    int InvitedPlaces,
    int NamedInvitedPlaces,
    int RsvpConfirmedPlaces,
    int CheckedInTotal,
    int ExceptionAdmittedPeople,
    int ActualEnteredTotal,
    double? CapacityUtilizationRate,
    int VarianceVsConfirmed,
    double? ConfirmedCheckInRate);

public sealed record PostReceptionRsvpDto(
    int AttendingPlaces,
    int MaybePlaces,
    int DeclinedPlaces,
    int NotRespondedPlaces,
    int AttendingParties,
    int MaybeParties,
    int DeclinedParties,
    int NotRespondedParties,
    int ConfirmedAndCheckedIn,
    int ConfirmedWithoutCheckIn,
    double? ConfirmedCheckInRate,
    int UnplannedArrivalsFromMaybe,
    int UnplannedArrivalsFromNotResponded,
    int UnplannedArrivalsFromDeclined,
    int OnlineParties,
    int OnlinePlaces,
    int ManualParties,
    int ManualPlaces,
    int NotRespondedSourceParties,
    int NotRespondedSourcePlaces,
    int PendingChangeRequests,
    int PendingExtraPlaces);

public sealed record PostReceptionCheckInDto(
    int OfficialCheckInsTotal,
    int InvitedPrimary,
    int InvitedCompanion,
    int WalkIn,
    int CounterVerified,
    int MethodNormal,
    int MethodCounterVerified,
    int ConvertedOfficialArrivalsExcluded,
    int ExceptionEntryRecords,
    int ExceptionEntryPeople,
    int WaitingRecords,
    int WaitingPeople,
    int NotAdmittedRecords,
    int NotAdmittedPeople,
    int ArrivalOnlyPeople = 0);

public sealed record PostReceptionTableRowDto(
    Guid TableId,
    string Name,
    string? Side,
    GuestGroupKind? Group,
    int Capacity,
    int Allocated,
    int CheckedIn,
    bool IsReserve = false,
    bool IsOpen = false,
    int WalkInSeats = 0,
    bool IsExtraEmergency = false,
    string? EmergencyReserveReason = null);

public sealed record PostReceptionSeatingDto(
    int ConfiguredTables,
    int ConfiguredSeats,
    int AllocatedSeats,
    int UnallocatedSeats,
    int CheckedInWithAssignedSeat,
    int CheckedInWithoutSeat,
    int? GapCapacityVsAllocated,
    int GapAllocatedVsActualEntered,
    IReadOnlyList<PostReceptionTableRowDto> Tables,
    int ReserveTables = 0,
    int OpenReserveTables = 0,
    int ExtraEmergencyReserveTables = 0,
    InviteMe.Application.Features.Seating.Planning.SeatingComparisonSummaryDto? BaselineComparison = null,
    int ActiveTablesWithCheckedIn = 0);

public sealed record PostReceptionGroupRowDto(
    GuestGroupKind Group,
    int InvitedPlaces,
    int ConfirmedPlaces,
    int MaybePlaces,
    int DeclinedPlaces,
    int NotRespondedPlaces,
    int CheckedInInvited,
    double? CheckInRate,
    int VarianceVsConfirmed,
    int ConfirmedAndCheckedIn = 0);

public sealed record PostReceptionGiftDto(
    int ReceptionTransactions,
    int CashAndTransferCount,
    int PhysicalItemCount,
    long ConfirmedAmountVnd,
    int PendingReconciliationCount,
    long PendingAmountVnd,
    int WeddingLevelUnmatchedCount,
    long WeddingLevelUnmatchedAmountVnd);

public sealed record PostReceptionSummaryDto(
    PostReceptionHeaderDto Reception,
    PostReceptionOverviewDto Overview,
    PostReceptionRsvpDto RsvpAnalysis,
    PostReceptionCheckInDto CheckInAndArrival,
    PostReceptionSeatingDto SeatingAndCapacity,
    IReadOnlyList<PostReceptionGroupRowDto> GuestGroups,
    PostReceptionGiftDto? GiftSummary);
