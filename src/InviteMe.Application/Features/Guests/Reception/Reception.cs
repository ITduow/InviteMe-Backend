using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Guests.Reception;

// Cohost04 (reception check-in) on Guest Planning v2 invitations. Everything here needs CHECKIN_MANAGE and works for every
// guest of the wedding: reception is not limited to a co-host's guest groups (capstone register, Co-host requirements).

/// <summary>Search for a guest without a QR. Q matches the recipient or a person's name (accents ignored) or a phone number.</summary>
public sealed record ReceptionSearchQuery(string Q);
/// <summary>One invitation found at the counter. Contact details are never returned, only what reception needs.</summary>
public sealed record ReceptionGuestDto(Guid ReceptionInvitationId, string RecipientName, string? Honorific, string Side, int GuestCount, int CheckedIn,
    string RsvpCheckInPolicy, bool AllowWalkIns, IReadOnlyList<string> Tables, IReadOnlyList<ReceptionSeatDto> Seats);

/// <summary>
/// Confirm arrival of places of one invitation: Code (scanned QR link or token) or ReceptionInvitationId (found by search), not both.
/// The BE always validates the latest per-place RSVP and wedding policy inside the write transaction.
/// </summary>
public sealed record CheckInGuests(string? Code, Guid? ReceptionInvitationId, IReadOnlyList<Guid> GuestIds,
    string? CapacityOverrideReason = null, string? DeclinedOverrideReason = null);

public static class CheckInStatusRules
{
    /// <summary>
    /// Maps an individual guest's attendance status at check-in time to one of the values permitted by
    /// ck_planning_check_ins_original_rsvp ('ATTENDING', 'MAYBE', 'DECLINED', 'NOT_RESPONDED').
    /// Never returns 'PENDING', even when the party-level RSVP row has status 'PENDING'.
    /// </summary>
    public static string ResolveGuestOriginalRsvpStatus(string? personAttendanceStatus, string? partyRsvpStatus) =>
        personAttendanceStatus switch
        {
            "ATTENDING" => "ATTENDING",
            "MAYBE" => "MAYBE",
            "DECLINED" => "DECLINED",
            _ => "NOT_RESPONDED"
        };

    /// <summary>
    /// Maps the party-level RSVP status for a counter-added companion to a valid OriginalRsvpStatus.
    /// Never returns 'PENDING'.
    /// </summary>
    public static string ResolveCompanionOriginalRsvpStatus(string? partyRsvpStatus) =>
        partyRsvpStatus switch
        {
            "ATTENDING" => "ATTENDING",
            "MAYBE" => "MAYBE",
            "DECLINED" => "DECLINED",
            _ => "NOT_RESPONDED"
        };
}
public static class CheckInOutcome
{
    public const string CheckedIn = "CHECKED_IN", AlreadyCheckedIn = "ALREADY_CHECKED_IN";
}
/// <summary>
/// Result per requested place. Result: CHECKED_IN (now) or ALREADY_CHECKED_IN (earlier; nothing is counted twice).
/// Kind describes the source; CheckInMethod describes normal check-in vs counter verification.
/// </summary>
public sealed record CheckInGuestResult(Guid GuestId, int Position, string? PersonName, string Status, string? Table, int? SeatNumber,
    string Result, DateTimeOffset CheckedInAt, string Kind, string? CheckInMethod, string? OriginalRsvpStatus);
public sealed record CheckInResultDto(Guid ReceptionInvitationId, string RecipientName, string? Honorific, IReadOnlyList<CheckInGuestResult> Guests,
    int OverCapacityBy = 0);

/// <summary>
/// Adds companion places to an existing invitation when ReceptionInvitationId is set, or creates a genuinely uninvited walk-in when it is null.
/// People includes the recipient for a new walk-in. Each new place is checked in with the same transaction. Capacity is never overridden.
/// </summary>
public sealed record AddWalkIn(Guid? ReceptionInvitationId, string? RecipientName, int People, string? Honorific = null, string? Side = null,
    IReadOnlyList<string>? Names = null, bool ConfirmDifferentPerson = false);
