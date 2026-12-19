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
            var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct);
            if (legacyLinks.Count > 0)
            {
                var linkedInvIds = legacyLinks.Select(l => l.ReceptionInvitationId).ToArray();
                var legacyParty = await (from pg in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    join wg in db.Set<Party>().AsNoTracking() on pg.PartyId equals wg.Id
                    join w in db.Weddings on pg.WeddingId equals w.Id
                    join owner in db.Users on w.OwnerUserId equals owner.Id
                    where linkedInvIds.Contains(pg.Id) && pg.ArchivedAt == null && wg.ArchivedAt == null && owner.Status == "ACTIVE" &&
                        (w.Status == "DRAFT" || w.Status == "PUBLISHED") && (weddingId == null || pg.WeddingId == weddingId)
                    orderby pg.PartyId == legacyLinks[0].OriginalPartyId ? 0 : 1, pg.Id
                    select new { OriginalPartyId = legacyLinks[0].OriginalPartyId, pg.WeddingId, wg.RecipientName, wg.Honorific }).FirstOrDefaultAsync(ct);
                if (legacyParty is null) return null;
                var legacyInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    .Where(g => g.WeddingId == legacyParty.WeddingId && linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null)
                    .Select(g => new { g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                    .ToListAsync(ct);
                if (weddingId.HasValue)
                {
                    var matchingLegacy = legacyInvitations.FirstOrDefault(g => g.ReceptionId == db.CurrentReceptionId);
                    if (matchingLegacy is not null)
                    {
                        if (matchingLegacy.ReceptionId is { } recId && !await db.Set<WeddingReception>().AnyAsync(r =>
                            r.WeddingId == legacyParty.WeddingId && r.Id == recId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
                            return null;
                        return new(matchingLegacy.Id, legacyParty.WeddingId, legacyParty.RecipientName, legacyParty.Honorific);
                    }
                    if (db.ReceptionContext?.IsRestrictedCoHost == true) return null;
                    var otherLegacyRecIds = legacyInvitations.Where(g => g.ReceptionId.HasValue).Select(g => g.ReceptionId!.Value).ToArray();
                    if (otherLegacyRecIds.Length > 0)
                    {
                        var otherRec = await db.Set<WeddingReception>().AsNoTracking()
                            .Where(r => r.WeddingId == legacyParty.WeddingId && r.Status == WeddingReceptionStatus.ACTIVE && otherLegacyRecIds.Contains(r.Id))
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
                    return null;
                }
                if (!await db.WeddingSettings.AnyAsync(x => x.WeddingId == legacyParty.WeddingId &&
                    x.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED && x.InvitationPublishedSnapshotJson != null, ct))
                {
                    var hasAnyPublishedRec = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                        join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
                        join inv in db.Set<ReceptionInvitationDesign>().AsNoTracking() on r.Id equals inv.ReceptionId
                        where linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE &&
                            inv.Status == InvitationPublicationStatus.PUBLISHED && inv.PublishedSnapshotJson != null
                        select inv.ReceptionId).AnyAsync(ct);
                    if (!hasAnyPublishedRec) return null;
                }
                return new(legacyParty.OriginalPartyId, legacyParty.WeddingId, legacyParty.RecipientName, legacyParty.Honorific);
            }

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

        var legacyLinkedInvIds = await db.Set<LegacyPartyInvitationLink>().AsNoTracking()
            .Where(l => l.WeddingId == target.WeddingId && l.OriginalPartyId == target.GuestId)
            .Select(l => l.ReceptionInvitationId)
            .Distinct()
            .ToArrayAsync(ct);

        var partyReceptionInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
            where g.WeddingId == target.WeddingId
                && (g.PartyId == target.GuestId || legacyLinkedInvIds.Contains(g.Id))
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
        var rows = await (from place in db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                          where effectiveGuestIds.Contains(place.InvitationId) && place.ArchivedAt == null
                          join person in db.Set<InvitationSlot>().IgnoreQueryFilters() on place.ParticipantId equals (Guid?)person.Id into people
                          from person in people.DefaultIfEmpty()
                          join assignment in db.Set<SeatAssignment>().IgnoreQueryFilters() on place.Id equals assignment.PlaceId into assignments
                          from assignment in assignments.DefaultIfEmpty()
                          join table in db.Set<SeatingTable>().IgnoreQueryFilters() on assignment.TableId equals table.Id into tables
                          from table in tables.DefaultIfEmpty()
                          join checkIn in db.Set<GuestCheckIn>().IgnoreQueryFilters() on place.Id equals checkIn.PlaceId into checkIns
                          from checkIn in checkIns.DefaultIfEmpty()
                          orderby place.InvitationId, place.Position
                          select new
                          {
                              place.InvitationId, place.Id, place.Position, place.ParticipantId,
                              PersonName = person == null ? null : (person.Guest == null ? (person.DisplayLabel == "" ? "Khách đi cùng" : person.DisplayLabel) : person.Guest!.FullName),
                              Attending = person != null && person.AttendanceStatus == "ATTENDING",
                              Declined = person != null && person.AttendanceStatus == "DECLINED",
                              Undecided = person != null && (person.AttendanceStatus == "PENDING" || person.AttendanceStatus == "MAYBE"),
                              Table = table == null ? null : table.Name, SeatNumber = assignment == null ? null : (int?)assignment.SeatNumber,
                              CheckedInAt = checkIn == null ? null : (DateTimeOffset?)checkIn.CheckedInAt,
                              CheckInKind = checkIn == null ? null : checkIn.Kind,
                              CheckInMethod = checkIn == null ? null : checkIn.CheckInMethod,
                              CheckInRsvpStatus = checkIn == null ? null : checkIn.OriginalRsvpStatus
                          }).ToListAsync(ct);
        return rows.Select(x =>
        {
            rsvpsByInvitation.TryGetValue(x.InvitationId, out var rsvp);
            var answered = rsvp is not null && rsvp.Status is RsvpResponse.Attending or RsvpResponse.Declined;
            var tableName = x.Table is not null && receptionLabelByInvitation is not null && receptionLabelByInvitation.TryGetValue(x.InvitationId, out var label)
                ? $"{label} · {x.Table}"
                : x.Table;
            return new ReceptionSeatDto(x.Id, x.Position, x.ParticipantId, x.PersonName,
                x.CheckInKind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion
                    ? RsvpPlaceStatus.Used
                    : RsvpPlaceStatus.Of(answered && !x.Undecided, x.Attending, x.Declined),
                tableName, x.SeatNumber, x.CheckedInAt, x.CheckInKind, x.CheckInMethod,
                x.CheckInKind == CheckInKind.WalkIn ? null : x.CheckInRsvpStatus ?? rsvp?.Status ?? "NOT_RESPONDED");
        }).ToList();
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
