using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.CheckIn;
using InviteMe.Infrastructure.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore(InviteMeDbContext db, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements,
    IDataProtectionProvider protection)
    : IGuestPlanningStore
{
    public async Task<PlanningCapacityDto> CapacityAsync(Guid weddingId, CancellationToken ct)
    {
        var allocated = (await GuestCapacity.Allocations(db, weddingId, ct)).Values.Sum();
        var limit = await GuestCapacity.Limit(db, weddingId, ct);
        return new(limit - allocated, limit, allocated);
    }

    public async Task<ManualGuestCapacityDto> ManualCapacityAsync(Guid weddingId, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var allocated = (await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true)).Values.Sum();
        var weddingLimit = await db.Weddings.Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleAsync(ct);
        var planLimit = (await entitlements.LimitsAsync(weddingId, ct)).GuestPlaces;
        var receptions = await GuestCapacity.RemainingByReceptionAsync(db, weddingId, ct);
        if (db.CurrentReceptionId is { } receptionId)
            receptions = receptions.Where(entry => entry.Key == receptionId).ToDictionary();
        await snapshot.CommitAsync(ct);
        return new(weddingLimit - allocated, planLimit - allocated, receptions);
    }

    public async Task<PartyMemberDto> CreatePartyMemberAsync(Guid weddingId, Guid partyId, CreatePartyMember input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var memberParty = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(memberParty, groupScope, receptionScope, ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { partyId, input }))));
        var receipt = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Key == input.RequestId, ct);
        if (receipt is not null)
        {
            if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
            return JsonSerializer.Deserialize<PartyMemberDto>(receipt.ResultJson)!;
        }
        var count = await db.Set<Guest>().CountAsync(
            g => g.WeddingId == weddingId && g.PartyId == partyId && g.ArchivedAt == null, ct);
        if (count >= WeddingRsvpSettings.MaxPartySize)
            throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
        var relation = input.Group ?? memberParty.Group;
        if (groupScope is not null && !groupScope.Contains(relation)) throw Missing("GROUP_NOT_FOUND");
        var person = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = partyId,
            Side = input.Side ?? "UNSPECIFIED", Group = relation, Note = Optional(input.Note), FullName = input.FullName, Phone = Optional(input.Phone), Email = Optional(input.Email), Honorific = Optional(input.Honorific) };
        if ((db.CurrentReceptionId ?? memberParty.ReceptionId) is { } receptionId)
        {
            var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()

                .SingleOrDefaultAsync(i => i.WeddingId == weddingId && i.PartyId == partyId && i.ArchivedAt == null &&
                    EF.Property<Guid?>(i, "ReceptionId") == receptionId, ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            await db.RequirePreparationAsync(weddingId, ct, receptionId);
            var roster = db.Set<Guest>().Where(p => p.ReceptionInvitationId == invitation.Id && p.ArchivedAt == null);
            if (await roster.CountAsync(ct) >= GuestPlanningLimits.MaxPartyPlacesPerReception)
                throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyPlacesLimitMessage);
            if (await GuestLifecyclePersistence.Phase(db, invitation, ct) == "CLOSED")
                throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc. Không thể thêm khách.");
            await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [receptionId] = 1 }, ct);
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
            person.ReceptionInvitationId = invitation.Id;
            person.InvitationOrder = (await roster.MaxAsync(p => (int?)p.InvitationOrder, ct) ?? 0) + 1;
            invitation.AdditionalGuestAllowance = Math.Max(0, invitation.AdditionalGuestAllowance - 1);
            invitation.Version++;
        }
        var result = new PartyMemberDto(person.Id, partyId, person.FullName);
        memberParty.Version++; memberParty.UpdatedAt = DateTimeOffset.UtcNow;
        db.Add(person); db.Add(new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = input.RequestId,
            RequestHash = hash, ResultJson = JsonSerializer.Serialize(result) });
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", person.Id, "PARTY_MEMBER_CREATED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return result;
    }

    private sealed record ImportPreviewStamp(Guid WeddingId, string RowsHash, string SnapshotHash, DateTimeOffset ExpiresAt, Guid? ReceptionId = null, string? GroupScopeHash = null);
    private IDataProtector PreviewProtector => protection.CreateProtector("InviteMe.GuestImportPreview.v1");

    private static string ComputeGroupScopeHash(IReadOnlySet<GuestGroupKind>? groupScope) =>
        groupScope is null
            ? "WIDE"
            : string.Join(",", groupScope.OrderBy(g => g).Select(g => g.ToString()));

    private static List<ImportIssue> ValidateRowGroupScope(PlanningImport input, IReadOnlySet<GuestGroupKind>? groupScope)
    {
        var issues = new List<ImportIssue>();
        if (groupScope is null) return issues;
        var decisionByRow = (input.Decisions ?? []).Where(d => d is not null).GroupBy(d => d.RowNumber).ToDictionary(g => g.Key, g => g.First().Action);
        foreach (var row in input.Rows ?? [])
        {
            if (row is null) continue;
            if (decisionByRow.TryGetValue(row.RowNumber, out var action) && action == "SKIP") continue;
            var effectiveGroup = row.Group ?? GuestGroupKind.OTHER;
            if (!groupScope.Contains(effectiveGroup) || (row.Members?.Any(m => !groupScope.Contains(m.Group ?? GuestGroupKind.OTHER)) ?? false))
                issues.Add(new(row.RowNumber, "group", "GROUP_OUT_OF_SCOPE", "Nhóm khách nằm ngoài phạm vi nhóm bạn được phân quyền."));
        }
        return issues;
    }

    private async Task<List<ImportGuestSnapshot>> ImportSnapshot(Guid weddingId, CancellationToken ct, bool lockRows = false,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        var scopedReceptionId = db.CurrentReceptionId;
        var weddingWide = !scopedReceptionId.HasValue;
        IQueryable<ReceptionInvitation> baseGuests;
        if (lockRows)
        {
            baseGuests = scopedReceptionId.HasValue
                ? db.Set<ReceptionInvitation>().FromSqlInterpolated(
                    $"SELECT * FROM inviteme.reception_invitations WHERE \"WeddingId\"={weddingId} AND reception_id={scopedReceptionId.Value} AND \"ArchivedAt\" IS NULL FOR UPDATE")
                : db.Set<ReceptionInvitation>().FromSqlInterpolated(
                    $"SELECT * FROM inviteme.reception_invitations WHERE \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE");
        }
        else
        {
            baseGuests = db.Set<ReceptionInvitation>().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
            if (scopedReceptionId.HasValue)
                baseGuests = baseGuests.IgnoreQueryFilters().Where(x => EF.Property<Guid?>(x, "ReceptionId") == scopedReceptionId.Value);
        }
        if (weddingWide) baseGuests = baseGuests.IgnoreQueryFilters();
        if (groupScope is not null)
        {
            var permitted = groupScope.ToArray();
            baseGuests = baseGuests.Where(i => i.Party!.Members.All(person => person.ArchivedAt != null || permitted.Contains(person.Group)));
        }
        var guestRows = await baseGuests.Include(x => x.Party).AsNoTracking()
            .Select(g => new { Guest = g, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") }).ToListAsync(ct);
        var scopedPartyIds = guestRows.Select(row => row.Guest.PartyId).Distinct().ToArray();
        var roster = scopedReceptionId.HasValue
            ? (scopedPartyIds.Length == 0
                ? []
                : await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId && scopedPartyIds.Contains(p.PartyId))
                    .Select(p => new { p.Id, p.PartyId, p.FullName, p.Phone, p.Email, p.Version, p.ArchivedAt, p.ReceptionInvitationId, p.AttendanceStatus }).ToListAsync(ct))
            : await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId)
                .Select(p => new { p.Id, p.PartyId, p.FullName, p.Phone, p.Email, p.Version, p.ArchivedAt, p.ReceptionInvitationId, p.AttendanceStatus }).ToListAsync(ct);
        var partyHashes = guestRows.GroupBy(row => row.Guest.PartyId).ToDictionary(group => group.Key,
            group => PlanningImportChecks.Hash(new {
                invitations = group.OrderBy(row => row.Guest.Id).Select(row => new { row.Guest.Id, row.Guest.Version, row.Guest.ArchivedAt, row.Guest.HandDeliveredAt,
                    row.ReceptionId, row.Guest.AdditionalGuestAllowance }),
                members = roster.Where(p => p.PartyId == group.Key).OrderBy(p => p.Id)
            }));
        var handDeliveredParties = guestRows.Where(row => row.Guest.HandDeliveredAt != null).Select(row => row.Guest.PartyId).ToHashSet();
        var guests = db.ReceptionContext?.Enabled == true
            ? guestRows.GroupBy(row => row.Guest.PartyId).Select(group => group.OrderByDescending(row => row.ReceptionId == db.CurrentReceptionId)
                .ThenBy(row => row.Guest.Id).First().Guest).ToList()
            : guestRows.Select(row => row.Guest).ToList();
        var allInvitationIds = guestRows.Select(row => row.Guest.Id).ToArray();
        var ids = guests.Select(x => x.Id).ToArray();
        var activeRoster = roster.Where(p => p.ReceptionInvitationId is { } id && allInvitationIds.Contains(id) && p.ArchivedAt == null).ToArray();
        var guestKeys = activeRoster.Select(p => p.Id).ToArray();
        var seats = await db.Set<SeatAssignment>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PersonGuestId.HasValue && guestKeys.Contains(x.PersonGuestId.Value)).OrderBy(x => x.PlaceId).ToListAsync(ct);
        var seatedGuestIds = seats.Select(x => x.PersonGuestId!.Value).ToHashSet();
        var partyIdsWithSeats = activeRoster.Where(p => seatedGuestIds.Contains(p.Id)).Select(p => p.PartyId).ToHashSet();
        var checkIns = (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PersonGuestId.HasValue && guestKeys.Contains(x.PersonGuestId.Value)).Select(x => x.PersonGuestId!.Value).ToListAsync(ct)).ToHashSet();
        var rsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var jobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && (x.ReceptionInvitationId != null || x.PartyId != null)).OrderBy(x => x.Id).ToListAsync(ct);
        var receptionTypes = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId)
            .ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var allocatedWgIds = guests.Select(g => g.PartyId).ToHashSet();
        var unallocatedWgs = weddingWide && db.ReceptionContext?.Enabled == true
            ? await db.Set<Party>().AsNoTracking()
                .Where(w => w.WeddingId == weddingId && w.ArchivedAt == null && !allocatedWgIds.Contains(w.Id))
                .ToListAsync(ct)
            : [];
        var partyReceptions = guestRows
            .Where(row => row.ReceptionId.HasValue)
            .GroupBy(row => row.Guest.PartyId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<ImportGuestReceptionSummary>)group
                    .OrderBy(row => row.ReceptionId)
                    .Select(row => new ImportGuestReceptionSummary(
                        row.ReceptionId!.Value,
                        receptionTypes.GetValueOrDefault(row.ReceptionId.Value, "Tiệc cưới"),
                        activeRoster.Count(p => p.ReceptionInvitationId == row.Guest.Id) + row.Guest.AdditionalGuestAllowance))
                    .ToArray());
        var partyMembers = roster
            .Where(p => p.ArchivedAt == null)
            .GroupBy(p => p.PartyId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group.OrderBy(p => p.Id).Select(p => p.FullName).ToArray());
        var invitationReceptionById = guestRows
            .Where(row => row.ReceptionId.HasValue)
            .ToDictionary(row => row.Guest.Id, row => row.ReceptionId!.Value);
        var guestInvitedReceptions = activeRoster.Where(p => invitationReceptionById.ContainsKey(p.ReceptionInvitationId!.Value))
            .ToDictionary(p => p.Id, p => (IReadOnlyList<Guid>)new[] { invitationReceptionById[p.ReceptionInvitationId!.Value] });
        var partyMemberDetails = roster
            .Where(p => p.ArchivedAt == null)
            .GroupBy(p => p.PartyId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    return (IReadOnlyList<ImportGuestMemberSummary>)group
                        .OrderBy(p => p.Id)
                        .Select(p => new ImportGuestMemberSummary(
                            p.Id,
                            p.FullName,
                            guestInvitedReceptions.GetValueOrDefault(p.Id, []),
                            p.Phone,
                            p.Email))
                        .ToArray();
                });
        var snapshots = guests.Select(g => {
            var gp = activeRoster.Where(p => p.ReceptionInvitationId == g.Id).OrderBy(p => p.Id).ToArray();
            var memberIds = gp.Select(p => p.Id).ToHashSet();
            var sp = seats.Where(s => s.PersonGuestId.HasValue && memberIds.Contains(s.PersonGuestId.Value)).ToArray();
            var rsvp = rsvps.SingleOrDefault(x => x.GuestId == g.Id);
            var cp = gp.Where(p => checkIns.Contains(p.Id)).Select(p => p.Id).ToArray();
            var gj = jobs.Where(x => x.ReceptionInvitationId == g.Id || x.PartyId == g.PartyId).ToArray();
            var members = partyMembers.GetValueOrDefault(g.PartyId, []);
            var memberDetailRows = partyMemberDetails.GetValueOrDefault(g.PartyId, []);
            var singlePhone = PartyContacts.Unique(memberDetailRows.Select(m => m.Phone));
            var singleEmail = PartyContacts.Unique(memberDetailRows.Select(m => m.Email));
            var existingRecs = partyReceptions.GetValueOrDefault(g.PartyId, []);
            var memberDetails = memberDetailRows;
            var inCurrentReception = !db.CurrentReceptionId.HasValue ||
                (invitationReceptionById.TryGetValue(g.Id, out var recId) && recId == db.CurrentReceptionId.Value);
            var onlineSent = gj.Any(x => x.SentAt != null || x.ProviderAcceptedAt != null || x.Status is "PENDING" or "SENDING");
            var handDelivered = g.HandDeliveredAt != null || (db.ReceptionContext?.Enabled == true && handDeliveredParties.Contains(g.PartyId));
            return new ImportGuestSnapshot(g.Id, null, g.Party!.RecipientName, g.Party.Honorific, gp.Length + g.AdditionalGuestAllowance,
                g.Party.Side, g.Party.Group, singlePhone, singleEmail, g.Party.Note, g.Version, sp.Length > 0 || partyIdsWithSeats.Contains(g.PartyId),
                onlineSent || handDelivered, rsvp != null,
                Math.Max(rsvp?.ConfirmedPartySize ?? 0, gp.Count(x => x.AttendanceStatus == "ATTENDING")), gp.Length,
                PlanningImportChecks.Hash(new { gp, sp, cp, rsvp, g.HandDeliveredAt, partyHash = partyHashes.GetValueOrDefault(g.PartyId), jobs = gj.Select(x => new { x.Id, x.Status, x.SentAt, x.ProviderAcceptedAt }) }),
                members, existingRecs, memberDetails, g.PartyId, inCurrentReception, false);
        }).ToList();
        if (unallocatedWgs.Count > 0)
        {
            foreach (var wg in unallocatedWgs)
            {
                var wgJobs = jobs.Where(x => x.PartyId == wg.Id).ToArray();
                var wgDetails = partyMemberDetails.GetValueOrDefault(wg.Id, []);
                snapshots.Add(new ImportGuestSnapshot(wg.Id, null, wg.RecipientName, wg.Honorific, 0,
                    wg.Side, wg.Group, PartyContacts.Unique(wgDetails.Select(m => m.Phone)), PartyContacts.Unique(wgDetails.Select(m => m.Email)), wg.Note, wg.Version,
                    InvitationSent: wgJobs.Any(x => x.SentAt != null || x.ProviderAcceptedAt != null || x.Status is "PENDING" or "SENDING"),
                    RelatedHash: PlanningImportChecks.Hash(new { members = roster.Where(person => person.PartyId == wg.Id), jobs = wgJobs.Select(x => new { x.Id, x.Status, x.SentAt, x.ProviderAcceptedAt }) }),
                    MemberNames: partyMembers.GetValueOrDefault(wg.Id, []),
                    ExistingReceptions: [],
                    MemberDetails: partyMemberDetails.GetValueOrDefault(wg.Id, []),
                    PartyId: wg.Id,
                    InCurrentReception: !db.CurrentReceptionId.HasValue,
                    IsUnallocatedParty: true));
            }
        }
        return snapshots;
    }

    private async Task<IReadOnlyList<PlanningImportRowCheck>> MatchWithCompanionsAsync(Guid weddingId,
        IReadOnlyList<PlanningRow?> rows, IReadOnlyList<ImportGuestSnapshot> existing, CancellationToken ct,
        IReadOnlyList<PlanningImportDecision>? decisions = null, IReadOnlyList<Guid>? defaultReceptionIds = null)
    {
        var rowMap = rows.OfType<PlanningRow>().ToDictionary(r => r.RowNumber);
        var isReceptionScoped = db.CurrentReceptionId.HasValue;
        var baseChecks = PlanningImportChecks.Match(rows, existing, includeNameOnlyCandidates: false).Select(check =>
        {
            if (isReceptionScoped)
                return check;
            if (!check.Reasons.Contains("EXACT_DUPLICATE_IN_WEDDING") || !rowMap.TryGetValue(check.RowNumber, out var sourceRow))
                return check;
            var targetRecIds = ResolveAllocations(sourceRow, defaultReceptionIds)
                .Select(a => a.ReceptionId)
                .Where(id => id != Guid.Empty)
                .ToHashSet();
            if (targetRecIds.Count == 0) return check;
            var alreadyCoversAllTargets = check.Matches.Any(m =>
                m.GuestId.HasValue &&
                m.Differences.Count == 0 &&
                m.Guest?.ExistingReceptions is { Count: > 0 } recs &&
                targetRecIds.All(tid => recs.Any(r => r.ReceptionId == tid)));
            if (alreadyCoversAllTargets) return check;
            var adjusted = check.Reasons.Where(r => r != "EXACT_DUPLICATE_IN_WEDDING").ToHashSet();
            var hasSharedContact = adjusted.Contains("SHARED_PHONE") || adjusted.Contains("SHARED_EMAIL");
            var incomingName = PlanningImportMatching.NameKey(sourceRow.RecipientName);
            var hasSameName = incomingName.Length > 0 && check.Matches.Any(m =>
                m.GuestId.HasValue && PlanningImportMatching.NameKey(m.RecipientName) == incomingName);
            if (hasSharedContact && hasSameName)
                adjusted.Add("SAME_NAME_AND_CONTACT_CHANGED");
            else if (hasSameName)
                adjusted.Add("SAME_NAME_NO_CONTACT");
            return check with { Reasons = adjusted.Order().ToArray() };
        }).ToList();
        if (db.CurrentReceptionId.HasValue)
        {
            // All spreadsheet lines participate, even when their group has multiple contacts.
            var directory = existing.SelectMany(group => (group.MemberDetails ?? [])
                .Select(m => (Group: group, Member: m))).ToLookup(x => PlanningImportMatching.NameKey(x.Member.FullName));
            var seen = new Dictionary<(string Name, string Contact), int>();
            return baseChecks.Select(check =>
            {
                var row = rowMap[check.RowNumber];
                var matches = check.Matches.ToList();
                var reasons = check.Reasons.ToHashSet();
                foreach (var person in new[] { new PlanningImportMember(row.RowNumber, row.RecipientName!, row.Phone, row.Email) }.Concat(row.Members ?? []))
                {
                    var name = PlanningImportMatching.NameKey(person.FullName);
                    var phone = PlanningImportMatching.PhoneKey(person.Phone);
                    var email = PlanningImportMatching.EmailKey(person.Email);
                    if (name.Length == 0 || (phone.Length == 0 && email.Length == 0)) continue;
                    foreach (var (group, member) in directory[name])
                    {
                        if (!(phone.Length > 0 && phone == PlanningImportMatching.PhoneKey(member.Phone)) &&
                            !(email.Length > 0 && email == PlanningImportMatching.EmailKey(member.Email))) continue;
                        if (matches.Any(m => m.GuestId == group.Id)) continue;
                        matches.Add(new(group.Id, null, member.FullName, [], group, member.Id));
                        reasons.Add("MATCHES_EXISTING_MEMBER");
                    }
                    foreach (var key in new[] { phone, email }.Where(k => k.Length != 0))
                    {
                        if (seen.TryGetValue((name,key), out var prior) && prior != row.RowNumber &&
                            !matches.Any(m => m.SourceRowNumber == prior))
                        {
                            matches.Add(new(null, prior, person.FullName, []));
                            reasons.Add("MATCHES_MEMBER_IN_FILE");
                        }
                        seen.TryAdd((name,key), row.RowNumber);
                    }
                }
                return check with { Matches = matches, MatchCount = matches.Count,
                    Status = matches.Count > 0 ? "NEED_DECISION" : check.Status, Reasons = reasons.Order().ToArray() };
            }).ToList();
        }
        var roster = await (from person in db.Set<Guest>().AsNoTracking()
                            join party in db.Set<Party>().AsNoTracking() on person.PartyId equals party.Id
                            where person.WeddingId == weddingId && person.ArchivedAt == null && party.ArchivedAt == null
                            select new { Person = person, party.RecipientName }).ToListAsync(ct);
        var contacts = existing.Select(g => (g.Phone, g.Email, Id: g.Id)).ToList();
        var directRoster = roster.Select(x => (x.Person.Phone, x.Person.Email, Id: (Guid?)x.Person.Id));
        var imported = new List<(int Row, string Name, string? Phone, string? Email)>();
        var decisionMap = (decisions ?? []).Where(d => d.RowNumber > 0).GroupBy(d => d.RowNumber).ToDictionary(g => g.Key, g => g.First());
        return baseChecks.Select(check =>
        {
            if (!rowMap.TryGetValue(check.RowNumber, out var rawRow)) return check;
            var row = decisionMap.TryGetValue(check.RowNumber, out var dec) && dec.UpdateValues is { } edited
                ? edited with { RowNumber = rawRow.RowNumber, Members = edited.Members ?? rawRow.Members }
                : rawRow;
            var reasons = check.Reasons.ToHashSet();
            var matches = check.Matches.ToList();
            var contactConflicts = new List<PlanningImportContactConflict>();
            var matchingFileIdentity = false;
            var people = new[] { new PlanningImportMember(row.RowNumber, row.RecipientName!, row.Phone, row.Email) }.Concat(row.Members ?? []);
            foreach (var person in people)
            {
                var name = PlanningImportMatching.NameKey(person.FullName);
                var phone = PlanningImportMatching.PhoneKey(person.Phone);
                var email = PlanningImportMatching.EmailKey(person.Email);
                var phoneOwners = directRoster.Where(x => phone.Length > 0 && PlanningImportMatching.PhoneKey(x.Phone) == phone).Select(x => x.Id).ToHashSet();
                var emailOwners = directRoster.Where(x => email.Length > 0 && PlanningImportMatching.EmailKey(x.Email) == email).Select(x => x.Id).ToHashSet();
                if (phoneOwners.Count > 0 || phone.Length > 0 && imported.Any(x => x.Phone == phone)) reasons.Add("SHARED_PHONE");
                if (emailOwners.Count > 0 || email.Length > 0 && imported.Any(x => x.Email == email)) reasons.Add("SHARED_EMAIL");
                var samePartyContact = contacts.Any(x => phone.Length > 0 && email.Length > 0 && PlanningImportMatching.PhoneKey(x.Phone) == phone && PlanningImportMatching.EmailKey(x.Email) == email);
                if (phoneOwners.Count > 0 && emailOwners.Count > 0 && !phoneOwners.Overlaps(emailOwners) && !samePartyContact)
                {
                    reasons.Add("CONFLICTING_IMPORT_CONTACTS");
                    var phoneOwnerDetails = roster.Where(x => phoneOwners.Contains(x.Person.Id))
                        .Select(x => new PlanningImportContactOwner(x.Person.Id, x.Person.FullName, x.RecipientName))
                        .DistinctBy(x => x.GuestId).ToArray();
                    var emailOwnerDetails = roster.Where(x => emailOwners.Contains(x.Person.Id))
                        .Select(x => new PlanningImportContactOwner(x.Person.Id, x.Person.FullName, x.RecipientName))
                        .DistinctBy(x => x.GuestId).ToArray();
                    contactConflicts.Add(new(person.FullName, person.Phone, phoneOwnerDetails, person.Email, emailOwnerDetails));
                }
                foreach (var match in roster.Where(x => name.Length > 0 && PlanningImportMatching.NameKey(x.Person.FullName) == name))
                {
                    if (check.Matches.Any(m => m.GuestId == match.Person.PartyId)) continue;
                    var partyName = match.RecipientName;
                    reasons.Add("MATCHES_EXISTING_MEMBER");
                    if (!phoneOwners.Contains(match.Person.Id) && !emailOwners.Contains(match.Person.Id)) continue;
                    // A match on a member of a coded group cannot target the whole group.
                    var target = person.RowNumber == row.RowNumber && row.Members is not { Count: > 0 } ? (Guid?)match.Person.PartyId : null;
                    matches.Add(new(target, target.HasValue ? null : person.RowNumber, $"{match.Person.FullName} · nhóm {partyName}", [], MatchedMemberId: match.Person.Id));
                }
                var sameNameInFile = imported.Where(x => (x.Row != row.RowNumber || person.RowNumber != row.RowNumber)
                    && name.Length > 0 && x.Name == name).ToArray();
                if (sameNameInFile.Length > 0) reasons.Add("MATCHES_MEMBER_IN_FILE");
                matchingFileIdentity |= sameNameInFile.Any(x => (phone.Length > 0 && x.Phone == phone)
                    || (email.Length > 0 && x.Email == email));
                imported.Add((row.RowNumber, name, phone, email));
            }
            return check with
            {
                Status = matches.Count > 0 || matchingFileIdentity ? "NEED_DECISION" : reasons.Count > 0 ? "WARNING" : check.Status,
                Reasons = reasons.Order().ToArray(),
                Matches = matches.DistinctBy(match => (match.GuestId, match.SourceRowNumber, match.MatchedMemberId)).ToArray(),
                MatchCount = matches.Count,
                ContactConflicts = contactConflicts.Count > 0 ? contactConflicts.ToArray() : null
            };
        }).ToList();
    }

    private Dictionary<Guid, int> receptionDefaults = [];
    private async Task LoadReceptionDefaults(Guid weddingId, CancellationToken ct) => receptionDefaults = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().Where(r => r.WeddingId == weddingId).ToDictionaryAsync(r => r.Id, r => r.DefaultPartySlots, ct);
    private string DefaultsHash => string.Join(";", receptionDefaults.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"));
    private IReadOnlyList<PlanningImportReceptionAllocation> ResolveAllocations(PlanningRow row, IReadOnlyList<Guid>? defaultReceptionIds)
    {
        if (db.CurrentReceptionId is { } scopedId)
            return [new(scopedId, row.ExpectedPeople ?? Math.Max(receptionDefaults.GetValueOrDefault(scopedId, 1), 1 + (row.Members?.Count ?? 0)))];
        if (row.ReceptionAllocations is not null)
            return row.ReceptionAllocations;
        if (defaultReceptionIds is { Count: > 0 })
            return defaultReceptionIds.Distinct().Select(id => new PlanningImportReceptionAllocation(id, row.ExpectedPeople ?? Math.Max(receptionDefaults.GetValueOrDefault(id, 1), 1 + (row.Members?.Count ?? 0)))).ToArray();
        return db.ReceptionContext?.Enabled == true ? [] : [new(Guid.Empty, row.ExpectedPeople ?? 1)];
    }

    public async Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        if (db.ReceptionContext?.Enabled == true && !db.CurrentReceptionId.HasValue)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc đích để kiểm tra file nhập khách mời.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        if (db.CurrentReceptionId is { } checkReceptionId)
            await db.RequirePreparationAsync(weddingId, ct, checkReceptionId);
        await LoadReceptionDefaults(weddingId, ct);
        var guests = await ImportSnapshot(weddingId, ct, lockRows: false, groupScope);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        var receptionCapacities = await GuestCapacity.RemainingByReceptionAsync(db, weddingId, ct);
        if (db.CurrentReceptionId is { } scopedCapacityRecId)
            receptionCapacities = receptionCapacities.Where(kv => kv.Key == scopedCapacityRecId).ToDictionary();
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var groupScopeHash = ComputeGroupScopeHash(groupScope);
        var token = PreviewProtector.Protect(JsonSerializer.Serialize(new ImportPreviewStamp(weddingId,
            PlanningImportChecks.RowsHash(input),
            PlanningImportChecks.SnapshotHash(guests, remaining) + DefaultsHash + ":" + await GuestCapacity.Remaining(db, weddingId, ct),
            expires, db.CurrentReceptionId, groupScopeHash)));
        var isAPlusScoped = db.ReceptionContext?.Enabled == true && db.CurrentReceptionId.HasValue;
        var updates = isAPlusScoped ? new UpdatePlans([], [], []) : PlanUpdates(input, guests, db.CurrentReceptionId.HasValue);
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct, input.Decisions, input.DefaultReceptionIds);
        var reused = new List<ReusedAllocation>();
        if (!isAPlusScoped)
        {
            var sharedTargets = new HashSet<(Guid, Guid)>();
            var sharedPartyEdits = new Dictionary<Guid, (IReadOnlyList<string> Fields, PlanningRow Values)>();
            var sharedNewMembers = new Dictionary<Guid, List<Guest>>();
            foreach (var decision in input.Decisions?.Where(d => d.Action == "ALLOCATE_EXISTING") ?? [])
            {
                try
                {
                    reused.AddRange(await PlanReusedAllocations(weddingId, input with { Decisions = [decision] }, checks, ct,
                        sharedTargets, sharedPartyEdits, sharedNewMembers, input.Decisions));
                }
                catch (ApplicationProblemException error) { updates.Errors.Add(new(decision.RowNumber, "receptions", error.Code, error.Message)); }
            }
            CheckImportContacts(input, guests, updates, reused);
            CheckIdentityDecisions(input, checks, updates.Errors);
            updates.Checks.AddRange(reused.GroupBy(p => p.Row).Select(group => new PlanningImportUpdateCheck(group.Key, group.First().Party.Id,
                ["receptions"], group.All(p => p.Delta == 0 && p.NewMembers.Count == 0 && !p.HasEntityUpdates), group.Sum(p => p.Delta), [], group.Where(p => p.Existing is not null)
                    .Select(p => new ImportIssue(p.Row, "receptions", "IMPORT_ALREADY_INVITED", $"Nhóm đã có {p.Count} suất ở tiệc đích. Giữ nguyên lời mời hiện có.")).ToArray(),
                group.ToDictionary(p => p.ReceptionId, p => p.Delta))));
        }
        else
        {
            updates.Errors.AddRange(ValidateRowGroupScope(input, groupScope));
            foreach (var decision in input.Decisions ?? [])
            {
                if (decision is not null && decision.Action is not ("CREATE_SEPARATE" or "SKIP"))
                    updates.Errors.Add(new(decision.RowNumber, "action", "IMPORT_ACTION_NOT_SUPPORTED", "Nhập Excel theo tiệc chỉ hỗ trợ Tạo mới hoặc Bỏ qua."));
            }
        }
        var decisionByRow = input.Decisions?.Where(d => d is not null).ToDictionary(d => d.RowNumber) ?? [];
        var reusedByRow = reused.GroupBy(p => p.Row).ToDictionary(g => g.Key, g => g.Sum(p => Math.Max(0, p.Delta)));
        var updateByRow = updates.Plans.ToDictionary(u => u.Row, u => Math.Max(0, u.Plan.After.ExpectedPeople - u.Plan.Before.ExpectedPeople));
        var proposedPlaces = input.Rows!.Where(x => x is not null).Sum(row =>
        {
            var action = decisionByRow.TryGetValue(row!.RowNumber, out var dec) ? dec.Action : null;
            return action switch
            {
                "SKIP" => 0,
                "ALLOCATE_EXISTING" => reusedByRow.GetValueOrDefault(row.RowNumber),
                "UPDATE" => updateByRow.GetValueOrDefault(row.RowNumber),
                _ => ResolveAllocations(row, input.DefaultReceptionIds).Sum(a => a.MemberRowNumbers?.Count ??
                    (db.CurrentReceptionId.HasValue ? 1 + (row.Members?.Count ?? 0) : a.ExpectedPeople)),
            };
        });
        var result = new PlanningImportPreview(token, expires, checks, updates.Errors, remaining,
            proposedPlaces, updates.Checks, await GuestCapacity.Remaining(db, weddingId, ct), receptionCapacities);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<IReadOnlyList<PlanningImportRowCheck>> ValidateImportPreview(Guid weddingId, PlanningImport input, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        if (string.IsNullOrWhiteSpace(input.PreviewToken)) throw Rule("IMPORT_CHECK_REQUIRED", "Kiểm tra danh sách trước khi xác nhận import.");
        ImportPreviewStamp stamp;
        try { stamp = JsonSerializer.Deserialize<ImportPreviewStamp>(PreviewProtector.Unprotect(input.PreviewToken))!; }
        catch (Exception error) when (error is CryptographicException or JsonException or ArgumentException)
        { throw Conflict("PREVIEW_STALE"); }
        var groupScopeHash = ComputeGroupScopeHash(groupScope);
        if (stamp is null || stamp.WeddingId != weddingId || stamp.ReceptionId != db.CurrentReceptionId
            || (stamp.GroupScopeHash is not null && stamp.GroupScopeHash != groupScopeHash)
            || stamp.ExpiresAt <= DateTimeOffset.UtcNow || stamp.RowsHash != PlanningImportChecks.RowsHash(input))
            throw Conflict("PREVIEW_STALE");
        await LoadReceptionDefaults(weddingId, ct);
        var guests = await ImportSnapshot(weddingId, ct, lockRows: true, groupScope);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        if (stamp.SnapshotHash != PlanningImportChecks.SnapshotHash(guests, remaining) + DefaultsHash + ":" + await GuestCapacity.Remaining(db, weddingId, ct)) throw Conflict("PREVIEW_STALE");
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct, input.Decisions, input.DefaultReceptionIds);
        var rowNumbers = checks.Select(x => x.RowNumber).ToHashSet();
        var decisions = input.Decisions;
        var isAPlusScoped = db.ReceptionContext?.Enabled == true && db.CurrentReceptionId.HasValue;
        if (decisions is null || decisions.Any(x => x is null) || decisions.Count != input.Rows!.Count || decisions.Select(x => x.RowNumber).Distinct().Count() != decisions.Count ||
            decisions.Any(x => (isAPlusScoped ? x.Action is not ("SKIP" or "CREATE_SEPARATE") : x.Action is not ("SKIP" or "CREATE_SEPARATE" or "UPDATE" or "ALLOCATE_EXISTING")) || !rowNumbers.Contains(x.RowNumber)))
            throw Rule("IMPORT_DECISION_REQUIRED", isAPlusScoped ? "Chọn tạo mới hoặc bỏ qua cho từng dòng." : "Chọn tạo riêng, cập nhật hoặc bỏ qua cho từng dòng.");
        return checks;
    }
    public async Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, Guid key, CreatePlanningGuest input,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var manual = input.Invitations;
        if (manual is not null && (db.ReceptionContext?.Enabled != true || db.CurrentReceptionId.HasValue))
            throw Rule("GUEST_RECEPTION_SCOPE_REQUIRED", "Tạo nhóm cho nhiều tiệc chỉ khả dụng trong danh sách khách toàn đám cưới.");
        var targetIds = manual?.Receptions.Select(r => r.ReceptionId).ToArray()
            ?? (db.CurrentReceptionId is { } scopedId ? [scopedId] : []);
        if (db.ReceptionContext?.Enabled == true && targetIds.Length == 0)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc cần thêm khách mời.");
        foreach (var targetId in targetIds) await db.RequirePreparationAsync(weddingId, ct, targetId);
        var guests = db.Set<ReceptionInvitation>().AsNoTracking();
        if (manual is not null) guests = guests.IgnoreQueryFilters();
        if (manual is null && input.ExpectedPeople == 0)
        {
            await LoadReceptionDefaults(weddingId, ct);
            var minPeople = 1 + (input.Companions?.Count ?? 0);
            var defaultSlots = db.CurrentReceptionId is { } recId ? receptionDefaults.GetValueOrDefault(recId, 1) : 1;
            input = input with { ExpectedPeople = Math.Max(defaultSlots, minPeople) };
        }

        var prior = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || db.Entry(prior).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
                throw Conflict("IDEMPOTENCY_KEY_REUSED");
            var priorResult = ReadCreateResult(prior.ResultJson);
            var priorGuest = await SingleOrDefaultGuestAsync(weddingId, guests
                .Where(x => x.WeddingId == weddingId && x.Id == priorResult.GuestId && x.ArchivedAt == null), ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            return new(priorGuest with { PossibleDuplicate = priorResult.PossibleDuplicate }, true);
        }

        if (groupScope is not null && (groupScope.Count == 0 || !groupScope.Contains(input.Group) || input.MemberDetails?.Any(m => !groupScope.Contains(m.Group ?? GuestGroupKind.OTHER)) == true))
            throw Missing("GROUP_NOT_FOUND");
        if (manual is not null)
        {
            var targets = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && targetIds.Contains(r.Id)
                    && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
                .Select(r => r.EndsAt).ToListAsync(ct);
            if (targets.Count != targetIds.Length) throw Missing("RECEPTION_NOT_FOUND");
            if (targets.Any(end => end <= DateTimeOffset.UtcNow))
                throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc; không thể thêm khách vào tiệc này.");
        }
        Party? reusableParty = null;
        var isRestrictedActor = groupScope is not null || db.ReceptionContext?.IsRestrictedCoHost == true;
        if (db.ReceptionContext?.Enabled != true && targetIds.Length > 0)
        {
            var contactKeys = ContactKeys(input.Phone, input.Email).ToHashSet();
            if (contactKeys.Count > 0)
            {
                var activeParties = await db.Set<Party>().Include(x => x.Members).AsNoTracking()
                    .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null)
                    .ToListAsync(ct);
                var matchedParties = activeParties
                    .Where(x => x.Members.Any(m => m.ArchivedAt == null && ContactKeys(m.Phone, m.Email).Any(contactKeys.Contains)))
                    .ToArray();
                var incomingNameKey = PlanningImportMatching.NameKey(input.RecipientName);
                var sameNameParties = matchedParties
                    .Where(x => PlanningImportMatching.NameKey(x.RecipientName) == incomingNameKey)
                    .ToArray();
                if (sameNameParties.Length == 1)
                {
                    var candidate = sameNameParties[0];
                    if (groupScope is not null && !await AllMembersInScope(candidate.Id, groupScope.ToArray(), ct))
                        throw Rule("GUEST_CONTACT_IN_USE", "SĐT/Email đã được dùng cho một nhóm khách ngoài phạm vi nhóm được phân quyền.");
                    var alreadyInTarget = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                        .AnyAsync(g => g.WeddingId == weddingId && g.PartyId == candidate.Id && g.ArchivedAt == null
                            && targetIds.Contains(EF.Property<Guid?>(g, "ReceptionId")!.Value), ct);
                    if (alreadyInTarget)
                        throw Rule("GUEST_CONTACT_IN_USE", "Khách mời với SĐT/Email này đã có trong danh sách của tiệc đang chọn.");
                    if (db.CurrentReceptionId is { } receptionId)
                    {
                        var targetRec = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                            .SingleOrDefaultAsync(r => r.Id == receptionId && r.WeddingId == weddingId
                                && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)
                            ?? throw Missing("RECEPTION_NOT_FOUND");
                        if (targetRec.EndsAt <= DateTimeOffset.UtcNow)
                            throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc; không thể thêm khách vào tiệc này.");
                    }
                    reusableParty = await db.Set<Party>().SingleAsync(p => p.Id == candidate.Id, ct);
                }
                else if (matchedParties.Length == 1)
                {
                    var candidate = matchedParties[0];
                    var alreadyInTarget = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                        .AnyAsync(g => g.WeddingId == weddingId && g.PartyId == candidate.Id && g.ArchivedAt == null
                            && targetIds.Contains(EF.Property<Guid?>(g, "ReceptionId")!.Value), ct);
                    if (alreadyInTarget)
                        throw Rule("GUEST_CONTACT_IN_USE", "Khách mời với SĐT/Email này đã có trong danh sách của tiệc đang chọn.");
                    if (!isRestrictedActor)
                        throw Rule("GUEST_CONTACT_IN_USE", $"SĐT/Email này đang thuộc nhóm \"{candidate.RecipientName}\" ở tiệc khác. Hãy mở nhóm đó để cấp thêm suất hoặc dùng thông tin liên hệ khác.");
                    throw Rule("GUEST_CONTACT_IN_USE", "SĐT/Email đã được dùng cho một nhóm khách khác trong đám cưới.");
                }
            }
        }
        if (reusableParty is null)
        {
            if (db.ReceptionContext?.Enabled == true || db.CurrentReceptionId.HasValue)
            {
                foreach (var targetReceptionId in targetIds)
                {
                    foreach (var contact in input.MemberDetails ?? [])
                        await EnsureLocalDuplicateConfirmedAsync(weddingId, targetReceptionId, contact.FullName,
                            contact.Phone, contact.Email, null, input.ConfirmDuplicate, groupScope, ct);
                    await EnsureLocalDuplicateConfirmedAsync(
                        weddingId,
                        targetReceptionId,
                        input.RecipientName,
                        input.Phone,
                        input.Email,
                        null,
                        input.ConfirmDuplicate,
                        groupScope,
                        ct);
                }
            }
            else
            {
                await RequireUniqueContacts(weddingId, input.Phone, input.Email, null, ct);
            }
        }
        var requested = db.CurrentReceptionId.HasValue ? 1 + (input.Companions?.Count ?? 0) : input.ExpectedPeople;
        if (manual is null)
            await GuestCapacity.Require(db, weddingId, requested, ct, distinguishWeddingCapacity: true);
        else
        {
            var allocations = manual.Receptions.ToDictionary(r => r.ReceptionId, r => db.ReceptionContext?.Enabled == true ? 1 + r.CompanionIndexes.Count() : r.Places);
            await GuestCapacity.RequireForReceptionsAsync(db, weddingId, allocations, ct, distinguishWeddingCapacity: true);
            requested = allocations.Values.Sum();
            if (reusableParty is not null && manual.Companions.Count > 0)
            {
                var count = await db.Set<Guest>().CountAsync(g => g.WeddingId == weddingId
                    && g.PartyId == reusableParty.Id && g.ArchivedAt == null, ct);
                if (count + manual.Companions.Count > WeddingRsvpSettings.MaxPartySize)
                    throw Rule("PARTY_MEMBER_LIMIT_REACHED", $"Một nhóm khách tối đa {WeddingRsvpSettings.MaxPartySize} thành viên.");
            }
        }
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, requested, ct);

        var possibleDuplicate = reusableParty is null && await HasPossibleDuplicateAsync(weddingId, input.RecipientName, input.Phone,
            input.Email, null, groupScope, ct);
        var batch = new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        if (reusableParty is not null)
        {
            if (!isRestrictedActor)
            {
                var reuseMembers = await db.Set<Guest>().Where(m => m.WeddingId == weddingId && m.PartyId == reusableParty.Id && m.ArchivedAt == null).ToListAsync(ct);
                var contactFilled = false;
                string? filledPhoneVal = null;
                string? filledEmailVal = null;
                if (PartyContacts.FirstPhone(reuseMembers) is null && Optional(input.Phone) is { } filledPhone) { filledPhoneVal = filledPhone; contactFilled = true; }
                if (PartyContacts.FirstEmail(reuseMembers) is null && Optional(input.Email) is { } filledEmail) { filledEmailVal = filledEmail; contactFilled = true; }
                reusableParty.Honorific ??= Optional(input.Honorific);
                reusableParty.Note ??= Optional(input.Note);
                reusableParty.InvitationToken ??= InvitationToken.Generate();
                reusableParty.Version++;
                reusableParty.UpdatedAt = DateTimeOffset.UtcNow;
                if (contactFilled) await UpdateSoloMemberAsync(reusableParty, filledPhoneVal, filledEmailVal, filledPhoneVal is not null, filledEmailVal is not null, ct);
            }
            else if (reusableParty.InvitationToken is null)
            {
                reusableParty.InvitationToken = InvitationToken.Generate();
                reusableParty.Version++;
                reusableParty.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        var scoped = db.CurrentReceptionId.HasValue;
        var created = manual is null
            ? [AddGuest(weddingId, scoped ? input with { ExpectedPeople = requested } : input, reusableParty?.Id)]
            : AddManualInvitations(weddingId, input, manual, reusableParty?.Id);
        if (scoped && manual is null)
            created[0].AdditionalGuestAllowance = Math.Max(0, input.ExpectedPeople - requested);
        foreach (var invitation in created)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", invitation.Id, "GUEST_CREATED", actorId,
                metadata: JsonSerializer.Serialize(new { invitation.ExpectedPeople, invitation.Party!.Side, invitation.Party.Group })));
        var guest = created[0];
        await db.SaveChangesAsync(ct);
        var result = await SingleGuestAsync(weddingId, guests.Where(x => x.WeddingId == weddingId && x.Id == guest.Id), ct);
        batch.ResultJson = JsonSerializer.Serialize(new { guestId = guest.Id, possibleDuplicate });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(result with { PossibleDuplicate = possibleDuplicate });
    }

    private List<ReceptionInvitation> AddManualInvitations(Guid weddingId, CreatePlanningGuest input, ManualGuestInvitations manual, Guid? partyId)
    {
        var invitations = new List<ReceptionInvitation>();
        foreach (var allocation in manual.Receptions)
        {
            var named = db.ReceptionContext?.Enabled == true ? 1 + allocation.CompanionIndexes.Count() : allocation.Places;
            var invitation = AddGuest(weddingId, input with { ExpectedPeople = named }, partyId);
            invitation.AdditionalGuestAllowance = Math.Max(0, allocation.Places - named);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = allocation.ReceptionId;
            partyId = invitation.PartyId;
            invitations.Add(invitation);
        }
        var companions = manual.Companions.Select((name, index) => new Guest
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = invitations[0].PartyId, FullName = PlanningText.Clean(name),
            Side = input.MemberDetails?[index].Side ?? "UNSPECIFIED", Group = input.MemberDetails?[index].Group ?? input.Group,
            Honorific = Optional(input.MemberDetails?[index].Honorific), Email = Optional(input.MemberDetails?[index].Email),
            Phone = Optional(input.MemberDetails?[index].Phone), Note = Optional(input.MemberDetails?[index].Note)
        }).ToArray();
        db.AddRange(companions);
        for (var i = 0; i < invitations.Count; i++)
        {
            var assigned = manual.Receptions[i].CompanionIndexes.Select(index => companions[index]);
            AssignNamedMembers(invitations[i], invitations[i].Members.Concat(assigned).ToArray());
        }
        return invitations;
    }

    public async Task<ArchivePlanningGuestResult> ArchiveAsync(Guid weddingId, Guid guestId, int expectedVersion,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        if (db.CurrentReceptionId.HasValue && db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        if (db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue is { } archiveRecId &&
            await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking().AnyAsync(r =>
                r.Id == archiveRecId && r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.FINALIZED, ct))
            throw Rule("RECEPTION_FINALIZED", "Tiệc đã kết thúc; không thể lưu trữ khách thuộc tiệc này.");
        if (await GuestLifecyclePersistence.Published(db, weddingId, guest.PartyId, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !await AllMembersInScope(guest.PartyId, scopeIds, ct)) throw Missing("GUEST_NOT_FOUND");
        if (guest.ArchivedAt is { } archivedAt)
            return new(guest.Id, guest.Version, archivedAt);
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (await db.Set<GuestCheckIn>().AnyAsync(x => x.GuestId == guestId, ct))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "GUEST_ALREADY_CHECKED_IN",
                "Không thể lưu trữ khách đã check-in. Hãy xử lý check-in trước.");

        guest.ArchivedAt = DateTimeOffset.UtcNow;
        guest.InvitationToken = null;
        guest.Version++;
        var placeIds = guest.Members.Select(p => p.Id).ToArray();
        var assignments = placeIds.Length == 0 ? [] : await db.Set<SeatAssignment>().Where(x => placeIds.Contains(x.PlaceId)).ToListAsync(ct);
        if (assignments.Count > 0)
        {
            db.RemoveRange(assignments);
            var plan = await db.Set<SeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
            if (plan is not null) plan.Version++;
        }
        var hasOtherActiveInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .AnyAsync(x => x.WeddingId == weddingId && x.PartyId == guest.PartyId && x.Id != guestId && x.ArchivedAt == null, ct);
        var queuedInvitations = await db.InvitationSendJobs.IgnoreQueryFilters()
            .Where(x => (x.ReceptionInvitationId == guestId || (!hasOtherActiveInvitations && x.PartyId == guest.PartyId)) &&
                (x.Status == "PENDING" || x.Status == "SENDING"))
            .ToListAsync(ct);
        foreach (var job in queuedInvitations)
        {
            job.Status = "FAILED";
            job.LastErrorCode = "GUEST_ARCHIVED";
            job.LeaseId = null;
            job.LeaseUntil = null;
        }
        var reminders = await db.Set<RsvpReminder>().IgnoreQueryFilters().Where(x => x.GuestId == guestId &&
            (x.Status == RsvpReminder.Pending || x.Status == RsvpReminder.Sending)).ToListAsync(ct);
        foreach (var reminder in reminders) reminder.Cancel("GUEST_ARCHIVED");
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guestId, "GUEST_ARCHIVED", actorId,
            metadata: JsonSerializer.Serialize(new { previousVersion = expectedVersion, version = guest.Version })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(guest.Id, guest.Version, guest.ArchivedAt.Value);
    }

    public async Task<RevokeGuestInvitationTokenResultDto> RevokeInvitationTokenAsync(Guid weddingId, Guid guestId, int expectedVersion,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        var guestReceptionId = db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue;
        if (db.CurrentReceptionId.HasValue && guestReceptionId != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        if (guestReceptionId is { } recId)
        {
            var rec = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == recId && r.WeddingId == weddingId, ct)
                ?? throw Missing("RECEPTION_NOT_FOUND");
            if (rec.Status != InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
                throw Rule("RECEPTION_CLOSED", "Buổi tiệc đã kết thúc hoặc đang xóa; không thể cấp lại link thiệp.");
        }
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var wg = guest.Party!;
        if (wg.ArchivedAt is not null)
            throw Missing("GUEST_NOT_FOUND");
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !await AllMembersInScope(wg.Id, scopeIds, ct))
            throw Missing("GUEST_NOT_FOUND");
        if (guest.Version != expectedVersion)
            throw Conflict("GUEST_VERSION_CONFLICT");

        var sourceReceptionId = guestReceptionId ?? wg.ReceptionId
            ?? throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc cụ thể để thu hồi và cấp lại link thiệp.");
        var now = DateTimeOffset.UtcNow;
        string? previousDigest = null;
        if (!string.IsNullOrWhiteSpace(guest.InvitationToken))
        {
            previousDigest = PublicTokenPersistence.Digest(guest.InvitationToken);
            if (!await db.Set<InviteMe.Domain.Weddings.RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == previousDigest, ct))
            {
                db.Add(new InviteMe.Domain.Weddings.RevokedInvitationToken
                {
                    TokenDigest = previousDigest,
                    SourceReceptionId = sourceReceptionId,
                    RevokedAt = now
                });
            }
        }

        string newToken;
        string newDigest;
        for (var attempt = 0; ; attempt++)
        {
            newToken = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
            newDigest = PublicTokenPersistence.Digest(newToken);
            if (newDigest != previousDigest && !await db.Set<InviteMe.Domain.Weddings.RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == newDigest, ct))
                break;
            if (attempt >= 5)
                throw Rule("INVITATION_TOKEN_UNAVAILABLE", "Không thể sinh đường dẫn thiệp mới. Vui lòng thử lại.");
        }

        var hadPrintedCard = guest.PrintedExportedAt != null || guest.HandDeliveredAt != null;
        guest.InvitationToken = newToken;
        if (guest.PrintedExportedAt != null)
        {
            guest.PrintedExportedAt = null;
            guest.PrintedExportedBy = null;
        }
        guest.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guestId, "GUEST_INVITATION_TOKEN_REVOKED", actorId,
            metadata: JsonSerializer.Serialize(new
            {
                receptionId = guestReceptionId,
                previousVersion = expectedVersion,
                version = guest.Version,
                previousTokenDigest = previousDigest,
                newTokenDigest = newDigest,
                hadPrintedCard
            })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(guest.Id, guest.Version, $"/invite/{newToken}", now, hadPrintedCard);
    }

    public async Task<PlanningGuestDto> UpdateAsync(Guid weddingId, Guid guestId, UpdatePlanningGuest input, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        if (db.CurrentReceptionId.HasValue && db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var wg = guest.Party!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !await AllMembersInScope(wg.Id, scopeIds, ct)) throw Missing("GUEST_NOT_FOUND");
        if (receptionScope is not null)
        {
            var otherReceptions = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.PartyId == wg.Id && x.Id != guest.Id && x.ArchivedAt == null)
                .Select(x => EF.Property<Guid?>(x, "ReceptionId"))
                .ToListAsync(ct);
            if (otherReceptions.Any(rid => rid is null || !receptionScope.Contains(rid.Value)))
                throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED",
                    "Nhóm khách tham gia tiệc khác ngoài phạm vi được cấp quyền, không thể sửa thông tin gốc dùng chung.");
        }
        if (guest.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (scopeIds is not null && input.Group != wg.Group && !scopeIds.Contains(input.Group))
            throw Missing("GUEST_NOT_FOUND");
        if (wg.Side != input.Side && await (from seat in db.Set<SeatAssignment>().IgnoreQueryFilters()
            join slot in db.Set<Guest>() on seat.PersonGuestId equals (Guid?)slot.Id
            where slot.PartyId == wg.Id && slot.WeddingId == weddingId select seat).AnyAsync(ct))
            throw Rule("SEATED_SIDE_LOCKED", "Nhóm đã được xếp bàn. Hãy kiểm tra và gỡ các chỗ đã xếp trước khi đổi phía khách mời.");
        var existingMembers = await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId && p.PartyId == wg.Id && p.ArchivedAt == null).ToListAsync(ct);
        var changedName = PlanningImportMatching.NameKey(input.RecipientName) != PlanningImportMatching.NameKey(wg.RecipientName);
        var changedPhone = PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(PartyContacts.UniquePhone(existingMembers));
        var changedEmail = PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(PartyContacts.UniqueEmail(existingMembers));
        var changedGroup = input.Group != wg.Group;
        var guestRecId = db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue ?? wg.ReceptionId ?? db.CurrentReceptionId;
        if (db.ReceptionContext?.Enabled == true || guestRecId.HasValue)
        {
            if (changedName || changedPhone || changedEmail || changedGroup)
            {
                await EnsureLocalDuplicateConfirmedAsync(
                    weddingId,
                    guestRecId,
                    input.RecipientName,
                    input.Phone,
                    input.Email,
                    wg.Id,
                    input.ConfirmDuplicate,
                    groupScope,
                    ct);
            }
        }
        else
        {
            await RequireUniqueContacts(weddingId, changedPhone ? input.Phone : null, changedEmail ? input.Email : null, wg.Id, ct);
        }
        var cleanedName = PlanningText.Clean(input.RecipientName);
        var honorific = Optional(input.Honorific);
        if (wg.RecipientName != cleanedName || wg.Honorific != honorific)
            await GuestLifecyclePersistence.RequirePartyNameEdit(db, weddingId, wg.Id, ct);
        wg.RecipientName = cleanedName;
        wg.Honorific = honorific;
        wg.Side = input.Side;
        wg.Group = input.Group;
        wg.Note = Optional(input.Note);
        wg.UpdatedAt = DateTimeOffset.UtcNow;
        wg.Version++;
        guest.Version++;
        await UpdateSoloMemberAsync(wg, Optional(input.Phone), Optional(input.Email), setPhone: true, setEmail: true, ct);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guestId, "GUEST_UPDATED", actorId, metadata:
            JsonSerializer.Serialize(new { previousVersion = input.ExpectedVersion, version = guest.Version, fields = new[] { "recipientName", "honorific", "side", "group", "phone", "email", "note" } })));
        await db.SaveChangesAsync(ct);
        var result = await SingleGuestAsync(weddingId, db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId), ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null, bool confirmDuplicate = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        var guestReceptionId = db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue;
        if (db.CurrentReceptionId.HasValue && guestReceptionId != db.CurrentReceptionId)
            throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var wg = guest.Party!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !await AllMembersInScope(wg.Id, scopeIds, ct)) throw Missing("GUEST_NOT_FOUND");

        if (guest.ArchivedAt is null)
        {
            if (guest.Version != expectedVersion + 1) throw Conflict("GUEST_NOT_ARCHIVED");
            var replay = await SingleGuestAsync(weddingId, db.Set<ReceptionInvitation>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId), ct);
            return replay;
        }
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (wg.ArchivedAt is not null)
            throw Conflict("GUEST_PARTY_ARCHIVED");
        if (guestReceptionId is { } targetRecId)
        {
            await db.RequirePreparationAsync(weddingId, ct, targetRecId);
            var rec = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == targetRecId && r.WeddingId == weddingId
                    && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)
                ?? throw Missing("RECEPTION_NOT_FOUND");
            if (rec.EndsAt <= DateTimeOffset.UtcNow)
                throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc; không thể khôi phục khách vào tiệc này.");
        }
        if (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(x =>
            x.WeddingId == weddingId && x.PartyId == wg.Id && x.Id != guest.Id && x.ArchivedAt == null
            && EF.Property<Guid?>(x, "ReceptionId") == guestReceptionId, ct))
            throw Conflict("GUEST_ALREADY_IN_RECEPTION");

        var wgMembers = await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId && p.PartyId == wg.Id && p.ArchivedAt == null).ToListAsync(ct);
        var restorePhone = PartyContacts.FirstPhone(wgMembers);
        var restoreEmail = PartyContacts.FirstEmail(wgMembers);
        if (db.ReceptionContext?.Enabled == true || guestReceptionId.HasValue)
        {
            await EnsureLocalDuplicateConfirmedAsync(
                weddingId,
                guestReceptionId,
                wg.RecipientName,
                restorePhone,
                restoreEmail,
                wg.Id,
                confirmDuplicate,
                groupScope,
                ct);
        }
        else
        {
            await RequireUniqueContacts(weddingId, restorePhone, restoreEmail, wg.Id, ct);
        }
        var named = await db.Set<Guest>().Where(p => p.PartyId == wg.Id && p.ArchivedAt == null &&
            (p.ReceptionInvitationId == guest.Id || p.ReceptionInvitationId == null)).OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).ToListAsync(ct);
        if (named.Count == 0) throw Rule("PARTICIPANT_NOT_FOUND", "Nhóm không còn khách có tên để khôi phục.");
        await GuestCapacity.Require(db, weddingId, named.Count, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, named.Count, ct);
        AssignNamedMembers(guest, named);
        guest.ArchivedAt = null;
        // Archival revokes the old public link. Restoring creates a fresh token; callers must share the returned link.
        guest.InvitationToken = InvitationToken.Generate();
        guest.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guestId, "GUEST_RESTORED", actorId,
            metadata: JsonSerializer.Serialize(new { previousVersion = expectedVersion, version = guest.Version })));
        await db.SaveChangesAsync(ct);
        var result = await SingleGuestAsync(weddingId, db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId), ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct) =>
        ImportAsync(weddingId, key, input, actorId, ct, null);

    public async Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope)
    {
        if (db.ReceptionContext?.Enabled == true && !db.CurrentReceptionId.HasValue)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc đích để nhập danh sách khách mời.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{db.CurrentReceptionId}:{ComputeGroupScopeHash(groupScope)}:{JsonSerializer.Serialize(input)}")));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var prior = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || db.Entry(prior).Property<Guid?>("ReceptionId").CurrentValue != db.CurrentReceptionId)
                throw Conflict("IDEMPOTENCY_KEY_REUSED");
            return new(JsonSerializer.Deserialize<PlanningImportResult>(prior.ResultJson)!, [], true);
        }
        await db.RequirePreparationAsync(weddingId, ct);
        var groupIssues = ValidateRowGroupScope(input, groupScope);
        if (groupIssues.Count > 0) return new(null, groupIssues);
        var checks = (await ValidateImportPreview(weddingId, input, ct, groupScope)).ToDictionary(x => x.RowNumber);
        var decisions = input.Decisions!.ToDictionary(x => x.RowNumber, x => x.Action);
        var selected = input.Rows!.OfType<PlanningRow>().Where(x => decisions[x.RowNumber] == "CREATE_SEPARATE").ToArray();
        var isAPlusScoped = db.ReceptionContext?.Enabled == true && db.CurrentReceptionId.HasValue;
        var reused = new List<ReusedAllocation>();
        UpdatePlans updates;
        if (!isAPlusScoped)
        {
            try { reused = await PlanReusedAllocations(weddingId, input, checks.Values.ToArray(), ct); }
            catch (ApplicationProblemException error)
            {
                var errRow = input.Decisions!.FirstOrDefault(d => d.Action == "ALLOCATE_EXISTING")?.RowNumber ?? 0;
                return new(null, [new(errRow, "receptions", error.Code, error.Message)]);
            }
            await LoadReceptionDefaults(weddingId, ct);
            var guests = await ImportSnapshot(weddingId, ct, lockRows: false, groupScope);
            updates = PlanUpdates(input, guests, db.CurrentReceptionId.HasValue);
            CheckImportContacts(input, guests, updates, reused);
            CheckIdentityDecisions(input, checks.Values, updates.Errors);
            if (updates.Errors.Count > 0) return new(null, updates.Errors);
        }
        else
        {
            await LoadReceptionDefaults(weddingId, ct);
            updates = new UpdatePlans([], [], []);
        }

        var rowAllocations = selected.ToDictionary(r => r!.RowNumber, r => ResolveAllocations(r!, input.DefaultReceptionIds));
        if (!db.CurrentReceptionId.HasValue)
        {
            var requestedReceptionIds = rowAllocations.Values.SelectMany(a => a).Select(a => a.ReceptionId).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (requestedReceptionIds.Length > 0)
            {
                var activeCount = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                    .CountAsync(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE && requestedReceptionIds.Contains(r.Id), ct);
                if (activeCount != requestedReceptionIds.Length)
                    throw Missing("RECEPTION_NOT_FOUND");
            }

        }
        int ImportedNamedPlaces(PlanningImportReceptionAllocation allocation, PlanningRow row) =>
            db.ReceptionContext?.Enabled == true ? allocation.MemberRowNumbers?.Count ?? (1 + (row.Members?.Count ?? 0)) : allocation.ExpectedPeople;
        var namedAllocations = selected.SelectMany(row => rowAllocations[row.RowNumber]
            .Select(allocation => (allocation.ReceptionId, Count: ImportedNamedPlaces(allocation, row)))).ToArray();
        var totalCreatedPlaces = namedAllocations.Sum(a => a.Count);
        var delta = totalCreatedPlaces + updates.Plans.Sum(x => x.Plan.After.ExpectedPeople - x.Plan.Before.ExpectedPeople) + reused.Sum(p => p.Delta);
        var reusedDeltas = reused.Select(p => (p.ReceptionId, p.Delta))
            .Concat(namedAllocations.Select(a => (a.ReceptionId, Delta: a.Count)))
            .GroupBy(p => p.ReceptionId).ToDictionary(g => g.Key, g => g.Sum(p => p.Delta));
        var updateReceptionById = new Dictionary<Guid, Guid?>();
        foreach (var update in updates.Plans)
        {
            if (update.Plan.Before.IsUnallocatedParty) continue;
            var recId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == update.Plan.Before.Id)
                .Select(g => EF.Property<Guid?>(g, "ReceptionId")).SingleAsync(ct);
            updateReceptionById[update.Plan.Before.Id!.Value] = recId;
            var bucket = recId ?? Guid.Empty;
            reusedDeltas[bucket] = reusedDeltas.GetValueOrDefault(bucket) + update.Plan.After.ExpectedPeople - update.Plan.Before.ExpectedPeople;
        }
        foreach (var targetId in reusedDeltas.Keys.Where(id => id != Guid.Empty))
            await db.RequirePreparationAsync(weddingId, ct, targetId);
        if (reusedDeltas.Remove(Guid.Empty, out var legacyReuseDelta)) await GuestCapacity.Require(db, weddingId, legacyReuseDelta, ct);
        await GuestCapacity.RequireForReceptionsAsync(db, weddingId, reusedDeltas, ct, distinguishWeddingCapacity: true);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, Math.Max(0, delta), ct);
        var batch = new IdempotencyReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        var items = new List<PlanningImportedRow>();
        var warnings = new List<ImportIssue>();
        foreach (var row in selected)
        {
            var r = row!;
            var allocations = rowAllocations[r.RowNumber];
            var wg = new Party
            {
                Id = Guid.NewGuid(), WeddingId = weddingId,
                ReceptionId = db.CurrentReceptionId ?? (allocations.Count == 1 && allocations[0].ReceptionId != Guid.Empty ? allocations[0].ReceptionId : null),
                RecipientName = PlanningText.Clean(r.RecipientName), Honorific = Optional(r.Honorific),
                Side = string.IsNullOrEmpty(r.Side) ? "UNSPECIFIED" : r.Side,
                Group = r.Group ?? GuestGroupKind.OTHER,
                Note = Optional(r.Note),
                InvitationToken = db.ReceptionContext?.Enabled == true ? null : InvitationToken.Generate()
            };
            db.Add(wg);
            var people = CreateImportRoster(weddingId, wg, r);
            if (allocations.Count == 0)
            {
                items.Add(new(r.RowNumber, wg.Id, 0));
            }
            else
            {
                foreach (var alloc in allocations)
                {
                    var invited = (alloc.MemberRowNumbers ?? people.Keys.ToArray()).Select(n => people[n]).ToArray();
                    var named = db.ReceptionContext?.Enabled == true ? invited.Length : alloc.ExpectedPeople;
                    var guest = AddGuest(weddingId, new CreatePlanningGuest(r.RecipientName!, r.Honorific,
                        named, wg.Side, wg.Group, r.Phone, r.Note, r.Email), wg.Id);
                    guest.AdditionalGuestAllowance = Math.Max(0, alloc.ExpectedPeople - named);
                    if (!db.CurrentReceptionId.HasValue)
                        db.Entry(guest).Property("ReceptionId").CurrentValue = alloc.ReceptionId == Guid.Empty ? null : alloc.ReceptionId;
                    AssignNamedMembers(guest, invited);
                    items.Add(new(r.RowNumber, guest.Id, guest.ExpectedPeople));
                }
            }
            foreach (var reason in checks[r.RowNumber].Reasons)
                warnings.Add(new(r.RowNumber, "recipientName", reason, "Đã tạo lời mời riêng theo lựa chọn của bạn."));
        }
        var skipped = input.Rows!.Where(x => decisions[x!.RowNumber] == "SKIP").Select(x => new PlanningSkippedRow(x!.RowNumber)).ToArray();
        var updated = new List<PlanningImportedRow>(); var unchanged = new List<PlanningImportedRow>();
        var tasks = new List<PlanningImportTaskDto>();
        var appliedPartyRows = new HashSet<int>();
        var appliedPartyUpdates = new HashSet<Guid>();
        foreach (var allocation in reused)
        {
            var item = await ApplyReusedAllocationAsync(weddingId, allocation, appliedPartyRows, appliedPartyUpdates, ct);
            if (item.Action == "NO_CHANGE") unchanged.Add(item);
            else updated.Add(item);
        }
        foreach (var update in updates.Plans)
        {
            var plan = update.Plan;
            var item = new PlanningImportedRow(update.Row, plan.Before.Id!.Value, plan.After.ExpectedPeople, plan.Fields.Length == 0 ? "NO_CHANGE" : "UPDATE");
            if (plan.Fields.Length == 0) { unchanged.Add(item); continue; }
            await ApplyImportUpdate(weddingId, plan, actorId, ct);
            updated.Add(item);
            var taskReceptionId = plan.Before.IsUnallocatedParty ? null : updateReceptionById.GetValueOrDefault(item.GuestId);
            foreach (var warning in plan.Warnings.GroupBy(x => x.Code).Select(x => x.First()))
            {
                var task = new GuestImportTask
                {
                    Id = Guid.NewGuid(), WeddingId = weddingId,
                    ReceptionInvitationId = plan.Before.IsUnallocatedParty ? null : item.GuestId,
                    PartyId = plan.Before.IsUnallocatedParty ? item.GuestId : plan.Before.PartyId,
                    ImportId = batch.Id, Kind = warning.Code, Reason = warning.Message
                };
                db.Add(task);
                if (!db.CurrentReceptionId.HasValue)
                    db.Entry(task).Property("ReceptionId").CurrentValue = taskReceptionId;
                tasks.Add(TaskDto(task, plan.After.RecipientName, db.CurrentReceptionId ?? taskReceptionId));
                warnings.Add(warning);
            }
        }
        var result = new PlanningImportResult(batch.Id, selected.Length, items.Sum(x => x.ExpectedPeople), items, warnings, skipped.Length, skipped,
            updated.DistinctBy(x => x.RowNumber).Count(), unchanged.Where(x => updated.All(u => u.RowNumber != x.RowNumber)).DistinctBy(x => x.RowNumber).Count(), updated, unchanged, tasks);
        batch.ResultJson = JsonSerializer.Serialize(result);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "idempotency_receipts", batch.Id, "GUESTS_IMPORTED", actorId,
            metadata: JsonSerializer.Serialize(new { guestCount = items.Count, expectedPeople = result.CreatedPlaceCount,
                warningCount = warnings.Count, skippedCount = skipped.Length,
                rows = input.Decisions!.Select(x => new { x.RowNumber, x.Action }) })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(result, []);
    }

    private static void CheckIdentityDecisions(PlanningImport input, IEnumerable<PlanningImportRowCheck> checks, List<ImportIssue> errors)
    {
        var checkByRow = checks.ToDictionary(x => x.RowNumber);
        var rowByNumber = (input.Rows ?? []).Where(r => r is not null).ToDictionary(r => r!.RowNumber, r => r!);
        foreach (var check in checks.Where(x => x.Reasons.Contains("CONFLICTING_IMPORT_CONTACTS")))
            if (input.Decisions?.Any(d => d.RowNumber == check.RowNumber && d.Action != "SKIP") == true)
                errors.Add(new(check.RowNumber, "phone", "CONFLICTING_IMPORT_CONTACTS", FormatContactConflictError(check)));

        foreach (var decision in (input.Decisions ?? []).Where(d => d.Action == "CREATE_SEPARATE"))
        {
            if (!checkByRow.TryGetValue(decision.RowNumber, out var check) || !rowByNumber.TryGetValue(decision.RowNumber, out var row))
                continue;
            var incomingName = PlanningImportMatching.NameKey(row.RecipientName);
            var incomingPhone = PlanningImportMatching.PhoneKey(row.Phone);
            var incomingEmail = PlanningImportMatching.EmailKey(row.Email);
            foreach (var match in check.Matches)
            {
                if (match.Guest is not { } existing) continue;
                var sameName = incomingName.Length > 0 && PlanningImportMatching.NameKey(existing.RecipientName) == incomingName;
                var samePhone = incomingPhone.Length > 0 && PlanningImportMatching.PhoneKey(existing.Phone) == incomingPhone;
                var sameEmail = incomingEmail.Length > 0 && PlanningImportMatching.EmailKey(existing.Email) == incomingEmail;
                if (!sameName || (!samePhone && !sameEmail)) continue;

                var contacts = new List<string>();
                if (samePhone) contacts.Add($"SĐT {existing.Phone}");
                if (sameEmail) contacts.Add($"Email {existing.Email}");
                errors.Add(new(
                    decision.RowNumber,
                    samePhone ? "phone" : "email",
                    "SAME_MEMBER_ALREADY_EXISTS",
                    $"Khách đã tồn tại trong hệ thống — {existing.RecipientName} với {string.Join(", ", contacts)}. Không thể tạo nhóm độc lập; hãy chọn Cùng nhóm hoặc Bỏ qua."));
                break;
            }
        }
    }

    private static string FormatContactConflictError(PlanningImportRowCheck check)
    {
        if (check.ContactConflicts is not { Count: > 0 } conflicts)
            return "SĐT và email khớp hai người khác nhau. Sửa liên hệ hoặc bỏ qua nhóm này.";

        static string FormatOwners(IReadOnlyList<PlanningImportContactOwner> owners) =>
            string.Join(", ", owners.Select(o =>
                string.Equals(o.FullName, o.PartyName, StringComparison.OrdinalIgnoreCase)
                    ? o.FullName
                    : $"{o.FullName} (nhóm {o.PartyName})"));

        var details = conflicts.Select(c =>
        {
            var prefix = string.IsNullOrWhiteSpace(c.IncomingName) ? "" : $"{c.IncomingName}: ";
            return $"{prefix}SĐT khớp với {FormatOwners(c.PhoneOwners)} · Email khớp với {FormatOwners(c.EmailOwners)}";
        });
        return $"{string.Join("; ", details)}. Sửa liên hệ hoặc bỏ qua nhóm này.";
    }

    private Dictionary<int, Guest> CreateImportRoster(Guid weddingId, Party party, PlanningRow row)
    {
        var people = new Dictionary<int, Guest>();
        foreach (var person in new[] { new PlanningImportMember(row.RowNumber, row.RecipientName!, row.Phone, row.Email, row.Honorific, row.Side, row.Group, row.Note) }.Concat(row.Members ?? []))
        {
            var guest = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                FullName = PlanningText.Clean(person.FullName), Phone = Optional(person.Phone), Email = Optional(person.Email),
                Honorific = Optional(person.Honorific), Side = Optional(person.Side) ?? "UNSPECIFIED",
                Group = person.Group ?? GuestGroupKind.OTHER, Note = Optional(person.Note) };
            db.Add(guest);
            people.Add(person.RowNumber, guest);
        }
        return people;
    }

    private static void AssignNamedMembers(ReceptionInvitation invitation, IReadOnlyList<Guest> people)
    {
        var newIds = people.Select(p => p.Id).ToHashSet();
        foreach (var member in invitation.Members.Where(p => !newIds.Contains(p.Id)).ToArray())
        {
            member.ReceptionInvitationId = null;
            member.InvitationOrder = 0;
            invitation.Members.Remove(member);
        }
        foreach (var (member, index) in people.Select((member, index) => (member, index)))
        {
            member.ReceptionInvitationId = invitation.Id;
            member.InvitationOrder = index + 1;
            if (!invitation.Members.Contains(member)) invitation.Members.Add(member);
        }
    }

    private IQueryable<PlanningGuestDto> Guests(IQueryable<ReceptionInvitation> source) =>
        source.Select(g => new PlanningGuestDto(g.Id, g.Version, g.Party!.RecipientName, g.Party.Honorific,
            g.Members.Count(p => p.ArchivedAt == null), g.Party.Side, g.Party.Group,
            g.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
            g.Party.Note,
            g.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
            g.InvitationToken == null ? null : "/invite/" + g.InvitationToken, g.ArchivedAt, false, null, EF.Property<Guid?>(g, "ReceptionId"), null, null, g.PartyId,
            false, g.HandDeliveredAt != null, g.HandDeliveredAt, g.DeliveryPreference, g.PrintedExportedAt, g.LinkSharedAt));

    private async Task<IReadOnlyList<PlanningGuestDto>> PopulateInvitationSentAsync(Guid weddingId, List<PlanningGuestDto> items, CancellationToken ct)
    {
        if (items.Count == 0) return items;
        var invIds = items.Select(x => x.Id).ToArray();
        var partyIds = items.Where(x => x.PartyId.HasValue).Select(x => x.PartyId!.Value).Distinct().ToArray();
        var sentJobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.WeddingId == weddingId &&
                ((j.ReceptionInvitationId != null && invIds.Contains(j.ReceptionInvitationId.Value)) ||
                 (j.PartyId != null && partyIds.Contains(j.PartyId.Value))) &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
            .Select(j => new { j.ReceptionInvitationId, j.PartyId })
            .ToListAsync(ct);
        if (sentJobs.Count == 0) return items;
        var sentInvIds = sentJobs.Where(j => j.ReceptionInvitationId.HasValue).Select(j => j.ReceptionInvitationId!.Value).ToHashSet();
        var sentPartyIds = sentJobs.Where(j => j.PartyId.HasValue).Select(j => j.PartyId!.Value).ToHashSet();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (sentInvIds.Contains(item.Id) || (item.PartyId is { } pid && sentPartyIds.Contains(pid)))
                items[i] = item with { InvitationSent = true };
        }
        return items;
    }

    private async Task<PlanningGuestDto?> SingleOrDefaultGuestAsync(Guid weddingId, IQueryable<ReceptionInvitation> source, CancellationToken ct)
    {
        var item = await Guests(source).SingleOrDefaultAsync(ct);
        if (item is null) return null;
        var populated = await PopulateInvitationSentAsync(weddingId, [item], ct);
        return populated[0];
    }

    private async Task<PlanningGuestDto> SingleGuestAsync(Guid weddingId, IQueryable<ReceptionInvitation> source, CancellationToken ct)
    {
        var item = await Guests(source).SingleAsync(ct);
        var populated = await PopulateInvitationSentAsync(weddingId, [item], ct);
        return populated[0];
    }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : PlanningText.Clean(value);

    private ReceptionInvitation AddGuest(Guid weddingId, CreatePlanningGuest input, Guid? weddingGuestId = null)
    {
        var party = weddingGuestId.HasValue ? db.Set<Party>().Local.Single(x => x.Id == weddingGuestId) : new Party
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, ReceptionId = db.CurrentReceptionId,
            RecipientName = PlanningText.Clean(input.RecipientName),
            Honorific = Optional(input.Honorific), Side = input.Side, Group = input.Group,
            Note = Optional(input.Note),
            InvitationToken = db.ReceptionContext?.Enabled == true ? null : InvitationToken.Generate()
        };
        if (!weddingGuestId.HasValue) db.Add(party);
        if (!weddingGuestId.HasValue)
            db.Add(new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                FullName = PlanningText.Clean(input.RecipientName), Honorific = Optional(input.Honorific),
                Side = input.Side, Group = input.Group, Note = Optional(input.Note),
                Phone = Optional(input.Phone), Email = Optional(input.Email) });
        var invitation = new ReceptionInvitation
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id, Party = party,
            InvitationToken = InvitationToken.Generate()
        };
        var members = db.Set<Guest>().Local.Where(p => p.PartyId == party.Id && p.ArchivedAt == null).ToArray();
        if (members.Length == 1) AssignNamedMembers(invitation, members);
        if (!weddingGuestId.HasValue && input.Companions is { Count: > 0 } singleCompanions)
        {
            var createdCompanions = singleCompanions
                .Select((name, index) => new Guest
                {
                    Id = Guid.NewGuid(),
                    WeddingId = weddingId,
                    PartyId = party.Id,
                    Side = input.MemberDetails?[index].Side ?? "UNSPECIFIED",
                    Group = input.MemberDetails?[index].Group ?? (input.MemberDetails == null ? input.Group : GuestGroupKind.OTHER),
                    Note = Optional(input.MemberDetails?[index].Note),
                    Honorific = Optional(input.MemberDetails?[index].Honorific), Phone = Optional(input.MemberDetails?[index].Phone),
                    Email = Optional(input.MemberDetails?[index].Email), FullName = PlanningText.Clean(name)
                })
                .ToArray();
            db.AddRange(createdCompanions);
            AssignNamedMembers(invitation, members.Concat(createdCompanions).ToArray());
        }
        invitation.AdditionalGuestAllowance = Math.Max(0, input.ExpectedPeople - invitation.Members.Count);
        db.Add(invitation);
        return invitation;
    }

    public Task<PlanningGuestPage> ListAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.GuestGroupKind? group, CancellationToken ct) =>
        ListScopedAsync(weddingId, page, pageSize, search, side, group, ct, null);

    public Task<IReadOnlyList<GuestGroupKind>> ListGroupsAsync(Guid weddingId, CancellationToken ct,
        IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope = null)
    {
        IReadOnlyList<GuestGroupKind> groups = Enum.GetValues<GuestGroupKind>()
            .Where(x => groupScope is null || groupScope.Contains(x)).ToArray();
        return Task.FromResult(groups);
    }

    public async Task<PlanningGuestPage> ListScopedAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.GuestGroupKind? group, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
        => await ListByArchiveStatusAsync(weddingId, page, pageSize, search, side, group, false, ct, groupScope);

    public async Task<PlanningGuestPage> ListByArchiveStatusAsync(Guid weddingId, int page, int pageSize, string? search,
        string? side, InviteMe.Domain.Guests.GuestGroupKind? group, bool archivedOnly, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope)
    {
        var query = db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId &&
            (archivedOnly ? x.ArchivedAt != null : x.ArchivedAt == null));
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) query = query.Where(_ => false);
            else { var scopedIds = groupScope.ToArray(); query = query.Where(x => x.Party!.Members.All(person => person.ArchivedAt != null || scopedIds.Contains(person.Group))); }
        }
        if (!string.IsNullOrWhiteSpace(search)) { var text = search.Trim().ToUpper(); query = query.Where(x => x.Party!.RecipientName.ToUpper().Contains(text)); }
        if (side is not null || group.HasValue)
            query = query.Where(x => x.Party!.Members.Any(m => m.ArchivedAt == null &&
                (side == null || m.Side == side) && (!group.HasValue || m.Group == group)));
        var count = await query.CountAsync(ct);
        var items = await Guests(query.OrderBy(x => x.Party!.RecipientName).ThenBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct);
        return new(await PopulateInvitationSentAsync(weddingId, items, ct), page, pageSize, count);
    }

    public async Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct)
        => await DetailWithArchiveAsync(weddingId, guestId, false, ct);

    public async Task<PlanningGuestDetail> DetailWithArchiveAsync(Guid weddingId, Guid guestId, bool includeArchived, CancellationToken ct)
    {
        var query = db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId);
        if (!includeArchived) query = query.Where(x => x.ArchivedAt == null);
        var guest = await SingleOrDefaultGuestAsync(weddingId, query, ct) ?? throw Missing("GUEST_NOT_FOUND");
        var places = await db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == guestId && p.ArchivedAt == null)
            .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id)
            .Select(p => new PlanningPlaceDto(p.Id, new PlanningPersonDto(p.Id, p.FullName, "MEMBER", p.AttendanceStatus))).ToListAsync(ct);
        var rsvpStatus = await db.Set<RsvpResponse>().AsNoTracking().Where(x => x.GuestId == guestId)
            .Select(x => x.Status).SingleOrDefaultAsync(ct);
        return new(guest with { RsvpStatus = rsvpStatus }, places);
    }

    private async Task<bool> HasPossibleDuplicateAsync(Guid weddingId, string recipientName, string? phone, string? email,
        Guid? excludingGuestId, IReadOnlySet<InviteMe.Domain.Guests.GuestGroupKind>? groupScope, CancellationToken ct)
    {
        var nameKey = PlanningImportMatching.NameKey(recipientName);
        var phoneKey = PlanningImportMatching.PhoneKey(phone);
        var emailKey = PlanningImportMatching.EmailKey(email);
        if (nameKey.Length == 0 && phoneKey.Length == 0 && emailKey.Length == 0) return false;
        if (groupScope is { Count: 0 }) return false;
        var scopedGroups = groupScope?.ToArray();

        if (db.CurrentReceptionId is { } targetReceptionId)
        {
            var localQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == weddingId
                    && g.ArchivedAt == null
                    && EF.Property<Guid?>(g, "ReceptionId") == targetReceptionId
                    && g.Party!.ArchivedAt == null);
            if (scopedGroups is not null)
                localQuery = localQuery.Where(g => g.Party!.Members.All(person => person.ArchivedAt != null || scopedGroups.Contains(person.Group)));
            if (excludingGuestId is { } excludedPartyId)
                localQuery = localQuery.Where(g => g.PartyId != excludedPartyId);
            var localExisting = await localQuery.Select(g => new { g.Party!.RecipientName,
                Phone = g.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                Email = g.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault() }).ToListAsync(ct);
            return localExisting.Any(x =>
                (nameKey.Length > 0 && PlanningImportMatching.NameKey(x.RecipientName) == nameKey) ||
                (phoneKey.Length > 0 && PlanningImportMatching.PhoneKey(x.Phone) == phoneKey) ||
                (emailKey.Length > 0 && PlanningImportMatching.EmailKey(x.Email) == emailKey));
        }

        var query = db.Set<Party>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (scopedGroups is not null)
            query = query.Where(x => x.Members.All(person => person.ArchivedAt != null || scopedGroups.Contains(person.Group)));
        if (excludingGuestId is { } id) query = query.Where(x => x.Id != id);
        var existing = await query.Select(x => new { x.RecipientName,
            Phone = x.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
            Email = x.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault() }).ToListAsync(ct);
        return existing.Any(x =>
            (nameKey.Length > 0 && PlanningImportMatching.NameKey(x.RecipientName) == nameKey) ||
            (phoneKey.Length > 0 && PlanningImportMatching.PhoneKey(x.Phone) == phoneKey) ||
            (emailKey.Length > 0 && PlanningImportMatching.EmailKey(x.Email) == emailKey));
    }

    private static (Guid GuestId, bool PossibleDuplicate) ReadCreateResult(string resultJson)
    {
        using var document = JsonDocument.Parse(resultJson);
        if (document.RootElement.ValueKind == JsonValueKind.String)
            return (document.RootElement.GetGuid(), false); // Backward compatibility with existing idempotency rows.
        var root = document.RootElement;
        return (root.GetProperty("guestId").GetGuid(), root.GetProperty("possibleDuplicate").GetBoolean());
    }

    private async Task EnsurePartyTokensAsync(Guid weddingId, List<Party> parties, CancellationToken ct)
    {
        if (db.ReceptionContext?.Enabled == true) return;
        var missing = parties.Where(p => p.ReceptionId == null && string.IsNullOrWhiteSpace(p.InvitationToken)).ToArray();
        if (missing.Length == 0) return;
        foreach (var p in missing)
        {
            var token = InvitationToken.Generate();
            var updated = await db.Set<Party>()
                .Where(x => x.Id == p.Id && x.WeddingId == weddingId && x.InvitationToken == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, token), ct);
            if (updated > 0) p.InvitationToken = token;
            else p.InvitationToken = await db.Set<Party>().AsNoTracking()
                .Where(x => x.Id == p.Id).Select(x => x.InvitationToken).SingleOrDefaultAsync(ct);
        }
    }

    public async Task<WeddingGuestListPage> ListWeddingGuestsAsync(Guid weddingId, int page, int pageSize,
        string? search, string? side, GuestGroupKind? group, Guid? receptionId, string? status,
        CancellationToken ct, IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null,
        string? delivery = null)
    {
        var receptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status != InviteMe.Domain.Weddings.WeddingReceptionStatus.DELETING)
            .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);
        var effectiveReceptionScope = receptionScope;
        if (effectiveReceptionScope is not null && db.CurrentReceptionId is { } boundRecId)
            effectiveReceptionScope = effectiveReceptionScope.Contains(boundRecId) ? new HashSet<Guid> { boundRecId } : new HashSet<Guid>();
        if (effectiveReceptionScope is not null)
            receptions = receptions.Where(r => effectiveReceptionScope.Contains(r.Id)).ToList();

        var targetRecFilter = db.CurrentReceptionId ?? receptionId;
        var wgQuery = db.Set<Party>().AsNoTracking()
            .Where(w => w.WeddingId == weddingId && w.ArchivedAt == null);
        if (targetRecFilter is { } filterRecId)
        {
            wgQuery = wgQuery.Where(w => w.ReceptionId == filterRecId
                || (w.ReceptionId == null && db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                    .Any(g => g.WeddingId == weddingId && g.PartyId == w.Id && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == filterRecId)));
        }
        else if (effectiveReceptionScope is not null)
        {
            var allowedRecs = effectiveReceptionScope.ToArray();
            wgQuery = wgQuery.Where(w => (w.ReceptionId.HasValue && allowedRecs.Contains(w.ReceptionId.Value))
                || (w.ReceptionId == null && db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                    .Any(g => g.WeddingId == weddingId && g.PartyId == w.Id && g.ArchivedAt == null
                        && EF.Property<Guid?>(g, "ReceptionId") != null && allowedRecs.Contains(EF.Property<Guid?>(g, "ReceptionId")!.Value))));
        }
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) wgQuery = wgQuery.Where(_ => false);
            else { var scoped = groupScope.ToArray(); wgQuery = wgQuery.Where(w => w.Members.All(person => person.ArchivedAt != null || scoped.Contains(person.Group))); }
        }
        if (side is not null || group.HasValue)
            wgQuery = wgQuery.Where(w => w.Members.Any(m => m.ArchivedAt == null &&
                (side == null || m.Side == side) && (!group.HasValue || m.Group == group)));
        var wgs = await wgQuery.OrderBy(w => w.RecipientName).ThenBy(w => w.Id).ToListAsync(ct);
        await EnsurePartyTokensAsync(weddingId, wgs, ct);
        var wgIds = wgs.Select(w => w.Id).ToArray();
        var pgs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && wgIds.Contains(g.PartyId))
            .Select(g => new
            {
                g.Id,
                g.PartyId,
                g.AdditionalGuestAllowance,
                ExpectedPeople = g.Members.Count(p => p.ArchivedAt == null),
                g.InvitationToken, g.Version,
                g.HandDeliveredAt,
                g.DeliveryPreference,
                g.PrintedExportedAt,
                g.LinkSharedAt,
                ReceptionId = EF.Property<Guid?>(g, "ReceptionId")
            })
            .ToListAsync(ct);
        var pgIds = pgs.Select(g => g.Id).ToArray();
        var rsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && pgIds.Contains(r.GuestId))
            .ToDictionaryAsync(r => r.GuestId, ct);
        var sentJobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.WeddingId == weddingId &&
                ((j.ReceptionInvitationId != null && pgIds.Contains(j.ReceptionInvitationId.Value)) ||
                 (j.PartyId != null && wgIds.Contains(j.PartyId.Value))) &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
            .Select(j => new { j.ReceptionInvitationId, j.PartyId })
            .ToListAsync(ct);
        var sentPgIds = sentJobs.Where(j => j.ReceptionInvitationId.HasValue).Select(j => j.ReceptionInvitationId!.Value).ToHashSet();
        var sentPartyIds = sentJobs.Where(j => j.PartyId.HasValue).Select(j => j.PartyId!.Value).ToHashSet();

        var locks = (await db.Set<InvitationRsvpLock>().IgnoreQueryFilters().Where(l => l.WeddingId == weddingId && pgIds.Contains(l.GuestId)).Select(l => l.GuestId).ToListAsync(ct)).ToHashSet();
        var archivedPublishedParties = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == weddingId && wgIds.Contains(g.PartyId) &&
            (db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") && r.RsvpOpensAt <= DateTimeOffset.UtcNow)
             || db.Set<RsvpResponse>().IgnoreQueryFilters().Any(r => r.GuestId == g.Id) || db.Set<GuestCheckIn>().IgnoreQueryFilters().Any(c => c.GuestId == g.Id)))
            .Select(g => g.PartyId).Distinct().ToListAsync(ct)).ToHashSet();
        var checkedIn = (await db.Set<GuestCheckIn>().IgnoreQueryFilters().Where(c => c.WeddingId == weddingId && pgIds.Contains(c.GuestId)).Select(c => c.GuestId).Distinct().ToListAsync(ct)).ToHashSet();
        var pgsByWg = pgs.ToLookup(g => g.PartyId);
        var identities = await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId && wgIds.Contains(p.PartyId) && p.ArchivedAt == null).ToListAsync(ct);
        var peopleByPg = identities.ToLookup(p => p.ReceptionInvitationId);
        WeddingGuestRowDto BuildRow(Party w)
        {
            var guestPgs = pgsByWg[w.Id].ToList();
            var recStatuses = receptions.Select(rec =>
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null) return new WeddingGuestReceptionStatusDto(rec.Id, rec.Name, null, 0, null, 0, 0, null, false, "NOT_INVITED", rec.RsvpDeadline, HandDelivered: false, HandDeliveredAt: null);
                rsvps.TryGetValue(pg.Id, out var rsvp);
                var roster = peopleByPg[pg.Id].ToList();
                var yes = roster.Count(s => s.AttendanceStatus == "ATTENDING");
                var maybe = roster.Count(s => s.AttendanceStatus == "MAYBE");
                var declined = roster.Count(s => s.AttendanceStatus == "DECLINED");
                var answer = yes > 0 ? "ATTENDING" : maybe > 0 ? "MAYBE" : declined > 0 ? "DECLINED" : rsvp is not null ? "PENDING" : null;
                var phase = rec.RsvpPhase(DateTimeOffset.UtcNow);
                if (phase == "OPEN" && locks.Contains(pg.Id)) phase = "LOCKED";
                return new WeddingGuestReceptionStatusDto(rec.Id, rec.Name, pg.Id, roster.Count + pg.AdditionalGuestAllowance, answer, yes, maybe,
                    pg.InvitationToken == null ? null : "/invite/" + pg.InvitationToken, sentPgIds.Contains(pg.Id) || sentPartyIds.Contains(w.Id), phase, rec.RsvpDeadline,
                    0, 0, pg.Version, locks.Contains(pg.Id), declined,
                    0, pg.HandDeliveredAt != null, pg.HandDeliveredAt, pg.AdditionalGuestAllowance,
                    pg.DeliveryPreference, pg.PrintedExportedAt, pg.LinkSharedAt);
            }).ToArray();

            // Build deduplicated member matrix across receptions, using real identities only
            var memberGroups = new Dictionary<string, WeddingGuestMemberDto>();
            foreach (var person in identities.Where(p => p.PartyId == w.Id))
            {
                var key = person.Id.ToString();
                memberGroups[key] = new(key, person.FullName, "MEMBER",
                    new Dictionary<Guid, string>(), person.Phone, person.Email, person.Honorific, person.Side, person.Group, person.Note);
            }
            foreach (var rec in receptions)
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null) continue;
                rsvps.TryGetValue(pg.Id, out var rsvp);
                foreach (var p in peopleByPg[pg.Id])
                {
                    var key = p.Id.ToString();
                    var entry = memberGroups[key];
                    memberGroups[key] = entry with { StatusByReception = new Dictionary<Guid, string>(entry.StatusByReception) { [rec.Id] = p.AttendanceStatus } };
                }
            }
            var members = memberGroups.Values.OrderBy(m => m.FullName).ThenBy(m => m.Key).ToArray();

            return new WeddingGuestRowDto(
                w.Id, w.Version, w.RecipientName, w.Honorific, w.Side, w.Group,
                PartyContacts.Unique(members.Select(m => m.Phone)),
                PartyContacts.Unique(members.Select(m => m.Email)),
                w.Note,
                recStatuses.Sum(r => r.ExpectedPeople),
                recStatuses.Sum(r => r.ConfirmedPartySize),
                recStatuses,
                members,
                receptionScope is not null ? null : (w.InvitationToken == null ? null : "/invite/" + w.InvitationToken), archivedPublishedParties.Contains(w.Id), w.Name);
        }

        static bool IsIncompleteRsvp(WeddingGuestReceptionStatusDto r) =>
            r.ReceptionInvitationId != null && r.Phase is "OPEN" or "LOCKED" or "EXPIRED" && r.RsvpStatus is null or "PENDING";

        var allRows = wgs.Select(BuildRow).ToList();
        IEnumerable<WeddingGuestRowDto> scopedQuery = allRows;
        if (effectiveReceptionScope is not null)
            scopedQuery = scopedQuery.Where(x => x.Receptions.Any(r => r.ReceptionInvitationId != null));
        if (receptionId is { } rid)
            scopedQuery = scopedQuery.Where(x => x.Receptions.Any(r => r.ReceptionId == rid && r.ReceptionInvitationId != null));

        var scopedRows = scopedQuery.ToList();
        var scopedReceptions = scopedRows.SelectMany(r => r.Receptions)
            .Where(r => receptionId == null || r.ReceptionId == receptionId).ToList();
        var scopedPgIds = scopedReceptions.Where(r => r.ReceptionInvitationId.HasValue)
            .Select(r => r.ReceptionInvitationId!.Value).ToHashSet();
        var scopedGuests = identities.Where(p => p.ReceptionInvitationId is { } id && scopedPgIds.Contains(id)).ToList();
        var totalSlots = scopedGuests.Count;
        // Match the individual rows shown in the guest list. Empty +1 reservations
        // affect capacity only, even when a group response marks them declined.
        IEnumerable<string> MemberStatuses(WeddingGuestRowDto row) =>
            row.Members.SelectMany(member => member.StatusByReception
                .Where(pair => receptionId == null || pair.Key == receptionId)
                .Select(pair => pair.Value));
        var responses = scopedRows.SelectMany(MemberStatuses).CountBy(value => value).ToDictionary();
        var confirmedSlots = scopedGuests.Count(p => p.AttendanceStatus == "ATTENDING");
        var incompleteParties = scopedRows.Count(row => row.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && IsIncompleteRsvp(r)));
        var incompleteIds = scopedReceptions.Where(IsIncompleteRsvp).Select(r => r.ReceptionInvitationId).ToHashSet();
        var incompleteSlots = scopedGuests.Count(p => incompleteIds.Contains(p.ReceptionInvitationId));
        var uniqueAttending = confirmedSlots;
        var summary = new WeddingGuestListSummaryDto(scopedRows.Count, scopedReceptions.Count(r => r.ReceptionInvitationId != null),
            totalSlots, confirmedSlots, responses.GetValueOrDefault("ATTENDING"), responses.GetValueOrDefault("MAYBE"),
            responses.GetValueOrDefault("DECLINED"), responses.GetValueOrDefault("PENDING"),
            scopedRows.Sum(r => receptionId is { } selectedReceptionId
                ? r.Members.Count(m => m.StatusByReception.ContainsKey(selectedReceptionId))
                : r.Members.Count), incompleteParties, incompleteSlots, uniqueAttending);

        IEnumerable<WeddingGuestRowDto> filtered = scopedRows;
        if (!string.IsNullOrWhiteSpace(status))
        {
            filtered = status switch
            {
                "UNALLOCATED" => filtered.Where(x => x.Receptions.All(r => r.ReceptionInvitationId == null)),
                "INCOMPLETE_RSVP" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && IsIncompleteRsvp(r))),
                "PENDING" or "ATTENDING" or "MAYBE" or "DECLINED" =>
                    filtered.Where(row => MemberStatuses(row).Contains(status)),
                _ => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.RsvpStatus == status)),
            };
        }
        if (!string.IsNullOrWhiteSpace(delivery))
        {
            filtered = delivery.Trim() switch
            {
                "DELIVERY_NONE" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && !r.InvitationSent && r.LinkSharedAt == null && !r.HandDelivered)),
                "DELIVERY_HAND" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.HandDelivered)),
                "DELIVERY_EXPORTED" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.PrintedExportedAt != null)),
                "DELIVERY_LINK_SHARED" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.LinkSharedAt != null)),
                "DELIVERY_ONLINE" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && (r.InvitationSent || r.LinkSharedAt != null))),
                "PREFER_ONLINE" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.DeliveryPreference is "ONLINE" or "BOTH")),
                "PREFER_PRINTED" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.DeliveryPreference is "PRINTED" or "BOTH")),
                "PREFER_BOTH" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ReceptionInvitationId != null && r.DeliveryPreference == "BOTH")),
                _ => throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_DELIVERY_FILTER", "Unsupported delivery filter."),
            };
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            filtered = filtered.Where(r =>
                (r.PartyName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                r.RecipientName.Contains(text, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(r.Honorific) && $"{r.Honorific} {r.RecipientName}".Contains(text, StringComparison.OrdinalIgnoreCase))
                || r.Members.Any(m => m.FullName.Contains(text, StringComparison.OrdinalIgnoreCase) || m.Email?.Contains(text, StringComparison.OrdinalIgnoreCase) == true || m.Phone?.Contains(text, StringComparison.OrdinalIgnoreCase) == true)
                || (r.Phone?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || (r.Email?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        var filteredList = filtered.ToList();
        var filteredSlots = filteredList.Sum(row => row.Receptions
            .Where(r => receptionId == null || r.ReceptionId == receptionId)
            .Sum(r => r.ExpectedPeople));
        var archivedInvQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt != null);
        if (targetRecFilter is { } archivedRecId)
            archivedInvQuery = archivedInvQuery.Where(g => EF.Property<Guid?>(g, "ReceptionId") == archivedRecId);
        else if (effectiveReceptionScope is not null)
        {
            var allowedRecs = effectiveReceptionScope.ToArray();
            archivedInvQuery = archivedInvQuery.Where(g => EF.Property<Guid?>(g, "ReceptionId") != null && allowedRecs.Contains(EF.Property<Guid?>(g, "ReceptionId")!.Value));
        }
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) archivedInvQuery = archivedInvQuery.Where(_ => false);
            else { var scopedGroups = groupScope.ToArray(); archivedInvQuery = archivedInvQuery.Where(g => g.Party!.Members.All(person => person.ArchivedAt != null || scopedGroups.Contains(person.Group))); }
        }
        var archivedParties = await archivedInvQuery.CountAsync(ct);
        summary = summary with { FilteredSlots = filteredSlots, ArchivedParties = archivedParties };
        var paged = filteredList.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        return new(summary, paged, page, pageSize, filteredList.Count);
    }

    public async Task<string> ExportCsvAsync(Guid weddingId, PlanningGuestQuery query, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        if (db.ReceptionContext?.Enabled == true && !db.CurrentReceptionId.HasValue)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc cần xuất danh sách khách.");
        if (receptionScope is not null && (!db.CurrentReceptionId.HasValue || !receptionScope.Contains(db.CurrentReceptionId.Value)))
            throw Missing("RECEPTION_NOT_FOUND");

        var invQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId
                && (query.ArchivedOnly ? x.ArchivedAt != null : x.ArchivedAt == null));
        if (db.CurrentReceptionId is { } recId)
            invQuery = invQuery.Where(x => EF.Property<Guid?>(x, "ReceptionId") == recId);
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) invQuery = invQuery.Where(_ => false);
            else
            {
                var allowedGroups = groupScope.ToArray();
                invQuery = invQuery.Where(x => x.Party!.Members.All(person => person.ArchivedAt != null || allowedGroups.Contains(person.Group)));
            }
        }
        if (!string.IsNullOrWhiteSpace(query.Side) || query.Group.HasValue)
            invQuery = invQuery.Where(x => x.Party!.Members.Any(m => m.ArchivedAt == null &&
                (string.IsNullOrWhiteSpace(query.Side) || m.Side == query.Side) && (!query.Group.HasValue || m.Group == query.Group)));

        var rows = await (from invitation in invQuery
            join person in db.Set<Guest>().AsNoTracking() on invitation.PartyId equals person.PartyId
            where person.WeddingId == weddingId && person.ArchivedAt == null
                && (string.IsNullOrWhiteSpace(query.Side) || person.Side == query.Side)
                && (!query.Group.HasValue || person.Group == query.Group)
            orderby invitation.Party!.RecipientName, invitation.Id, person.FullName, person.Id
            select new { invitation.Id, person.Honorific, person.FullName, person.Phone, person.Email,
                person.Group, person.Side, person.Note,
                Status = person.ReceptionInvitationId == invitation.Id ? person.AttendanceStatus : null,
                ExpectedPeople = invitation.Members.Count(p => p.ArchivedAt == null) })
            .ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var text = query.Search.Trim();
            rows = rows.Where(r => $"{r.Honorific} {r.FullName}".Contains(text, StringComparison.OrdinalIgnoreCase)
                || r.Phone?.Contains(text, StringComparison.OrdinalIgnoreCase) == true
                || r.Email?.Contains(text, StringComparison.OrdinalIgnoreCase) == true).ToList();
        }

        static string CsvCell(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var safe = value;
            if (safe[0] is '=' or '@' or '\t' or '\r' || ((safe[0] is '+' or '-') && !PlanningText.ValidPhone(safe)))
                safe = "'" + safe;
            if (safe.IndexOfAny([',', '"', '\n', '\r']) >= 0)
                return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            return safe;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Họ và tên,Danh xưng,SĐT,Email,Mã nhóm nhận chung thiệp,Phía khách mời,Mối quan hệ,Ghi chú,Trạng thái RSVP,Số chỗ của thiệp");
        var numbers = new Dictionary<Guid, int>();
        foreach (var r in rows)
        {
            var first = numbers.TryAdd(r.Id, numbers.Count + 1);
            sb.AppendLine(string.Join(",",
                CsvCell(r.FullName), CsvCell(r.Honorific), CsvCell(r.Phone), CsvCell(r.Email),
                numbers[r.Id].ToString(System.Globalization.CultureInfo.InvariantCulture),
                r.Side switch { "GROOM" => "Nhà trai", "BRIDE" => "Nhà gái", "MUTUAL" => "Chung", _ => "" },
                CsvCell(r.Group.Vietnamese()), CsvCell(r.Note), CsvCell(r.Status),
                first ? r.ExpectedPeople.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""));
        }
        return sb.ToString();
    }

    public async Task<WeddingGuestRowDto> SetWeddingGuestReceptionsAsync(Guid weddingId, Guid weddingGuestId,
        SetWeddingGuestReceptions input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var wg = await db.Set<Party>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == weddingGuestId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(wg, groupScope, receptionScope, ct);
        if (wg.ReceptionId is { } partyReceptionId && input.Allocations.Any(a => a.ReceptionId != partyReceptionId))
            throw Rule("CROSS_RECEPTION_PARTY_FORBIDDEN", "Nhóm khách của từng buổi tiệc là độc lập; không thể gán một nhóm khách sang tiệc khác.");

        var activeReceptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
            .Select(r => r.Id).ToListAsync(ct);
        var activeSet = activeReceptions.ToHashSet();
        if (input.Allocations.Any(a => !activeSet.Contains(a.ReceptionId)))
            throw Missing("RECEPTION_NOT_FOUND");

        var existingPgs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.PartyId == weddingGuestId && g.ArchivedAt == null)
            .ToListAsync(ct);

        var existingByRec = existingPgs
            .Where(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue is not null)
            .ToDictionary(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue!.Value);
        var desiredByRec = input.Allocations.ToDictionary(a => a.ReceptionId, a => a.ExpectedPeople);
        if (input.ExpectedVersion is { } version && wg.Version != version) throw Conflict("GUEST_VERSION_CONFLICT");
        if ((db.CurrentReceptionId ?? wg.ReceptionId) is { } scopedId && desiredByRec.Count == 1
            && desiredByRec.TryGetValue(scopedId, out var newLimit) && existingByRec.TryGetValue(scopedId, out var scopedInvitation))
        {
            if (input.ReceptionVersions?.TryGetValue(scopedId, out var revision) == true && scopedInvitation.Version != revision)
                throw Conflict("GUEST_VERSION_CONFLICT");
            await db.RequirePreparationAsync(weddingId, ct, scopedId);
            if (await GuestLifecyclePersistence.Phase(db, scopedInvitation, ct) == "CLOSED")
                throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc. Không thể sửa giới hạn người đi cùng.");
            var named = await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == scopedInvitation.Id && p.ArchivedAt == null, ct);
            if (newLimit < named || newLimit > GuestPlanningLimits.MaxPartyPlacesPerReception)
                throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyPlacesLimitMessage);
            var allowance = newLimit - named;
            if (allowance != scopedInvitation.AdditionalGuestAllowance)
            {
                scopedInvitation.AdditionalGuestAllowance = allowance;
                scopedInvitation.Version++;
                wg.Version++;
                wg.UpdatedAt = DateTimeOffset.UtcNow;
                db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", scopedInvitation.Id, "ADDITIONAL_GUEST_ALLOWANCE_UPDATED", actorId,
                    metadata: JsonSerializer.Serialize(new { allowance })));
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return await PartyRow(weddingId, weddingGuestId, ct, groupScope, receptionScope);
        }
        if (desiredByRec.Any(a => a.Value == 0 && !existingByRec.ContainsKey(a.Key))) throw Rule("INVALID_ALLOCATION", "Chỉ có thể giữ 0 suất cho một tiệc đã được mời; không tạo lời mời mới không có suất.");
        var published = await GuestLifecyclePersistence.Published(db, weddingId, weddingGuestId, ct);
        if (published && existingByRec.Keys.Except(desiredByRec.Keys).Any()) throw GuestLifecyclePersistence.IdentityLocked();
        var addedRecIds = desiredByRec.Keys.Except(existingByRec.Keys).ToArray();
        foreach (var targetId in desiredByRec.Keys.Union(existingByRec.Keys))
            if (!existingByRec.TryGetValue(targetId, out var currentReception) || !desiredByRec.TryGetValue(targetId, out var nextSize) || nextSize != currentReception.ExpectedPeople)
                await db.RequirePreparationAsync(weddingId, ct, targetId);
        if (addedRecIds.Length > 0 && await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(r =>
            r.WeddingId == weddingId && addedRecIds.Contains(r.Id)
            && (r.Status != InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE || r.EndsAt <= DateTimeOffset.UtcNow), ct))
            throw Rule("RECEPTION_CLOSED", "Không thể mời thêm khách vào tiệc đã kết thúc.");
        foreach (var (recId, pg) in existingByRec)
        {
            if (input.ReceptionVersions?.TryGetValue(recId, out var expectedVersion) == true && pg.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
            if (!desiredByRec.TryGetValue(recId, out var count) || count < pg.ExpectedPeople)
                await GuestLifecyclePersistence.RequireMemberEdit(db, pg, ct);
            if (await GuestLifecyclePersistence.Phase(db, pg, ct) == "CLOSED" && (!desiredByRec.TryGetValue(recId, out var next) || next != pg.ExpectedPeople)) throw Rule("RECEPTION_CLOSED", "Không thể sửa suất của tiệc đã kết thúc.");
        }


        // Compute positive capacity/quota deltas
        var deltasByRec = new Dictionary<Guid, int>();
        var totalDelta = 0;
        foreach (var (recId, expected) in desiredByRec)
        {
            var prev = existingByRec.TryGetValue(recId, out var oldPg) ? oldPg.ExpectedPeople : 0;
            var diff = expected - prev;
            if (diff > 0)
            {
                if (expected > GuestPlanningLimits.MaxPartyPlacesPerReception)
                    throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyPlacesLimitMessage);
                deltasByRec[recId] = diff;
                totalDelta += diff;
            }
        }
        await GuestCapacity.RequireForReceptionsAsync(db, weddingId, deltasByRec, ct);
        if (totalDelta > 0)
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, totalDelta, ct);

        // Remove/archive unchecked receptions
        var removedPgIds = new List<Guid>();
        foreach (var (recId, pg) in existingByRec)
        {
            if (desiredByRec.ContainsKey(recId)) continue;
            if (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == pg.Id, ct))
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                    InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "GUEST_ALREADY_CHECKED_IN",
                    "Không thể bỏ mời khách đã check-in khỏi tiệc này.");
            if (await (from seat in db.Set<SeatAssignment>().IgnoreQueryFilters() join person in db.Set<Guest>() on seat.PersonGuestId equals (Guid?)person.Id where person.ReceptionInvitationId == pg.Id select seat).AnyAsync(ct)) throw Rule("SEATED_PLACE_LOCKED", "Hãy gỡ các chỗ đã xếp trước khi bỏ mời nhóm khỏi tiệc này.");
            pg.ArchivedAt = DateTimeOffset.UtcNow;
            pg.InvitationToken = null;
            pg.Version++;
            removedPgIds.Add(pg.Id);
        }
        if (removedPgIds.Count > 0)
        {
            var noRemainingReceptions = desiredByRec.Count == 0;
            var queuedInvitations = await db.InvitationSendJobs.IgnoreQueryFilters()
                .Where(x => ((x.ReceptionInvitationId.HasValue && removedPgIds.Contains(x.ReceptionInvitationId.Value))
                    || (noRemainingReceptions && x.PartyId == wg.Id))
                    && (x.Status == "PENDING" || x.Status == "SENDING"))
                .ToListAsync(ct);
            foreach (var job in queuedInvitations)
            {
                job.Status = "FAILED";
                job.LastErrorCode = "GUEST_ARCHIVED";
                job.LeaseId = null;
                job.LeaseUntil = null;
            }
            var reminders = await db.Set<RsvpReminder>().IgnoreQueryFilters()
                .Where(x => removedPgIds.Contains(x.GuestId) && (x.Status == RsvpReminder.Pending || x.Status == RsvpReminder.Sending))
                .ToListAsync(ct);
            foreach (var reminder in reminders) reminder.Cancel("GUEST_ARCHIVED");
        }

        // Create or update desired receptions
        foreach (var (recId, expected) in desiredByRec)
        {
            if (existingByRec.TryGetValue(recId, out var pg))
            {
                if (pg.ExpectedPeople != expected)
                {
                    var named = pg.Members.Count(p => p.ArchivedAt == null);
                    if (expected < named) throw Rule("PEOPLE_CONFLICT", "Không thể giảm dưới số khách đã có tên.");
                    pg.AdditionalGuestAllowance = expected - named;
                    pg.Version++;
                }
            }
            else
            {
                var named = await db.Set<Guest>().Where(p => p.PartyId == wg.Id && p.ArchivedAt == null)
                    .OrderBy(p => p.InvitationOrder).ThenBy(p => p.Id).Take(expected).ToListAsync(ct);
                var created = AddGuest(weddingId, new CreatePlanningGuest(wg.RecipientName, wg.Honorific, expected, wg.Side, wg.Group, PartyContacts.FirstPhone(named), wg.Note, PartyContacts.FirstEmail(named)), wg.Id);
                db.Entry(created).Property("ReceptionId").CurrentValue = recId;
                AssignNamedMembers(created, named);
                created.AdditionalGuestAllowance = expected - named.Count;
            }
        }

        wg.Version++; wg.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_guests", wg.Id, "GUEST_RECEPTIONS_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { allocations = input.Allocations })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return await PartyRow(weddingId, weddingGuestId, ct, groupScope, receptionScope);
    }

    public async Task<WeddingGuestRowDto> ToggleMemberReceptionAsync(Guid weddingId, Guid weddingGuestId,
        ToggleMemberReception input, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null, IReadOnlySet<Guid>? receptionScope = null)
    {
        if (db.ReceptionContext?.IsRestrictedCoHost == true && db.CurrentReceptionId != input.ReceptionId)
            throw Missing("RECEPTION_NOT_FOUND");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        using var operationScope = db.ReceptionContext is { Enabled: true } execution ? execution.EnterReadScope(weddingId, input.ReceptionId) : null;
        await LockWedding(db, weddingId, ct);
        await db.RequirePreparationAsync(weddingId, ct, input.ReceptionId);
        var party = await db.Set<Party>().SingleOrDefaultAsync(x => x.Id == weddingGuestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await VerifyPartyScope(party, groupScope, receptionScope, ct);
        if (party.ReceptionId is { } scopedPartyReceptionId && input.ReceptionId != scopedPartyReceptionId)
            throw Rule("CROSS_RECEPTION_PARTY_FORBIDDEN", "Nhóm khách của từng buổi tiệc là độc lập; không thể chỉnh thành viên sang tiệc khác.");
        if (!await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(x => x.Id == input.ReceptionId
            && x.WeddingId == weddingId && x.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)) throw Missing("RECEPTION_NOT_FOUND");
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.PartyId == party.Id && x.ArchivedAt == null
                && EF.Property<Guid?>(x, "ReceptionId") == input.ReceptionId, ct);
        if (db.ReceptionContext?.IsRestrictedCoHost == true && invitation is null)
            throw Missing("GUEST_NOT_FOUND");
        if (invitation is not null)
        {
            await GuestLifecyclePersistence.RequireMemberEdit(db, invitation, ct);
            if (await GuestLifecyclePersistence.Phase(db, invitation, ct) == "NOT_OPEN" && input.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED")
                throw Rule("INVITATION_NOT_PUBLISHED", "Trước phát hành, chỉ phân bổ người vào suất. Hãy phát hành lời mời trước khi ghi nhận RSVP.");
        }
        if (invitation is not null && input.ExpectedVersion is { } expected && invitation.Version != expected) throw Conflict("GUEST_VERSION_CONFLICT");
        if (invitation is null && await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(x =>
            x.Id == input.ReceptionId && x.WeddingId == weddingId
            && (x.Status != InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE || x.EndsAt <= DateTimeOffset.UtcNow), ct))
            throw Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc hoặc đang được xóa; không thể chỉnh phân bổ tại tiệc này.");
        var createdInvitation = invitation is null;
        if (invitation is null)
        {
            if (!input.Invited) throw Missing("GUEST_NOT_FOUND");
            await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
            var partyMembersForToggle = await db.Set<Guest>().AsNoTracking().Where(p => p.PartyId == party.Id && p.WeddingId == weddingId && p.ArchivedAt == null).ToListAsync(ct);
            invitation = AddGuest(weddingId, new CreatePlanningGuest(party.RecipientName, party.Honorific, 1, party.Side, party.Group, PartyContacts.FirstPhone(partyMembersForToggle), party.Note, PartyContacts.FirstEmail(partyMembersForToggle)), party.Id);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = input.ReceptionId;
        }
        if (createdInvitation && input.AttendanceStatus is "ATTENDING" or "DECLINED" or "MAYBE") throw Rule("INVITATION_NOT_PUBLISHED", "Hãy phát hành lời mời trước khi ghi nhận RSVP.");
        var priorRsvp = await db.Set<RsvpResponse>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.GuestId == invitation.Id, ct);
        var members = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == invitation.Id && p.ArchivedAt == null).ToListAsync(ct);
        string Snapshot(string? state, int size) => JsonSerializer.Serialize(new { status = state, partySize = size,
            guests = members.OrderBy(p => p.Id).Select(p => new { guestId = p.Id, attendanceStatus = p.AttendanceStatus }) });
        var oldStatus = priorRsvp?.Status; var oldSize = priorRsvp?.ConfirmedPartySize; var oldSnapshot = Snapshot(oldStatus, oldSize ?? 0);
        if (!Guid.TryParse(input.MemberKey, out var personId)) throw Missing("PARTICIPANT_NOT_FOUND");
        var person = await db.Set<Guest>().SingleOrDefaultAsync(p => p.Id == personId && p.PartyId == party.Id && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
            ?? throw Missing("PARTICIPANT_NOT_FOUND");
        var invited = person.ReceptionInvitationId == invitation.Id;
        if (invited && (!input.Invited || input.AttendanceStatus is "DECLINED" or "MAYBE" or "PENDING") &&
            await db.Set<GuestCheckIn>().IgnoreQueryFilters().AnyAsync(c => c.PersonGuestId == person.Id, ct))
            throw Rule("GUEST_ALREADY_CHECKED_IN", "Người này đã check-in. Hãy hủy check-in trước khi chỉnh phản hồi.");
        if (input.Invited)
        {
            if (!invited)
            {
                if (members.Count >= GuestPlanningLimits.MaxPartyPlacesPerReception) throw Rule("PARTY_SIZE_LIMIT", GuestPlanningLimits.PartyPlacesLimitMessage);
                if (!createdInvitation)
                {
                    await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
                    await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
                    invitation.AdditionalGuestAllowance = Math.Max(0, invitation.AdditionalGuestAllowance - 1);
                }
                person.ReceptionInvitationId = invitation.Id;
                person.InvitationOrder = members.Select(p => p.InvitationOrder).DefaultIfEmpty(0).Max() + 1;
                person.AttendanceStatus = "PENDING";
                members.Add(person);
            }
            if (input.AttendanceStatus is "ATTENDING" or "DECLINED" or "PENDING" or "MAYBE") person.AttendanceStatus = input.AttendanceStatus;
        }
        else
        {
            if (!invited) throw Missing("PARTICIPANT_NOT_FOUND");
            if (await db.Set<SeatAssignment>().AnyAsync(a => a.PersonGuestId == person.Id, ct))
                throw Rule("SEATED_PLACE_LOCKED", "Hãy gỡ chỗ đã xếp trước khi bỏ mời khách này.");
            person.ReceptionInvitationId = null;
            person.InvitationOrder = 0;
            person.AttendanceStatus = "PENDING";
            person.DietaryNote = null;
            members.Remove(person);
        }
        invitation.Version++; party.Version++; person.Version++;
        var rsvp = priorRsvp;
        if (rsvp is not null || input.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED")
        {
            var yes = members.Count(p => p.AttendanceStatus == "ATTENDING");
            var maybe = members.Count(p => p.AttendanceStatus == "MAYBE");
            if (rsvp is null) { rsvp = RsvpResponse.Create(weddingId, invitation.Id, DateTimeOffset.UtcNow); db.Add(rsvp); }
            rsvp.Submit(yes > 0 ? RsvpResponse.Attending : maybe > 0 ? RsvpResponse.Maybe : members.Any(p => p.AttendanceStatus == "DECLINED") ? RsvpResponse.Declined : "PENDING", yes, maybe, DateTimeOffset.UtcNow);
            rsvp.SetResponse(null); rsvp.Advance();
            var afterSnapshot = Snapshot(rsvp.Status, rsvp.ConfirmedPartySize);
            if (oldSnapshot != afterSnapshot) db.Add(RsvpResponseHistory.Record(rsvp.Id, oldStatus, oldSize, rsvp.Status, rsvp.ConfirmedPartySize,
                oldSnapshot, afterSnapshot, actorId, invitation.Id, "RSVP_HOST_UPDATED", DateTimeOffset.UtcNow));
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", person.Id, "INVITED_GUEST_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { invitationId = invitation.Id, input.Invited, person.AttendanceStatus })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await PartyRow(weddingId, party.Id, ct, groupScope, receptionScope);
    }
}