public sealed record WalkInResultDto(Guid ReceptionInvitationId, string RecipientName, string? Honorific, bool NewGuest, bool OverCapacity,
    IReadOnlyList<CheckInGuestResult> Guests);

/// <summary>Undo a check-in made by mistake. The reason is kept in the audit log.</summary>
public sealed record VoidCheckIn(string Reason);
public sealed record VoidCheckInResultDto(Guid ReceptionInvitationId, Guid GuestId, DateTimeOffset VoidedAt, IReadOnlyList<ReceptionSeatDto> Seats);

/// <summary>
/// Actual attendance. Expected = places with status USED. Checked-in places are split into walk-ins and, for invited places,
/// by their RSVP status (confirmed, without RSVP, exception = had said no).
/// </summary>
public sealed record CheckInSummaryDto(int ConfirmedGuestCount, int CheckedIn, int CheckedInConfirmed, int CheckedInWithoutRsvp,
    int CheckedInExceptions, int CheckedInWalkIns, IReadOnlyList<CheckInSideStats> BySide,
    int CheckedInCounterVerified = 0, int CheckedInInvitedCompanions = 0, int CheckedInUnassigned = 0,
    int ConfirmedGuestsCheckedIn = 0);
public sealed record CheckInSideStats(string Side, int ConfirmedGuestCount, int CheckedIn, int ConfirmedGuestsCheckedIn);

public sealed record ReceptionGuest(Guid ReceptionInvitationId, string RecipientName, string? Honorific);
public sealed record ReceptionCandidate(Guid ReceptionInvitationId, string RecipientName, string? Honorific, string Side, string? Phone,
    IReadOnlyList<string> PeopleNames, int GuestCount, int CheckedIn, IReadOnlyList<string> Tables);
public sealed record CheckInGuestStats(string Side, string Status, bool CheckedIn, bool WalkIn, string? Kind,
    string? CheckInMethod, string? OriginalRsvpStatus, bool Assigned, bool HasExceptionReason);
public sealed record WalkInOutcome(Guid ReceptionInvitationId,
    string RecipientName, string? Honorific, IReadOnlyList<Guid> GuestIds, bool NewGuest,
    bool OverCapacity, bool Replayed = false);
public sealed record VoidedCheckIn(Guid ReceptionInvitationId, DateTimeOffset VoidedAt);
public sealed record ReleaseSeats(IReadOnlyList<Guid> GuestIds);
public sealed record ReleaseSeatsResultDto(Guid ReceptionInvitationId, IReadOnlyList<ReceptionSeatDto> Seats);

