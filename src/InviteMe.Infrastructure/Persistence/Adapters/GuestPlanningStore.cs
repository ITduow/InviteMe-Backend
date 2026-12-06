using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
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

    public async Task<PartyMemberDto> CreatePartyMemberAsync(Guid weddingId, Guid partyId, CreatePartyMember input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var memberParty = await db.Set<Party>().SingleOrDefaultAsync(p => p.Id == partyId && p.WeddingId == weddingId && p.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"PARTY_MEMBER:{partyId}:{input.FullName}")));
        var receipt = await db.Set<PlanningRequestReceipt>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Key == input.RequestId, ct);
        if (receipt is not null)
        {
            if (receipt.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
            return JsonSerializer.Deserialize<PartyMemberDto>(receipt.ResultJson)!;
        }
        var person = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = partyId, FullName = input.FullName };
        var result = new PartyMemberDto(person.Id, partyId, person.FullName);
        memberParty.Version++; memberParty.UpdatedAt = DateTimeOffset.UtcNow;
        db.Add(person); db.Add(new PlanningRequestReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = input.RequestId,
            RequestHash = hash, ResultJson = JsonSerializer.Serialize(result) });
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "guests", person.Id, "PARTY_MEMBER_CREATED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return result;
    }

    private sealed record ImportPreviewStamp(Guid WeddingId, string RowsHash, string SnapshotHash, DateTimeOffset ExpiresAt, Guid? ReceptionId = null);
    private IDataProtector PreviewProtector => protection.CreateProtector("InviteMe.GuestImportPreview.v1");

    private async Task<List<ImportGuestSnapshot>> ImportSnapshot(Guid weddingId, CancellationToken ct, bool lockRows = false)
    {
        var weddingWide = !db.CurrentReceptionId.HasValue;
        var baseGuests = lockRows
            ? db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            : db.Set<ReceptionInvitation>().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (weddingWide || db.ReceptionContext?.Enabled == true) baseGuests = baseGuests.IgnoreQueryFilters();
        var guestRows = await baseGuests.Include(x => x.Party).AsNoTracking()
            .Select(g => new { Guest = g, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") }).ToListAsync(ct);
        var roster = await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId)
            .Select(p => new { p.Id, p.PartyId, p.FullName, p.Version, p.ArchivedAt }).ToListAsync(ct);
        var partyHashes = guestRows.GroupBy(row => row.Guest.WeddingGuestId).ToDictionary(group => group.Key,
            group => PlanningImportChecks.Hash(new {
                invitations = group.OrderBy(row => row.Guest.Id).Select(row => new { row.Guest.Id, row.Guest.Version, row.Guest.ArchivedAt,
                    row.ReceptionId, slots = row.Guest.Slots.OrderBy(slot => slot.Id).Select(slot => new { slot.Id, slot.PersonGuestId, slot.AttendanceStatus, slot.ArchivedAt }) }),
                members = roster.Where(p => p.PartyId == group.Key).OrderBy(p => p.Id)
            }));
        var guests = db.ReceptionContext?.Enabled == true
            ? guestRows.GroupBy(row => row.Guest.WeddingGuestId).Select(group => group.OrderByDescending(row => row.ReceptionId == db.CurrentReceptionId)
                .ThenBy(row => row.Guest.Id).First().Guest).ToList()
            : guestRows.Select(row => row.Guest).ToList();
        var ids = guests.Select(x => x.Id).ToArray();
        var places = await db.Set<InvitationSlot>().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var placeIds = places.Select(x => x.Id).ToArray();
        var seats = await db.Set<PlanningSeatAssignment>().AsNoTracking().Where(x => placeIds.Contains(x.PlaceId)).OrderBy(x => x.PlaceId).ToListAsync(ct);
        var people = await db.Set<InvitationSlot>().AsNoTracking().Where(x => ids.Contains(x.GuestId) && x.ParticipantId != null).OrderBy(x => x.Id).ToListAsync(ct);
        var rsvps = await db.Set<PlanningRsvp>().IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var jobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && x.PlanningGuestId != null).OrderBy(x => x.Id).ToListAsync(ct);
        var snapshots = guests.Select(g => {
            var gp = places.Where(x => x.GuestId == g.Id).ToArray(); var pp = people.Where(x => x.GuestId == g.Id).ToArray();
            var sp = seats.Where(x => gp.Any(p => p.Id == x.PlaceId)).ToArray(); var rsvp = rsvps.SingleOrDefault(x => x.GuestId == g.Id);
            var protectedPlaces = gp.Count(x => x.ParticipantId != null || sp.Any(y => y.PlaceId == x.Id));
            var gj = jobs.Where(x => x.PlanningGuestId == g.Id).ToArray();
            return new ImportGuestSnapshot(g.Id, null, g.Party!.RecipientName, g.Party.Honorific, g.Slots.Count(s => s.ArchivedAt == null),
                g.Party.Side, g.Party.Group, g.Party.Phone, g.Party.Email, g.Party.Note, g.Version, sp.Length > 0,
                gj.Any(x => x.SentAt != null || x.ProviderAcceptedAt != null || x.Status is "PENDING" or "SENDING"), rsvp != null,
                Math.Max(rsvp?.ConfirmedPartySize ?? 0, pp.Count(x => x.AttendanceStatus == "ATTENDING")), protectedPlaces,
                PlanningImportChecks.Hash(new { gp, pp, sp, rsvp, partyHash = partyHashes.GetValueOrDefault(g.WeddingGuestId), jobs = gj.Select(x => new { x.Id, x.Status, x.SentAt, x.ProviderAcceptedAt }) }));
        }).ToList();
        if (weddingWide && db.ReceptionContext?.Enabled == true)
        {
            var allocatedWgIds = guests.Select(g => g.WeddingGuestId).ToHashSet();
            var unallocatedWgs = await db.Set<Party>().AsNoTracking()
                .Where(w => w.WeddingId == weddingId && w.ArchivedAt == null && !allocatedWgIds.Contains(w.Id))
                .ToListAsync(ct);
            foreach (var wg in unallocatedWgs)
                snapshots.Add(new ImportGuestSnapshot(wg.Id, null, wg.RecipientName, wg.Honorific, 0,
                    wg.Side, wg.Group, wg.Phone, wg.Email, wg.Note, wg.Version));
        }
        return snapshots;
    }

    private async Task<IReadOnlyList<PlanningImportRowCheck>> MatchWithCompanionsAsync(Guid weddingId,
        IReadOnlyList<PlanningRow?> rows, IReadOnlyList<ImportGuestSnapshot> existing, CancellationToken ct)
    {
        var baseChecks = PlanningImportChecks.Match(rows, existing);
        if (db.CurrentReceptionId.HasValue) return baseChecks;
        var companions = await (from p in db.Set<InvitationSlot>().AsNoTracking()
            join g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on p.GuestId equals g.Id
            join wg in db.Set<Party>().AsNoTracking() on g.WeddingGuestId equals wg.Id
            where g.WeddingId == weddingId && g.ArchivedAt == null && p.Role == "COMPANION"
            select new { FullName = (p.PersonGuest == null ? p.DisplayLabel : p.PersonGuest.FullName), LeadName = wg.RecipientName, g.WeddingGuestId }).ToListAsync(ct);
        if (companions.Count == 0) return baseChecks;
        var companionByName = companions.GroupBy(c => PlanningImportMatching.NameKey(c.FullName))
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.First());
        var rowMap = rows.OfType<PlanningRow>().ToDictionary(r => r.RowNumber);
        return baseChecks.Select(check =>
        {
            if (!rowMap.TryGetValue(check.RowNumber, out var row)) return check;
            var key = PlanningImportMatching.NameKey(row.RecipientName);
            if (!companionByName.TryGetValue(key, out var match)) return check;
            var reasons = check.Reasons.Contains("MATCHES_EXISTING_COMPANION")
                ? check.Reasons : [.. check.Reasons, "MATCHES_EXISTING_COMPANION"];
            return check with
            {
                Status = "NEED_DECISION",
                Reasons = reasons,
                Matches = check.Matches.Count > 0 ? check.Matches : [new(match.WeddingGuestId, null, $"{match.FullName} (đi cùng {match.LeadName})", [])],
                MatchCount = Math.Max(check.MatchCount, 1)
            };
        }).ToList();
    }

    private Dictionary<Guid, int> receptionDefaults = [];
    private async Task LoadReceptionDefaults(Guid weddingId, CancellationToken ct) => receptionDefaults = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().Where(r => r.WeddingId == weddingId).ToDictionaryAsync(r => r.Id, r => r.DefaultPartySlots, ct);
    private string DefaultsHash => string.Join(";", receptionDefaults.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"));
    private IReadOnlyList<PlanningImportReceptionAllocation> ResolveAllocations(PlanningRow row, IReadOnlyList<Guid>? defaultReceptionIds)
    {
        if (db.CurrentReceptionId is { } scopedId)
            return [new(scopedId, row.ExpectedPeople ?? receptionDefaults.GetValueOrDefault(scopedId, 1))];
        if (row.ReceptionAllocations is not null)
            return row.ReceptionAllocations;
        if (defaultReceptionIds is { Count: > 0 })
            return defaultReceptionIds.Distinct().Select(id => new PlanningImportReceptionAllocation(id, row.ExpectedPeople ?? receptionDefaults.GetValueOrDefault(id, 1))).ToArray();
        return db.ReceptionContext?.Enabled == true ? [] : [new(Guid.Empty, row.ExpectedPeople ?? 1)];
    }

    public async Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await LoadReceptionDefaults(weddingId, ct);
        var guests = await ImportSnapshot(weddingId, ct);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        var receptionCapacities = await GuestCapacity.RemainingByReceptionAsync(db, weddingId, ct);
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var token = PreviewProtector.Protect(JsonSerializer.Serialize(new ImportPreviewStamp(weddingId,
            PlanningImportChecks.RowsHash(input), PlanningImportChecks.SnapshotHash(guests, remaining) + DefaultsHash + ":" + await GuestCapacity.Remaining(db, weddingId, ct), expires, db.CurrentReceptionId)));
        var updates = PlanUpdates(input, guests);
        CheckImportContacts(input, guests, updates);
        var proposedPlaces = input.Rows!.Sum(x => ResolveAllocations(x!, input.DefaultReceptionIds).Sum(a => a.ExpectedPeople));
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct);
        var reused = await PlanReusedAllocations(weddingId, input, checks, ct);
        updates.Checks.AddRange(reused.GroupBy(p => p.Row).Select(group => new PlanningImportUpdateCheck(group.Key, group.First().Party.Id,
            ["receptions"], group.All(p => p.Delta == 0), group.Sum(p => p.Delta), [], [], group.ToDictionary(p => p.ReceptionId, p => p.Delta))));
        var result = new PlanningImportPreview(token, expires, checks, updates.Errors, remaining,
            proposedPlaces, updates.Checks, await GuestCapacity.Remaining(db, weddingId, ct), receptionCapacities);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<IReadOnlyList<PlanningImportRowCheck>> ValidateImportPreview(Guid weddingId, PlanningImport input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.PreviewToken)) throw Rule("IMPORT_CHECK_REQUIRED", "Kiểm tra danh sách trước khi xác nhận import.");
        ImportPreviewStamp stamp;
        try { stamp = JsonSerializer.Deserialize<ImportPreviewStamp>(PreviewProtector.Unprotect(input.PreviewToken))!; }
        catch (Exception error) when (error is CryptographicException or JsonException or ArgumentException)
        { throw Conflict("PREVIEW_STALE"); }
        if (stamp is null || stamp.WeddingId != weddingId || stamp.ReceptionId != db.CurrentReceptionId || stamp.ExpiresAt <= DateTimeOffset.UtcNow || stamp.RowsHash != PlanningImportChecks.RowsHash(input))
            throw Conflict("PREVIEW_STALE");
        await LoadReceptionDefaults(weddingId, ct);
        var guests = await ImportSnapshot(weddingId, ct, lockRows: true);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        if (stamp.SnapshotHash != PlanningImportChecks.SnapshotHash(guests, remaining) + DefaultsHash + ":" + await GuestCapacity.Remaining(db, weddingId, ct)) throw Conflict("PREVIEW_STALE");
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct);
        var rowNumbers = checks.Select(x => x.RowNumber).ToHashSet();
        var decisions = input.Decisions;
        if (decisions is null || decisions.Any(x => x is null) || decisions.Count != input.Rows!.Count || decisions.Select(x => x.RowNumber).Distinct().Count() != decisions.Count ||
            decisions.Any(x => x.Action is not ("SKIP" or "CREATE_SEPARATE" or "UPDATE" or "ALLOCATE_EXISTING") || !rowNumbers.Contains(x.RowNumber)))
            throw Rule("IMPORT_DECISION_REQUIRED", "Chọn tạo riêng, cập nhật hoặc bỏ qua cho từng dòng.");
        return checks;
    }
    public async Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, Guid key, CreatePlanningGuest input,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        if (input.ExpectedPeople == 0)
        {
            await LoadReceptionDefaults(weddingId, ct);
            input = input with { ExpectedPeople = db.CurrentReceptionId is { } recId ? receptionDefaults.GetValueOrDefault(recId, 1) : 1 };
        }

        var prior = await db.Set<PlanningRequestReceipt>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
            var priorResult = ReadCreateResult(prior.ResultJson);
            var priorGuest = await Guests(db.Set<ReceptionInvitation>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == priorResult.GuestId && x.ArchivedAt == null)).SingleOrDefaultAsync(ct)
                ?? throw Missing("GUEST_NOT_FOUND");
            return new(priorGuest with { PossibleDuplicate = priorResult.PossibleDuplicate }, true);
        }

        if (groupScope is not null && (groupScope.Count == 0 || !groupScope.Contains(input.Group)))
            throw Missing("GROUP_NOT_FOUND");
        await RequireUniqueContacts(weddingId, input.Phone, input.Email, null, ct);
        await GuestCapacity.Require(db, weddingId, input.ExpectedPeople, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, input.ExpectedPeople, ct);

        var possibleDuplicate = await HasPossibleDuplicateAsync(weddingId, input.RecipientName, input.Phone,
            null, groupScope, ct);
        var batch = new PlanningRequestReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        var guest = AddGuest(weddingId, input);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_guests", guest.Id, "GUEST_CREATED", actorId,
            metadata: JsonSerializer.Serialize(new { guest.ExpectedPeople, guest.Party!.Side, guest.Party.Group })));
        await db.SaveChangesAsync(ct);
        var result = await Guests(db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guest.Id)).SingleAsync(ct);
        batch.ResultJson = JsonSerializer.Serialize(new { guestId = guest.Id, possibleDuplicate });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(result with { PossibleDuplicate = possibleDuplicate });
    }

    public async Task<ArchivePlanningGuestResult> ArchiveAsync(Guid weddingId, Guid guestId, int expectedVersion,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        if (await GuestLifecyclePersistence.Published(db, weddingId, guest.WeddingGuestId, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(guest.Party!.Group)) throw Missing("GUEST_NOT_FOUND");
        if (guest.ArchivedAt is { } archivedAt)
            return new(guest.Id, guest.Version, archivedAt);
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (await db.Set<PlanningCheckIn>().AnyAsync(x => x.GuestId == guestId, ct))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "GUEST_ALREADY_CHECKED_IN",
                "Không thể lưu trữ khách đã check-in. Hãy xử lý check-in trước.");

        guest.ArchivedAt = DateTimeOffset.UtcNow;
        foreach (var slot in guest.Slots.Where(s => s.ArchivedAt == null)) slot.ArchivedAt = guest.ArchivedAt;
        guest.InvitationToken = null;
        guest.Version++;
        var placeIds = await db.Set<InvitationSlot>().Where(x => x.GuestId == guestId).Select(x => x.Id).ToArrayAsync(ct);
        var assignments = await db.Set<PlanningSeatAssignment>().Where(x => placeIds.Contains(x.PlaceId)).ToListAsync(ct);
        if (assignments.Count > 0)
        {
            db.RemoveRange(assignments);
            var plan = await db.Set<PlanningSeatingPlan>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
            if (plan is not null) plan.Version++;
        }
        var queuedInvitations = await db.InvitationSendJobs.Where(x => x.PlanningGuestId == guestId &&
            (x.Status == "PENDING" || x.Status == "SENDING")).ToListAsync(ct);
        foreach (var job in queuedInvitations)
        {
            job.Status = "FAILED";
            job.LastErrorCode = "GUEST_ARCHIVED";
            job.LeaseId = null;
            job.LeaseUntil = null;
        }
        var reminders = await db.Set<PlanningRsvpReminder>().Where(x => x.GuestId == guestId &&
            (x.Status == PlanningRsvpReminder.Pending || x.Status == PlanningRsvpReminder.Sending)).ToListAsync(ct);
        foreach (var reminder in reminders) reminder.Cancel("GUEST_ARCHIVED");
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_guests", guestId, "GUEST_ARCHIVED", actorId,
            metadata: JsonSerializer.Serialize(new { previousVersion = expectedVersion, version = guest.Version })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(guest.Id, guest.Version, guest.ArchivedAt.Value);
    }

    public async Task<PlanningGuestDto> UpdateAsync(Guid weddingId, Guid guestId, UpdatePlanningGuest input, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var wg = guest.Party!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(wg.Group)) throw Missing("GUEST_NOT_FOUND");
        if (guest.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (scopeIds is not null && input.Group != wg.Group && !scopeIds.Contains(input.Group))
            throw Missing("GUEST_NOT_FOUND");
        var changedPhone = PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(wg.Phone);
        var changedEmail = PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(wg.Email);
        await RequireUniqueContacts(weddingId, changedPhone ? input.Phone : null, changedEmail ? input.Email : null, wg.Id, ct);
        if ((wg.RecipientName != input.RecipientName.Trim() || wg.Honorific != Optional(input.Honorific)) && await GuestLifecyclePersistence.Published(db, weddingId, wg.Id, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        var oldName = wg.RecipientName;
        wg.RecipientName = PlanningText.Clean(input.RecipientName);
        wg.Honorific = Optional(input.Honorific);
        wg.Side = input.Side;
        wg.Group = input.Group;
        wg.Phone = Optional(input.Phone);
        wg.Note = Optional(input.Note);
        wg.Email = Optional(input.Email);
        wg.UpdatedAt = DateTimeOffset.UtcNow;
        guest.Version++;
        await SyncPrimaryName(guest, oldName, ct);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_guests", guestId, "GUEST_UPDATED", actorId, metadata:
            JsonSerializer.Serialize(new { previousVersion = input.ExpectedVersion, version = guest.Version, fields = new[] { "recipientName", "honorific", "side", "group", "phone", "email", "note" } })));
        await db.SaveChangesAsync(ct);
        var result = await Guests(db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId)).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.Party).LoadAsync(ct);
        var wg = guest.Party!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(wg.Group)) throw Missing("GUEST_NOT_FOUND");

        if (guest.ArchivedAt is null)
        {
            if (guest.Version != expectedVersion + 1) throw Conflict("GUEST_NOT_ARCHIVED");
            var replay = await Guests(db.Set<ReceptionInvitation>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId)).SingleAsync(ct);
            return replay;
        }
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");

        await RequireUniqueContacts(weddingId, wg.Phone, wg.Email, wg.Id, ct);
        var restoredAllocation = (await GuestCapacity.Allocations(db, weddingId, ct, includeArchived: true))[guest.Id];
        await GuestCapacity.Require(db, weddingId, restoredAllocation, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, restoredAllocation, ct);

        await db.Entry(guest).Collection(x => x.Slots).Query().IgnoreQueryFilters().LoadAsync(ct);
        var archivedAt = guest.ArchivedAt;
        foreach (var slot in guest.Slots.Where(s => s.ArchivedAt == archivedAt)) slot.ArchivedAt = null;
        guest.ArchivedAt = null;
        // Archival revokes the old public link. Restoring creates a fresh token; callers must share the returned link.
        guest.InvitationToken = InvitationToken.Generate();
        guest.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_guests", guestId, "GUEST_RESTORED", actorId,
            metadata: JsonSerializer.Serialize(new { previousVersion = expectedVersion, version = guest.Version })));
        await db.SaveChangesAsync(ct);
        var result = await Guests(db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId)).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningImportOutcome> ImportAsync(Guid weddingId, Guid key, PlanningImport input, Guid actorId, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var prior = await db.Set<PlanningRequestReceipt>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
            return new(JsonSerializer.Deserialize<PlanningImportResult>(prior.ResultJson)!, [], true);
        }
        var checks = (await ValidateImportPreview(weddingId, input, ct)).ToDictionary(x => x.RowNumber);
        var decisions = input.Decisions!.ToDictionary(x => x.RowNumber, x => x.Action);
        var selected = input.Rows!.Where(x => decisions[x!.RowNumber] == "CREATE_SEPARATE").ToArray();
        var reused = await PlanReusedAllocations(weddingId, input, checks.Values.ToArray(), ct);
        await LoadReceptionDefaults(weddingId, ct);
        var guests = await ImportSnapshot(weddingId, ct);
        var updates = PlanUpdates(input, guests);
        CheckImportContacts(input, guests, updates);
        if (updates.Errors.Count > 0) return new(null, updates.Errors);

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
        var totalCreatedPlaces = rowAllocations.Values.SelectMany(a => a).Sum(a => a.ExpectedPeople);
        var delta = totalCreatedPlaces + updates.Plans.Sum(x => x.Plan.After.ExpectedPeople - x.Plan.Before.ExpectedPeople) + reused.Sum(p => p.Delta);
        var reusedDeltas = reused.Select(p => (p.ReceptionId, p.Delta))
            .Concat(rowAllocations.Values.SelectMany(a => a).Select(a => (a.ReceptionId, Delta: a.ExpectedPeople)))
            .GroupBy(p => p.ReceptionId).ToDictionary(g => g.Key, g => g.Sum(p => p.Delta));
        foreach (var update in updates.Plans)
        {
            var receptionId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == update.Plan.Before.Id)
                .Select(g => EF.Property<Guid?>(g, "ReceptionId")).SingleAsync(ct) ?? Guid.Empty;
            reusedDeltas[receptionId] = reusedDeltas.GetValueOrDefault(receptionId) + update.Plan.After.ExpectedPeople - update.Plan.Before.ExpectedPeople;
        }
        if (reusedDeltas.Remove(Guid.Empty, out var legacyReuseDelta)) await GuestCapacity.Require(db, weddingId, legacyReuseDelta, ct);
        await GuestCapacity.RequireForReceptionsAsync(db, weddingId, reusedDeltas, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, Math.Max(0, delta), ct);
        var batch = new PlanningRequestReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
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
                RecipientName = PlanningText.Clean(r.RecipientName), Honorific = Optional(r.Honorific),
                Side = string.IsNullOrEmpty(r.Side) ? "UNSPECIFIED" : r.Side,
                Group = r.Group ?? PlanningGroupKind.OTHER,
                Phone = Optional(r.Phone), Email = Optional(r.Email), Note = Optional(r.Note),
                InvitationToken = InvitationToken.Generate()
            };
            db.Add(wg);
            if (allocations.Count == 0)
            {
                items.Add(new(r.RowNumber, wg.Id, 0));
            }
            else
            {
                foreach (var alloc in allocations)
                {
                    var guest = AddGuest(weddingId, new CreatePlanningGuest(r.RecipientName!, r.Honorific,
                        alloc.ExpectedPeople, wg.Side, wg.Group, r.Phone, r.Note, r.Email), wg.Id);
                    if (!db.CurrentReceptionId.HasValue)
                        db.Entry(guest).Property("ReceptionId").CurrentValue = alloc.ReceptionId == Guid.Empty ? null : alloc.ReceptionId;
                    items.Add(new(r.RowNumber, guest.Id, guest.ExpectedPeople));
                }
            }
            foreach (var reason in checks[r.RowNumber].Reasons)
                warnings.Add(new(r.RowNumber, "recipientName", reason, "Đã tạo lời mời riêng theo lựa chọn của bạn."));
        }
        var skipped = input.Rows!.Where(x => decisions[x!.RowNumber] == "SKIP").Select(x => new PlanningSkippedRow(x!.RowNumber)).ToArray();
        var updated = new List<PlanningImportedRow>(); var unchanged = new List<PlanningImportedRow>();
        var tasks = new List<PlanningImportTaskDto>();
        foreach (var allocation in reused) updated.Add(await ApplyReusedAllocation(weddingId, allocation, ct));
        foreach (var update in updates.Plans)
        {
            var plan = update.Plan;
            var item = new PlanningImportedRow(update.Row, plan.Before.Id!.Value, plan.After.ExpectedPeople, plan.Fields.Length == 0 ? "NO_CHANGE" : "UPDATE");
            if (plan.Fields.Length == 0) { unchanged.Add(item); continue; }
            await ApplyImportUpdate(weddingId, plan, actorId, ct);
            updated.Add(item);
            foreach (var warning in plan.Warnings.GroupBy(x => x.Code).Select(x => x.First()))
            {
                var task = new PlanningImportTask { Id = Guid.NewGuid(), WeddingId = weddingId, GuestId = item.GuestId,
                    ImportId = batch.Id, Kind = warning.Code, Reason = warning.Message };
                db.Add(task); tasks.Add(TaskDto(task, plan.After.RecipientName)); warnings.Add(warning);
            }
        }
        var result = new PlanningImportResult(batch.Id, items.Count, items.Sum(x => x.ExpectedPeople), items, warnings, skipped.Length, skipped, updated.Count, unchanged.Count, updated, unchanged, tasks);
        batch.ResultJson = JsonSerializer.Serialize(result);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_request_receipts", batch.Id, "GUESTS_IMPORTED", actorId,
            metadata: JsonSerializer.Serialize(new { guestCount = items.Count, expectedPeople = result.CreatedPlaceCount,
                warningCount = warnings.Count, skippedCount = skipped.Length,
                rows = input.Decisions!.Select(x => new { x.RowNumber, x.Action }) })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(result, []);
    }

    private IQueryable<PlanningGuestDto> Guests(IQueryable<ReceptionInvitation> source) =>
        source.Select(g => new PlanningGuestDto(g.Id, g.Version, g.Party!.RecipientName, g.Party.Honorific,
            g.Slots.Count(s => s.ArchivedAt == null), g.Party.Side, g.Party.Group, g.Party.Phone, g.Party.Note, g.Party.Email,
            g.InvitationToken == null ? null : "/invite/" + g.InvitationToken, g.ArchivedAt, false, null, EF.Property<Guid?>(g, "ReceptionId"), null, null, g.WeddingGuestId));

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : PlanningText.Clean(value);

    private ReceptionInvitation AddGuest(Guid weddingId, CreatePlanningGuest input, Guid? weddingGuestId = null)
    {
        var party = weddingGuestId.HasValue ? db.Set<Party>().Local.Single(x => x.Id == weddingGuestId) : new Party
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, RecipientName = PlanningText.Clean(input.RecipientName),
            Honorific = Optional(input.Honorific), Side = input.Side, Group = input.Group,
            Phone = Optional(input.Phone), Email = Optional(input.Email), Note = Optional(input.Note),
            InvitationToken = InvitationToken.Generate()
        };
        if (!weddingGuestId.HasValue) db.Add(party);
        if (party.LeaderGuestId is null)
        {
            var leader = new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                FullName = PlanningText.Clean(input.RecipientName), Phone = Optional(input.Phone), Email = Optional(input.Email) };
            db.Add(leader); party.LeaderGuestId = leader.Id;
        }
        var invitation = new ReceptionInvitation
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, WeddingGuestId = party.Id, Party = party,
            InvitationToken = InvitationToken.Generate()
        };
        invitation.Resize(input.ExpectedPeople);
        var first = invitation.Slots[0]; first.PersonGuestId = party.LeaderGuestId; first.Register("PRIMARY");
        first.PersonGuest = db.Set<Guest>().Local.FirstOrDefault(x => x.Id == party.LeaderGuestId);
        db.Add(invitation);
        return invitation;
    }

    public Task<PlanningGuestPage> ListAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.PlanningGroupKind? group, CancellationToken ct) =>
        ListScopedAsync(weddingId, page, pageSize, search, side, group, ct, null);

    public Task<IReadOnlyList<PlanningGroupKind>> ListGroupsAsync(Guid weddingId, CancellationToken ct,
        IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        IReadOnlyList<PlanningGroupKind> groups = Enum.GetValues<PlanningGroupKind>()
            .Where(x => groupScope is null || groupScope.Contains(x)).ToArray();
        return Task.FromResult(groups);
    }

    public async Task<PlanningGuestPage> ListScopedAsync(Guid weddingId, int page, int pageSize, string? search, string? side, InviteMe.Domain.Guests.PlanningGroupKind? group, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)
        => await ListByArchiveStatusAsync(weddingId, page, pageSize, search, side, group, false, ct, groupScope);

    public async Task<PlanningGuestPage> ListByArchiveStatusAsync(Guid weddingId, int page, int pageSize, string? search,
        string? side, InviteMe.Domain.Guests.PlanningGroupKind? group, bool archivedOnly, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope)
    {
        var query = db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId &&
            (archivedOnly ? x.ArchivedAt != null : x.ArchivedAt == null));
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) query = query.Where(_ => false);
            else { var scopedIds = groupScope.ToArray(); query = query.Where(x => scopedIds.Contains(x.Party!.Group)); }
        }
        if (!string.IsNullOrWhiteSpace(search)) { var text = search.Trim().ToUpper(); query = query.Where(x => x.Party!.RecipientName.ToUpper().Contains(text)); }
        if (side is not null) query = query.Where(x => x.Party!.Side == side);
        if (group is not null) query = query.Where(x => x.Party!.Group == group);
        var count = await query.CountAsync(ct);
        return new(await Guests(query.OrderBy(x => x.Party!.RecipientName).ThenBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct), page, pageSize, count);
    }

    public async Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct)
        => await DetailWithArchiveAsync(weddingId, guestId, false, ct);

    public async Task<PlanningGuestDetail> DetailWithArchiveAsync(Guid weddingId, Guid guestId, bool includeArchived, CancellationToken ct)
    {
        var query = db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId);
        if (!includeArchived) query = query.Where(x => x.ArchivedAt == null);
        var guest = await Guests(query).SingleOrDefaultAsync(ct) ?? throw Missing("GUEST_NOT_FOUND");
        var places = await (from place in db.Set<InvitationSlot>().AsNoTracking() where place.GuestId == guestId
            join p in db.Set<InvitationSlot>() on place.ParticipantId equals (Guid?)p.Id into people
            from p in people.DefaultIfEmpty() orderby place.Position
            select new PlanningPlaceDto(place.Id, p == null ? null : new PlanningPersonDto(p.Id, (p.PersonGuest == null ? p.DisplayLabel : p.PersonGuest.FullName), p.Role, p.AttendanceStatus))).ToListAsync(ct);
        var rsvpStatus = await db.Set<PlanningRsvp>().AsNoTracking().Where(x => x.GuestId == guestId)
            .Select(x => x.Status).SingleOrDefaultAsync(ct);
        return new(guest with { RsvpStatus = rsvpStatus }, places);
    }

    private async Task<bool> HasPossibleDuplicateAsync(Guid weddingId, string recipientName, string? phone,
        Guid? excludingGuestId, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope, CancellationToken ct)
    {
        var nameKey = PlanningText.Key(recipientName);
        var phoneKey = PlanningText.PhoneKey(phone);
        if (nameKey.Length == 0 && phoneKey.Length == 0) return false;
        var query = db.Set<Party>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) return false;
            var scopedGroups = groupScope.ToArray();
            query = query.Where(x => scopedGroups.Contains(x.Group));
        }
        if (excludingGuestId is { } id) query = query.Where(x => x.Id != id);
        var existing = await query.Select(x => new { x.RecipientName, x.Phone }).ToListAsync(ct);
        return existing.Any(x => PlanningText.Key(x.RecipientName) == nameKey ||
            (phoneKey.Length > 0 && x.Phone != null && PlanningText.PhoneKey(x.Phone) == phoneKey));
    }

    private static (Guid GuestId, bool PossibleDuplicate) ReadCreateResult(string resultJson)
    {
        using var document = JsonDocument.Parse(resultJson);
        if (document.RootElement.ValueKind == JsonValueKind.String)
            return (document.RootElement.GetGuid(), false); // Backward compatibility with existing idempotency rows.
        var root = document.RootElement;
        return (root.GetProperty("guestId").GetGuid(), root.GetProperty("possibleDuplicate").GetBoolean());
    }

    public async Task<WeddingGuestListPage> ListWeddingGuestsAsync(Guid weddingId, int page, int pageSize,
        string? search, string? side, PlanningGroupKind? group, Guid? receptionId, string? status,
        CancellationToken ct, IReadOnlySet<PlanningGroupKind>? groupScope = null)
    {
        var receptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
            .OrderBy(r => r.Type).ThenBy(r => r.CreatedAt)
            .ToListAsync(ct);

        var commonDeadline = await db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == weddingId).Select(s => s.RsvpDeadline).SingleOrDefaultAsync(ct);
        var wgQuery = db.Set<Party>().AsNoTracking()
            .Where(w => w.WeddingId == weddingId && w.ArchivedAt == null);
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) wgQuery = wgQuery.Where(_ => false);
            else { var scoped = groupScope.ToArray(); wgQuery = wgQuery.Where(w => scoped.Contains(w.Group)); }
        }
        if (side is not null) wgQuery = wgQuery.Where(w => w.Side == side);
        if (group is not null) wgQuery = wgQuery.Where(w => w.Group == group);
        var wgs = await wgQuery.OrderBy(w => w.RecipientName).ThenBy(w => w.Id).ToListAsync(ct);
        var wgIds = wgs.Select(w => w.Id).ToArray();
        var pgs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && wgIds.Contains(g.WeddingGuestId))
            .Select(g => new
            {
                g.Id,
                g.WeddingGuestId,
                ExpectedPeople = g.Slots.Count(s => s.ArchivedAt == null),
                g.InvitationToken, g.Version,
                ReceptionId = EF.Property<Guid?>(g, "ReceptionId")
            })
            .ToListAsync(ct);
        var pgIds = pgs.Select(g => g.Id).ToArray();
        var rsvps = await db.Set<PlanningRsvp>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && pgIds.Contains(r.GuestId))
            .ToDictionaryAsync(r => r.GuestId, ct);
        var participants = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(p => pgIds.Contains(p.GuestId) && p.ParticipantId != null)
            .OrderBy(p => p.Role == "PRIMARY" ? 0 : 1).ThenBy(p => p.Id)
            .ToListAsync(ct);
        var places = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(pl => pgIds.Contains(pl.GuestId) && pl.ArchivedAt == null)
            .OrderBy(pl => pl.Position)
            .ToListAsync(ct);
        var sentPgIds = (await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.WeddingId == weddingId && j.PlanningGuestId != null && pgIds.Contains(j.PlanningGuestId.Value) &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
            .Select(j => j.PlanningGuestId!.Value)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        var locks = (await db.Set<PlanningRsvpLock>().IgnoreQueryFilters().Where(l => l.WeddingId == weddingId && pgIds.Contains(l.GuestId)).Select(l => l.GuestId).ToListAsync(ct)).ToHashSet();
        var archivedPublishedParties = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == weddingId && wgIds.Contains(g.WeddingGuestId) &&
            (db.Set<InviteMe.Domain.Weddings.WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") && r.RsvpOpensAt <= DateTimeOffset.UtcNow)
             || db.Set<PlanningRsvp>().IgnoreQueryFilters().Any(r => r.GuestId == g.Id) || db.Set<PlanningCheckIn>().IgnoreQueryFilters().Any(c => c.GuestId == g.Id)))
            .Select(g => g.WeddingGuestId).Distinct().ToListAsync(ct)).ToHashSet();
        var checkedIn = (await db.Set<PlanningCheckIn>().IgnoreQueryFilters().Where(c => c.WeddingId == weddingId && pgIds.Contains(c.GuestId)).Select(c => c.GuestId).Distinct().ToListAsync(ct)).ToHashSet();
        var pgsByWg = pgs.ToLookup(g => g.WeddingGuestId);
        var peopleByPg = participants.ToLookup(p => p.GuestId);
        var placesByPg = places.ToLookup(pl => pl.GuestId);

        var identities = await db.Set<Guest>().AsNoTracking().Where(p => p.WeddingId == weddingId && wgIds.Contains(p.PartyId) && p.ArchivedAt == null).ToListAsync(ct);
        WeddingGuestRowDto BuildRow(Party w)
        {
            var guestPgs = pgsByWg[w.Id].ToList();
            var recStatuses = receptions.Select(rec =>
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null) return new WeddingGuestReceptionStatusDto(rec.Id, rec.Type.ToString(), null, 0, null, 0, 0, null, false, "NOT_INVITED", rec.RsvpDeadline ?? commonDeadline);
                rsvps.TryGetValue(pg.Id, out var rsvp);
                var slots = placesByPg[pg.Id].ToList();
                var yes = slots.Count(s => s.AttendanceStatus == "ATTENDING");
                var maybe = slots.Count(s => s.AttendanceStatus == "MAYBE");
                var declined = slots.Count(s => s.AttendanceStatus == "DECLINED");
                var answer = yes > 0 ? "ATTENDING" : maybe > 0 ? "MAYBE" : declined > 0 ? "DECLINED" : rsvp is not null ? "PENDING" : null;
                var phase = rec.RsvpPhase(DateTimeOffset.UtcNow, commonDeadline);
                if (phase == "OPEN" && locks.Contains(pg.Id)) phase = "LOCKED";
                return new WeddingGuestReceptionStatusDto(rec.Id, rec.Type.ToString(), pg.Id, pg.ExpectedPeople, answer, yes, maybe,
                    pg.InvitationToken == null ? null : "/invite/" + pg.InvitationToken, sentPgIds.Contains(pg.Id), phase, rec.RsvpDeadline ?? commonDeadline,
                    slots.Count(s => s.PersonGuestId == null), slots.Count(s => s.PersonGuestId == null && s.AttendanceStatus == "ATTENDING"), pg.Version, locks.Contains(pg.Id), declined);
            }).ToArray();

            // Build deduplicated member matrix across receptions, using real identities only
            var memberGroups = new Dictionary<string, (string FullName, string Role, Dictionary<Guid, string> ByRec)>();
            foreach (var person in identities.Where(p => p.PartyId == w.Id))
                memberGroups[person.Id.ToString()] = (person.FullName, person.Id == w.LeaderGuestId ? "PRIMARY" : "COMPANION", new Dictionary<Guid, string>());
            foreach (var rec in receptions)
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null) continue;
                rsvps.TryGetValue(pg.Id, out var rsvp);
                foreach (var p in peopleByPg[pg.Id].Where(p => p.PersonGuestId.HasValue))
                {
                    var key = p.PersonGuestId?.ToString() ?? $"SLOT:{rec.Id}:{p.Id}";
                    if (!memberGroups.TryGetValue(key, out var entry))
                    {
                        entry = (string.IsNullOrWhiteSpace(p.FullName) ? $"Khách đi cùng {p.Position}" : p.FullName, p.PersonGuestId.HasValue ? p.Role : "UNASSIGNED", new Dictionary<Guid, string>());
                        memberGroups[key] = entry;
                    }
                    var effectiveStatus = p.AttendanceStatus;
                    entry.ByRec[rec.Id] = effectiveStatus;
                }
            }
            var members = memberGroups.OrderBy(kvp => kvp.Value.Role == "PRIMARY" ? 0 : 1).ThenBy(kvp => kvp.Value.FullName).ThenBy(kvp => kvp.Key).Select(kvp =>
                new WeddingGuestMemberDto(kvp.Key, kvp.Value.FullName, kvp.Value.Role, kvp.Value.ByRec)).ToArray();

            return new WeddingGuestRowDto(
                w.Id, w.Version, w.RecipientName, w.Honorific, w.Side, w.Group, w.Phone, w.Email, w.Note,
                recStatuses.Sum(r => r.ExpectedPeople),
                recStatuses.Sum(r => r.ConfirmedPartySize),
                recStatuses,
                members,
                w.InvitationToken == null ? null : "/invite/" + w.InvitationToken, archivedPublishedParties.Contains(w.Id), w.LeaderGuestId);
        }

        static bool IsIncompleteRsvp(WeddingGuestReceptionStatusDto r) =>
            r.PlanningGuestId != null && r.Phase is "OPEN" or "LOCKED" or "EXPIRED" && r.RsvpStatus is null or "PENDING";

        var allRows = wgs.Select(BuildRow).ToList();
        IEnumerable<WeddingGuestRowDto> scopedQuery = allRows;
        if (receptionId is { } rid)
            scopedQuery = scopedQuery.Where(x => x.Receptions.Any(r => r.ReceptionId == rid && r.PlanningGuestId != null));

        var scopedRows = scopedQuery.ToList();
        var scopedReceptions = scopedRows.SelectMany(r => r.Receptions)
            .Where(r => receptionId == null || r.ReceptionId == receptionId).ToList();
        var scopedPgIds = scopedReceptions.Where(r => r.PlanningGuestId.HasValue)
            .Select(r => r.PlanningGuestId!.Value).ToHashSet();
        var scopedSlots = places.Where(pl => scopedPgIds.Contains(pl.GuestId)).ToList();
        var totalSlots = scopedReceptions.Sum(r => r.ExpectedPeople);
        var confirmedSlots = scopedSlots.Count(s => s.AttendanceStatus == "ATTENDING");
        var maybeSlots = scopedSlots.Count(s => s.AttendanceStatus == "MAYBE");
        var declinedSlots = scopedSlots.Count(s => s.AttendanceStatus == "DECLINED");
        var pendingReceptions = scopedReceptions.Count(r => r.PlanningGuestId != null && r.RsvpStatus is null or "PENDING");
        var incompleteParties = scopedRows.Count(row => row.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && IsIncompleteRsvp(r)));
        var incompleteSlots = scopedReceptions.Where(IsIncompleteRsvp).Sum(r => r.ExpectedPeople);
        var uniqueAttending = scopedSlots.Where(s => s.AttendanceStatus == "ATTENDING" && s.PersonGuestId.HasValue)
            .Select(s => s.PersonGuestId!.Value).Distinct().Count();
        var summary = new WeddingGuestListSummaryDto(scopedRows.Count, scopedReceptions.Count(r => r.PlanningGuestId != null),
            totalSlots, confirmedSlots, confirmedSlots, maybeSlots, declinedSlots, pendingReceptions,
            scopedRows.Sum(r => r.Members.Count), incompleteParties, incompleteSlots, uniqueAttending);

        IEnumerable<WeddingGuestRowDto> filtered = scopedRows;
        if (!string.IsNullOrWhiteSpace(status))
        {
            filtered = status switch
            {
                "UNALLOCATED" => filtered.Where(x => x.Receptions.All(r => r.PlanningGuestId == null)),
                "INCOMPLETE_RSVP" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && IsIncompleteRsvp(r))),
                "PENDING" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.PlanningGuestId != null && r.RsvpStatus is null or "PENDING")),
                "ATTENDING" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.ConfirmedPartySize > 0)),
                "MAYBE" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.MaybePartySize > 0)),
                "DECLINED" => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.DeclinedPartySize > 0)),
                _ => filtered.Where(x => x.Receptions.Any(r => (receptionId == null || r.ReceptionId == receptionId) && r.RsvpStatus == status)),
            };
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            filtered = filtered.Where(r =>
                r.RecipientName.Contains(text, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(r.Honorific) && $"{r.Honorific} {r.RecipientName}".Contains(text, StringComparison.OrdinalIgnoreCase))
                || r.Members.Any(m => m.FullName.Contains(text, StringComparison.OrdinalIgnoreCase))
                || (r.Phone?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || (r.Email?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        var filteredList = filtered.ToList();
        var filteredSlots = filteredList.Sum(row => row.Receptions
            .Where(r => receptionId == null || r.ReceptionId == receptionId)
            .Sum(r => r.ExpectedPeople));
        var archivedPartiesQuery = db.Set<Party>().AsNoTracking()
            .Where(w => w.WeddingId == weddingId && w.ArchivedAt != null);
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) archivedPartiesQuery = archivedPartiesQuery.Where(_ => false);
            else { var scopedGroups = groupScope.ToArray(); archivedPartiesQuery = archivedPartiesQuery.Where(w => scopedGroups.Contains(w.Group)); }
        }
        var archivedParties = await archivedPartiesQuery.CountAsync(ct);
        summary = summary with { FilteredSlots = filteredSlots, ArchivedParties = archivedParties };
        var paged = filteredList.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        return new(summary, paged, page, pageSize, filteredList.Count);
    }

    public async Task<WeddingGuestRowDto> SetWeddingGuestReceptionsAsync(Guid weddingId, Guid weddingGuestId,
        SetWeddingGuestReceptions input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var wg = await db.Set<Party>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == weddingGuestId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");

        var activeReceptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
            .Select(r => r.Id).ToListAsync(ct);
        var activeSet = activeReceptions.ToHashSet();
        if (input.Allocations.Any(a => !activeSet.Contains(a.ReceptionId)))
            throw Missing("RECEPTION_NOT_FOUND");

        var existingPgs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.WeddingGuestId == weddingGuestId && g.ArchivedAt == null)
            .ToListAsync(ct);

        var existingByRec = existingPgs
            .Where(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue is not null)
            .ToDictionary(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue!.Value);
        var desiredByRec = input.Allocations.ToDictionary(a => a.ReceptionId, a => a.ExpectedPeople);
        if (input.ExpectedVersion is { } version && wg.Version != version) throw Conflict("GUEST_VERSION_CONFLICT");
        if (desiredByRec.Any(a => a.Value == 0 && !existingByRec.ContainsKey(a.Key))) throw Rule("INVALID_ALLOCATION", "Chỉ có thể giữ 0 suất cho một tiệc đã được mời; không tạo lời mời mới không có suất.");
        var published = await GuestLifecyclePersistence.Published(db, weddingId, weddingGuestId, ct);
        if (published && !existingByRec.Keys.ToHashSet().SetEquals(desiredByRec.Keys)) throw GuestLifecyclePersistence.IdentityLocked();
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
                deltasByRec[recId] = diff;
                totalDelta += diff;
            }
        }
        await GuestCapacity.RequireForReceptionsAsync(db, weddingId, deltasByRec, ct);
        if (totalDelta > 0)
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, totalDelta, ct);

        // Remove/archive unchecked receptions
        foreach (var (recId, pg) in existingByRec)
        {
            if (desiredByRec.ContainsKey(recId)) continue;
            if (await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == pg.Id, ct))
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                    InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "GUEST_ALREADY_CHECKED_IN",
                    "Không thể bỏ mời khách đã check-in khỏi tiệc này.");
            if (await (from seat in db.Set<PlanningSeatAssignment>().IgnoreQueryFilters() join slot in db.Set<InvitationSlot>().IgnoreQueryFilters() on seat.PlaceId equals slot.Id where slot.GuestId == pg.Id select seat).AnyAsync(ct)) throw Rule("SEATED_PLACE_LOCKED", "Hãy gỡ các chỗ đã xếp trước khi bỏ mời nhóm khỏi tiệc này.");
            pg.ArchivedAt = DateTimeOffset.UtcNow;
            foreach (var slot in pg.Slots.Where(s => s.ArchivedAt == null)) slot.ArchivedAt = pg.ArchivedAt;
            pg.InvitationToken = null;
            pg.Version++;
            var placeIds = await db.Set<InvitationSlot>().Where(x => x.GuestId == pg.Id).Select(x => x.Id).ToArrayAsync(ct);
            var assignments = await db.Set<PlanningSeatAssignment>().Where(x => placeIds.Contains(x.PlaceId)).ToListAsync(ct);
            if (assignments.Count > 0) db.RemoveRange(assignments);
        }

        // Create or update desired receptions
        foreach (var (recId, expected) in desiredByRec)
        {
            if (existingByRec.TryGetValue(recId, out var pg))
            {
                if (pg.ExpectedPeople != expected)
                {
                    var places = await db.Set<InvitationSlot>().Where(x => x.GuestId == pg.Id).OrderBy(x => x.Position).ToListAsync(ct);
                    if (expected < pg.ExpectedPeople)
                    {
                        var assigned = await (from s in db.Set<PlanningSeatAssignment>()
                            join p in db.Set<InvitationSlot>() on s.PlaceId equals p.Id where p.GuestId == pg.Id select p.Id).ToArrayAsync(ct);
                        var removeCount = Math.Max(0, places.Count - expected);
                        var checkedPlaces = await db.Set<PlanningCheckIn>().IgnoreQueryFilters().Where(c => c.GuestId == pg.Id).Select(c => c.PlaceId).ToArrayAsync(ct);
                        var removable = places.Where(x => x.ParticipantId is null && x.PersonGuestId == null && x.AttendanceStatus == "PENDING" && !assigned.Contains(x.Id) && !checkedPlaces.Contains(x.Id)).OrderByDescending(x => x.Position).Take(removeCount).ToArray();
                        if (removable.Length != removeCount)
                            throw Rule("PEOPLE_CONFLICT", "Không thể giảm suất đã gắn người hoặc xếp chỗ.");
                        foreach (var slot in removable) slot.ArchivedAt = DateTimeOffset.UtcNow;
                    }
                    else
                    {
                        var next = places.Count == 0 ? 1 : places.Max(x => x.Position) + 1;
                        for (var i = places.Count; i < expected; i++)
                            {
                                var added = new InvitationSlot { Id = Guid.NewGuid(), GuestId = pg.Id, WeddingId = pg.WeddingId,
                                    PartyId = pg.WeddingGuestId, Position = next++ };
                                pg.Slots.Add(added); db.Add(added);
                            }
                    }
                    pg.ExpectedPeople = expected;
                    pg.Version++;
                }
            }
            else
            {
                var created = AddGuest(weddingId, new CreatePlanningGuest(wg.RecipientName, wg.Honorific, expected, wg.Side, wg.Group, wg.Phone, wg.Note, wg.Email), wg.Id);
                db.Entry(created).Property("ReceptionId").CurrentValue = recId;
            }
        }

        wg.Version++; wg.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_guests", wg.Id, "GUEST_RECEPTIONS_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { allocations = input.Allocations })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var updatedPage = await ListWeddingGuestsAsync(weddingId, 1, 500, wg.RecipientName, null, null, null, null, ct);
        return await PartyRow(weddingId, weddingGuestId, ct);
    }

    public async Task<WeddingGuestRowDto> ToggleMemberReceptionAsync(Guid weddingId, Guid weddingGuestId,
        ToggleMemberReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        using var operationScope = db.ReceptionContext is { Enabled: true } execution ? execution.EnterReadScope(weddingId, input.ReceptionId) : null;
        await LockWedding(db, weddingId, ct);
        var party = await db.Set<Party>().SingleOrDefaultAsync(x => x.Id == weddingGuestId && x.WeddingId == weddingId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        if (!await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AnyAsync(x => x.Id == input.ReceptionId
            && x.WeddingId == weddingId && x.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct)) throw Missing("RECEPTION_NOT_FOUND");
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Slots)
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.WeddingGuestId == party.Id && x.ArchivedAt == null
                && EF.Property<Guid?>(x, "ReceptionId") == input.ReceptionId, ct);
        if (invitation is not null)
        {
            await GuestLifecyclePersistence.RequireMemberEdit(db, invitation, ct);
            if (await GuestLifecyclePersistence.Phase(db, invitation, ct) == "NOT_OPEN" && input.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED")
                throw Rule("INVITATION_NOT_PUBLISHED", "Trước phát hành, chỉ phân bổ người vào suất. Hãy phát hành lời mời trước khi ghi nhận RSVP.");
        }
        if (invitation is not null && input.ExpectedVersion is { } expected && invitation.Version != expected) throw Conflict("GUEST_VERSION_CONFLICT");
        if (invitation is null && await GuestLifecyclePersistence.Published(db, weddingId, party.Id, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        var createdInvitation = invitation is null;
        if (invitation is null)
        {
            if (!input.Invited) throw Missing("GUEST_NOT_FOUND");
            await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
            invitation = AddGuest(weddingId, new CreatePlanningGuest(party.RecipientName, party.Honorific, 1, party.Side, party.Group, party.Phone, party.Note, party.Email), party.Id);
            db.Entry(invitation).Property("ReceptionId").CurrentValue = input.ReceptionId;
        }
        if (createdInvitation && input.AttendanceStatus is "ATTENDING" or "DECLINED" or "MAYBE") throw Rule("INVITATION_NOT_PUBLISHED", "Hãy phát hành lời mời trước khi ghi nhận RSVP.");
        var priorRsvp = await db.Set<PlanningRsvp>().IgnoreQueryFilters().SingleOrDefaultAsync(r => r.GuestId == invitation.Id, ct);
        string Snapshot(string? state, int size) => JsonSerializer.Serialize(new { status = state, partySize = size, slots = invitation.Slots.Where(s => s.ArchivedAt == null).OrderBy(s => s.Id).Select(s => new { id = s.Id, guestId = s.PersonGuestId, registered = s.ParticipantId != null, attendanceStatus = s.AttendanceStatus }) });
        var oldStatus = priorRsvp?.Status; var oldSize = priorRsvp?.ConfirmedPartySize; var oldSnapshot = Snapshot(oldStatus, oldSize ?? 0);
        var slots = invitation.Slots.Where(x => x.ArchivedAt == null).ToList();
        Guid? personId = input.MemberKey == "PRIMARY" ? party.LeaderGuestId
            : Guid.TryParse(input.MemberKey, out var parsed) ? parsed : null;
        Guest? person = personId is { } pid ? await db.Set<Guest>().SingleOrDefaultAsync(x => x.Id == pid && x.PartyId == party.Id
            && x.WeddingId == weddingId && x.ArchivedAt == null, ct) : null;
        if (personId.HasValue && person is null) throw Missing("PARTICIPANT_NOT_FOUND");
        var anonymousKey = input.MemberKey.StartsWith($"SLOT:{input.ReceptionId}:", StringComparison.Ordinal)
            && Guid.TryParse(input.MemberKey.Split(':').Last(), out _);
        if (!personId.HasValue && !anonymousKey) throw Missing("PARTICIPANT_NOT_FOUND");
        if (createdInvitation && personId != party.LeaderGuestId)
        {
            // Creating an invitation for a companion must not silently invite the leader too.
            var initial = invitation.Slots[0];
            initial.PersonGuestId = null; initial.PersonGuest = null;
            initial.ParticipantId = null; initial.Role = "UNASSIGNED";
        }
        var slot = personId.HasValue ? slots.FirstOrDefault(x => x.PersonGuestId == personId)
            : input.MemberKey.StartsWith($"SLOT:{input.ReceptionId}:", StringComparison.Ordinal)
                && Guid.TryParse(input.MemberKey.Split(':').Last(), out var slotId) ? slots.SingleOrDefault(x => x.Id == slotId) : null;
        if (anonymousKey && slot is null) throw Missing("PARTICIPANT_NOT_FOUND");
        if (slot is not null && await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(c => c.PlaceId == slot.Id, ct)
            && (!input.Invited || input.AttendanceStatus is "DECLINED" or "MAYBE" or "PENDING"))
            throw Rule("GUEST_ALREADY_CHECKED_IN", "Người này đã check-in. Không thể bỏ chọn hoặc đổi phản hồi trước khi hủy check-in tại quầy.");
        if (input.Invited)
        {
            slot ??= slots.FirstOrDefault(x => x.ParticipantId == null);
            if (slot is null)
            {
                if (slots.Count >= 500) throw Rule("PARTY_SIZE_LIMIT", "An invitation can reserve at most 500 slots.");
                await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
                await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
                slot = new InvitationSlot { Id = Guid.NewGuid(), GuestId = invitation.Id, WeddingId = weddingId, PartyId = party.Id,
                    Position = slots.Select(x => x.Position).DefaultIfEmpty(0).Max() + 1 };
                invitation.Slots.Add(slot); db.Add(slot);
            }
            slot.PersonGuestId = person?.Id; slot.PersonGuest = person;
            slot.Register(person?.Id == party.LeaderGuestId ? "PRIMARY" : "COMPANION");
            if (input.AttendanceStatus is "ATTENDING" or "DECLINED" or "PENDING" or "MAYBE")
                slot.AttendanceStatus = input.AttendanceStatus;
        }
        else
        {
            if (slot is null) throw Missing("PARTICIPANT_NOT_FOUND");
            if (await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(c => c.PlaceId == slot.Id, ct))
                throw Rule("GUEST_ALREADY_CHECKED_IN", "A checked-in slot cannot be withdrawn.");
            var dietary = await db.Set<PlanningDietaryNote>().SingleOrDefaultAsync(n => n.ParticipantId == slot.Id, ct);
            if (dietary is not null) db.Remove(dietary);
            slot.PersonGuestId = null; slot.PersonGuest = null; slot.ParticipantId = null;
            slot.Role = "UNASSIGNED"; slot.AttendanceStatus = "PENDING";
        }
        invitation.Version++; party.Version++;
        var rsvp = priorRsvp;
        if (rsvp is not null || input.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED")
        {
            var active = invitation.Slots.Where(s => s.ArchivedAt == null).ToArray();
            var yes = active.Count(s => s.AttendanceStatus == "ATTENDING");
            var maybe = active.Count(s => s.AttendanceStatus == "MAYBE");
            if (rsvp is null) { rsvp = PlanningRsvp.Create(weddingId, invitation.Id, DateTimeOffset.UtcNow); db.Add(rsvp); }
            rsvp.Submit(yes > 0 ? PlanningRsvp.Attending : maybe > 0 ? PlanningRsvp.Maybe : active.Any(s => s.AttendanceStatus == "DECLINED") ? PlanningRsvp.Declined : "PENDING", yes, maybe, DateTimeOffset.UtcNow);
            rsvp.SetResponse(null); rsvp.Advance();
            var afterSnapshot = Snapshot(rsvp.Status, rsvp.ConfirmedPartySize);
            if (oldSnapshot != afterSnapshot) db.Add(PlanningRsvpHistory.Record(rsvp.Id, oldStatus, oldSize, rsvp.Status, rsvp.ConfirmedPartySize,
                oldSnapshot, afterSnapshot, actorId, invitation.Id, "RSVP_HOST_UPDATED", DateTimeOffset.UtcNow));
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "invitation_slots", slot!.Id, "SLOT_REGISTRATION_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { input, guestId = slot.PersonGuestId, slot.AttendanceStatus })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        var page = await ListWeddingGuestsAsync(weddingId, 1, 500, party.RecipientName, null, null, null, null, ct);
        return await PartyRow(weddingId, party.Id, ct);
    }
}
