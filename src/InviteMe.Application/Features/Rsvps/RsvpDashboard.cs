using System.Globalization;
using System.Text;
using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Rsvps;

// ---------- read model loaded by the store (one wedding) ----------

/// <summary>One person of an invitation: RSVP attendance, origin and optional dietary note.</summary>
public sealed record RsvpDashboardPerson(Guid GuestId, string Role, string AttendanceStatus, string? DietaryNote, bool HasAssignedSeat = false, string? FullName = null, Guid? PersonId = null,
    string Origin = InviteMe.Domain.Guests.GuestOrigin.HostInvited);
public sealed record RsvpGuestPersonDto(Guid? PersonId, string FullName, string AttendanceStatus, string? DietaryNote, bool HasAssignedSeat,
    string Origin = InviteMe.Domain.Guests.GuestOrigin.HostInvited);
public sealed record RsvpDashboardGuest(Guid Id, string RecipientName, string Side, InviteMe.Domain.Guests.GuestGroupKind? Group, string? GroupName,
    string? Phone, string? Email, string? RsvpStatus, int ConfirmedPartySize, int MaybePartySize, int MaxAllowedGuests, bool OverLimit, string? Note,
    DateTimeOffset? SubmittedAt, DateTimeOffset? UpdatedAt, bool Locked, bool PendingRequest, IReadOnlyList<RsvpDashboardPerson> People, int RemindersSent = 0, DateTimeOffset? LastRemindedAt = null, string? LastReminderStatus = null,
    bool OnlineSent = false, bool HandDelivered = false, int SendCount = 0);
public sealed record RsvpDashboardData(Guid WeddingId, int? Capacity, long Occupied, DateTimeOffset? RsvpDeadline, IReadOnlyList<RsvpDashboardGuest> Guests, long? Allocated = null);

// ---------- API contracts ----------

/// <summary>Filters shared by the dashboard, the guest list and the export. Status: NOT_RESPONDED, ATTENDING, MAYBE, DECLINED, NEEDS_ACTION.</summary>
public sealed record RsvpDashboardFilter(string? Side = null, InviteMe.Domain.Guests.GuestGroupKind? Group = null, string? Status = null, string? Search = null);

/// <summary>
/// Wedding-wide. Expected = people coming (ATTENDING answers + walk-ins). Nothing is ever refused because of the capacity:
/// OverCapacity / OverBy only warn the couple. MaybeMayExceed = expected + MAYBE people would be more than the capacity.
/// </summary>
public sealed record RsvpCapacityStats(int? Max, long Expected, long? Remaining, bool OverCapacity, long OverBy, bool MaybeMayExceed, long? Allocated = null, long? AllocationRemaining = null);
/// <summary>Invitations by answer: Attending + Maybe + Declined + NotResponded = Invited. ResponseRate = firm answers (Có/Không) / invited, in percent.</summary>
public sealed record RsvpInvitationStats(int Invited, int Attending, int Maybe, int Declined, int NotResponded, decimal ResponseRate);
/// <summary>"Cần xử lý": invitations over their threshold that the couple has not marked as seen, and changes sent after the deadline / lock.</summary>
public sealed record RsvpActionStats(int Invitations, int OverLimit, int ChangeRequests);
/// <summary>
/// Expected = confirmed attending guests. Companions = attending plus-ones (GUEST_PLUS_ONE + HOST_APPROVED_EXTRA).
/// Breakdown fields split confirmed guests by Origin and count distinct invitations with at least one confirmed guest.
/// </summary>
public sealed record RsvpPeopleStats(int Expected, int Companions, int Maybe,
    int ConfirmedInvitations = 0, int HostInvitedConfirmed = 0, int GuestPlusOneConfirmed = 0,
    int HostApprovedExtraConfirmed = 0, int WalkInConfirmed = 0);
public sealed record RsvpSeatStats(int Invited, int Attending, int Maybe, int Pending, int Declined, int UnassignedAttending);
public sealed record RsvpNoteCount(string Note, int Count);
public sealed record RsvpNoteStats(int InvitationsWithDietaryNote, int InvitationsWithNote, IReadOnlyList<RsvpNoteCount> TopDietaryNotes);
public sealed record RsvpSideStats(string Side, int Invited, int Responded, int Expected);
public sealed record RsvpDeliveryStats(int Sent, int Unsent, int Online, int HandDelivered, int TotalSends);