public interface IReceptionStore
{
    // Same open-wedding rule as the token lookup: active owner, DRAFT or PUBLISHED wedding.
    Task<ReceptionGuest?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct);
    Task<IReadOnlyList<ReceptionCandidate>> CandidatesAsync(Guid weddingId, CancellationToken ct);
    Task<IReadOnlyList<ReceptionCandidate>> CandidatesScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) => CandidatesAsync(weddingId, ct);
    // Inserts the missing check-ins (existing ones are kept) with one audit row each; returns the places checked in now.
    Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, CancellationToken ct);
    Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, string? capacityOverrideReason, CancellationToken ct) =>
        CheckInAsync(weddingId, receptionInvitationId, guestIds, actor, ct);
    Task<IReadOnlyCollection<Guid>> CheckInAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor,
        string? capacityOverrideReason, string? declinedOverrideReason, CancellationToken ct) =>
        CheckInAsync(weddingId, receptionInvitationId, guestIds, actor, capacityOverrideReason, ct);
    // How many people inside exceed the capacity of the hall; 0 when they fit or no capacity is set.
    Task<int> OverCapacityAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(0);
    Task<IReadOnlyList<CheckInGuestStats>> GuestStatsAsync(Guid weddingId, CancellationToken ct);
    Task<IReadOnlyList<CheckInGuestStats>> GuestStatsScopedAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) => GuestStatsAsync(weddingId, ct);
    Task<CheckInExportData> ExportDataAsync(Guid weddingId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope) =>
        Task.FromResult(new CheckInExportData(null, "Asia/Ho_Chi_Minh", [], [], []));
    Task<Guid?> FindReceptionInvitationIdByGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) => Task.FromResult<Guid?>(null);
    // Idempotent by key: the same key and body replays the first outcome. Adds ATTENDING people with WALK_IN check-ins.
    Task<WalkInOutcome> AddWalkInAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct);
    Task<WalkInOutcome> AdmitNamedArrivalAsync(Guid weddingId, Guid key, AddWalkIn input, Guid actor, CancellationToken ct) =>
        AddWalkInAsync(weddingId, key, input, actor, ct);
    // Removes the check-in (a walk-in person stops attending); null when the place is not checked in.
    Task<VoidedCheckIn?> VoidAsync(Guid weddingId, Guid guestId, Guid actor, string reason, CancellationToken ct);
    // Frees the table seat and the capacity of people who did not come; returns false when all were released before.
    Task<bool> ReleaseSeatsAsync(Guid weddingId, Guid receptionInvitationId, IReadOnlyList<Guid> guestIds, Guid actor, CancellationToken ct) =>
        throw new NotSupportedException();
}

public sealed class ReceptionSearchQueryValidator : AbstractValidator<ReceptionSearchQuery>
{
    public ReceptionSearchQueryValidator() => RuleFor(x => x.Q).Must(x => (x ?? "").Trim().Length is >= 2 and <= 100)
        .WithMessage("Type 2 to 100 characters of a name or phone number.");
}

public sealed class AddWalkInValidator : AbstractValidator<AddWalkIn>
{
    public AddWalkInValidator()
    {
        RuleFor(x => x).Must(x => string.IsNullOrWhiteSpace(x.RecipientName) != (x.ReceptionInvitationId is null))
            .WithMessage("Send either the guest id (extra people) or the recipient name (new walk-in).");
        RuleFor(x => x.People).InclusiveBetween(1, 20);
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150)).WithMessage("Recipient name is at most 150 characters.");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithMessage("Honorific is at most 50 characters.");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithMessage("Side is BRIDE, GROOM, MUTUAL or UNSPECIFIED.");
        RuleFor(x => x).Must(x => (x.Names?.Count ?? 0) <= (x.ReceptionInvitationId is null ? x.People - 1 : x.People))
            .WithMessage("More names than walk-in people.");
        RuleForEach(x => x.Names).Must(x => PlanningText.Valid(x, 150, required: true)).WithMessage("Each name is 1 to 150 characters.");
    }
}

public sealed class VoidCheckInValidator : AbstractValidator<VoidCheckIn>
{
    public VoidCheckInValidator() => RuleFor(x => x.Reason).Must(x => PlanningText.Valid(x, 500, required: true))
        .WithMessage("Reason is 1 to 500 characters.");
}

public sealed class ReleaseSeatsValidator : AbstractValidator<ReleaseSeats>
{
    public ReleaseSeatsValidator() => RuleFor(x => x.GuestIds).NotNull()
        .Must(x => x is { Count: >= 1 and <= 50 } && x.Distinct().Count() == x.Count).WithMessage("Choose 1 to 50 different places.");
}

