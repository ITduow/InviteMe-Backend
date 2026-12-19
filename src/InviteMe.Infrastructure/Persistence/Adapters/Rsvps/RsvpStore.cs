using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Rsvps;

/// <summary>
/// RSVP persistence over reception invitations and stable invitation slots.
/// Guest stores real identities; nullable slot occupants allow unnamed reservations.
/// Slot attendance drives the guest list, seating and check-in; place usage is derived.
/// Invited places are confirmed immediately; extra people are a separate pending change request.
/// A host approval allocates the extra places after checking reception capacity and wedding quota.
/// Legacy confirmed/check-in attendance is preserved. MAYBE does not create attending people.
/// Deadline/explicit locks continue to queue the whole change until a host approves it.
/// Lock order for every write: wedding row → planning guest row (FOR UPDATE).
/// </summary>
public sealed class RsvpStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Infrastructure.Notifications.WeddingNotifier notifier, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IRsvpStore
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);
    private const string Primary = "PRIMARY", Companion = "COMPANION", Attending = "ATTENDING", Declined = "DECLINED", Pending = "PENDING";

    // ---------- reads ----------

    public async Task<RsvpMemberDto> PublicCreateMemberAsync(string token, CreateRsvpMember input, CancellationToken ct)
    {
        var created = (await PublicCreateMembersAsync(token, new([input]), ct)).Single();
        return new(created.Id, created.FullName);
    }

    public async Task<IReadOnlyList<CreatedRsvpMemberDto>> PublicCreateMembersAsync(string token, CreateRsvpMembers input, CancellationToken ct)
    {
        var hub = await PublicHubGetAsync(token, ct);
        if (hub.Receptions.Count == 0)
            throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct, asNoTracking: false);
        if (legacyLinks.Count > 0)
        {
            var weddingId = legacyLinks[0].WeddingId;
            await PlanningPersistence.LockWedding(db, weddingId, ct);
            if (await PublicTokenPersistence.Retired(db, token, ct))
                throw InvitationUnavailable();
            var linkedInvIds = legacyLinks.Select(l => l.ReceptionInvitationId).ToArray();
            var activeInvPartyIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == weddingId && linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null)
                .Select(g => g.PartyId)
                .Distinct()
                .ToListAsync(ct);
            if (activeInvPartyIds.Count == 0)
                throw InvitationUnavailable();
            var allowedRecIds = hub.Receptions.Where(r => r.ReceptionId != Guid.Empty).Select(r => r.ReceptionId).ToArray();
            var publicRecs = await db.Set<WeddingReception>().Where(r => r.WeddingId == weddingId && allowedRecIds.Contains(r.Id)).ToListAsync(ct);
            if (publicRecs.Count > 0 && publicRecs.All(r => r.RsvpPhase(clock.GetUtcNow(), hub.Receptions.FirstOrDefault(x => x.ReceptionId == r.Id)?.Rsvp.RsvpDeadline) is "NOT_OPEN" or "CLOSED"))
                throw Rule("RSVP_UNAVAILABLE", "Chưa có tiệc mở nhận phản hồi hoặc các tiệc đã kết thúc.");
            if (input.Members is null || input.Members.Count == 0 || input.Members.Count > WeddingRsvpSettings.MaxPartySize)
                throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một lần gửi tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
            foreach (var candidate in input.Members)
            {
                if (candidate is null || candidate.RequestId == Guid.Empty || !InviteMe.Application.Features.Guests.Planning.PlanningText.Valid(candidate.FullName, 150, required: true))
                    throw new FluentValidation.ValidationException("Họ tên thành viên không hợp lệ (1–150 ký tự, không bắt đầu bằng ký tự công thức).");
            }

            var canonicalPartyId = activeInvPartyIds.Contains(legacyLinks[0].OriginalPartyId)
                ? legacyLinks[0].OriginalPartyId
                : activeInvPartyIds[0];
            var existingCanonicalCount = (hub.LeaderGuestId.HasValue ? 1 : 0) + hub.KnownCompanions.Count;
            var legacyCreated = new List<CreatedRsvpMemberDto>();
            foreach (var member in input.Members)
            {
                var cleanedName = InviteMe.Application.Features.Guests.Planning.PlanningText.Clean(member.FullName);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    $"RSVP_MEMBER:{legacyLinks[0].OriginalPartyId}:{cleanedName}")));
                var receipt = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Key == member.RequestId, ct);
                if (receipt is not null)
                {
                    if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
                    var prior = JsonSerializer.Deserialize<RsvpMemberDto>(receipt.ResultJson)!;
                    legacyCreated.Add(new(member.RequestId, prior.Id, prior.FullName));
                    continue;
                }
                if (existingCanonicalCount >= WeddingRsvpSettings.MaxPartySize)
                    throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
                existingCanonicalCount++;

                var canonicalPerson = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = canonicalPartyId, FullName = cleanedName };
                db.Add(canonicalPerson);
                var localIdByParty = new Dictionary<Guid, Guid> { [canonicalPartyId] = canonicalPerson.Id };
                foreach (var otherPartyId in activeInvPartyIds.Where(pid => pid != canonicalPartyId))
                {
                    var clone = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = otherPartyId, FullName = cleanedName };
                    db.Add(clone);
                    localIdByParty[otherPartyId] = clone.Id;
                }
                foreach (var link in legacyLinks.Where(l => localIdByParty.ContainsKey(l.LocalPartyId)))
                {
                    var map = LegacyPartyTokenPersistence.ParseForwardMap(link.GuestIdMapJson);
                    map[canonicalPerson.Id] = localIdByParty[link.LocalPartyId];
                    link.GuestIdMapJson = LegacyPartyTokenPersistence.SerializeForwardMap(map);
                }

                var dto = new RsvpMemberDto(canonicalPerson.Id, canonicalPerson.FullName);
                db.Add(new IdempotencyReceipt
                {
                    Id = Guid.NewGuid(),
                    WeddingId = weddingId,
                    Key = member.RequestId,
                    RequestHash = hash,
                    ResultJson = JsonSerializer.Serialize(dto)
                });
                legacyCreated.Add(new(member.RequestId, canonicalPerson.Id, canonicalPerson.FullName));
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return legacyCreated;
        }

        var party = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == hub.WeddingGuestId && p.ArchivedAt == null, ct)
            ?? throw InvitationUnavailable();
        await PlanningPersistence.LockWedding(db, party.WeddingId, ct);
        var isPartyToken = await db.Set<Party>().AnyAsync(p => p.Id == party.Id && p.InvitationToken == token && p.ArchivedAt == null, ct);
        Guid? scopedReceptionId = null;
        if (!isPartyToken)
        {
            var scopedInvitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.PartyId == party.Id && g.InvitationToken == token && g.ArchivedAt == null)
                .Select(g => new { g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                .SingleOrDefaultAsync(ct);
            if (scopedInvitation is null)
                throw InvitationUnavailable();
            scopedReceptionId = scopedInvitation.ReceptionId;
        }
        if (await PublicTokenPersistence.Retired(db, token, ct)
            || !await ReceptionGuestPersistence.Active(db).AnyAsync(g => g.WeddingId == party.WeddingId && g.PartyId == party.Id, ct))
            throw InvitationUnavailable();
        var allowedReceptionIds = hub.Receptions.Where(r => r.ReceptionId != Guid.Empty).Select(r => r.ReceptionId).ToArray();
        var publicReceptions = await db.Set<WeddingReception>().Where(r => r.WeddingId == party.WeddingId && allowedReceptionIds.Contains(r.Id)
            && (scopedReceptionId == null || r.Id == scopedReceptionId.Value)).ToListAsync(ct);
        if (publicReceptions.Count > 0 && publicReceptions.All(r => r.RsvpPhase(clock.GetUtcNow(), hub.Receptions.FirstOrDefault(x => x.ReceptionId == r.Id)?.Rsvp.RsvpDeadline) is "NOT_OPEN" or "CLOSED"))
            throw Rule("RSVP_UNAVAILABLE", "Chưa có tiệc mở nhận phản hồi hoặc các tiệc đã kết thúc.");
        if (input.Members is null || input.Members.Count == 0 || input.Members.Count > WeddingRsvpSettings.MaxPartySize)
            throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một lần gửi tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
        foreach (var candidate in input.Members)
        {
            if (candidate is null || candidate.RequestId == Guid.Empty || !InviteMe.Application.Features.Guests.Planning.PlanningText.Valid(candidate.FullName, 150, required: true))
                throw new FluentValidation.ValidationException("Họ tên thành viên không hợp lệ (1–150 ký tự, không bắt đầu bằng ký tự công thức).");
        }
        var existingMemberCount = await db.Set<Guest>().CountAsync(g => g.WeddingId == party.WeddingId && g.PartyId == party.Id && g.ArchivedAt == null, ct);
        var created = new List<CreatedRsvpMemberDto>();
        foreach (var member in input.Members)
        {
            var cleanedName = InviteMe.Application.Features.Guests.Planning.PlanningText.Clean(member.FullName);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"RSVP_MEMBER:{party.Id}:{cleanedName}")));
            var receipt = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == party.WeddingId && r.Key == member.RequestId, ct);
            if (receipt is not null)
            {
                if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
                var prior = JsonSerializer.Deserialize<RsvpMemberDto>(receipt.ResultJson)!;
                created.Add(new(member.RequestId, prior.Id, prior.FullName)); continue;
            }
            if (existingMemberCount >= WeddingRsvpSettings.MaxPartySize)
                throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
            existingMemberCount++;
            var person = new Guest { Id = Guid.NewGuid(), WeddingId = party.WeddingId, PartyId = party.Id, FullName = cleanedName };
            var dto = new RsvpMemberDto(person.Id, person.FullName);
            db.Add(person); db.Add(new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = party.WeddingId,
                Key = member.RequestId, RequestHash = hash, ResultJson = JsonSerializer.Serialize(dto) });
            created.Add(new(member.RequestId, person.Id, person.FullName));
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return created;
    }

    public async Task<RsvpDto> PublicGetAsync(string token, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, guest) = await LockToken(token, ct);
        var result = await State(guest, ct);
        await tx.CommitAsync(ct); return GuestView(result);
    }

    public async Task<RsvpHubDto> PublicHubGetAsync(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct);
        if (legacyLinks.Count > 0)
            return await PublicLegacyHubGetAsync(legacyLinks, ct);
        var wg = await db.Set<Party>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        Guid? scopedInvitationId = null;
        if (wg is null)
        {
            var scopedRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => new { x.Id, x.PartyId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
                .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
            if (scopedRow.ReceptionId is { } tokenRecId &&
                !await db.Set<WeddingReception>().AsNoTracking().AnyAsync(r =>
                    r.Id == tokenRecId && r.Status == WeddingReceptionStatus.ACTIVE, ct))
                throw InvitationUnavailable();
            scopedInvitationId = scopedRow.Id;
            wg = await db.Set<Party>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == scopedRow.PartyId && x.ArchivedAt == null, ct) ?? throw InvitationUnavailable();
        }
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == wg.WeddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();

        var pgs = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Party).AsNoTracking()
                         join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                         from r in recs.DefaultIfEmpty()
                         where g.WeddingId == wg.WeddingId && g.PartyId == wg.Id && g.ArchivedAt == null
                             && (scopedInvitationId == null || g.Id == scopedInvitationId.Value)
                             && (EF.Property<Guid?>(g, "ReceptionId") == null || r != null && r.Status == WeddingReceptionStatus.ACTIVE)
                         orderby r == null ? 1 : 0, r == null || r.StartsAt == null ? 1 : 0, r == null ? DateTimeOffset.MinValue : (r.StartsAt ?? DateTimeOffset.MinValue), r == null ? DateTimeOffset.MinValue : r.CreatedAt, g.Id
                         select new { Guest = g, Reception = r }).ToListAsync(ct);

        var settingsFallback = pgs.Any(x => x.Reception is null)
            ? await db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == wedding.Id)
                .Select(s => new { s.VenueName, s.MainEventAt }).SingleOrDefaultAsync(ct)
            : null;
        var receptionDtos = new List<RsvpHubReceptionDto>();
        var previousScope = db.CurrentReceptionId;
        foreach (var item in pgs)
        {
            using var readScope = item.Reception is not null && db.ReceptionContext is { Enabled: true } scope
                ? scope.EnterReadScope(wedding.Id, item.Reception.Id) : null;
            var dto = GuestView(await State(item.Guest, ct));
            receptionDtos.Add(item.Reception is not null
                ? new RsvpHubReceptionDto(item.Guest.Id, item.Reception.Id, item.Reception.EffectiveInvitationTitle,
                    item.Reception.VenueName, item.Reception.StartsAt, dto,
                    item.Reception.Name, item.Reception.EffectiveInvitationTitle, item.Reception.WelcomeAt, item.Reception.MapUrl)
                : new RsvpHubReceptionDto(item.Guest.Id, Guid.Empty, "Tiệc cưới",
                    settingsFallback?.VenueName, settingsFallback?.MainEventAt, dto,
                    "Tiệc cưới", "Tiệc cưới"));
        }
        if (db.ReceptionContext is { Enabled: true } restoreScope && previousScope is { } prevId)
            restoreScope.Bind(wedding.Id, prevId);

        var known = await db.Set<Guest>().AsNoTracking().Where(g => g.WeddingId == wedding.Id && g.PartyId == wg.Id
            && g.ArchivedAt == null).OrderBy(g => g.FullName).ToListAsync(ct);
        var knownCompanions = known.Where(g => g.Id != wg.LeaderGuestId).Select(g => new RsvpHubCompanionDto(g.Id, g.FullName, "")).ToList();

        return new RsvpHubDto(wg.Id, wedding.Title, wg.RecipientName, wg.Honorific, receptionDtos, knownCompanions, wg.LeaderGuestId, known.FirstOrDefault(g => g.Id == wg.LeaderGuestId)?.FullName);
    }

    private async Task<RsvpHubDto> PublicLegacyHubGetAsync(IReadOnlyList<LegacyPartyInvitationLink> legacyLinks, CancellationToken ct)
    {
        var weddingId = legacyLinks[0].WeddingId;
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();

        var allowedInvitationIds = legacyLinks.Select(x => x.ReceptionInvitationId).ToArray();
        var linkByInvitationId = legacyLinks.ToDictionary(x => x.ReceptionInvitationId);
        var pgs = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Party).AsNoTracking()
                         join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                         from r in recs.DefaultIfEmpty()
                         where g.WeddingId == weddingId && allowedInvitationIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null
                             && (EF.Property<Guid?>(g, "ReceptionId") == null || (r != null && r.Status == WeddingReceptionStatus.ACTIVE))
                         orderby r == null ? 1 : 0, r == null || r.StartsAt == null ? 1 : 0, r == null ? DateTimeOffset.MinValue : (r.StartsAt ?? DateTimeOffset.MinValue), r == null ? DateTimeOffset.MinValue : r.CreatedAt, g.Id
                         select new { Guest = g, Reception = r }).ToListAsync(ct);
        if (pgs.Count == 0)
            throw InvitationUnavailable();

        var primaryParty = pgs.FirstOrDefault(x => x.Guest.PartyId == legacyLinks[0].OriginalPartyId)?.Guest.Party
            ?? pgs[0].Guest.Party!;
        var settingsFallback = pgs.Any(x => x.Reception is null)
            ? await db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == wedding.Id)
                .Select(s => new { s.VenueName, s.MainEventAt }).SingleOrDefaultAsync(ct)
            : null;

        var reverseMapsByInvitation = pgs.ToDictionary(
            x => x.Guest.Id,
            x => LegacyPartyTokenPersistence.BuildReverseMap(
                LegacyPartyTokenPersistence.ParseForwardMap(linkByInvitationId[x.Guest.Id].GuestIdMapJson)));

        var receptionDtos = new List<RsvpHubReceptionDto>();
        var previousScope = db.CurrentReceptionId;
        foreach (var item in pgs)
        {
            using var readScope = item.Reception is not null && db.ReceptionContext is { Enabled: true } scope
                ? scope.EnterReadScope(wedding.Id, item.Reception.Id) : null;
            var rawDto = GuestView(await State(item.Guest, ct));
            var dto = LegacyPartyTokenPersistence.RemapToCanonical(rawDto, reverseMapsByInvitation[item.Guest.Id]);
            receptionDtos.Add(item.Reception is not null
                ? new RsvpHubReceptionDto(item.Guest.Id, item.Reception.Id, item.Reception.EffectiveInvitationTitle,
                    item.Reception.VenueName, item.Reception.StartsAt, dto,
                    item.Reception.Name, item.Reception.EffectiveInvitationTitle, item.Reception.WelcomeAt, item.Reception.MapUrl)
                : new RsvpHubReceptionDto(item.Guest.Id, Guid.Empty, "Tiệc cưới",
                    settingsFallback?.VenueName, settingsFallback?.MainEventAt, dto,
                    "Tiệc cưới", "Tiệc cưới"));
        }
        if (db.ReceptionContext is { Enabled: true } restoreScope && previousScope is { } prevId)
            restoreScope.Bind(wedding.Id, prevId);

        var activePartyIds = pgs.Select(x => x.Guest.PartyId).Distinct().ToArray();
        var allMembers = await db.Set<Guest>().AsNoTracking()
            .Where(g => g.WeddingId == wedding.Id && activePartyIds.Contains(g.PartyId) && g.ArchivedAt == null)
            .OrderBy(g => g.FullName)
            .ToListAsync(ct);

        var globalReverseMap = new Dictionary<Guid, Guid>();
        foreach (var rev in reverseMapsByInvitation.Values)
            foreach (var (localId, canonicalId) in rev)
                globalReverseMap[localId] = canonicalId;

        Guid? canonicalLeaderId = primaryParty.LeaderGuestId.HasValue
            ? globalReverseMap.GetValueOrDefault(primaryParty.LeaderGuestId.Value, primaryParty.LeaderGuestId.Value)
            : null;
        string? canonicalLeaderName = null;
        var companionsById = new Dictionary<Guid, RsvpHubCompanionDto>();
        foreach (var person in allMembers)
        {
            var canonicalId = globalReverseMap.GetValueOrDefault(person.Id, person.Id);
            if (canonicalLeaderId.HasValue && canonicalId == canonicalLeaderId.Value)
            {
                canonicalLeaderName ??= person.FullName;
                continue;
            }
            companionsById.TryAdd(canonicalId, new RsvpHubCompanionDto(canonicalId, person.FullName, ""));
        }

        return new RsvpHubDto(
            legacyLinks[0].OriginalPartyId,
            wedding.Title,
            primaryParty.RecipientName,
            primaryParty.Honorific,
            receptionDtos,
            companionsById.Values.OrderBy(c => c.FullName).ToList(),
            canonicalLeaderId,
            canonicalLeaderName);
    }

    public async Task<RsvpWriteResult> PublicHubSubmitAsync(string token, Guid planningGuestId, SubmitRsvp input,
        RsvpWriteMode mode, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct, asNoTracking: false);
        if (legacyLinks.Count > 0)
        {
            var matchedLegacyLink = legacyLinks.SingleOrDefault(l => l.ReceptionInvitationId == planningGuestId)
                ?? throw InvitationUnavailable();
            var legacyCandidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == planningGuestId && x.PartyId == matchedLegacyLink.LocalPartyId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
                .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
                .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();

            var legacyWedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={legacyCandidate.WeddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
            if (legacyWedding is null || !legacyWedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == legacyWedding.OwnerUserId && u.Status == "ACTIVE", ct))
                throw InvitationUnavailable();
            if (legacyCandidate.ReceptionId is { } legacyRecId)
            {
                if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(x =>
                    x.WeddingId == legacyWedding.Id && x.Id == legacyRecId && x.Status == WeddingReceptionStatus.ACTIVE, ct))
                    throw InvitationUnavailable();
                scope.Bind(legacyWedding.Id, legacyRecId);
            }
            var legacyGuest = await LockGuest(legacyWedding.Id, legacyCandidate.Id, ct) ?? throw InvitationUnavailable();

            var forwardMap = LegacyPartyTokenPersistence.ParseForwardMap(matchedLegacyLink.GuestIdMapJson);
            if (input.Attendees is { Count: > 0 } rawAttendees)
            {
                var siblingPartyIds = legacyLinks.Select(l => l.LocalPartyId).Distinct().ToArray();
                var remappedAttendees = new List<RsvpAttendee>(rawAttendees.Count);
                var mapChanged = false;
                foreach (var attendee in rawAttendees)
                {
                    if (attendee.GuestId is not { } canonicalId)
                    {
                        remappedAttendees.Add(attendee);
                        continue;
                    }
                    if (!forwardMap.TryGetValue(canonicalId, out var localId))
                    {
                        var directOwned = await db.Set<Guest>().AsNoTracking().SingleOrDefaultAsync(p =>
                            p.Id == canonicalId && p.PartyId == matchedLegacyLink.LocalPartyId && p.WeddingId == legacyWedding.Id && p.ArchivedAt == null, ct);
                        if (directOwned is not null)
                        {
                            localId = directOwned.Id;
                            forwardMap[canonicalId] = localId;
                            mapChanged = true;
                        }
                        else
                        {
                            var siblingSource = await db.Set<Guest>().AsNoTracking()
                                .Where(p => p.Id == canonicalId && siblingPartyIds.Contains(p.PartyId) && p.WeddingId == legacyWedding.Id && p.ArchivedAt == null)
                                .FirstOrDefaultAsync(ct)
                                ?? throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
                            var cloned = new Guest
                            {
                                Id = Guid.NewGuid(),
                                WeddingId = legacyWedding.Id,
                                PartyId = matchedLegacyLink.LocalPartyId,
                                FullName = siblingSource.FullName,
                                Phone = siblingSource.Phone,
                                Email = siblingSource.Email
                            };
                            db.Add(cloned);
                            await db.SaveChangesAsync(ct);
                            localId = cloned.Id;
                            forwardMap[canonicalId] = localId;
                            mapChanged = true;
                        }
                    }
                    else if (!await db.Set<Guest>().AnyAsync(p => p.Id == localId && p.PartyId == matchedLegacyLink.LocalPartyId && p.WeddingId == legacyWedding.Id && p.ArchivedAt == null, ct))
                    {
                        throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
                    }
                    remappedAttendees.Add(attendee with { GuestId = localId });
                }
                if (mapChanged)
                {
                    matchedLegacyLink.GuestIdMapJson = LegacyPartyTokenPersistence.SerializeForwardMap(forwardMap);
                    await db.SaveChangesAsync(ct);
                }
                input = input with { Attendees = remappedAttendees };
            }

            input = Canonical(input);
            var legacyResult = await Submit(legacyWedding, legacyGuest, null, input, mode, null, ct);
            if (input.Note != DemoMarkers.Rsvp &&
                InviteMe.Application.Features.Notifications.RsvpNotifications.For(legacyResult, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } legacyNote)
            {
                await notifier.RsvpAsync(legacyWedding.Id, legacyGuest.Party!.Group, legacyNote.Type, legacyNote.Data, ct);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            var reverseMap = LegacyPartyTokenPersistence.BuildReverseMap(forwardMap);
            return legacyResult with { Rsvp = LegacyPartyTokenPersistence.RemapToCanonical(GuestView(legacyResult.Rsvp), reverseMap) };
        }

        var wg = await db.Set<Party>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null, ct);
        Guid? wgId = wg?.Id;
        Guid? scopedInvitationId = null;
        if (wgId is null)
        {
            var scopedRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.InvitationToken == token && x.ArchivedAt == null)
                .Select(x => new { x.Id, x.PartyId })
                .SingleOrDefaultAsync(ct);
            if (scopedRow is not null &&
                await db.Set<Party>().AsNoTracking().AnyAsync(p => p.Id == scopedRow.PartyId && p.ArchivedAt == null, ct))
            {
                wgId = scopedRow.PartyId;
                scopedInvitationId = scopedRow.Id;
            }
        }
        if (wgId is null) throw InvitationUnavailable();
        if (scopedInvitationId.HasValue && planningGuestId != scopedInvitationId.Value)
            throw InvitationUnavailable();

        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == planningGuestId && x.PartyId == wgId.Value && x.ArchivedAt == null)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
            .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();

        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={candidate.WeddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();
        if (candidate.ReceptionId is { } receptionId)
        {
            if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(x =>
                x.WeddingId == wedding.Id && x.Id == receptionId && x.Status == WeddingReceptionStatus.ACTIVE, ct)) throw InvitationUnavailable();
            scope.Bind(wedding.Id, receptionId);
        }
        var guest = await LockGuest(wedding.Id, candidate.Id, ct) ?? throw InvitationUnavailable();

        if (input.Attendees is { Count: > 0 })
        {
            var ids = input.Attendees.Where(a => a.GuestId.HasValue).Select(a => a.GuestId!.Value).Distinct().ToArray();
            var owned = await db.Set<Guest>().CountAsync(p => ids.Contains(p.Id) && p.PartyId == wgId.Value
                && p.WeddingId == wedding.Id && p.ArchivedAt == null, ct);
            if (owned != ids.Length) throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
        }

        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        if (input.Note != DemoMarkers.Rsvp &&
            InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.Party!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().Include(x => x.Party).AsNoTracking().SingleOrDefaultAsync(x => x.Id == guestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        return await State(guest, ct);
    }

    public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string status, PageRequest page, CancellationToken ct)
    {
        var query = from r in db.Set<RsvpChangeRequest>().AsNoTracking()
                    join g in db.Set<ReceptionInvitation>() on r.GuestId equals g.Id
                    where r.WeddingId == weddingId && r.Status == status
                    select new { Request = r, g.Party!.RecipientName };
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Request.RequestedAt).ThenBy(x => x.Request.Id)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize).ToListAsync(ct);
        return new(rows.Select(x => ToDto(x.Request, x.RecipientName)).ToList(), page.Page, page.PageSize, count);
    }

    public async Task<RsvpSettingsDto> SettingsAsync(Guid weddingId, CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct)) throw Missing("WEDDING_NOT_FOUND");
        if (db.CurrentReceptionId is { } receptionId)
        {
            var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            return new(weddingId, policy?.PlusOneLimit ?? 0, policy?.Version ?? 0, await Deadline(weddingId, ct),
                policy?.RsvpCheckInPolicy ?? WeddingRsvpSettings.CheckInRequired, policy?.AllowWalkIns ?? false, receptionId);
        }
        var settings = await db.Set<WeddingRsvpSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        return new(weddingId, settings?.PlusOneLimit ?? 0, settings?.Version ?? 0, await Deadline(weddingId, ct),
            settings?.RsvpCheckInPolicy ?? WeddingRsvpSettings.CheckInRequired, settings?.AllowWalkIns ?? false);
    }

    public async Task<RsvpDashboardData> DashboardAsync(Guid weddingId, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope, CancellationToken ct)
    {
        // One consistent snapshot of the wedding (a host may be editing while the dashboard reads).
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        var scopedIds = groupScope?.ToArray();
        var guests = await (from g in db.Set<ReceptionInvitation>().AsNoTracking()
                            join wg in db.Set<Party>().AsNoTracking() on g.PartyId equals wg.Id
                            where g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || scopedIds.Contains(wg.Group))
                            select new { g.Id, wg.RecipientName, wg.Side, Group = (GuestGroupKind?)wg.Group, wg.Phone, wg.Email, ExpectedPeople = g.Slots.Count(s => s.ArchivedAt == null) }).ToListAsync(ct);
        var rsvps = await db.Set<RsvpResponse>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToDictionaryAsync(x => x.GuestId, ct);
        var people = (await (from p in db.Set<InvitationSlot>().AsNoTracking()
                             join g in db.Set<ReceptionInvitation>() on p.InvitationId equals g.Id
                             join wg in db.Set<Party>() on g.PartyId equals wg.Id
                             join n in db.Set<SlotDietaryNote>() on p.Id equals n.ParticipantId into notes
                             from n in notes.DefaultIfEmpty()
                             where g.WeddingId == weddingId && g.ArchivedAt == null && (scopedIds == null || scopedIds.Contains(wg.Group))
                             select new RsvpDashboardPerson(p.InvitationId, p.Role, p.AttendanceStatus, n == null ? null : n.Note,
                                 db.Set<SeatAssignment>().Any(a => a.PlaceId == p.Id))).ToListAsync(ct))
            .ToLookup(x => x.GuestId);
        var locked = (await db.Set<InvitationRsvpLock>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var pending = (await db.Set<RsvpChangeRequest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Status == RsvpChangeRequest.Pending)
            .Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
        var reminders = (await db.Set<RsvpReminder>().AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.GuestId, x.Status, x.SentAt, x.CreatedAt }).ToListAsync(ct)).ToLookup(x => x.GuestId);
        var deadline = await Deadline(weddingId, ct);
        var receptionWindow = db.CurrentReceptionId is { } windowId ? await db.Set<WeddingReception>().AsNoTracking().SingleAsync(r => r.Id == windowId && r.WeddingId == weddingId, ct) : null;
        var lateForAll = receptionWindow is not null ? receptionWindow.RsvpPhase(clock.GetUtcNow(), deadline) != "OPEN" : deadline <= clock.GetUtcNow();
        var occupied = await Occupied(weddingId, ct, scopedIds);
        var capacity = db.CurrentReceptionId is { } selectedReception
            ? await db.Set<WeddingReception>().Where(x => x.Id == selectedReception && x.WeddingId == weddingId).Select(x => x.MaxCapacity).SingleAsync(ct)
            : wedding.MaxCapacity;
        var allocations = await GuestCapacity.Allocations(db, weddingId, ct);
        var allocated = guests.Sum(g => allocations.GetValueOrDefault(g.Id));
        await tx.CommitAsync(ct);
        return new(weddingId, scopedIds is null ? capacity : null, occupied, deadline, guests.Select(g =>
        {
            var rsvp = rsvps.GetValueOrDefault(g.Id);
            var threshold = g.ExpectedPeople;
            return new RsvpDashboardGuest(g.Id, g.RecipientName, g.Side, g.Group, g.Group?.Vietnamese(), g.Phone, g.Email,
                rsvp?.Status, rsvp?.ConfirmedPartySize ?? 0, rsvp?.MaybePartySize ?? 0, threshold, rsvp?.OverThreshold(threshold) ?? false,
                rsvp?.Note, rsvp?.SubmittedAt, rsvp?.UpdatedAt,
                lateForAll || locked.Contains(g.Id), pending.Contains(g.Id), people[g.Id].ToList(),
                reminders[g.Id].Count(r => r.Status == RsvpReminder.Sent), reminders[g.Id].Max(r => r.SentAt),
                reminders[g.Id].OrderByDescending(r => r.CreatedAt).Select(r => r.Status).FirstOrDefault());
        }).ToList(), allocated);
    }

    // ---------- writes ----------

    public async Task<RsvpWriteResult> PublicSubmitAsync(string token, SubmitRsvp input, RsvpWriteMode mode, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (wedding, guest) = await LockToken(token, ct);
        input = Canonical(input);
        var result = await Submit(wedding, guest, null, input, mode, null, ct);
        // Tell the couple (and co-hosts who see this guest) in the same transaction as the answer.
        if (input.Note != DemoMarkers.Rsvp &&
            InviteMe.Application.Features.Notifications.RsvpNotifications.For(result, input.ExpectedVersion, input.Attendees is { Count: 0 } ? Pending : input.Decision, input.Attendees is { Count: 0 } ? 0 : input.PartySize) is { } note)
        {
            await notifier.RsvpAsync(wedding.Id, guest.Party!.Group, note.Type, note.Data, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct); return result with { Rsvp = GuestView(result.Rsvp) };
    }

    public async Task<RsvpWriteResult> SubmitAsync(Guid weddingId, Guid guestId, Guid actor, SubmitRsvp input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var result = await Submit(wedding, guest, actor, input, RsvpWriteMode.Upsert, null, ct);
        await tx.CommitAsync(ct); return result;
    }

    // Caller owns the transaction and holds the wedding + guest row locks, so the RSVP, participants, places, notes,
    // request, history and audit rows commit or roll back together.
    // actor = null → the guest (token link); otherwise the couple / a co-host. approved = a guest change request being applied.
    private async Task<RsvpWriteResult> Submit(Wedding wedding, ReceptionInvitation guest, Guid? actor, SubmitRsvp input, RsvpWriteMode mode,
        RsvpChangeRequest? approved, CancellationToken ct)
    {
        if (actor is not null && approved is null) await GuestLifecyclePersistence.RequireMemberEdit(db, guest, ct, response: true);
        var phase = await GuestLifecyclePersistence.Phase(db, guest, ct);
        if (actor is null || approved is not null)
            await db.RequirePreparationAsync(wedding.Id, ct, db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue);
        if (actor is null && phase is "NOT_OPEN" or "CLOSED") throw Rule("RSVP_UNAVAILABLE", phase == "NOT_OPEN" ? "Tiệc chưa mở nhận phản hồi. Vui lòng quay lại khi RSVP mở." : "Tiệc đã kết thúc, không thể gửi phản hồi.");
        var now = clock.GetUtcNow();
        input = Canonical(input);
        var status = input.Attendees is { Count: 0 } ? Pending : input.Decision;
        var allowIdentityEdits = actor is not null && approved is null;

        // 1. Create vs replace, and the version the client last read (0 = never answered).
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (mode == RsvpWriteMode.Create && rsvp is not null)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RSVP_ALREADY_EXISTS", "An RSVP already exists for this invitation. Use PUT to update it.");
        if (mode == RsvpWriteMode.Replace && rsvp is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "RSVP_NOT_FOUND", "No RSVP has been submitted for this invitation yet.");
        if (approved is null && (rsvp?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");

        if (input.Attendees is { } detail)
        {
            var ids = detail.Where(p => p.ParticipantId is not null).Select(p => p.ParticipantId!.Value).ToArray();
            var owned = await db.Set<InvitationSlot>().Where(p => p.InvitationId == guest.Id && (ids.Contains(p.Id) || p.LegacyParticipantId != null && ids.Contains(p.LegacyParticipantId.Value))).CountAsync(ct);
            if (owned != ids.Length) throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");

        }

        // Detailed responses reserve invitation slots for ATTENDING/MAYBE attendees; DECLINED entries beyond
        // the invitation's existing allocation remain recorded in the RSVP receipt without requesting extra capacity.
        var requested = input.Decision == RsvpResponse.Attending ? input.PartySize ?? 1 : 0;
        var reserved = guest.ExpectedPeople;
        var activeAttendeeCount = input.Attendees?.Count(a => a.Decision != Declined);
        var requestedPlaces = activeAttendeeCount.HasValue
            ? Math.Max(Math.Min(input.Attendees!.Count, reserved), activeAttendeeCount.Value)
            : requested;

        // 2. Locked (deadline passed or locked by the couple): a guest change is stored as a request for the couple.
        if (actor is null && await LockReason(wedding.Id, guest.Id, now, ct) is { } reason)
        {
            if (await IsLockedNoOpAsync(guest, rsvp, input, status, ct) is { } unchangedResult)
                return unchangedResult;
            return await Queue(wedding, guest, input, reason, now, ct);
        }

        if (actor is null && requestedPlaces > reserved)
        {
            var baseAttendees = input.Attendees is null
                ? null
                : reserved == 0
                    ? []
                    : input.Attendees.Where(a => a.Decision != Declined).Take(reserved)
                        .Concat(input.Attendees.Where(a => a.Decision == Declined))
                        .ToArray();
            var baseChange = Canonical(input with { PartySize = reserved, People = input.People?.Take(reserved).ToArray(),
                Attendees = baseAttendees });
            var saved = await Submit(wedding, guest, null, baseChange, mode, null, ct);
            if (input.Attendees is { } full && saved.Rsvp.Response?.Attendees is { } savedPeople)
            {
                var usedSaved = new HashSet<int>();
                input = input with
                {
                    Attendees = full.Select(person =>
                    {
                        var matchIndex = savedPeople
                            .Select((s, idx) => (s, idx))
                            .FirstOrDefault(x => !usedSaved.Contains(x.idx) && x.s.ParticipantId.HasValue
                                && ((person.ParticipantId.HasValue && x.s.ParticipantId == person.ParticipantId)
                                    || (person.GuestId.HasValue && x.s.GuestId == person.GuestId)
                                    || (!person.ParticipantId.HasValue && !person.GuestId.HasValue && x.s.Decision == person.Decision && x.s.FullName == person.FullName)));
                        if (matchIndex.s is not null && matchIndex.s.ParticipantId.HasValue)
                        {
                            usedSaved.Add(matchIndex.idx);
                            return person with { ParticipantId = matchIndex.s.ParticipantId };
                        }
                        return person;
                    }).ToArray()
                };
            }
            var queued = await Queue(wedding, guest, input, RsvpChangeRequest.ExtraPeopleReason, now, ct);
            return queued with { SeatsNeedAttention = saved.SeatsNeedAttention, OverLimit = true };
        }
        var allocationChanged = actor is not null && requestedPlaces > guest.ExpectedPeople;
        if (allocationChanged)
        {
            await db.RequirePreparationAsync(wedding.Id, ct, db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue);
            var allocated = (await GuestCapacity.Allocations(db, wedding.Id, ct))[guest.Id];
            var delta = Math.Max(0, requestedPlaces - allocated);
            await GuestCapacity.Require(db, wedding.Id, delta, ct);
            await entitlements.RequireQuotaAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, delta, ct);
            var existingSlotIds = guest.Slots.Select(s => s.Id).ToHashSet();
            guest.Resize(requestedPlaces);
            foreach (var added in guest.Slots.Where(s => !existingSlotIds.Contains(s.Id))) db.Add(added);
            guest.Version++;
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "reception_invitations", guest.Id, "RSVP_EXTRA_PLACES_ALLOCATED", actor,
                metadata: JsonSerializer.Serialize(new { expectedPeople = requestedPlaces, additionalPlaces = delta }, SnapshotJson)));
        }

        // Only accepted people become ATTENDING participants and receive places.
        // Include slots allocated in this transaction, before they have database rows.
        if (input.Note != DemoMarkers.Rsvp)
        {
            await db.Set<GuestCheckIn>()
                .Where(x => x.GuestId == guest.Id && x.ExceptionReason == DemoMarkers.CheckIn)
                .ExecuteDeleteAsync(ct);
        }
        var places = guest.Slots.Where(x => x.ArchivedAt == null).OrderBy(x => x.Position).ToList();
        var participants = places.Where(x => x.ParticipantId != null).ToList();
        var checkedInPlaceIds = await db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().AsNoTracking()
            .Where(x => x.GuestId == guest.Id && x.ExceptionReason != DemoMarkers.CheckIn).Select(x => x.PlaceId).ToHashSetAsync(ct);
        var (confirm, maybe) = Headcount(input);
        var before = Before(rsvp, places);
        var priorNames = participants.ToDictionary(p => p.Id, p => p.FullName);
        var plan = input.Attendees is { } attendees
            ? await PlanDetailedPeople(guest, participants, places, attendees, checkedInPlaceIds, allowIdentityEdits, ct)
            : await PlanPeople(guest, participants, places, input.Decision, input.Decision == RsvpResponse.Maybe ? maybe : confirm, checkedInPlaceIds, ct);
        if (plan.Attendees is not null) input = input with { Attendees = plan.Attendees };
        if (checkedInPlaceIds.Count > 0)
        {
            var allPeople = participants.ToDictionary(p => p.Id);
            var dropsCheckedIn = input.Decision != RsvpResponse.Attending
                || confirm < checkedInPlaceIds.Count
                || places.Any(pl => checkedInPlaceIds.Contains(pl.Id) && pl.ParticipantId is { } pid
                    && allPeople.TryGetValue(pid, out var person) && plan.Targets[person] != Attending);
            if (dropsCheckedIn)
                throw Rule("RSVP_ALREADY_CHECKED_IN", actor is null
                    ? "Bạn đã check-in tại buổi tiệc nên không thể hủy hoặc giảm số người thấp hơn số người đã vào cổng. Vui lòng liên hệ cô dâu chú rể hoặc bàn lễ tân để được hỗ trợ."
                    : "Không thể hủy hoặc giảm số người thấp hơn số suất đã check-in. Hãy hủy check-in tại quầy lễ tân trước.");
        }
        // A host entering an ATTENDING answer has seen its number of people: no over-threshold warning for it.
        var hostAccepts = actor is not null && input.Decision == RsvpResponse.Attending;

        // 5. Notes (optional; omitted = unchanged). The dietary note lives on the recipient. Never copied into RSVP history.
        var wantedNote = input.Note is null ? rsvp?.Note : Normalize(input.Note);
        var dietary = plan.Primary is null ? null : await db.Set<SlotDietaryNote>().SingleOrDefaultAsync(x => x.ParticipantId == plan.Primary.Id, ct);
        var wantedDietary = plan.Primary is null ? null : input.DietaryNote is null ? dietary?.Note : Normalize(input.DietaryNote);
        // Names identify existing people by ID, never by the spelling of their name.
        var namesChanged = participants.Any(p => !priorNames.TryGetValue(p.Id, out var old) || old != p.FullName);
        if (input.People is { } names)
        {
            var allPeople = participants.ToList();
            var namedIds = names.Where(n => n.ParticipantId is not null).Select(n => n.ParticipantId!.Value).ToHashSet();
            if (namedIds.Any(id => allPeople.All(p => p.Id != id)))
                throw Rule("RSVP_INVALID_PARTICIPANT", "Người tham dự không thuộc lời mời này. Vui lòng tải lại biểu mẫu.");
            var available = new Queue<InvitationSlot>(plan.Targets.Keys.Where(p => !namedIds.Contains(p.Id)
                && (input.Decision == RsvpResponse.Maybe || plan.Targets[p] == Attending)));
            foreach (var name in names)
            {
                var person = name.ParticipantId is { } id ? allPeople.Single(p => p.Id == id)
                    : available.Count > 0 ? available.Dequeue() : null;
                if (person is null || (input.Decision == RsvpResponse.Attending && plan.Targets[person] != Attending))
                    throw Rule("RSVP_INVALID_PARTICIPANT", "Danh sách tên không khớp với số người tham dự. Vui lòng tải lại biểu mẫu.");
                var fullName = name.FullName.Trim();
                var oldName = person.FullName;
                await Identify(guest, person, fullName, allowIdentityEdits, ct);
                namesChanged |= oldName != person.FullName;
            }
        }
        var responseJson = input.Attendees is null ? null : JsonSerializer.Serialize(input with { ExpectedVersion = 0, Source = null }, SnapshotJson);
        var responseChanged = !SameResponse(rsvp?.ResponsePayload, responseJson);
        var notesChanged = responseChanged || namesChanged || wantedNote != rsvp?.Note || wantedDietary != dietary?.Note;

        var bindingChanged = before.Snapshot != (rsvp is null ? null : Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, places));
        var attendanceUnchanged = !bindingChanged && !allocationChanged && rsvp is not null && rsvp.Status == status
            && rsvp.ConfirmedPartySize == confirm && rsvp.MaybePartySize == maybe && participants.All(p => p.AttendanceStatus == plan.Targets[p])
            && (!hostAccepts || rsvp.AcceptedPartySize == confirm);
        if (attendanceUnchanged && !notesChanged)
        {
            if (await Settle(guest.Id, approved, actor, now, ct))
            {
                if (approved is not null) db.AuditLogs.Add(Audit(wedding.Id, rsvp!.Id, "RSVP_CHANGE_APPROVED", actor, guest.Id, input, approved));
                await db.SaveChangesAsync(ct);
            }
            return new(wedding.Id, await State(guest, ct)); // no-op: no write, no version bump
        }

        if (wantedDietary != dietary?.Note)
        {
            if (wantedDietary is null) db.Remove(dietary!);
            else if (dietary is null) db.Add(SlotDietaryNote.Create(plan.Primary!.Id, wantedDietary));
            else dietary.Rewrite(wantedDietary);
        }
        if (attendanceUnchanged)
        {
            rsvp!.SetNote(wantedNote, now); rsvp.SetResponse(responseJson); rsvp.Advance();
            await Settle(guest.Id, approved, actor, now, ct);
            db.AuditLogs.Add(Audit(wedding.Id, rsvp.Id, approved is null ? namesChanged ? "RSVP_PEOPLE_UPDATED" : "RSVP_NOTE_UPDATED" : "RSVP_CHANGE_APPROVED", actor, guest.Id, input, approved));
            await db.SaveChangesAsync(ct); return new(wedding.Id, await State(guest, ct));
        }

        var oldConfirmed = participants.Where(p => p.AttendanceStatus == Attending).Select(p => p.Id).ToHashSet();
        var oldPlaceStatus = PlaceStatuses(places, participants, rsvp?.Status, p => p.AttendanceStatus);

        // Slots already carry both registration and allocation; no participant-to-place linking step.
        var addedPlaces = places.Where(p => db.Entry(p).State == EntityState.Added).ToList();
        var newPlaceStatus = PlaceStatuses(places, participants, status, p => plan.Targets[p]);
        var seatsFlagged = await FlagStoppedSeats(wedding.Id, actor, places, oldPlaceStatus, newPlaceStatus, ct);
        foreach (var p in places) p.AttendanceStatus = plan.Targets[p];
        var grew = await FlagUnseatedGrowth(wedding.Id, guest.Id, addedPlaces, actor, ct);

        // 7. RSVP + immutable history. Only the couple accepting the number again writes an audit row without a history row.
        var threshold = await Threshold(guest, ct);
        var wasOver = rsvp?.OverThreshold(threshold) ?? false;
        var created = rsvp is null;
        if (rsvp is null) { rsvp = RsvpResponse.Create(wedding.Id, guest.Id, now); db.Add(rsvp); }
        var confirmedChanged = created || before.Status != status || before.Size != confirm || rsvp.MaybePartySize != maybe
            || !oldConfirmed.SetEquals(participants.Where(p => plan.Targets[p] == Attending).Select(p => p.Id))
            || before.Snapshot != Snapshot(status, confirm, places);
        rsvp.Submit(status, confirm, maybe, now); rsvp.SetNote(wantedNote, now); rsvp.SetResponse(responseJson);
        if (hostAccepts) rsvp.Accept(now);
        var historyReason = approved is not null ? "RSVP_CHANGE_APPROVED" : created ? "RSVP_SUBMITTED" : "RSVP_UPDATED";
        if (confirmedChanged || before.Snapshot != Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, places)) AddHistory(rsvp, before, places, actor, guest.Id, historyReason, now);
        rsvp.Advance();
        await Settle(guest.Id, approved, actor, now, ct);
        db.AuditLogs.Add(Audit(wedding.Id, rsvp.Id, confirmedChanged ? historyReason : "RSVP_OVER_LIMIT_ACCEPTED", actor, guest.Id, input, approved));
        await db.SaveChangesAsync(ct);
        // The couple is told when the answer goes over the threshold, or grows further while still over it.
        var overLimit = rsvp.OverThreshold(threshold) && (!wasOver || confirm > before.Size);
        return new(wedding.Id, await State(guest, ct), seatsFlagged || grew, OverLimit: overLimit);
    }

    // Accepted attendance, after the allocation/request gate above; MAYBE is tracked separately.
    private static (int Confirm, int Maybe) Headcount(SubmitRsvp input) => input.Attendees is { } attendees
        ? (attendees.Count(p => p.Decision == Attending), attendees.Count(p => p.Decision == RsvpResponse.Maybe))
        : input.Decision switch
    {
        RsvpResponse.Attending => (input.PartySize ?? 1, 0),
        RsvpResponse.Maybe => (0, input.PartySize ?? 1),
        _ => (0, 0)
    };

    private sealed record PeoplePlan(InvitationSlot? Primary, Dictionary<InvitationSlot, string> Targets,
        IReadOnlyList<RsvpAttendee>? Attendees = null);

    private static bool SameResponse(string? left, string? right)
    {
        if (left is null || right is null) return left == right;
        using var a = JsonDocument.Parse(left);
        using var b = JsonDocument.Parse(right);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    private static SubmitRsvp Canonical(SubmitRsvp input)
    {
        if (input.Attendees is not { } people) return input;
        var yes = people.Count(p => p.Decision == Attending);
        var maybe = people.Count(p => p.Decision == RsvpResponse.Maybe);
        return input with { Decision = yes > 0 ? Attending : maybe > 0 ? RsvpResponse.Maybe : Declined,
            PartySize = yes > 0 ? yes : maybe > 0 ? maybe : null };
    }

    private async Task Identify(ReceptionInvitation invitation, InvitationSlot slot, string fullName, bool allowIdentityEdits, CancellationToken ct)
    {
        if (slot.GuestId is { } id)
        {
            if (!allowIdentityEdits) return;
            slot.Guest ??= await db.Set<Guest>().SingleAsync(g => g.Id == id && g.WeddingId == invitation.WeddingId
                && g.PartyId == invitation.PartyId && g.ArchivedAt == null, ct);
            slot.Guest.FullName = fullName;
            slot.Guest.Version++;
        }
        else
        {
            var person = new Guest { Id = Guid.NewGuid(), WeddingId = invitation.WeddingId,
                PartyId = invitation.PartyId, FullName = fullName };
            db.Add(person);
            slot.Guest = person; slot.GuestId = person.Id;
        }
    }

    private async Task<PeoplePlan> PlanDetailedPeople(ReceptionInvitation guest, List<InvitationSlot> participants,
        List<InvitationSlot> places, IReadOnlyList<RsvpAttendee> attendees, HashSet<Guid> checkedInPlaceIds, bool allowIdentityEdits, CancellationToken ct)
    {
        var targets = new Dictionary<InvitationSlot, string>();
        var responseByIndex = new RsvpAttendee[attendees.Count];
        var claimed = new HashSet<Guid>();
        var requestedSlots = attendees.Where(a => a.ParticipantId.HasValue).Select(a => a.ParticipantId!.Value).ToHashSet();
        var requestedPeople = attendees.Where(a => a.GuestId.HasValue).Select(a => a.GuestId!.Value).ToHashSet();
        var activeRequestedSlots = attendees.Where(a => a.Decision != Declined && a.ParticipantId.HasValue).Select(a => a.ParticipantId!.Value).ToHashSet();
        var activeRequestedPeople = attendees.Where(a => a.Decision != Declined && a.GuestId.HasValue).Select(a => a.GuestId!.Value).ToHashSet();
        var orderedEntries = attendees.Select((entry, index) => (entry, index))
            .OrderBy(x => x.entry.Decision == Declined ? 1 : 0)
            .ThenBy(x => x.index)
            .ToArray();
        foreach (var (entry, originalIndex) in orderedEntries)
        {
            var slot = entry.ParticipantId is { } id
                ? places.SingleOrDefault(p => p.Id == id || p.LegacyParticipantId == id)
                : entry.GuestId is { } personId ? places.SingleOrDefault(p => p.GuestId == personId) : null;
            if (slot is not null && claimed.Contains(slot.Id))
                slot = null;
            slot ??= places.FirstOrDefault(p => !claimed.Contains(p.Id) && p.ParticipantId == null && !requestedSlots.Contains(p.Id));
            slot ??= places.FirstOrDefault(p => !claimed.Contains(p.Id) && !checkedInPlaceIds.Contains(p.Id)
                && !requestedSlots.Contains(p.Id) && !(p.LegacyParticipantId.HasValue && requestedSlots.Contains(p.LegacyParticipantId.Value))
                && !(p.GuestId.HasValue && requestedPeople.Contains(p.GuestId.Value)));
            if (slot is null && entry.Decision != Declined)
            {
                slot = places.FirstOrDefault(p => !claimed.Contains(p.Id) && !checkedInPlaceIds.Contains(p.Id)
                    && !activeRequestedSlots.Contains(p.Id) && !(p.LegacyParticipantId.HasValue && activeRequestedSlots.Contains(p.LegacyParticipantId.Value))
                    && !(p.GuestId.HasValue && activeRequestedPeople.Contains(p.GuestId.Value)));
            }
            if (slot is null && entry.Decision == Declined)
            {
                string? resolvedName = entry.FullName?.Trim();
                if (entry.GuestId is { } declinedGuestId)
                {
                    var declinedPerson = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == declinedGuestId && g.PartyId == guest.PartyId
                        && g.WeddingId == guest.WeddingId && g.ArchivedAt == null, ct)
                        ?? throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
                    resolvedName = declinedPerson.FullName;
                }
                responseByIndex[originalIndex] = entry with { ParticipantId = null, FullName = resolvedName };
                continue;
            }
            if (slot is null) throw Rule("RSVP_EXTRA_PEOPLE", "Additional slots require host approval.");
            if (!claimed.Add(slot.Id)) throw Rule("RSVP_INVALID_PARTICIPANT", "A slot can appear only once.");
            if (entry.GuestId is { } linkedId)
            {
                var person = await db.Set<Guest>().SingleOrDefaultAsync(g => g.Id == linkedId && g.PartyId == guest.PartyId
                    && g.WeddingId == guest.WeddingId && g.ArchivedAt == null, ct)
                    ?? throw Rule("RSVP_INVALID_PARTICIPANT", "Member does not belong to this party.");
                if (places.Any(p => p.Id != slot.Id && p.GuestId == linkedId && claimed.Contains(p.Id)))
                    throw Rule("RSVP_INVALID_PARTICIPANT", "A person can attend a reception only once.");
                if (slot.GuestId != linkedId && slot.GuestId != null && await db.Set<GuestCheckIn>().AnyAsync(c => c.PlaceId == slot.Id && c.ExceptionReason != DemoMarkers.CheckIn, ct))
                    throw Rule("RSVP_ALREADY_CHECKED_IN", "A checked-in occupant cannot be replaced.");
                if (slot.GuestId != linkedId)
                {
                    var note = await db.Set<SlotDietaryNote>().SingleOrDefaultAsync(n => n.ParticipantId == slot.Id, ct);
                    if (note is not null) db.Remove(note);
                }
                slot.GuestId = person.Id; slot.Guest = person;
                if (allowIdentityEdits && !string.IsNullOrWhiteSpace(entry.FullName) && person.FullName != entry.FullName.Trim())
                { person.FullName = entry.FullName.Trim(); person.Version++; }
            }
            else if (!string.IsNullOrWhiteSpace(entry.FullName)) await Identify(guest, slot, entry.FullName.Trim(), allowIdentityEdits, ct);
            slot.Register(slot.GuestId == guest.Party?.LeaderGuestId ? Primary : Companion);
            if (!participants.Contains(slot)) participants.Add(slot);
            targets[slot] = entry.Decision;
            responseByIndex[originalIndex] = entry with { ParticipantId = slot.Id, GuestId = slot.GuestId, FullName = slot.Guest?.FullName };
        }
        var response = responseByIndex.ToList();
        foreach (var slot in places.Where(p => !claimed.Contains(p.Id)))
        {
            if (slot.ParticipantId != null && await db.Set<GuestCheckIn>().AnyAsync(c => c.PlaceId == slot.Id && c.ExceptionReason != DemoMarkers.CheckIn, ct))
                throw Rule("RSVP_ALREADY_CHECKED_IN", "A checked-in occupant cannot be omitted.");
            var oldDietary = await db.Set<SlotDietaryNote>().SingleOrDefaultAsync(n => n.ParticipantId == slot.Id, ct);
            if (oldDietary is not null) db.Remove(oldDietary);
            slot.GuestId = null; slot.Guest = null; slot.ParticipantId = null; slot.Role = "UNASSIGNED";
            targets[slot] = Pending;
        }
        var primary = places.FirstOrDefault(p => claimed.Contains(p.Id) && p.GuestId == guest.Party?.LeaderGuestId)
            ?? places.OrderBy(p => p.Position).FirstOrDefault(p => claimed.Contains(p.Id));
        return new(primary, targets, response);
    }

    private async Task<PeoplePlan> PlanPeople(ReceptionInvitation guest, List<InvitationSlot> participants, List<InvitationSlot> places,
        string decision, int confirm, HashSet<Guid> checkedInPlaceIds, CancellationToken ct)
    {
        await Task.CompletedTask;
        var ordered = places.OrderBy(p => checkedInPlaceIds.Contains(p.Id) ? 0 : 1)
            .ThenBy(p => p.Role == Primary ? 0 : 1).ThenBy(p => p.Position).ToList();
        var targets = new Dictionary<InvitationSlot, string>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var slot = ordered[i];
            if (i < confirm)
            {
                slot.Register(slot.GuestId == guest.Party?.LeaderGuestId ? Primary : Companion);
                if (!participants.Contains(slot)) participants.Add(slot);
                targets[slot] = decision;
            }
            else targets[slot] = decision == Declined || slot.ParticipantId != null ? Declined : Pending;
        }
        return new(ordered.FirstOrDefault(), targets);
    }

    // Usage of each place for an answer: USED when its person attends; PENDING without a firm answer (none / MAYBE); else UNUSED.
    private static Dictionary<Guid, string> PlaceStatuses(IEnumerable<InvitationSlot> places, List<InvitationSlot> people, string? answer,
        Func<InvitationSlot, string> attendance) =>
        places.ToDictionary(x => x.Id, x =>
        {
            var person = people.FirstOrDefault(p => p.Id == x.ParticipantId);
            return RsvpPlaceStatus.Of(answer is not null && answer != RsvpResponse.Maybe && answer != Pending && (person is null || attendance(person) != Pending && attendance(person) != RsvpResponse.Maybe),
                person is not null && attendance(person) == Attending,
                person is not null && attendance(person) == Declined);
        });

    // Seated places that stop being used KEEP their seat: RSVP never moves or removes guests from tables (committee Q8 / F3-E2).
    // They are flagged for the couple (red in seating), who may clear the seat themselves.
    // "Stops" = a place that was (or could still be) used and now is not: PENDING/USED → UNUSED, or USED → PENDING (MAYBE).
    private async Task<bool> FlagStoppedSeats(Guid weddingId, Guid? actor, List<InvitationSlot> places, Dictionary<Guid, string> before,
        Dictionary<Guid, string> after, CancellationToken ct)
    {
        var stopped = places.Where(x => before.TryGetValue(x.Id, out var old) && old != RsvpPlaceStatus.Unused
            && after[x.Id] != RsvpPlaceStatus.Used && after[x.Id] != old).Select(x => x.Id).ToList();
        var seats = await db.Set<SeatAssignment>().AsNoTracking().Where(x => stopped.Contains(x.PlaceId)).ToListAsync(ct);
        foreach (var seat in seats)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seat_assignments", seat.PlaceId, "SEAT_NEEDS_ATTENTION", actor, null,
                JsonSerializer.Serialize(new { placeId = seat.PlaceId, participantId = places.Single(x => x.Id == seat.PlaceId).ParticipantId,
                    seat.TableId, seat.SeatNumber, placeStatus = after[seat.PlaceId] }, SnapshotJson)));
        return seats.Count > 0;
    }

    // Closes the guest's change request once a host has decided: an approved request is marked APPROVED; a host entering
    // the answer directly (phone, chat...) supersedes a still-pending request so it no longer waits on the dashboard.
    private async Task<bool> Settle(Guid guestId, RsvpChangeRequest? approved, Guid? actor, DateTimeOffset now, CancellationToken ct)
    {
        if (approved is not null) { approved.Resolve(RsvpChangeRequest.Approved, actor, now); return true; }
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.GuestId == guestId && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var request in pending) request.Resolve(RsvpChangeRequest.Superseded, actor, now);
        return pending.Count > 0;
    }

    // The latest change wins: an older pending request of the same guest is superseded.
    private async Task<RsvpWriteResult?> IsLockedNoOpAsync(ReceptionInvitation guest, RsvpResponse? rsvp, SubmitRsvp input, string status, CancellationToken ct)
    {
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
        if (pending is not null)
        {
            return SameLockedSubmission(ReadChange(pending.Payload), input)
                ? new(guest.WeddingId, await State(guest, ct), Queued: true)
                : null;
        }
        if (rsvp is null) return null;
        var (confirm, maybe) = Headcount(input);
        if (rsvp.Status != status || rsvp.ConfirmedPartySize != confirm || rsvp.MaybePartySize != maybe)
            return null;

        var slots = await db.Set<InvitationSlot>().Include(s => s.Guest).AsNoTracking()
            .Where(x => x.InvitationId == guest.Id && x.ArchivedAt == null)
            .OrderBy(x => x.Position).ToListAsync(ct);
        var wantedNote = input.Note is null ? rsvp.Note : Normalize(input.Note);
        var primaryIds = slots.Where(p => p.ParticipantId != null && p.Role == Primary).Select(p => p.Id).ToList();
        var currentDietary = primaryIds.Count == 0
            ? null
            : await db.Set<SlotDietaryNote>().AsNoTracking().Where(x => primaryIds.Contains(x.ParticipantId)).Select(x => x.Note).FirstOrDefaultAsync(ct);
        var wantedDietary = input.DietaryNote is null ? currentDietary : Normalize(input.DietaryNote);
        if (wantedNote != rsvp.Note || wantedDietary != currentDietary)
            return null;

        if (input.Attendees is { } attendees)
        {
            if (rsvp.ResponsePayload is { } savedPayload && ReadChange(savedPayload).Attendees is { } savedAttendees)
            {
                if (!SameAttendeeList(savedAttendees, attendees)) return null;
            }
            else
            {
                var registered = slots.Where(p => p.ParticipantId != null).ToList();
                if (registered.Count != attendees.Count) return null;
                var usedSlots = new HashSet<Guid>();
                foreach (var attendee in attendees)
                {
                    var match = registered.FirstOrDefault(s => !usedSlots.Contains(s.Id)
                        && ((attendee.ParticipantId.HasValue && s.Id == attendee.ParticipantId.Value)
                            || (!attendee.ParticipantId.HasValue && attendee.GuestId.HasValue && s.GuestId == attendee.GuestId.Value)));
                    if (match is null || match.AttendanceStatus != attendee.Decision) return null;
                    if (!attendee.GuestId.HasValue && Normalize(attendee.FullName) != Normalize(match.Guest?.FullName)) return null;
                    usedSlots.Add(match.Id);
                }
            }
        }
        else if (input.People is { } people)
        {
            var registered = slots.Where(p => p.ParticipantId != null && (status == RsvpResponse.Maybe ? p.AttendanceStatus == RsvpResponse.Maybe : p.AttendanceStatus == Attending)).ToList();
            if (registered.Count != people.Count) return null;
            var usedSlots = new HashSet<Guid>();
            foreach (var person in people)
            {
                var match = person.ParticipantId.HasValue
                    ? registered.FirstOrDefault(s => !usedSlots.Contains(s.Id) && s.Id == person.ParticipantId.Value)
                    : registered.FirstOrDefault(s => !usedSlots.Contains(s.Id) && Normalize(s.FullName) == Normalize(person.FullName));
                if (match is null || Normalize(match.FullName) != Normalize(person.FullName)) return null;
                usedSlots.Add(match.Id);
            }
        }
        else if (rsvp.ResponsePayload is not null)
        {
            return null;
        }

        return new(guest.WeddingId, await State(guest, ct), Queued: false);
    }

    private static bool SameLockedSubmission(SubmitRsvp saved, SubmitRsvp incoming)
    {
        saved = Canonical(saved);
        incoming = Canonical(incoming);
        if (saved.Decision != incoming.Decision || saved.PartySize != incoming.PartySize
            || Normalize(saved.Note) != Normalize(incoming.Note)
            || Normalize(saved.DietaryNote) != Normalize(incoming.DietaryNote))
            return false;
        if (saved.Attendees is not null || incoming.Attendees is not null)
            return saved.Attendees is not null && incoming.Attendees is not null && SameAttendeeList(saved.Attendees, incoming.Attendees);
        if (saved.People is not null || incoming.People is not null)
            return saved.People is not null && incoming.People is not null && saved.People.Count == incoming.People.Count
                && saved.People.Zip(incoming.People).All(pair => pair.First.ParticipantId == pair.Second.ParticipantId
                    && Normalize(pair.First.FullName) == Normalize(pair.Second.FullName));
        return true;
    }

    private static bool SameAttendeeList(IReadOnlyList<RsvpAttendee> saved, IReadOnlyList<RsvpAttendee> incoming)
    {
        if (saved.Count != incoming.Count) return false;
        for (var i = 0; i < saved.Count; i++)
        {
            var s = saved[i];
            var a = incoming[i];
            if (s.Decision != a.Decision || s.GuestId != a.GuestId || s.ParticipantId != a.ParticipantId)
                return false;
            if (a.GuestId is null && Normalize(a.FullName) != Normalize(s.FullName))
                return false;
        }
        return true;
    }

    private async Task<RsvpWriteResult> Queue(Wedding wedding, ReceptionInvitation guest, SubmitRsvp input, string reason, DateTimeOffset now, CancellationToken ct)
    {
        now = clock.GetUtcNow();
        var pending = await db.Set<RsvpChangeRequest>().Where(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending).ToListAsync(ct);
        foreach (var old in pending) old.Resolve(RsvpChangeRequest.Superseded, null, now);
        if (pending.Count > 0) await db.SaveChangesAsync(ct); // release uq_planning_rsvp_requests_pending_guest
        var request = RsvpChangeRequest.Create(wedding.Id, guest.Id, JsonSerializer.Serialize(input, SnapshotJson), reason, now);
        db.Add(request);
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_change_requests", request.Id, "RSVP_CHANGE_REQUESTED", null, null,
            JsonSerializer.Serialize(new { source = RsvpSource.GuestLink, guestId = guest.Id, reason }, SnapshotJson)));
        await db.SaveChangesAsync(ct);
        return new(wedding.Id, await State(guest, ct), Queued: true);
    }

    public async Task<RsvpWriteResult> ResolveRequestAsync(Guid weddingId, Guid requestId, Guid actor, bool approve, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var request = await db.Set<RsvpChangeRequest>().SingleOrDefaultAsync(x => x.Id == requestId && x.WeddingId == weddingId, ct)
            ?? throw Missing("REQUEST_NOT_FOUND");
        var guest = await LockGuest(weddingId, request.GuestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(request).ReloadAsync(ct); // re-read under the guest lock: a concurrent decision now sees it resolved
        if (request.Status != RsvpChangeRequest.Pending) throw Rule("REQUEST_NOT_PENDING", "This change request was already handled.");
        RsvpWriteResult result;
        if (approve)
        {
            var change = ReadChange(request.Payload);
            result = await Submit(wedding, guest, actor, change with { Source = null }, RsvpWriteMode.Upsert, request, ct);
        }
        else
        {
            request.Resolve(RsvpChangeRequest.Rejected, actor, clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "rsvp_change_requests", request.Id, "RSVP_CHANGE_REJECTED", actor));
            await db.SaveChangesAsync(ct);
            result = new(weddingId, await State(guest, ct));
        }
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<RsvpWriteResult> AcknowledgeAsync(Guid weddingId, Guid guestId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var guest = await LockGuest(weddingId, guestId, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var rsvp = await db.Set<RsvpResponse>().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        if (rsvp?.Status != RsvpResponse.Attending) throw Rule("RSVP_NOT_ATTENDING", "Chỉ thiệp đã xác nhận tham dự mới có thể đánh dấu đã xem.");
        if (rsvp.AcceptedPartySize != rsvp.ConfirmedPartySize)
        {
            // The guest's version is kept on purpose: the guest form must not get a conflict because the couple looked at it.
            rsvp.Accept(clock.GetUtcNow());
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "rsvp_responses", rsvp.Id, "RSVP_OVER_LIMIT_ACCEPTED", actor, null,
                JsonSerializer.Serialize(new { guestId, acceptedPartySize = rsvp.AcceptedPartySize }, SnapshotJson)));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(wedding.Id, await State(guest, ct));
    }

    public async Task<LockRsvpsResult> LockAsync(Guid weddingId, Guid actor, LockRsvps input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        await db.RequireActiveReceptionAsync(weddingId, ct);
        var ids = (input.GuestIds ?? []).ToHashSet();
        if (ids.Count > 0 && await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == weddingId && ids.Contains(x.Id), ct) != ids.Count)
            throw Missing("GUEST_NOT_FOUND");
        if (input.Group is { } group)
        {
            ids.UnionWith(await db.Set<ReceptionInvitation>().Where(x => x.WeddingId == weddingId && x.Party!.Group == group).Select(x => x.Id).ToListAsync(ct));
        }
        if (!input.Locked)
        {
            var rec = db.CurrentReceptionId is { } recId ? await db.Set<WeddingReception>().SingleAsync(r => r.Id == recId && r.WeddingId == weddingId, ct) : null;
            if (await Deadline(weddingId, ct) <= clock.GetUtcNow() || rec?.EndsAt <= clock.GetUtcNow() || rec is { Status: not WeddingReceptionStatus.ACTIVE })
                throw Rule("RSVP_REOPEN_BLOCKED", "Không thể mở lại RSVP sau hạn xác nhận hoặc khi tiệc đã kết thúc. Hãy kiểm tra deadline và trạng thái tiệc.");
        }
        var existing = await db.Set<InvitationRsvpLock>().Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)).ToListAsync(ct);
        int affected;
        if (input.Locked)
        {
            var now = clock.GetUtcNow();
            var added = ids.Except(existing.Select(x => x.GuestId)).ToList();
            db.AddRange(added.Select(id => InvitationRsvpLock.Create(weddingId, id, actor, now)));
            affected = added.Count;
        }
        else { db.RemoveRange(existing); affected = existing.Count; }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_rsvp_locks", weddingId, input.Locked ? "RSVP_LOCKED" : "RSVP_UNLOCKED", actor, null,
            JsonSerializer.Serialize(new { guests = ids.Count, input.Group }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(affected, input.Locked);
    }

    public async Task<RsvpSettingsDto> SaveSettingsAsync(Guid weddingId, SaveRsvpSettings input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        if (db.CurrentReceptionId is { } receptionId)
        {
            await db.RequireActiveReceptionAsync(weddingId, ct);
            var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            if ((policy?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
            if (policy is null) { policy = new ReceptionRsvpPolicy { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
            var oldScopedPolicy = policy.RsvpCheckInPolicy;
            var scopedNextPolicy = input.RsvpCheckInPolicy ?? policy.RsvpCheckInPolicy;
            var scopedNextWalkIns = input.AllowWalkIns ?? policy.AllowWalkIns;
            if ((policy.RsvpCheckInPolicy != scopedNextPolicy || policy.AllowWalkIns != scopedNextWalkIns) &&
                (policy.CheckInPolicyLocked || await db.Set<GuestCheckIn>().AnyAsync(x => x.WeddingId == weddingId && x.ExceptionReason != DemoMarkers.CheckIn, ct)))
                throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
            policy.Update(input.PlusOneLimit, scopedNextPolicy, scopedNextWalkIns);
            if (oldScopedPolicy == WeddingRsvpSettings.CheckInOptional && scopedNextPolicy == WeddingRsvpSettings.CheckInRequired)
            {
                await db.Set<GuestCheckIn>()
                    .Where(x => x.WeddingId == weddingId && x.ExceptionReason == DemoMarkers.CheckIn && x.OriginalRsvpStatus != RsvpResponse.Attending)
                    .ExecuteDeleteAsync(ct);
            }
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_rsvp_policies", receptionId, "RSVP_POLICY_CHANGED", actor));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return await SettingsAsync(weddingId, ct);
        }
        var settings = await db.Set<WeddingRsvpSettings>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        if ((settings?.Version ?? 0) != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT");
        if (settings is null) { settings = WeddingRsvpSettings.Create(weddingId); db.Add(settings); }
        var oldPolicy = settings.RsvpCheckInPolicy;
        var oldWalkIns = settings.AllowWalkIns;
        var nextPolicy = input.RsvpCheckInPolicy ?? oldPolicy;
        var nextWalkIns = input.AllowWalkIns ?? oldWalkIns;
        if ((oldPolicy != nextPolicy || oldWalkIns != nextWalkIns) &&
            (await db.Set<GuestCheckIn>().AnyAsync(x => x.WeddingId == weddingId && x.ExceptionReason != DemoMarkers.CheckIn, ct) ||
             await db.AuditLogs.AnyAsync(x => x.WeddingId == weddingId &&
                 (((x.EntityType == "guest_check_ins" || x.EntityType == "planning_check_ins") && x.Action == "GUEST_CHECKED_IN") ||
                  ((x.EntityType == "reception_invitations" || x.EntityType == "planning_guests") && (x.Action == "GUEST_WALK_IN" || x.Action == "INVITED_COMPANIONS_ADDED"))), ct)))
            throw Rule("CHECKIN_POLICY_LOCKED", "Check-in policy cannot be changed after the first arrival has been recorded.");
        settings.Update(input.PlusOneLimit, nextPolicy, nextWalkIns);
        if (oldPolicy == WeddingRsvpSettings.CheckInOptional && nextPolicy == WeddingRsvpSettings.CheckInRequired)
        {
            await db.Set<GuestCheckIn>()
                .Where(x => x.WeddingId == weddingId && x.ExceptionReason == DemoMarkers.CheckIn && x.OriginalRsvpStatus != RsvpResponse.Attending)
                .ExecuteDeleteAsync(ct);
        }
        if (oldPolicy != nextPolicy || oldWalkIns != nextWalkIns)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_rsvp_settings", weddingId, "CHECKIN_POLICY_CHANGED", actor, null,
                JsonSerializer.Serialize(new { oldPolicy, newPolicy = nextPolicy, oldWalkIns, newWalkIns = nextWalkIns }, SnapshotJson)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(weddingId, settings.PlusOneLimit, settings.Version, await Deadline(weddingId, ct), settings.RsvpCheckInPolicy, settings.AllowWalkIns);
    }

    // ---------- helpers ----------

    // Main-sheet edge case: a party already seated at a table now has more confirmed people. Their new places have no seat;
    // RSVP does not seat them (hosts decide) but flags them so seating shows "needs a seat" and the dashboard warns.
    private async Task<bool> FlagUnseatedGrowth(Guid weddingId, Guid guestId, IReadOnlyCollection<InvitationSlot> addedPlaces, Guid? actor, CancellationToken ct)
    {
        if (addedPlaces.Count == 0) return false;
        var seated = await (from seat in db.Set<SeatAssignment>() join place in db.Set<InvitationSlot>() on seat.PlaceId equals place.Id
                            where place.InvitationId == guestId select seat.TableId).Distinct().ToListAsync(ct);
        if (seated.Count == 0) return false;
        foreach (var place in addedPlaces)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_slots", place.Id, "SEAT_NEEDS_ATTENTION", actor, null,
                JsonSerializer.Serialize(new { placeId = place.Id, participantId = place.ParticipantId, reason = "PARTY_GREW", partyTableIds = seated }, SnapshotJson)));
        return true;
    }

    private async Task<RsvpDto> State(ReceptionInvitation guest, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rsvp = await db.Set<RsvpResponse>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id, ct);
        var places = await db.Set<InvitationSlot>().AsNoTracking().Where(x => x.InvitationId == guest.Id).OrderBy(x => x.Position).ToListAsync(ct);
        var position = places.Where(x => x.ParticipantId is not null).ToDictionary(x => x.ParticipantId!.Value, x => x.Position);
        var people = await db.Set<InvitationSlot>().AsNoTracking().Where(p => p.InvitationId == guest.Id && p.ParticipantId != null).ToListAsync(ct);
        var ordered = people.OrderBy(p => p.Role == Primary ? 0 : 1).ThenBy(p => position.GetValueOrDefault(p.Id, int.MaxValue))
            .ThenBy(p => CompanionNumber(p.FullName)).ThenBy(p => p.Id).ToList();
        var primaryIds = people.Where(p => p.Role == Primary).Select(p => p.Id).ToList();
        var dietary = await db.Set<SlotDietaryNote>().AsNoTracking().Where(x => primaryIds.Contains(x.ParticipantId)).Select(x => x.Note).FirstOrDefaultAsync(ct);
        var deadline = await Deadline(guest.WeddingId, ct);
        var phase = await GuestLifecyclePersistence.Phase(db, guest, ct);
        var locked = phase != "OPEN";
        var pending = await db.Set<RsvpChangeRequest>().AsNoTracking().SingleOrDefaultAsync(x => x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, ct);
        var latest = await db.Set<RsvpChangeRequest>().AsNoTracking()
            .Where(x => x.GuestId == guest.Id && x.Status != RsvpChangeRequest.Superseded)
            .OrderByDescending(x => x.RequestedAt).FirstOrDefaultAsync(ct);
        var useRequest = latest is not null && (latest.Status == RsvpChangeRequest.Pending || rsvp is null || latest.RequestedAt > rsvp.UpdatedAt);
        var appliedResponse = rsvp?.ResponsePayload is { } payload ? ReadChange(payload) : null;
        var response = useRequest ? ReadChange(latest!.Payload) : appliedResponse;
        var pendingRequest = pending is null ? null : ToDto(pending, guest.Party!.RecipientName);
        if (pendingRequest is { Reason: RsvpChangeRequest.ExtraPeopleReason, Change.Attendees: { } requestedAttendees }
            && appliedResponse?.Attendees is { } appliedAttendees)
        {
            // The stored response contains the active attendees that fit when this request was received.
            var appliedCount = appliedAttendees.Count(a => a.Decision != Declined);
            pendingRequest = pendingRequest with
            {
                ExtraAttendees = requestedAttendees.Where(a => a.Decision != Declined).Skip(appliedCount).ToArray()
            };
        }
        var receipt = useRequest ? latest!.Reason switch
        {
            RsvpChangeRequest.LateReason => "Phản hồi của bạn đã được gửi sau hạn xác nhận. Gia đình đã nhận thông tin và sẽ liên hệ nếu cần điều chỉnh.",
            RsvpChangeRequest.ExtraPeopleReason => "Đã nhận thông tin người đi cùng bổ sung. Gia đình sẽ liên hệ để thống nhất việc đón tiếp.",
            _ => "Gia đình đã nhận thay đổi của bạn và sẽ liên hệ nếu cần điều chỉnh."
        } : null;
        var status = rsvp?.Status ?? Pending;
        var threshold = await Threshold(guest, ct);
        var over = rsvp?.OverThreshold(threshold) ?? false;
        var answered = rsvp is not null && status is Attending or Declined;
        return new(guest.Id, guest.Party!.RecipientName, rsvp?.Version ?? 0, rsvp?.Id, status,
            status == RsvpResponse.Maybe ? rsvp!.MaybePartySize : rsvp?.ConfirmedPartySize ?? 0, threshold, over,
            rsvp is null ? null : status == Pending && rsvp.ResponsePayload is not null ? "Đã ghi nhận phản hồi. Bạn chưa chọn thành viên nào cho tiệc này." : RsvpMessages.ThankYou(status, deadline),
            pending?.Reason == RsvpChangeRequest.ExtraPeopleReason
                ? $"Đã xác nhận {rsvp?.ConfirmedPartySize ?? 0} người. Phản hồi bổ sung đang chờ chủ tiệc xử lý."
                : pending is not null ? RsvpMessages.Locked : over ? RsvpMessages.OverLimit(threshold) : null, rsvp?.Note, dietary,
            places.Select(x => new RsvpPlaceDto(x.Id, x.Position, RsvpPlaceStatus.Of(answered && !people.Any(p => p.Id == x.ParticipantId && (p.AttendanceStatus == Pending || p.AttendanceStatus == RsvpResponse.Maybe)),
                people.Any(p => p.Id == x.ParticipantId && p.AttendanceStatus == Attending),
                people.Any(p => p.Id == x.ParticipantId && p.AttendanceStatus == Declined)), x.ParticipantId)).ToList(),
            ordered.Select(p => new RsvpParticipantDto(p.Id, p.Guest?.FullName ?? "", p.Role, p.AttendanceStatus, p.GuestId)).ToList(),
            locked, deadline, pendingRequest, rsvp?.SubmittedAt, rsvp?.UpdatedAt, db.CurrentReceptionId, response,
            useRequest ? latest!.RequestedAt : rsvp?.UpdatedAt, receipt, rsvp?.MaybePartySize ?? 0, phase);
    }

    // Public receipts describe what was received, never the couple's approval workflow.
    private static RsvpDto GuestView(RsvpDto value) => value with
    { Message = value.ReceiptNotice };

    // Threshold of the invitation: people invited on it + the wedding plus-one limit.
    private async Task<int> Threshold(ReceptionInvitation guest, CancellationToken ct)
    {
        await Task.CompletedTask;
        return guest.ExpectedPeople;
    }

    private static int CompanionNumber(string fullName) =>
        fullName.StartsWith("Khách đi kèm ", StringComparison.Ordinal) && int.TryParse(fullName.AsSpan(13).ToString().Split(' ')[0], out var n) ? n : int.MaxValue;

    private static RsvpRequestDto ToDto(RsvpChangeRequest request, string recipientName) =>
        new(request.Id, request.GuestId, recipientName, request.Reason, request.Status,
            ReadChange(request.Payload), request.RequestedAt, request.ResolvedAt);

    // Requests stored before 27/10/2026 hold participantIds / plusOnes instead of partySize: read them as a number of people.
    private static SubmitRsvp ReadChange(string payload)
    {
        try { return JsonSerializer.Deserialize<SubmitRsvp>(payload, SnapshotJson)!; }
        catch (JsonException)
        {
            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            int Count(string name) => r.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
            string? Text(string name) => r.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var decision = Text("decision") ?? RsvpResponse.Declined;
            return new(r.TryGetProperty("expectedVersion", out var v) && v.TryGetInt32(out var version) ? version : 0, decision,
                decision == RsvpResponse.Declined ? null : Math.Max(1, Count("participantIds") + Count("plusOnes")), Text("note"));
        }
    }

    private Task<DateTimeOffset?> Deadline(Guid weddingId, CancellationToken ct) => db.CurrentReceptionId is { } receptionId
        ? db.Set<WeddingReception>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == receptionId).Select(x => x.RsvpDeadline ?? db.WeddingSettings.Where(s => s.WeddingId == weddingId).Select(s => s.RsvpDeadline).SingleOrDefault()).SingleOrDefaultAsync(ct)
        : db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.RsvpDeadline).SingleOrDefaultAsync(ct);

    private async Task<string?> LockReason(Guid weddingId, Guid guestId, DateTimeOffset now, CancellationToken ct)
    {
        var invitation = await db.Set<ReceptionInvitation>().SingleAsync(g => g.Id == guestId, ct);
        return await GuestLifecyclePersistence.Phase(db, invitation, ct) switch
        { "EXPIRED" => RsvpChangeRequest.LateReason, "LOCKED" => RsvpChangeRequest.LockedReason, _ => null };
    }

    // Where the answer came from (committee Q6): the guest link, a host entering an answer received by phone/chat/in person,
    // or a guest request approved by a host. audit_logs.actor_guest_id points at the legacy guests table, so a guest-link
    // change is logged as SYSTEM with the planning guest id.
    private static AuditLog Audit(Guid weddingId, Guid rsvpId, string action, Guid? actor, Guid guestId, SubmitRsvp input, RsvpChangeRequest? approved) =>
        AuditLog.ForEntity(weddingId, "rsvp_responses", rsvpId, action, actor, null, JsonSerializer.Serialize(new
        {
            source = approved is not null ? "GUEST_REQUEST" : actor is null ? RsvpSource.GuestLink : input.Source ?? RsvpSource.Other,
            guestId, requestId = approved?.Id
        }, SnapshotJson));

    private static string? Normalize(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    // State before a change, for the immutable history row written after it.
    private readonly record struct RsvpBefore(string? Status, int? Size, string? Snapshot);
    private static RsvpBefore Before(RsvpResponse? rsvp, IEnumerable<InvitationSlot> people) =>
        rsvp is null ? default : new(rsvp.Status, rsvp.ConfirmedPartySize, Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, people));
    private void AddHistory(RsvpResponse rsvp, RsvpBefore before, IEnumerable<InvitationSlot> people, Guid? actor, Guid? guestId,
        string reason, DateTimeOffset now) =>
        db.Add(RsvpResponseHistory.Record(rsvp.Id, before.Status, before.Size, rsvp.Status, rsvp.ConfirmedPartySize, before.Snapshot,
            Snapshot(rsvp.Status, rsvp.ConfirmedPartySize, people), actor, guestId, reason, now));

    // RSVP history snapshot: RSVP state + participant attendance. Never contains names, notes, tokens or contact data.
    private static string Snapshot(string status, int confirmedPartySize, IEnumerable<InvitationSlot> participants) =>
        JsonSerializer.Serialize(new
        {
            status, confirmedPartySize,
            slots = participants.OrderBy(p => p.Id).Select(p => new { id = p.Id, guestId = p.GuestId, registered = p.ParticipantId != null, attendanceStatus = p.AttendanceStatus })
        }, SnapshotJson);

    // People coming (ATTENDING) plus any un-RSVPed/MAYBE places already checked in under OPTIONAL, optionally scoped by group.
    private Task<long> Occupied(Guid weddingId, CancellationToken ct, GuestGroupKind[]? groups = null) =>
        ReceptionGuestPersistence.CommittedCountAsync(db, weddingId, ct, groups);

    private async Task<Wedding> LockWedding(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await db.RequireActiveReceptionAsync(weddingId, ct);
        return wedding;
    }

    private async Task<ReceptionInvitation?> LockGuest(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (guest is null) return null;
        if (db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            return null;
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        return guest.Party?.ArchivedAt is null ? guest : null;
    }

    // Unknown, malformed, closed-wedding or inactive-owner tokens all give the same 404, so nothing leaks.
    // Same validity rule as GET /api/guest-invitations/{token} (InvitationDesignStore.FindPublicAsync).
    private async Task<(Wedding Wedding, ReceptionInvitation Guest)> LockToken(string token, CancellationToken ct)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw InvitationUnavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw InvitationUnavailable();
        var candidate = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(x => x.InvitationToken == token && x.ArchivedAt == null)
            .Select(x => new { x.Id, x.WeddingId, ReceptionId = EF.Property<Guid?>(x, "ReceptionId"), MatchedByParty = false }).SingleOrDefaultAsync(ct);
        var matchedByLegacyLink = false;
        if (candidate is null)
        {
            var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct);
            if (legacyLinks.Count > 0)
            {
                var linkedInvIds = legacyLinks.Select(l => l.ReceptionInvitationId).ToArray();
                var legacyInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                                               join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                                               from r in recs.DefaultIfEmpty()
                                               where g.WeddingId == legacyLinks[0].WeddingId && linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null
                                                   && (EF.Property<Guid?>(g, "ReceptionId") == null || (r != null && r.Status == WeddingReceptionStatus.ACTIVE))
                                               select new { g.Id, g.WeddingId, ReceptionId = EF.Property<Guid?>(g, "ReceptionId"), MatchedByParty = false }).ToListAsync(ct);
                if (legacyInvitations.Count == 0) throw InvitationUnavailable();
                if (legacyInvitations.Count > 1)
                    throw Rule("MULTI_RECEPTION_HUB_REQUIRED", "Lời mời này áp dụng cho nhiều tiệc. Vui lòng phản hồi qua giao diện RSVP đa tiệc (/hub).");
                candidate = legacyInvitations[0];
                matchedByLegacyLink = true;
            }
            else
            {
                var party = await db.Set<Party>().AsNoTracking()
                    .Where(p => p.InvitationToken == token && p.ArchivedAt == null)
                    .Select(p => new { p.Id, p.WeddingId })
                    .SingleOrDefaultAsync(ct) ?? throw InvitationUnavailable();
                var partyInvitations = await (from g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                                              join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals (Guid?)r.Id into recs
                                              from r in recs.DefaultIfEmpty()
                                              where g.WeddingId == party.WeddingId && g.PartyId == party.Id && g.ArchivedAt == null
                                                  && (EF.Property<Guid?>(g, "ReceptionId") == null || r != null && r.Status == WeddingReceptionStatus.ACTIVE)
                                              select new { g.Id, g.WeddingId, ReceptionId = EF.Property<Guid?>(g, "ReceptionId"), MatchedByParty = true }).ToListAsync(ct);
                if (partyInvitations.Count == 0) throw InvitationUnavailable();
                if (partyInvitations.Count > 1)
                    throw Rule("MULTI_RECEPTION_HUB_REQUIRED", "Lời mời này áp dụng cho nhiều tiệc. Vui lòng phản hồi qua giao diện RSVP đa tiệc (/hub).");
                candidate = partyInvitations[0];
            }
        }
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={candidate.WeddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw InvitationUnavailable();
        if (candidate.ReceptionId is { } receptionId)
        {
            if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(x =>
                x.WeddingId == wedding.Id && x.Id == receptionId && x.Status == WeddingReceptionStatus.ACTIVE, ct)) throw InvitationUnavailable();
            scope.Bind(wedding.Id, receptionId);
        }
        var guest = await LockGuest(wedding.Id, candidate.Id, ct);
        if (guest is null || (!matchedByLegacyLink && (candidate.MatchedByParty ? guest.Party?.InvitationToken != token : guest.InvitationToken != token)))
            throw InvitationUnavailable();
        return (wedding, guest);
    }

    // Same code and text as the invitation page and Guest06/07 (GuestAccess, InvitationDesign) so the FE shows one
    // "link unavailable" message for every API opened from /invite/{token}.
    private static ApplicationProblemException InvitationUnavailable() => new(ProblemKind.NotFound,
        "INVITATION_UNAVAILABLE", "Thiệp chưa được lưu hoặc liên kết không còn khả dụng.");
    private static ApplicationProblemException Missing(string code) => new(ProblemKind.NotFound, code, "Record is unavailable in this wedding.");
    private static ApplicationProblemException Rule(string code, string message) => new(ProblemKind.BusinessRule, code, message);
    private static ApplicationProblemException Conflict(string code) => new(ProblemKind.Conflict, code, "Data changed or the request conflicts. Refresh and retry.");
}