/// <summary>
/// Couple06 live headcount. Capacity numbers are wedding-wide; the other numbers follow the side/group filter.
/// Clients refetch it on realtime events (RsvpChanged, RsvpOverLimit, ...) and after a reconnect.
/// </summary>
public sealed record RsvpDashboardDto(Guid WeddingId, DateTimeOffset GeneratedAt, DateTimeOffset? RsvpDeadline, RsvpCapacityStats Capacity,
    RsvpInvitationStats Invitations, RsvpActionStats NeedsAction, RsvpPeopleStats People, int LockedGuests, RsvpNoteStats Notes,
    IReadOnlyList<RsvpSideStats> BySide, RsvpSeatStats? Seats = null, RsvpDeliveryStats? Delivery = null);

/// <summary>
/// One invitation in the couple's list. MaxAllowedGuests = the invitation's threshold; People = people coming; OverLimit = over the threshold
/// and not marked as seen. Phone/Email are only filled for users who may view guests (GUEST_VIEW).
/// Guest05: RemindersSent (of at most 3), when the last reminder went out and the status of the latest one.
/// </summary>
public sealed record RsvpGuestRowDto(Guid GuestId, string RecipientName, string Side, InviteMe.Domain.Guests.GuestGroupKind? Group, string? GroupName, string? Phone, string? Email,
    string RsvpStatus, int MaxAllowedGuests, int People, int MaybePeople, bool OverLimit, bool NeedsAction, bool PendingRequest, bool Locked,
    string? DietaryNote, string? Note, DateTimeOffset? RespondedAt, DateTimeOffset? UpdatedAt, int RemindersSent, DateTimeOffset? LastRemindedAt,
    string? LastReminderStatus, IReadOnlyList<RsvpGuestPersonDto>? Members = null,
    bool OnlineSent = false, bool HandDelivered = false, int SendCount = 0);

public sealed record RsvpExportFile(byte[] Content, string FileName);

public static class RsvpGuestStatus
{
    public const string NotResponded = "NOT_RESPONDED", Attending = "ATTENDING", Maybe = "MAYBE", Declined = "DECLINED", NeedsAction = "NEEDS_ACTION";
    public static readonly IReadOnlySet<string> Filters = new HashSet<string> { NotResponded, Attending, Maybe, Declined, NeedsAction };

    public static string Of(RsvpDashboardGuest g) => g.RsvpStatus switch
    {
        null or "PENDING" => NotResponded, "MAYBE" => Maybe, "DECLINED" => Declined, _ => Attending
    };

    public static bool WaitsForCouple(RsvpDashboardGuest g) => g.OverLimit || g.PendingRequest;

    /// <summary>NEEDS_ACTION is not an answer: it lists invitations the couple should look at, whatever their answer.</summary>
    public static bool Matches(RsvpDashboardGuest g, string status) => status == NeedsAction ? WaitsForCouple(g) : Of(g) == status;
}

public sealed class RsvpDashboardFilterValidator : AbstractValidator<RsvpDashboardFilter>
{
    public RsvpDashboardFilterValidator()
    {
        RuleFor(x => x.Side).Must(x => x is null || x is "BRIDE" or "GROOM" or "MUTUAL" or "UNSPECIFIED").WithMessage("Side must be BRIDE, GROOM, MUTUAL or UNSPECIFIED.");
        RuleFor(x => x.Status).Must(x => x is null || RsvpGuestStatus.Filters.Contains(x))
            .WithMessage("Status must be NOT_RESPONDED, ATTENDING, MAYBE, DECLINED or NEEDS_ACTION.");
        RuleFor(x => x.Search).MaximumLength(100);
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value));
    }
}