public sealed class CheckInGuestsValidator : AbstractValidator<CheckInGuests>
{
    public CheckInGuestsValidator()
    {
        RuleFor(x => x).Must(x => string.IsNullOrWhiteSpace(x.Code) != (x.ReceptionInvitationId is null))
            .WithMessage("Send either the scanned code or the reception invitation id.");
        RuleFor(x => x.Code).Must(x => x is null || GuestAccessHandler.TryReadToken(x, out _))
            .WithMessage("Scan the guest QR or paste the invitation link / token.");
        RuleFor(x => x.GuestIds).NotNull().Must(x => x is { Count: >= 1 and <= 50 } && x.Distinct().Count() == x.Count)
            .WithMessage("Choose 1 to 50 different guests.");
        RuleFor(x => x.CapacityOverrideReason).Must(x => PlanningText.Valid(x, 500))
            .WithMessage("Reason is at most 500 characters.");
        RuleFor(x => x.DeclinedOverrideReason).Must(x => PlanningText.Valid(x, 500))
            .WithMessage("Declined override reason is at most 500 characters.");
    }
}

public sealed partial class ReceptionHandler(IReceptionStore store, IGuestAccessStore access, IWeddingPermissionService permissions,
    ICurrentUser user, IPlanningChangePublisher changes, RequestValidation<ReceptionSearchQuery> searchValidation,
    RequestValidation<CheckInGuests> checkInValidation, RequestValidation<AddWalkIn> walkInValidation, RequestValidation<VoidCheckIn> voidValidation, RequestValidation<ReleaseSeats> releaseValidation,
    InviteMe.Application.Features.Billing.IWeddingEntitlements plans)
{
    private const int SearchLimit = 20;

    public async Task<IReadOnlyList<ReceptionGuestDto>> SearchAsync(Guid weddingId, ReceptionSearchQuery query, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        await searchValidation.ValidateAsync(query, ct);
        var candidates = (await store.CandidatesAsync(weddingId, ct))
            .Where(x => ReceptionSearch.Matches(query.Q, x.Phone, [x.RecipientName, .. x.PeopleNames]))
            .OrderBy(x => x.RecipientName, StringComparer.Create(CultureInfo.GetCultureInfo("vi-VN"), true))
            .Take(SearchLimit)
            .ToList();
        var policy = await access.CheckInPolicyAsync(weddingId, ct);
        var result = new List<ReceptionGuestDto>(candidates.Count);
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new ReceptionGuestDto(candidate.ReceptionInvitationId, candidate.RecipientName, candidate.Honorific,
                candidate.Side, candidate.GuestCount, candidate.CheckedIn, policy.RsvpCheckInPolicy, policy.AllowWalkIns, candidate.Tables,
                await access.SeatsAsync(candidate.ReceptionInvitationId, ct)));
        }
        return result;
    }

    public async Task<CheckInResultDto> CheckInAsync(Guid weddingId, CheckInGuests input, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        await checkInValidation.ValidateAsync(input, ct);
        var actor = Actor();
        var guest = await Guest(weddingId, input, ct);
        var inserted = await store.CheckInAsync(weddingId, guest.ReceptionInvitationId, input.GuestIds, actor,
            input.CapacityOverrideReason, input.DeclinedOverrideReason, ct);
        if (inserted.Count > 0) await changes.PublishAsync(weddingId, new("GuestCheckedIn", guest.ReceptionInvitationId), ct);

        var after = (await access.SeatsAsync(guest.ReceptionInvitationId, ct)).ToDictionary(x => x.GuestId);
        return new(guest.ReceptionInvitationId, guest.RecipientName, guest.Honorific, input.GuestIds.Select(id => after[id]).Select(x => new CheckInGuestResult(
            x.GuestId, x.Position, x.PersonName, x.Status, x.Table, x.SeatNumber,
            inserted.Contains(x.GuestId) ? CheckInOutcome.CheckedIn : CheckInOutcome.AlreadyCheckedIn, x.CheckedInAt!.Value,
            x.CheckInKind!, x.CheckInMethod, x.OriginalRsvpStatus)).ToList(),
            inserted.Count > 0 ? await store.OverCapacityAsync(weddingId, ct) : 0);
    }

    // A new, uninvited guest needs WALK_IN_MANAGE. Adding a companion to an existing invitation uses CHECKIN_MANAGE.
    public async Task<WalkInResultDto> WalkInAsync(Guid weddingId, string? idempotencyKey, AddWalkIn input, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, input.ReceptionInvitationId is null ? WeddingPermission.WALK_IN_MANAGE : WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        if (!Guid.TryParse(idempotencyKey, out var key) || key == Guid.Empty)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key must be a non-empty UUID.")]);
        await walkInValidation.ValidateAsync(input, ct);
        var outcome = await store.AddWalkInAsync(weddingId, key, input, Actor(), ct);
        if (!outcome.Replayed)
        {
            await changes.PublishAsync(weddingId, new("PlanningWalkInAdded", outcome.ReceptionInvitationId), ct);
            await changes.PublishAsync(weddingId, new("GuestCheckedIn", outcome.ReceptionInvitationId), ct);
        }
        var seats = await access.SeatsAsync(outcome.ReceptionInvitationId, ct);
        return new(outcome.ReceptionInvitationId, outcome.RecipientName, outcome.Honorific, outcome.NewGuest, outcome.OverCapacity, seats
            .Where(x => outcome.GuestIds.Contains(x.GuestId) && x.CheckedInAt is not null)
            .Select(x => new CheckInGuestResult(x.GuestId, x.Position, x.PersonName, x.Status, x.Table, x.SeatNumber, CheckInOutcome.CheckedIn,
                x.CheckedInAt!.Value, x.CheckInKind!, x.CheckInMethod, x.OriginalRsvpStatus)).ToList());
    }

    public async Task<VoidCheckInResultDto> VoidAsync(Guid weddingId, Guid guestId, VoidCheckIn input, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        await voidValidation.ValidateAsync(input, ct);
        var receptionInvitationId = await store.FindReceptionInvitationIdByGuestAsync(weddingId, guestId, ct);
        if (receptionInvitationId is null) throw new ApplicationProblemException(ProblemKind.NotFound, "CHECK_IN_NOT_FOUND", "This place is not checked in.");
        var voided = await store.VoidAsync(weddingId, guestId, Actor(), PlanningText.Clean(input.Reason), ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "CHECK_IN_NOT_FOUND", "This place is not checked in.");
        await changes.PublishAsync(weddingId, new("GuestCheckInVoided", voided.ReceptionInvitationId), ct);
        return new(voided.ReceptionInvitationId, guestId, voided.VoidedAt, await access.SeatsAsync(voided.ReceptionInvitationId, ct));
    }

    public async Task<ReleaseSeatsResultDto> ReleaseSeatsAsync(Guid weddingId, Guid receptionInvitationId, ReleaseSeats input, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        await releaseValidation.ValidateAsync(input, ct);
        if (await store.ReleaseSeatsAsync(weddingId, receptionInvitationId, input.GuestIds, Actor(), ct))
            await changes.PublishAsync(weddingId, new("PlanningSeatingChanged", weddingId), ct);
        return new(receptionInvitationId, await access.SeatsAsync(receptionInvitationId, ct));
    }

    // Reception and the couple's dashboard (RSVP_VIEW) both read the actual attendance.
    public async Task<CheckInSummaryDto> SummaryAsync(Guid weddingId, CancellationToken ct)
    {
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        var permission = await permissions.HasPermissionAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct)
            ? WeddingPermission.CHECKIN_MANAGE : WeddingPermission.RSVP_VIEW;
        var scope = await permissions.RequireScopeAsync(weddingId, permission, ct);
        var places = await store.GuestStatsScopedAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
        static bool IsCounterAdded(CheckInGuestStats p) =>
            p.WalkIn || p.Kind == InviteMe.Domain.CheckIn.CheckInKind.InvitedCompanion;
        int Confirmed(IEnumerable<CheckInGuestStats> x) => x.Count(p => !IsCounterAdded(p) && p.Status == RsvpPlaceStatus.Used);
        int Arrived(IEnumerable<CheckInGuestStats> x) => x.Count(p => p.CheckedIn);
        int Snapshot(string status, string legacyStatus) => places.Count(p => p.CheckedIn && !IsCounterAdded(p) &&
            (p.OriginalRsvpStatus == status || p.OriginalRsvpStatus is null && p.Status == legacyStatus));
        return new(Confirmed(places), Arrived(places), Snapshot("ATTENDING", RsvpPlaceStatus.Used),
            places.Count(p => p.CheckedIn && !IsCounterAdded(p) && (p.OriginalRsvpStatus is "MAYBE" or "NOT_RESPONDED" ||
                p.OriginalRsvpStatus is null && p.Status == RsvpPlaceStatus.Pending)),
            places.Count(p => p.CheckedIn && !IsCounterAdded(p) && (p.OriginalRsvpStatus == "DECLINED" || p.HasExceptionReason)),
            places.Count(p => p.CheckedIn && p.WalkIn),
            places.GroupBy(x => x.Side).OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new CheckInSideStats(x.Key, Confirmed(x), Arrived(x), Confirmed(x.Where(p => p.CheckedIn)))).ToList(),
            places.Count(p => p.CheckedIn && p.CheckInMethod == InviteMe.Domain.CheckIn.CheckInMethod.CounterVerified),
            places.Count(p => p.CheckedIn && p.Kind == InviteMe.Domain.CheckIn.CheckInKind.InvitedCompanion),
            places.Count(p => p.CheckedIn && !p.Assigned),
            Confirmed(places.Where(p => p.CheckedIn)));
    }

    public async Task<CheckInExportFile> ExportExcelAsync(Guid weddingId, CancellationToken ct)
    {
        await plans.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.Checkin, ct);
        var permission = await permissions.HasPermissionAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct)
            ? WeddingPermission.CHECKIN_MANAGE : WeddingPermission.RSVP_VIEW;
        var scope = await permissions.RequireScopeAsync(weddingId, permission, ct);
        var summary = await SummaryAsync(weddingId, ct);
        var data = await store.ExportDataAsync(weddingId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
        return new(CheckInExcelExport.Build(summary, data), "DanhSachCheckIn.xlsx");
    }

    private Guid Actor() => user.UserId
        ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");

    private async Task<ReceptionGuest> Guest(Guid weddingId, CheckInGuests input, CancellationToken ct)
    {
        if (input.ReceptionInvitationId is { } id)
            return await store.FindGuestAsync(weddingId, id, ct)
                ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is not in this wedding.");
        GuestAccessHandler.TryReadToken(input.Code, out var token);
        var target = await access.FindAsync(token, weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_UNAVAILABLE", "Thiệp chưa được lưu hoặc liên kết không còn khả dụng.");
        return new(target.GuestId, target.RecipientName, target.Honorific);
    }
}

/// <summary>How every reception desk (check-in, gifts) finds a guest: by name without accents, or by at least 4 digits of the phone.</summary>
public static partial class ReceptionSearch
{
    public static bool Matches(string query, string? phone, params string[] names)
    {
        var text = Fold(query);
        var digits = NonDigits().Replace(query, "");
        return text.Length > 0 && names.Any(n => Fold(n).Contains(text, StringComparison.Ordinal))
               || digits.Length >= 4 && phone is not null && NonDigits().Replace(phone, "").Contains(digits, StringComparison.Ordinal);
    }

    // "Nguyễn Văn Đức" and "nguyen van duc" match: lower case, no accents, đ -> d, single spaces.
    internal static string Fold(string? value)
    {
        var text = PlanningText.Clean(value).ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(text.Length);
        foreach (var c in text)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) folded.Append(c);
        return folded.ToString().Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex("[^0-9]")]
    private static partial Regex NonDigits();
}
