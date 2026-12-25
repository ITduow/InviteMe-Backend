using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class GuestAccessStore(InviteMeDbContext db, TimeProvider clock) : IGuestAccessStore
{
    // Guest routes (no weddingId) also need the published invitation, like InvitationDesignStore.FindPublicAsync;
    // the reception lookup does not depend on the invitation being published.
    public async Task<GuestAccessTarget?> FindAsync(string token, Guid? weddingId, CancellationToken ct)
    {
        if (await PublicTokenPersistence.Retired(db, token, ct)) return null;
        var row = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join wg in db.Set<Party>().AsNoTracking() on g.PartyId equals wg.Id
            join w in db.Weddings on g.WeddingId equals w.Id
            join owner in db.Users on w.OwnerUserId equals owner.Id
            where g.InvitationToken == token && g.ArchivedAt == null && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                (w.Status == "DRAFT" || w.Status == "PUBLISHED") && (weddingId == null || g.WeddingId == weddingId)
            select new { g.Id, g.WeddingId, wg.RecipientName, wg.Honorific, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") }).SingleOrDefaultAsync(ct);
        if (row is null)
        {
            var party = await (from wg in db.Set<Party>().AsNoTracking()
                join w in db.Weddings on wg.WeddingId equals w.Id
                join owner in db.Users on w.OwnerUserId equals owner.Id
                where wg.InvitationToken == token && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                    (w.Status == "DRAFT" || w.Status == "PUBLISHED") && (weddingId == null || wg.WeddingId == weddingId)
                select new { wg.Id, wg.WeddingId, wg.RecipientName, wg.Honorific }).SingleOrDefaultAsync(ct);
            if (party is null) return null;
            if (weddingId.HasValue)
            {
                var partyInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    .Where(g => g.WeddingId == party.WeddingId && g.PartyId == party.Id && g.ArchivedAt == null)
                    .Select(g => new { g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                    .ToListAsync(ct);
                var matching = partyInvitations.FirstOrDefault(g => g.ReceptionId == db.CurrentReceptionId);
                if (matching is not null)
                {
                    if (matching.ReceptionId is { } recId && !await db.Set<WeddingReception>().AnyAsync(r =>
                        r.WeddingId == party.WeddingId && r.Id == recId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
                        return null;
                    return new(matching.Id, party.WeddingId, party.RecipientName, party.Honorific);
                }
                if (db.ReceptionContext?.IsRestrictedCoHost == true) return null;
                var otherRecIds = partyInvitations.Where(g => g.ReceptionId.HasValue).Select(g => g.ReceptionId!.Value).ToArray();
                if (otherRecIds.Length > 0)
                {
                    var otherRec = await db.Set<WeddingReception>().AsNoTracking()
                        .Where(r => r.WeddingId == party.WeddingId && r.Status == WeddingReceptionStatus.ACTIVE && otherRecIds.Contains(r.Id))
                        .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt)
                        .Select(r => new { r.Id, r.Name })
                        .FirstOrDefaultAsync(ct);
                    if (otherRec is not null)
                        throw new ApplicationProblemException(ProblemKind.Conflict, "WRONG_RECEPTION",
                            "This invitation belongs to a different reception of this wedding.")
                        {
                            Extensions = new Dictionary<string, object?>
                            {
                                ["receptionId"] = otherRec.Id,
                                ["receptionType"] = otherRec.Name,
                                ["receptionName"] = otherRec.Name
                            }
                        };
                }
                else if (db.CurrentReceptionId.HasValue && partyInvitations.Any(g => g.ReceptionId == null))
                {
                    throw new ApplicationProblemException(ProblemKind.Conflict, "WRONG_RECEPTION",
                        "This invitation belongs to a different reception of this wedding.")
                    {
                        Extensions = new Dictionary<string, object?>
                        {
                            ["receptionId"] = null,
                            ["receptionType"] = null
                        }
                    };
                }
                return null;
            }
            if (!await db.WeddingSettings.AnyAsync(x => x.WeddingId == party.WeddingId &&
                x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED && x.InvitationPublishedSnapshotJson != null, ct))
            {
                var hasAnyPublishedRec = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
                    join inv in db.Set<ReceptionInvitationDesign>().AsNoTracking() on r.Id equals inv.ReceptionId
                    where g.PartyId == party.Id && g.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE &&
                        inv.Status == InvitationPublicationStatus.PUBLISHED && inv.PublishedSnapshotJson != null
                    select inv.ReceptionId).AnyAsync(ct);
                if (!hasAnyPublishedRec) return null;
            }
            return new(party.Id, party.WeddingId, party.RecipientName, party.Honorific);
        }
        if ((weddingId.HasValue || db.CurrentReceptionId.HasValue) && db.CurrentReceptionId != row.ReceptionId)
        {
            if (db.ReceptionContext?.IsRestrictedCoHost == true) return null;
            if (weddingId.HasValue)
            {
                string? actualName = null;
                if (row.ReceptionId is { } actualId)
                {
                    actualName = await db.Set<WeddingReception>().AsNoTracking()
                        .Where(r => r.WeddingId == row.WeddingId && r.Id == actualId && r.Status == WeddingReceptionStatus.ACTIVE)
                        .Select(r => r.Name)
                        .SingleOrDefaultAsync(ct);
                    if (actualName is null) return null;
                }
                throw new ApplicationProblemException(ProblemKind.Conflict, "WRONG_RECEPTION",
                    "This invitation belongs to a different reception of this wedding.")
                {
                    Extensions = new Dictionary<string, object?>
                    {
                        ["receptionId"] = row.ReceptionId,
                        ["receptionType"] = actualName,
                        ["receptionName"] = actualName
                    }
                };
            }
            return null;
        }
        if (row.ReceptionId is { } receptionId)
        {
            if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(r =>
                r.WeddingId == row.WeddingId && r.Id == receptionId && r.Status == WeddingReceptionStatus.ACTIVE, ct)) return null;
            if (weddingId is null)
            {
                var recDesign = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                    .Where(i => i.WeddingId == row.WeddingId && i.ReceptionId == receptionId)
                    .Select(i => new { i.DesignMode, i.Status, i.PublishedSnapshotJson, i.SharedPublishedSnapshotJson, i.PinnedSharedVersion })
                    .SingleOrDefaultAsync(ct);
                var weddingPublished = await db.WeddingSettings.AsNoTracking()
                    .Where(x => x.WeddingId == row.WeddingId && x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                    .Select(x => x.InvitationPublishedSnapshotJson)
                    .SingleOrDefaultAsync(ct);
                var effectiveSnapshot = InvitationDesignStore.EffectiveReceptionSnapshotJson(
                    recDesign?.DesignMode,
                    recDesign?.Status,
                    recDesign?.PublishedSnapshotJson,
                    recDesign?.SharedPublishedSnapshotJson,
                    recDesign?.PinnedSharedVersion,
                    weddingPublished);
                if (string.IsNullOrWhiteSpace(effectiveSnapshot)) return null;
            }
            scope.Bind(row.WeddingId, receptionId);
        }
        else if (weddingId is null && !await db.WeddingSettings.AnyAsync(x => x.WeddingId == row.WeddingId &&
            x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED && x.InvitationPublishedSnapshotJson != null, ct)) return null;
        return new(row.Id, row.WeddingId, row.RecipientName, row.Honorific);
    }

    public async Task<(bool Published, IReadOnlyList<ReceptionSeatDto> Seats)> PublicSeatsForTargetAsync(GuestAccessTarget target, CancellationToken ct)
    {
        if (db.CurrentReceptionId.HasValue)
        {
            var published = (await PublicationAsync(target.WeddingId, ct)).Published;
            return published ? (true, await SeatsAsync(target.GuestId, ct)) : (false, []);
        }

        var partyReceptionInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
            where g.WeddingId == target.WeddingId && g.PartyId == target.GuestId
                && g.ArchivedAt == null && g.Party!.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
            orderby r.StartsAt == null, r.StartsAt, r.CreatedAt
            select new { g.Id, ReceptionId = r.Id, r.Name, r.InvitationTitle }).ToListAsync(ct);

        if (partyReceptionInvitations.Count > 0)
        {
            var recIds = partyReceptionInvitations.Select(x => x.ReceptionId).ToArray();
            var weddingPublishedSnapshot = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == target.WeddingId && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                .Select(s => s.InvitationPublishedSnapshotJson)
                .SingleOrDefaultAsync(ct);
            var recDesignsByRecId = await db.Set<InviteMe.Domain.Invitations.ReceptionInvitationDesign>().AsNoTracking()
                .Where(d => d.WeddingId == target.WeddingId && recIds.Contains(d.ReceptionId))
                .ToDictionaryAsync(d => d.ReceptionId, ct);
            var receptionDesignRecIds = recIds
                .Where(rid =>
                {
                    recDesignsByRecId.TryGetValue(rid, out var d);
                    return !string.IsNullOrWhiteSpace(InvitationDesignStore.EffectiveReceptionSnapshotJson(
                        d?.DesignMode, d?.Status, d?.PublishedSnapshotJson, d?.SharedPublishedSnapshotJson, d?.PinnedSharedVersion, weddingPublishedSnapshot));
                })
                .ToHashSet();
            var publishedRecIds = (await db.Set<SeatingPlan>().IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.WeddingId == target.WeddingId && p.PublishedAt != null
                    && EF.Property<Guid?>(p, "ReceptionId") != null
                    && recIds.Contains(EF.Property<Guid?>(p, "ReceptionId")!.Value))
                .Select(p => EF.Property<Guid?>(p, "ReceptionId")!.Value)
                .ToListAsync(ct))
                .Where(receptionDesignRecIds.Contains)
                .ToHashSet();

            if (publishedRecIds.Count == 0) return (false, []);

            var publishedInvitations = partyReceptionInvitations.Where(x => publishedRecIds.Contains(x.ReceptionId)).ToArray();
            var labelByInvitation = partyReceptionInvitations.Count > 1
                ? publishedInvitations.ToDictionary(x => x.Id, x => string.IsNullOrWhiteSpace(x.InvitationTitle) ? x.Name : x.InvitationTitle!)
                : null;

            var seats = await LoadSeatsForInvitationsAsync(publishedInvitations.Select(x => x.Id).ToArray(), labelByInvitation, ct);
            return (true, seats);
        }

        var legacyPublished = (await PublicationAsync(target.WeddingId, ct)).Published;
        return legacyPublished ? (true, await SeatsAsync(target.GuestId, ct)) : (false, []);
    }

    // Place status follows RsvpStore: PENDING until the party answers, then USED when the place's person attends.
    public async Task<IReadOnlyList<ReceptionSeatDto>> SeatsAsync(Guid guestId, CancellationToken ct)
    {
        var guestIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.PartyId == guestId && g.ArchivedAt == null)
            .Select(g => g.Id)
            .ToArrayAsync(ct);
        var effectiveGuestIds = guestIds.Length > 0 ? guestIds : [guestId];
        return await LoadSeatsForInvitationsAsync(effectiveGuestIds, null, ct);
    }

    private async Task<IReadOnlyList<ReceptionSeatDto>> LoadSeatsForInvitationsAsync(
        Guid[] effectiveGuestIds,
        IReadOnlyDictionary<Guid, string>? receptionLabelByInvitation,
        CancellationToken ct)
    {
        var rsvpsByInvitation = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => effectiveGuestIds.Contains(x.GuestId))
            .ToDictionaryAsync(x => x.GuestId, ct);
            var named = await (from person in db.Set<Guest>().AsNoTracking()
                               where person.ReceptionInvitationId.HasValue && effectiveGuestIds.Contains(person.ReceptionInvitationId.Value)
                                     && person.ArchivedAt == null
                               join assignment in db.Set<SeatAssignment>() on (Guid?)person.Id equals assignment.PersonGuestId into assignments
                               from assignment in assignments.DefaultIfEmpty()
                               join table in db.Set<SeatingTable>().IgnoreQueryFilters() on assignment.TableId equals table.Id into tables
                               from table in tables.DefaultIfEmpty()
                               join c in db.Set<GuestCheckIn>().IgnoreQueryFilters()
                                   on new { GuestId = (Guid?)person.Id, InvitationId = person.ReceptionInvitationId }
                                   equals new { GuestId = c.PersonGuestId, InvitationId = (Guid?)c.GuestId } into checkIns
                               from checkIn in checkIns.DefaultIfEmpty()
                               orderby person.ReceptionInvitationId, person.InvitationOrder
                               select new { person.Id, person.ReceptionInvitationId, person.InvitationOrder, person.FullName, person.AttendanceStatus, person.SeatReleasedAt,
                                   TableName = table == null ? null : table.Name, SeatNumber = assignment == null ? (int?)null : assignment.SeatNumber,
                                   CheckedInAt = checkIn == null ? (DateTimeOffset?)null : checkIn.CheckedInAt,
                                   Kind = checkIn == null ? null : checkIn.Kind, Method = checkIn == null ? null : checkIn.CheckInMethod,
                                   Original = checkIn == null ? null : checkIn.OriginalRsvpStatus }).ToListAsync(ct);
            return named.Select(p =>
            {
                rsvpsByInvitation.TryGetValue(p.ReceptionInvitationId!.Value, out var rsvp);
                var status = p.Kind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion ? RsvpPlaceStatus.Used
                    : RsvpPlaceStatus.Of(rsvp?.Status is RsvpResponse.Attending or RsvpResponse.Declined && p.AttendanceStatus is not ("PENDING" or "MAYBE"),
                        p.AttendanceStatus == RsvpResponse.Attending, p.AttendanceStatus == RsvpResponse.Declined);
                var table = p.TableName is not null && receptionLabelByInvitation?.TryGetValue(p.ReceptionInvitationId.Value, out var label) == true
                    ? $"{label} · {p.TableName}" : p.TableName;
                return new ReceptionSeatDto(p.Id, p.InvitationOrder, p.Id, p.FullName, status, table, p.SeatNumber,
                    p.CheckedInAt, p.Kind, p.Method, p.Kind == CheckInKind.WalkIn ? null : p.Original ?? rsvp?.Status ?? "NOT_RESPONDED", p.SeatReleasedAt);
            }).ToList();
    }

    public async Task<GuestSeatingMapDto> PublicSeatingMapForTargetAsync(GuestAccessTarget target, CancellationToken ct)
    {
        if (db.CurrentReceptionId is { } scopedReceptionId)
        {
            var rec = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == target.WeddingId && r.Id == scopedReceptionId && r.Status == WeddingReceptionStatus.ACTIVE)
                .Select(r => new { r.Id, r.Name, r.InvitationTitle, r.VenueName, r.StartsAt, r.Timezone })
                .SingleOrDefaultAsync(ct);
            if (rec is null) return new(target.RecipientName, target.Honorific, false, []);
            var map = await BuildReceptionSeatingMapAsync(
                target.WeddingId,
                rec.Id,
                string.IsNullOrWhiteSpace(rec.InvitationTitle) ? rec.Name : rec.InvitationTitle!,
                rec.VenueName,
                rec.StartsAt,
                rec.Timezone,
                target.GuestId,
                ct);
            return map is null
                ? new(target.RecipientName, target.Honorific, false, [])
                : new(target.RecipientName, target.Honorific, true, [map]);
        }

        var partyReceptionInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
            where g.WeddingId == target.WeddingId && g.PartyId == target.GuestId
                && g.ArchivedAt == null && g.Party!.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
            orderby r.StartsAt == null, r.StartsAt, r.CreatedAt
            select new { g.Id, ReceptionId = r.Id, r.Name, r.InvitationTitle, r.VenueName, r.StartsAt, r.Timezone }).ToListAsync(ct);

        if (partyReceptionInvitations.Count > 0)
        {
            var recIds = partyReceptionInvitations.Select(x => x.ReceptionId).ToArray();
            var weddingPublishedSnapshot = await db.WeddingSettings.AsNoTracking()
                .Where(s => s.WeddingId == target.WeddingId && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                .Select(s => s.InvitationPublishedSnapshotJson)
                .SingleOrDefaultAsync(ct);
            var recDesignsByRecId = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
                .Where(d => d.WeddingId == target.WeddingId && recIds.Contains(d.ReceptionId))
                .ToDictionaryAsync(d => d.ReceptionId, ct);
            var publishedDesignRecIds = recIds.Where(rid =>
            {
                recDesignsByRecId.TryGetValue(rid, out var d);
                return !string.IsNullOrWhiteSpace(InvitationDesignStore.EffectiveReceptionSnapshotJson(
                    d?.DesignMode, d?.Status, d?.PublishedSnapshotJson, d?.SharedPublishedSnapshotJson, d?.PinnedSharedVersion, weddingPublishedSnapshot));
            }).ToHashSet();

            var receptionMaps = new List<GuestReceptionSeatingMapDto>();
            foreach (var item in partyReceptionInvitations.Where(x => publishedDesignRecIds.Contains(x.ReceptionId)))
            {
                var map = await BuildReceptionSeatingMapAsync(
                    target.WeddingId,
                    item.ReceptionId,
                    string.IsNullOrWhiteSpace(item.InvitationTitle) ? item.Name : item.InvitationTitle!,
                    item.VenueName,
                    item.StartsAt,
                    item.Timezone,
                    item.Id,
                    ct);
                if (map is not null) receptionMaps.Add(map);
            }
            return receptionMaps.Count == 0
                ? new(target.RecipientName, target.Honorific, false, [])
                : new(target.RecipientName, target.Honorific, true, receptionMaps);
        }

        var weddingTitle = await db.Weddings.AsNoTracking()
            .Where(w => w.Id == target.WeddingId)
            .Select(w => w.Title)
            .SingleOrDefaultAsync(ct) ?? "Tiệc cưới";
        var legacyMap = await BuildReceptionSeatingMapAsync(
            target.WeddingId, null, weddingTitle, null, null, "Asia/Ho_Chi_Minh", target.GuestId, ct);
        return legacyMap is null
            ? new(target.RecipientName, target.Honorific, false, [])
            : new(target.RecipientName, target.Honorific, true, [legacyMap]);
    }

    private async Task<GuestReceptionSeatingMapDto?> BuildReceptionSeatingMapAsync(
        Guid weddingId,
        Guid? receptionId,
        string receptionName,
        string? venueName,
        DateTimeOffset? startsAt,
        string timezone,
        Guid invitationId,
        CancellationToken ct)
    {
        var plan = await db.Set<SeatingPlan>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(p => p.WeddingId == weddingId && EF.Property<Guid?>(p, "ReceptionId") == receptionId, ct);
        if (plan?.PublishedAt is null) return null;

        var rsvp = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.GuestId == invitationId, ct);

        var named = await (from person in db.Set<Guest>().AsNoTracking()
            where person.ReceptionInvitationId == invitationId && person.ArchivedAt == null
            join assignment in db.Set<SeatAssignment>().AsNoTracking() on (Guid?)person.Id equals assignment.PersonGuestId into assignments
            from assignment in assignments.DefaultIfEmpty()
            join table in db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking() on assignment.TableId equals table.Id into tables
            from table in tables.DefaultIfEmpty()
            join c in db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                on new { GuestId = (Guid?)person.Id, InvitationId = person.ReceptionInvitationId }
                equals new { GuestId = c.PersonGuestId, InvitationId = (Guid?)c.GuestId } into checkIns
            from checkIn in checkIns.DefaultIfEmpty()
            orderby person.InvitationOrder
            select new
            {
                person.InvitationOrder,
                person.FullName,
                person.AttendanceStatus,
                TableId = table == null ? (Guid?)null : table.Id,
                TableName = table == null ? null : table.Name,
                SeatNumber = assignment == null ? (int?)null : assignment.SeatNumber,
                Kind = checkIn == null ? null : checkIn.Kind
            }).ToListAsync(ct);

        var seats = named.Select(p =>
        {
            var status = p.Kind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion
                ? RsvpPlaceStatus.Used
                : RsvpPlaceStatus.Of(
                    rsvp?.Status is RsvpResponse.Attending or RsvpResponse.Declined && p.AttendanceStatus is not ("PENDING" or "MAYBE"),
                    p.AttendanceStatus == RsvpResponse.Attending,
                    p.AttendanceStatus == RsvpResponse.Declined);
            var hideSeat = status == RsvpPlaceStatus.Unused;
            return new GuestSeatMapAssignmentDto(
                p.InvitationOrder,
                p.FullName,
                status,
                hideSeat ? null : p.TableId,
                hideSeat ? null : p.TableName,
                hideSeat ? null : p.SeatNumber);
        }).ToArray();

        var mySeatNumbersByTable = seats
            .Where(s => s.TableId.HasValue)
            .GroupBy(s => s.TableId!.Value)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<int>)g.Where(s => s.SeatNumber.HasValue).Select(s => s.SeatNumber!.Value).Distinct().Order().ToArray());

        var canvas = ReadCanvasLayout(plan.CanvasLayout);
        var canvasTables = canvas?.Tables ?? [];

        var allTables = await db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && EF.Property<Guid?>(t, "ReceptionId") == receptionId)
            .OrderBy(t => t.Name).ThenBy(t => t.Id)
            .ToListAsync(ct);

        // Hide unopened reserve tables unless this guest is explicitly seated at one.
        var visibleTables = allTables
            .Where(t => !t.IsReserve || t.ReserveOpenedAt != null || mySeatNumbersByTable.ContainsKey(t.Id))
            .Select(t =>
            {
                canvasTables.TryGetValue(t.Id.ToString(), out var ctPos);
                var isMine = mySeatNumbersByTable.TryGetValue(t.Id, out var mySeats);
                return new GuestSeatingMapTableDto(
                    t.Id,
                    t.Name,
                    t.Capacity,
                    ctPos?.Side ?? t.Side,
                    t.Row,
                    t.Column,
                    ctPos?.Shape ?? "round",
                    ctPos?.X,
                    ctPos?.Y,
                    isMine,
                    isMine ? mySeats! : []);
            })
            .ToArray();

        var layout = new GuestSeatingMapLayoutDto(
            canvas?.SplitZones ?? true,
            plan.BrideTablesPerRow,
            plan.GroomTablesPerRow,
            canvas?.Stage,
            canvas?.Zones ?? new Dictionary<string, CanvasZone>(),
            canvas?.Objects ?? [],
            canvas?.ReceptionMode);

        return new GuestReceptionSeatingMapDto(
            receptionId,
            receptionName,
            venueName,
            startsAt,
            timezone,
            seats,
            visibleTables,
            layout);
    }

    private static CanvasLayout? ReadCanvasLayout(JsonDocument? doc)
    {
        if (doc is null) return null;
        try
        {
            return doc.Deserialize<CanvasLayout>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<ReceptionPolicyDto> CheckInPolicyAsync(Guid weddingId, CancellationToken ct)
    {
        return await ReceptionPolicyPersistence.Read(db, weddingId, ct);
    }

    public async Task<SeatingPublicationDto> PublicationAsync(Guid weddingId, CancellationToken ct) =>
        Dto(await db.Set<SeatingPlan>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct));

    // Publishing does not bump the plan version, so open drag/drop sessions keep their expectedVersion.
    public async Task<SeatingPublicationDto> SetPublishedAsync(Guid weddingId, Guid? actor, bool published, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if (plan is null) { plan = new() { WeddingId = weddingId }; db.Add(plan); }
        if (published && plan.PublishedAt is null) { plan.PublishedAt = clock.GetUtcNow(); plan.PublishedBy = actor; }
        if (!published) { plan.PublishedAt = null; plan.PublishedBy = null; }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(plan);
    }

    private static SeatingPublicationDto Dto(SeatingPlan? plan) => new(plan?.PublishedAt is not null, plan?.PublishedAt, plan?.PublishedBy);
}