/// <summary>Couple06 dashboard: headcount, filters, guest list (incl. who has not answered yet) and CSV export for Excel.</summary>
public sealed class RsvpDashboardHandler(IRsvpStore store, IWeddingPermissionService permissions, RequestValidation<RsvpDashboardFilter> filters,
    RequestValidation<PageRequest> pages, TimeProvider clock)
{
    public async Task<RsvpDashboardDto> SummaryAsync(Guid weddingId, RsvpDashboardFilter filter, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.RSVP_VIEW, ct);
        await filters.ValidateAsync(filter, ct);
        var scopedFilter = ScopedFilter(filter, scope);
        return RsvpDashboardMath.Summarize(await store.DashboardAsync(weddingId, scope.IsWeddingWide ? null : scope.GroupIds, ct), scopedFilter, clock.GetUtcNow());
    }

    public async Task<PagedResult<RsvpGuestRowDto>> GuestsAsync(Guid weddingId, RsvpDashboardFilter filter, PageRequest page, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.RSVP_VIEW, ct);
        await filters.ValidateAsync(filter, ct); await pages.ValidateAsync(page, ct);
        var contacts = await CanViewContactsAsync(weddingId, scope, ct);
        var rows = RsvpDashboardMath.Filter(await store.DashboardAsync(weddingId, scope.IsWeddingWide ? null : scope.GroupIds, ct), ScopedFilter(filter, scope)).Select(g => RsvpDashboardMath.Row(g, contacts)).ToList();
        return new(rows.Skip((page.Page - 1) * page.PageSize).Take(page.PageSize).ToList(), page.Page, page.PageSize, rows.Count);
    }

    public async Task<RsvpExportFile> ExportAsync(Guid weddingId, RsvpDashboardFilter filter, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.RSVP_VIEW, ct);
        await filters.ValidateAsync(filter, ct);
        var contacts = await CanViewContactsAsync(weddingId, scope, ct);
        var guests = RsvpDashboardMath.Filter(await store.DashboardAsync(weddingId, scope.IsWeddingWide ? null : scope.GroupIds, ct), ScopedFilter(filter, scope));
        return new(RsvpDashboardMath.Csv(guests, contacts), $"rsvp-{clock.GetUtcNow():yyyyMMdd-HHmm}.csv");
    }

    private static RsvpDashboardFilter ScopedFilter(RsvpDashboardFilter filter, WeddingPermissionScope scope)
    {
        if (scope.IsWeddingWide) return filter;
        if (filter.Group is { } id && !scope.GroupIds.Contains(id)) return filter with { Group = (InviteMe.Domain.Guests.GuestGroupKind)(-1) };
        return filter;
    }

    private async Task<bool> CanViewContactsAsync(Guid weddingId, WeddingPermissionScope rsvpScope, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.GUEST_VIEW, ct)) return false;
        var guestScope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.GUEST_VIEW, ct);
        return guestScope.IsWeddingWide || (!rsvpScope.IsWeddingWide && rsvpScope.GroupIds.IsSubsetOf(guestScope.GroupIds));
    }
}

/// <summary>Pure counting/formatting, unit-testable without a database.</summary>
public static class RsvpDashboardMath
{
    public static IReadOnlyList<RsvpDashboardGuest> Filter(RsvpDashboardData data, RsvpDashboardFilter filter)
    {
        var search = filter.Search?.Trim();
        return data.Guests
            .Where(g => filter.Side is null || g.Side == filter.Side)
            .Where(g => filter.Group is null || g.Group == filter.Group)
            .Where(g => string.IsNullOrEmpty(search) || g.RecipientName.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Where(g => filter.Status is null || RsvpGuestStatus.Matches(g, filter.Status))
            .OrderBy(g => g.RecipientName, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Id)
            .ToList();
    }

    public static RsvpDashboardDto Summarize(RsvpDashboardData data, RsvpDashboardFilter filter, DateTimeOffset now)
    {
        var guests = Filter(data, filter with { Status = null, Search = null });
        var invited = guests.Count;
        int Count(string status) => guests.Count(g => RsvpGuestStatus.Of(g) == status);
        var (attending, maybe, declined) = (Count(RsvpGuestStatus.Attending), Count(RsvpGuestStatus.Maybe), Count(RsvpGuestStatus.Declined));
        var seats = guests.SelectMany(g => g.People).ToList();
        var confirmed = seats.Where(p => p.AttendanceStatus == "ATTENDING").ToList();
        var maybeSeats = seats.Count(p => p.AttendanceStatus == "MAYBE");
        var declinedSeats = seats.Count(p => p.AttendanceStatus == "DECLINED");
        var maybePeople = guests.Sum(g => g.MaybePartySize);
        var dietary = guests.Select(Dietary).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();
        var topNotes = dietary.GroupBy(n => n.ToLower(CultureInfo.CurrentCulture))
            .Select(x => new RsvpNoteCount(x.First(), x.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Note, StringComparer.CurrentCulture).Take(10).ToList();
        return new(data.WeddingId, now, data.RsvpDeadline,
            new(data.Capacity, data.Occupied, data.Capacity is { } max ? Math.Max(0, max - data.Occupied) : null,
                data.Capacity is { } over && data.Occupied > over, data.Capacity is { } by ? Math.Max(0, data.Occupied - by) : 0,
                data.Capacity is { } cap && data.Occupied + data.Guests.Sum(g => g.MaybePartySize) > cap,
                data.Allocated, data.Capacity is { } capacity && data.Allocated is { } allocated ? Math.Max(0, capacity - allocated) : null),
            new(invited, attending, maybe, declined, invited - attending - maybe - declined,
                invited == 0 ? 0 : Math.Round(100m * (attending + declined) / invited, 1)),
            new(guests.Count(RsvpGuestStatus.WaitsForCouple), guests.Count(g => g.OverLimit), guests.Count(g => g.PendingRequest)),
            new(confirmed.Count,
                confirmed.Count(p => p.Origin is InviteMe.Domain.Guests.GuestOrigin.GuestPlusOne or InviteMe.Domain.Guests.GuestOrigin.HostApprovedExtra),
                maybePeople,
                guests.Count(g => g.People.Any(p => p.AttendanceStatus == "ATTENDING")),
                confirmed.Count(p => p.Origin == InviteMe.Domain.Guests.GuestOrigin.HostInvited),
                confirmed.Count(p => p.Origin == InviteMe.Domain.Guests.GuestOrigin.GuestPlusOne),
                confirmed.Count(p => p.Origin == InviteMe.Domain.Guests.GuestOrigin.HostApprovedExtra),
                confirmed.Count(p => p.Origin == InviteMe.Domain.Guests.GuestOrigin.WalkIn)),
            guests.Count(g => g.Locked),
            new(dietary.Count, guests.Count(g => g.Note is not null), topNotes),
            guests.GroupBy(g => g.Side).OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new RsvpSideStats(x.Key, x.Count(), x.Count(g => g.RsvpStatus is not null and not "PENDING"),
                    x.Sum(g => g.People.Count(p => p.AttendanceStatus == "ATTENDING")))).ToList(),
            new(seats.Count, confirmed.Count, maybeSeats, seats.Count - confirmed.Count - maybeSeats - declinedSeats,
                declinedSeats, confirmed.Count(p => !p.HasAssignedSeat)),
            new(guests.Count(g => g.OnlineSent || g.HandDelivered),
                guests.Count(g => !g.OnlineSent && !g.HandDelivered),
                guests.Count(g => g.OnlineSent),
                guests.Count(g => g.HandDelivered),
                guests.Sum(g => g.SendCount)));
    }

    public static RsvpGuestRowDto Row(RsvpDashboardGuest g, bool contacts) =>
        new(g.Id, g.RecipientName, g.Side, g.Group, g.GroupName, contacts ? g.Phone : null, contacts ? g.Email : null, RsvpGuestStatus.Of(g),
            g.MaxAllowedGuests, g.People.Count(p => p.AttendanceStatus == "ATTENDING"), g.MaybePartySize, g.OverLimit, RsvpGuestStatus.WaitsForCouple(g),
            g.PendingRequest, g.Locked, Dietary(g), g.Note, g.SubmittedAt, g.UpdatedAt, g.RemindersSent, g.LastRemindedAt, g.LastReminderStatus,
            g.People.Select(p => new RsvpGuestPersonDto(p.PersonId, p.FullName ?? "", p.AttendanceStatus, p.DietaryNote, p.HasAssignedSeat, p.Origin)).ToList(),
            g.OnlineSent, g.HandDelivered, g.SendCount);

    /// <summary>One line per invitation (UTF-8 with BOM so Excel shows Vietnamese). Cells are protected against formula injection.</summary>
    public static byte[] Csv(IEnumerable<RsvpDashboardGuest> guests, bool contacts)
    {
        var sb = new StringBuilder();
        var header = new List<string> { "Khách mời", "Bên", "Nhóm" };
        if (contacts) header.AddRange(["Số điện thoại", "Email"]);
        header.AddRange(["Trạng thái RSVP", "Ngưỡng (người)", "Đi (người)", "Phân vân (người)", "Vượt ngưỡng", "Món ăn",
            "Ghi chú RSVP", "Trả lời lúc (UTC)", "Đã nhắc (lần)", "Nhắc gần nhất (UTC)"]);
        Line(sb, header);
        foreach (var g in guests)
        {
            var cells = new List<string?> { g.RecipientName, g.Side, g.GroupName };
            if (contacts) cells.AddRange([g.Phone, g.Email]);
            cells.AddRange([RsvpGuestStatus.Of(g), Number(g.MaxAllowedGuests), Number(g.People.Count(p => p.AttendanceStatus == "ATTENDING")),
                Number(g.MaybePartySize), g.OverLimit ? "Có" : "", Dietary(g), g.Note,
                g.SubmittedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Number(g.RemindersSent),
                g.LastRemindedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)]);
            Line(sb, cells);
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string? Dietary(RsvpDashboardGuest g)
    {
        var notes = g.People
            .Select(p => p.DietaryNote?.Trim())
            .Where(note => !string.IsNullOrEmpty(note))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return notes.Count == 0 ? null : string.Join(", ", notes);
    }
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Line(StringBuilder sb, IEnumerable<string?> cells) =>
        sb.Append(string.Join(',', cells.Select(Cell))).Append("\r\n");

    private static string Cell(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') text = "'" + text; // spreadsheet formula injection
        return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }
}
