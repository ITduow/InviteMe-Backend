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

    private sealed record ImportPreviewStamp(Guid WeddingId, string RowsHash, string SnapshotHash, DateTimeOffset ExpiresAt, Guid? ReceptionId = null);
    private IDataProtector PreviewProtector => protection.CreateProtector("InviteMe.GuestImportPreview.v1");

    private async Task<List<ImportGuestSnapshot>> ImportSnapshot(Guid weddingId, CancellationToken ct, bool lockRows = false)
    {
        var weddingWide = !db.CurrentReceptionId.HasValue;
        var baseGuests = lockRows
            ? db.Set<PlanningGuest>().FromSqlInterpolated($"SELECT * FROM inviteme.planning_guests WHERE \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE")
            : db.Set<PlanningGuest>().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null);
        if (weddingWide) baseGuests = baseGuests.IgnoreQueryFilters();
        var guests = await baseGuests.Include(x => x.WeddingGuest).AsNoTracking().ToListAsync(ct);
        var ids = guests.Select(x => x.Id).ToArray();
        var places = await db.Set<PlanningPlace>().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var placeIds = places.Select(x => x.Id).ToArray();
        var seats = await db.Set<PlanningSeatAssignment>().AsNoTracking().Where(x => placeIds.Contains(x.PlaceId)).OrderBy(x => x.PlaceId).ToListAsync(ct);
        var people = await db.Set<PlanningParticipant>().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var rsvps = await db.Set<PlanningRsvp>().IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.GuestId)).OrderBy(x => x.Id).ToListAsync(ct);
        var jobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && x.PlanningGuestId != null).OrderBy(x => x.Id).ToListAsync(ct);
        var snapshots = guests.Select(g => {
            var gp = places.Where(x => x.GuestId == g.Id).ToArray(); var pp = people.Where(x => x.GuestId == g.Id).ToArray();
            var sp = seats.Where(x => gp.Any(p => p.Id == x.PlaceId)).ToArray(); var rsvp = rsvps.SingleOrDefault(x => x.GuestId == g.Id);
            var protectedPlaces = gp.Count(x => x.ParticipantId != null || sp.Any(y => y.PlaceId == x.Id));
            var gj = jobs.Where(x => x.PlanningGuestId == g.Id).ToArray();
            return new ImportGuestSnapshot(g.Id, null, g.WeddingGuest!.RecipientName, g.WeddingGuest.Honorific, g.ExpectedPeople,
                g.WeddingGuest.Side, g.WeddingGuest.Group, g.WeddingGuest.Phone, g.WeddingGuest.Email, g.WeddingGuest.Note, g.Version, sp.Length > 0,
                gj.Any(x => x.SentAt != null || x.ProviderAcceptedAt != null || x.Status is "PENDING" or "SENDING"), rsvp != null,
                Math.Max(rsvp?.ConfirmedPartySize ?? 0, pp.Count(x => x.AttendanceStatus == "ATTENDING")), protectedPlaces,
                PlanningImportChecks.Hash(new { gp, pp, sp, rsvp, jobs = gj.Select(x => new { x.Id, x.Status, x.SentAt, x.ProviderAcceptedAt }) }));
        }).ToList();
        if (weddingWide)
        {
            var allocatedWgIds = guests.Select(g => g.WeddingGuestId).ToHashSet();
            var unallocatedWgs = await db.Set<WeddingGuest>().AsNoTracking()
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
        var companions = await (from p in db.Set<PlanningParticipant>().AsNoTracking()
            join g in db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking() on p.GuestId equals g.Id
            join wg in db.Set<WeddingGuest>().AsNoTracking() on g.WeddingGuestId equals wg.Id
            where g.WeddingId == weddingId && g.ArchivedAt == null && p.Role == "COMPANION"
            select new { p.FullName, LeadName = wg.RecipientName, g.WeddingGuestId }).ToListAsync(ct);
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

    private IReadOnlyList<PlanningImportReceptionAllocation> ResolveAllocations(PlanningRow row, IReadOnlyList<Guid>? defaultReceptionIds)
    {
        if (db.CurrentReceptionId is { } scopedId)
            return [new(scopedId, row.ExpectedPeople ?? 1)];
        if (row.ReceptionAllocations is not null)
            return row.ReceptionAllocations;
        if (defaultReceptionIds is { Count: > 0 })
            return defaultReceptionIds.Distinct().Select(id => new PlanningImportReceptionAllocation(id, row.ExpectedPeople ?? 1)).ToArray();
        return [];
    }

    public async Task<PlanningImportPreview> CheckImportAsync(Guid weddingId, PlanningImport input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct) ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        var guests = await ImportSnapshot(weddingId, ct);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        var receptionCapacities = await GuestCapacity.RemainingByReceptionAsync(db, weddingId, ct);
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var token = PreviewProtector.Protect(JsonSerializer.Serialize(new ImportPreviewStamp(weddingId,
            PlanningImportChecks.RowsHash(input), PlanningImportChecks.SnapshotHash(guests, remaining) + ":" + await GuestCapacity.Remaining(db, weddingId, ct), expires, db.CurrentReceptionId)));
        var updates = PlanUpdates(input, guests);
        CheckImportContacts(input, guests, updates);
        var proposedPlaces = input.Rows!.Sum(x => ResolveAllocations(x!, input.DefaultReceptionIds).Sum(a => a.ExpectedPeople));
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct);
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
        var guests = await ImportSnapshot(weddingId, ct, lockRows: true);
        var plan = await entitlements.GetAsync(weddingId, ct);
        int? remaining = plan.Limits.GuestPlaces.HasValue ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces) : null;
        if (stamp.SnapshotHash != PlanningImportChecks.SnapshotHash(guests, remaining) + ":" + await GuestCapacity.Remaining(db, weddingId, ct)) throw Conflict("PREVIEW_STALE");
        var checks = await MatchWithCompanionsAsync(weddingId, input.Rows!, guests, ct);
        var rowNumbers = checks.Select(x => x.RowNumber).ToHashSet();
        var decisions = input.Decisions;
        if (decisions is null || decisions.Any(x => x is null) || decisions.Count != input.Rows!.Count || decisions.Select(x => x.RowNumber).Distinct().Count() != decisions.Count ||
            decisions.Any(x => x.Action is not ("SKIP" or "CREATE_SEPARATE" or "UPDATE") || !rowNumbers.Contains(x.RowNumber)))
            throw Rule("IMPORT_DECISION_REQUIRED", "Chọn tạo riêng, cập nhật hoặc bỏ qua cho từng dòng.");
        return checks;
    }
    public async Task<CreatePlanningGuestOutcome> CreateAsync(Guid weddingId, Guid key, CreatePlanningGuest input,
        Guid actorId, CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var prior = await db.Set<PlanningRequestReceipt>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash) throw Conflict("IDEMPOTENCY_KEY_REUSED");
            var priorResult = ReadCreateResult(prior.ResultJson);
            var priorGuest = await Guests(db.Set<PlanningGuest>().AsNoTracking()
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
            metadata: JsonSerializer.Serialize(new { guest.ExpectedPeople, guest.WeddingGuest!.Side, guest.WeddingGuest.Group })));
        await db.SaveChangesAsync(ct);
        var result = await Guests(db.Set<PlanningGuest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guest.Id)).SingleAsync(ct);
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
        var guest = await db.Set<PlanningGuest>().FromSqlInterpolated($"SELECT * FROM inviteme.planning_guests WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.WeddingGuest).LoadAsync(ct);
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(guest.WeddingGuest!.Group)) throw Missing("GUEST_NOT_FOUND");
        if (guest.ArchivedAt is { } archivedAt)
            return new(guest.Id, guest.Version, archivedAt);
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (await db.Set<PlanningCheckIn>().AnyAsync(x => x.GuestId == guestId, ct))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "GUEST_ALREADY_CHECKED_IN",
                "Không thể lưu trữ khách đã check-in. Hãy xử lý check-in trước.");

        guest.ArchivedAt = DateTimeOffset.UtcNow;
        guest.InvitationToken = null;
        guest.Version++;
        var placeIds = await db.Set<PlanningPlace>().Where(x => x.GuestId == guestId).Select(x => x.Id).ToArrayAsync(ct);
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
        var guest = await db.Set<PlanningGuest>().FromSqlInterpolated($"SELECT * FROM inviteme.planning_guests WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} AND \"ArchivedAt\" IS NULL FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.WeddingGuest).LoadAsync(ct);
        var wg = guest.WeddingGuest!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(wg.Group)) throw Missing("GUEST_NOT_FOUND");
        if (guest.Version != input.ExpectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");
        if (scopeIds is not null && input.Group != wg.Group && !scopeIds.Contains(input.Group))
            throw Missing("GUEST_NOT_FOUND");
        var changedPhone = PlanningImportMatching.PhoneKey(input.Phone) != PlanningImportMatching.PhoneKey(wg.Phone);
        var changedEmail = PlanningImportMatching.EmailKey(input.Email) != PlanningImportMatching.EmailKey(wg.Email);
        await RequireUniqueContacts(weddingId, changedPhone ? input.Phone : null, changedEmail ? input.Email : null, wg.Id, ct);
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
        var result = await Guests(db.Set<PlanningGuest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId)).SingleAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PlanningGuestDto> RestoreAsync(Guid weddingId, Guid guestId, int expectedVersion, Guid actorId,
        CancellationToken ct, IReadOnlySet<InviteMe.Domain.Guests.PlanningGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var guest = await db.Set<PlanningGuest>().FromSqlInterpolated($"SELECT * FROM inviteme.planning_guests WHERE \"Id\"={guestId} AND \"WeddingId\"={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        await db.Entry(guest).Reference(x => x.WeddingGuest).LoadAsync(ct);
        var wg = guest.WeddingGuest!;
        var scopeIds = groupScope?.ToArray();
        if (scopeIds is not null && !scopeIds.Contains(wg.Group)) throw Missing("GUEST_NOT_FOUND");

        if (guest.ArchivedAt is null)
        {
            if (guest.Version != expectedVersion + 1) throw Conflict("GUEST_NOT_ARCHIVED");
            var replay = await Guests(db.Set<PlanningGuest>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId)).SingleAsync(ct);
            return replay;
        }
        if (guest.Version != expectedVersion) throw Conflict("GUEST_VERSION_CONFLICT");

        await RequireUniqueContacts(weddingId, wg.Phone, wg.Email, wg.Id, ct);
        var restoredAllocation = (await GuestCapacity.Allocations(db, weddingId, ct, includeArchived: true))[guest.Id];
        await GuestCapacity.Require(db, weddingId, restoredAllocation, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, restoredAllocation, ct);

        guest.ArchivedAt = null;
        // Archival revokes the old public link. Restoring creates a fresh token; callers must share the returned link.
        guest.InvitationToken = InvitationToken.Generate();
        guest.Version++;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "planning_guests", guestId, "GUEST_RESTORED", actorId,
            metadata: JsonSerializer.Serialize(new { previousVersion = expectedVersion, version = guest.Version })));
        await db.SaveChangesAsync(ct);
        var result = await Guests(db.Set<PlanningGuest>().AsNoTracking()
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
        var guests = await ImportSnapshot(weddingId, ct);
        var updates = PlanUpdates(input, guests);
        CheckImportContacts(input, guests, updates);
        if (updates.Errors.Count > 0) return new(null, updates.Errors);

        var rowAllocations = selected.ToDictionary(r => r!.RowNumber, r => ResolveAllocations(r!, input.DefaultReceptionIds));
        if (!db.CurrentReceptionId.HasValue)
        {
            var requestedReceptionIds = rowAllocations.Values.SelectMany(a => a).Select(a => a.ReceptionId).Distinct().ToArray();
            if (requestedReceptionIds.Length > 0)
            {
                var activeCount = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
                    .CountAsync(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE && requestedReceptionIds.Contains(r.Id), ct);
                if (activeCount != requestedReceptionIds.Length)
                    throw Missing("RECEPTION_NOT_FOUND");
            }
            var deltasByReception = rowAllocations.Values.SelectMany(a => a)
                .GroupBy(a => a.ReceptionId)
                .ToDictionary(grp => grp.Key, grp => grp.Sum(a => a.ExpectedPeople));
            await GuestCapacity.RequireForReceptionsAsync(db, weddingId, deltasByReception, ct);
        }
        var totalCreatedPlaces = rowAllocations.Values.SelectMany(a => a).Sum(a => a.ExpectedPeople);
        var delta = totalCreatedPlaces + updates.Plans.Sum(x => x.Plan.After.ExpectedPeople - x.Plan.Before.ExpectedPeople);
        if (db.CurrentReceptionId.HasValue)
            await GuestCapacity.Require(db, weddingId, delta, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, Math.Max(0, delta), ct);
        var batch = new PlanningRequestReceipt { Id = Guid.NewGuid(), WeddingId = weddingId, Key = key, RequestHash = hash };
        db.Add(batch);
        var items = new List<PlanningImportedRow>();
        var warnings = new List<ImportIssue>();
        foreach (var row in selected)
        {
            var r = row!;
            var allocations = rowAllocations[r.RowNumber];
            var wg = new WeddingGuest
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
                        db.Entry(guest).Property("ReceptionId").CurrentValue = alloc.ReceptionId;
                    items.Add(new(r.RowNumber, guest.Id, guest.ExpectedPeople));
                }
            }
            foreach (var reason in checks[r.RowNumber].Reasons)
                warnings.Add(new(r.RowNumber, "recipientName", reason, "Đã tạo lời mời riêng theo lựa chọn của bạn."));
        }
        var skipped = input.Rows!.Where(x => decisions[x!.RowNumber] == "SKIP").Select(x => new PlanningSkippedRow(x!.RowNumber)).ToArray();
        var updated = new List<PlanningImportedRow>(); var unchanged = new List<PlanningImportedRow>();
        var tasks = new List<PlanningImportTaskDto>();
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

    private IQueryable<PlanningGuestDto> Guests(IQueryable<PlanningGuest> source) =>
        source.Select(g => new PlanningGuestDto(g.Id, g.Version, g.WeddingGuest!.RecipientName, g.WeddingGuest.Honorific,
            g.ExpectedPeople, g.WeddingGuest.Side, g.WeddingGuest.Group, g.WeddingGuest.Phone, g.WeddingGuest.Note, g.WeddingGuest.Email,
            g.InvitationToken == null ? null : "/invite/" + g.InvitationToken, g.ArchivedAt, false, null, EF.Property<Guid?>(g, "ReceptionId")));

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : PlanningText.Clean(value);

    private PlanningGuest AddGuest(Guid weddingId, CreatePlanningGuest input, Guid? weddingGuestId = null)
    {
        var cleanName = PlanningText.Clean(input.RecipientName);
        if (weddingGuestId is null)
        {
            var wg = new WeddingGuest
            {
                Id = Guid.NewGuid(), WeddingId = weddingId,
                RecipientName = cleanName, Honorific = Optional(input.Honorific),
                Side = input.Side, Group = input.Group,
                Phone = Optional(input.Phone), Email = Optional(input.Email), Note = Optional(input.Note),
                InvitationToken = InvitationToken.Generate()
            };
            db.Add(wg);
            weddingGuestId = wg.Id;
        }
        var guest = new PlanningGuest
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, WeddingGuestId = weddingGuestId.Value,
            ExpectedPeople = input.ExpectedPeople,
            InvitationToken = InvitationToken.Generate()
        };
        db.Add(guest);
        var primary = new PlanningParticipant { Id = Guid.NewGuid(), GuestId = guest.Id, FullName = cleanName };
        db.Add(primary);
        for (var position = 1; position <= guest.ExpectedPeople; position++)
            db.Add(new PlanningPlace { Id = Guid.NewGuid(), GuestId = guest.Id, Position = position,
                ParticipantId = position == 1 ? primary.Id : null });
        return guest;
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
        var query = db.Set<PlanningGuest>().AsNoTracking().Where(x => x.WeddingId == weddingId &&
            (archivedOnly ? x.ArchivedAt != null : x.ArchivedAt == null));
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) query = query.Where(_ => false);
            else { var scopedIds = groupScope.ToArray(); query = query.Where(x => scopedIds.Contains(x.WeddingGuest!.Group)); }
        }
        if (!string.IsNullOrWhiteSpace(search)) { var text = search.Trim().ToUpper(); query = query.Where(x => x.WeddingGuest!.RecipientName.ToUpper().Contains(text)); }
        if (side is not null) query = query.Where(x => x.WeddingGuest!.Side == side);
        if (group is not null) query = query.Where(x => x.WeddingGuest!.Group == group);
        var count = await query.CountAsync(ct);
        return new(await Guests(query.OrderBy(x => x.WeddingGuest!.RecipientName).ThenBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct), page, pageSize, count);
    }

    public async Task<PlanningGuestDetail> DetailAsync(Guid weddingId, Guid guestId, CancellationToken ct)
        => await DetailWithArchiveAsync(weddingId, guestId, false, ct);

    public async Task<PlanningGuestDetail> DetailWithArchiveAsync(Guid weddingId, Guid guestId, bool includeArchived, CancellationToken ct)
    {
        var query = db.Set<PlanningGuest>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.Id == guestId);
        if (!includeArchived) query = query.Where(x => x.ArchivedAt == null);
        var guest = await Guests(query).SingleOrDefaultAsync(ct) ?? throw Missing("GUEST_NOT_FOUND");
        var places = await (from place in db.Set<PlanningPlace>().AsNoTracking() where place.GuestId == guestId
            join p in db.Set<PlanningParticipant>() on place.ParticipantId equals (Guid?)p.Id into people
            from p in people.DefaultIfEmpty() orderby place.Position
            select new PlanningPlaceDto(place.Id, p == null ? null : new PlanningPersonDto(p.Id, p.FullName, p.Role, p.AttendanceStatus))).ToListAsync(ct);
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
        var query = db.Set<WeddingGuest>().AsNoTracking()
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
            .Select(r => new { r.Id, Type = r.Type.ToString() })
            .ToListAsync(ct);

        var wgQuery = db.Set<WeddingGuest>().AsNoTracking()
            .Where(w => w.WeddingId == weddingId && w.ArchivedAt == null);
        if (groupScope is not null)
        {
            if (groupScope.Count == 0) wgQuery = wgQuery.Where(_ => false);
            else { var scoped = groupScope.ToArray(); wgQuery = wgQuery.Where(w => scoped.Contains(w.Group)); }
        }
        if (side is not null) wgQuery = wgQuery.Where(w => w.Side == side);
        if (group is not null) wgQuery = wgQuery.Where(w => w.Group == group);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim().ToUpper();
            wgQuery = wgQuery.Where(w =>
                w.RecipientName.ToUpper().Contains(text) ||
                (w.Phone != null && w.Phone.ToUpper().Contains(text)) ||
                (w.Email != null && w.Email.ToUpper().Contains(text)) ||
                db.Set<PlanningGuest>().IgnoreQueryFilters().Any(pg =>
                    pg.WeddingGuestId == w.Id && pg.ArchivedAt == null &&
                    db.Set<PlanningParticipant>().Any(p => p.GuestId == pg.Id && p.FullName.ToUpper().Contains(text))));
        }

        var wgs = await wgQuery.OrderBy(w => w.RecipientName).ThenBy(w => w.Id).ToListAsync(ct);
        var wgIds = wgs.Select(w => w.Id).ToArray();
        var pgs = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && wgIds.Contains(g.WeddingGuestId))
            .Select(g => new
            {
                g.Id,
                g.WeddingGuestId,
                g.ExpectedPeople,
                g.InvitationToken,
                ReceptionId = EF.Property<Guid?>(g, "ReceptionId")
            })
            .ToListAsync(ct);
        var pgIds = pgs.Select(g => g.Id).ToArray();
        var rsvps = await db.Set<PlanningRsvp>().IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && pgIds.Contains(r.GuestId))
            .ToDictionaryAsync(r => r.GuestId, ct);
        var participants = await db.Set<PlanningParticipant>().AsNoTracking()
            .Where(p => pgIds.Contains(p.GuestId))
            .OrderBy(p => p.Role == "PRIMARY" ? 0 : 1).ThenBy(p => p.Id)
            .ToListAsync(ct);
        var places = await db.Set<PlanningPlace>().AsNoTracking()
            .Where(pl => pgIds.Contains(pl.GuestId))
            .OrderBy(pl => pl.Position)
            .ToListAsync(ct);
        var sentPgIds = (await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.WeddingId == weddingId && j.PlanningGuestId != null && pgIds.Contains(j.PlanningGuestId.Value) &&
                (j.SentAt != null || j.ProviderAcceptedAt != null || j.Status == "SENT" || j.Status == "DELIVERED"))
            .Select(j => j.PlanningGuestId!.Value)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        var pgsByWg = pgs.ToLookup(g => g.WeddingGuestId);
        var peopleByPg = participants.ToLookup(p => p.GuestId);
        var placesByPg = places.ToLookup(pl => pl.GuestId);

        WeddingGuestRowDto BuildRow(WeddingGuest w)
        {
            var guestPgs = pgsByWg[w.Id].ToList();
            var recStatuses = receptions.Select(rec =>
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null)
                    return new WeddingGuestReceptionStatusDto(rec.Id, rec.Type, null, 0, null, 0, 0, null, false);
                rsvps.TryGetValue(pg.Id, out var rsvp);
                return new WeddingGuestReceptionStatusDto(
                    rec.Id, rec.Type, pg.Id, pg.ExpectedPeople,
                    rsvp?.Status, rsvp?.ConfirmedPartySize ?? 0, rsvp?.MaybePartySize ?? 0,
                    pg.InvitationToken == null ? null : "/invite/" + pg.InvitationToken,
                    sentPgIds.Contains(pg.Id));
            }).ToArray();

            // Build deduplicated member matrix across receptions, including unnamed reserved slots
            var memberGroups = new Dictionary<string, (string FullName, string Role, Dictionary<Guid, string> ByRec)>();
            foreach (var rec in receptions)
            {
                var pg = guestPgs.FirstOrDefault(x => x.ReceptionId == rec.Id);
                if (pg is null) continue;
                rsvps.TryGetValue(pg.Id, out var rsvp);
                foreach (var p in peopleByPg[pg.Id])
                {
                    var key = p.Role == "PRIMARY"
                        ? "PRIMARY"
                        : p.MemberIdentityId?.ToString() ?? p.Id.ToString();
                    if (!memberGroups.TryGetValue(key, out var entry))
                    {
                        entry = (p.FullName, p.Role, new Dictionary<Guid, string>());
                        memberGroups[key] = entry;
                    }
                    var effectiveStatus = p.AttendanceStatus == "PENDING" && rsvp?.Status == PlanningRsvp.Maybe
                        ? PlanningRsvp.Maybe
                        : p.AttendanceStatus;
                    entry.ByRec[rec.Id] = effectiveStatus;
                }
                var unnamedIndex = 0;
                foreach (var place in placesByPg[pg.Id].Where(pl => pl.ParticipantId is null))
                {
                    unnamedIndex++;
                    var slotKey = $"SLOT:{rec.Id}:{place.Id}";
                    var slotStatus = rsvp?.Status is PlanningRsvp.Maybe or PlanningRsvp.Declined
                        ? rsvp.Status
                        : "PENDING";
                    memberGroups[slotKey] = ($"Người đi kèm dự kiến {unnamedIndex}", "UNASSIGNED",
                        new Dictionary<Guid, string> { [rec.Id] = slotStatus });
                }
            }
            var members = memberGroups.Select(kvp =>
                new WeddingGuestMemberDto(kvp.Key, kvp.Value.FullName, kvp.Value.Role, kvp.Value.ByRec)).ToArray();

            return new WeddingGuestRowDto(
                w.Id, w.Version, w.RecipientName, w.Honorific, w.Side, w.Group, w.Phone, w.Email, w.Note,
                recStatuses.Sum(r => r.ExpectedPeople),
                recStatuses.Sum(r => r.ConfirmedPartySize),
                recStatuses,
                members,
                w.InvitationToken == null ? null : "/invite/" + w.InvitationToken);
        }

        var allRows = wgs.Select(BuildRow).ToList();
        var summary = new WeddingGuestListSummaryDto(
            allRows.Count,
            allRows.Sum(x => x.Receptions.Count(r => r.PlanningGuestId != null)),
            allRows.Sum(x => x.TotalSlots),
            allRows.Sum(x => x.TotalConfirmed),
            allRows.Sum(x => x.Receptions.Count(r => r.RsvpStatus == PlanningRsvp.Attending)),
            allRows.Sum(x => x.Receptions.Count(r => r.RsvpStatus == PlanningRsvp.Maybe)),
            allRows.Sum(x => x.Receptions.Count(r => r.RsvpStatus == PlanningRsvp.Declined)),
            allRows.Sum(x => x.Receptions.Count(r => r.PlanningGuestId != null && r.RsvpStatus == null)));

        IEnumerable<WeddingGuestRowDto> filtered = allRows;
        if (receptionId is { } rid)
            filtered = filtered.Where(x => x.Receptions.Any(r => r.ReceptionId == rid && r.PlanningGuestId != null));
        if (!string.IsNullOrWhiteSpace(status))
        {
            filtered = status switch
            {
                "UNALLOCATED" => filtered.Where(x => x.Receptions.All(r => r.PlanningGuestId == null)),
                "PENDING" => filtered.Where(x => x.Receptions.Any(r => r.PlanningGuestId != null && r.RsvpStatus == null)),
                _ => filtered.Where(x => x.Receptions.Any(r => r.RsvpStatus == status)),
            };
        }

        var filteredList = filtered.ToList();
        var paged = filteredList.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        return new(summary, paged, page, pageSize, filteredList.Count);
    }

    public async Task<WeddingGuestRowDto> SetWeddingGuestReceptionsAsync(Guid weddingId, Guid weddingGuestId,
        SetWeddingGuestReceptions input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var wg = await db.Set<WeddingGuest>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == weddingGuestId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");

        var activeReceptions = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE)
            .Select(r => r.Id).ToListAsync(ct);
        var activeSet = activeReceptions.ToHashSet();
        if (input.Allocations.Any(a => !activeSet.Contains(a.ReceptionId)))
            throw Missing("RECEPTION_NOT_FOUND");

        var existingPgs = await db.Set<PlanningGuest>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.WeddingGuestId == weddingGuestId && g.ArchivedAt == null)
            .ToListAsync(ct);

        var existingByRec = existingPgs
            .Where(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue is not null)
            .ToDictionary(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue!.Value);
        var desiredByRec = input.Allocations.ToDictionary(a => a.ReceptionId, a => a.ExpectedPeople);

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
            pg.ArchivedAt = DateTimeOffset.UtcNow;
            pg.InvitationToken = null;
            pg.Version++;
            var placeIds = await db.Set<PlanningPlace>().Where(x => x.GuestId == pg.Id).Select(x => x.Id).ToArrayAsync(ct);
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
                    var places = await db.Set<PlanningPlace>().Where(x => x.GuestId == pg.Id).OrderBy(x => x.Position).ToListAsync(ct);
                    if (expected < pg.ExpectedPeople)
                    {
                        var assigned = await (from s in db.Set<PlanningSeatAssignment>()
                            join p in db.Set<PlanningPlace>() on s.PlaceId equals p.Id where p.GuestId == pg.Id select p.Id).ToArrayAsync(ct);
                        var removeCount = Math.Max(0, places.Count - expected);
                        var removable = places.Where(x => x.ParticipantId is null && !assigned.Contains(x.Id)).OrderByDescending(x => x.Position).Take(removeCount).ToArray();
                        if (removable.Length != removeCount)
                            throw Rule("PEOPLE_CONFLICT", "Không thể giảm suất đã gắn người hoặc xếp chỗ.");
                        db.RemoveRange(removable);
                    }
                    else
                    {
                        var next = places.Count == 0 ? 1 : places.Max(x => x.Position) + 1;
                        for (var i = places.Count; i < expected; i++)
                            db.Add(new PlanningPlace { Id = Guid.NewGuid(), GuestId = pg.Id, Position = next++ });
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

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_guests", wg.Id, "GUEST_RECEPTIONS_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { allocations = input.Allocations })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var updatedPage = await ListWeddingGuestsAsync(weddingId, 1, 500, wg.RecipientName, null, null, null, null, ct);
        return updatedPage.Items.Single(x => x.Id == weddingGuestId);
    }

    public async Task<WeddingGuestRowDto> ToggleMemberReceptionAsync(Guid weddingId, Guid weddingGuestId,
        ToggleMemberReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var wg = await db.Set<WeddingGuest>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == weddingGuestId && x.ArchivedAt == null, ct)
            ?? throw Missing("GUEST_NOT_FOUND");
        var isActiveRec = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .AnyAsync(r => r.WeddingId == weddingId && r.Id == input.ReceptionId && r.Status == InviteMe.Domain.Weddings.WeddingReceptionStatus.ACTIVE, ct);
        if (!isActiveRec) throw Missing("RECEPTION_NOT_FOUND");

        var existingPgs = await db.Set<PlanningGuest>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.WeddingGuestId == weddingGuestId && g.ArchivedAt == null)
            .ToListAsync(ct);
        var targetPg = existingPgs.FirstOrDefault(g => db.Entry(g).Property<Guid?>("ReceptionId").CurrentValue == input.ReceptionId);

        if (input.Invited)
        {
            if (targetPg is null)
            {
                await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
                await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
                targetPg = AddGuest(weddingId, new CreatePlanningGuest(wg.RecipientName, wg.Honorific, 1, wg.Side, wg.Group, wg.Phone, wg.Note, wg.Email), wg.Id);
                db.Entry(targetPg).Property("ReceptionId").CurrentValue = input.ReceptionId;
            }
            else if (input.AttendanceStatus is "ATTENDING" or "DECLINED" or "PENDING" or "MAYBE")
            {
                var people = await db.Set<PlanningParticipant>().Where(p => p.GuestId == targetPg.Id).ToListAsync(ct);
                var places = await db.Set<PlanningPlace>().Where(pl => pl.GuestId == targetPg.Id).ToListAsync(ct);
                PlanningParticipant? person = null;
                if (input.MemberKey == "PRIMARY")
                {
                    person = people.FirstOrDefault(p => p.Role == "PRIMARY");
                }
                else if (input.MemberKey.StartsWith($"SLOT:{input.ReceptionId}:", StringComparison.Ordinal))
                {
                    if (Guid.TryParse(input.MemberKey.Split(':').LastOrDefault(), out var placeId))
                    {
                        var place = places.FirstOrDefault(pl => pl.Id == placeId);
                        if (place is not null)
                        {
                            person = new PlanningParticipant
                            {
                                Id = Guid.NewGuid(),
                                GuestId = targetPg.Id,
                                FullName = $"Người đi kèm {place.Position}",
                                Role = "COMPANION",
                                AttendanceStatus = input.AttendanceStatus == "MAYBE" ? "PENDING" : input.AttendanceStatus
                            };
                            db.Add(person);
                            people.Add(person);
                            place.ParticipantId = person.Id;
                        }
                    }
                }
                else
                {
                    person = people.FirstOrDefault(p => p.Role != "PRIMARY" &&
                        (p.MemberIdentityId?.ToString() == input.MemberKey || p.Id.ToString() == input.MemberKey));
                }
                if (person is not null)
                {
                    person.AttendanceStatus = input.AttendanceStatus == "MAYBE" ? "PENDING" : input.AttendanceStatus;
                    var now = DateTimeOffset.UtcNow;
                    var rsvp = await db.Set<PlanningRsvp>().IgnoreQueryFilters()
                        .SingleOrDefaultAsync(r => r.GuestId == targetPg.Id, ct);
                    var attendingCount = people.Count(p => p.AttendanceStatus == "ATTENDING");
                    var allDeclined = people.Count > 0 && people.All(p => p.AttendanceStatus == "DECLINED");
                    if (input.AttendanceStatus == "MAYBE" && attendingCount == 0)
                    {
                        if (rsvp is null)
                        {
                            rsvp = PlanningRsvp.Create(weddingId, targetPg.Id, now);
                            db.Add(rsvp);
                            db.Entry(rsvp).Property("ReceptionId").CurrentValue = input.ReceptionId;
                        }
                        rsvp.Submit(PlanningRsvp.Maybe, 0, Math.Max(1, targetPg.ExpectedPeople), now);
                        rsvp.Advance();
                    }
                    else if (attendingCount > 0)
                    {
                        if (rsvp is null)
                        {
                            rsvp = PlanningRsvp.Create(weddingId, targetPg.Id, now);
                            db.Add(rsvp);
                            db.Entry(rsvp).Property("ReceptionId").CurrentValue = input.ReceptionId;
                        }
                        rsvp.Submit(PlanningRsvp.Attending, attendingCount, now);
                        rsvp.Accept(now);
                        rsvp.Advance();
                    }
                    else if (allDeclined)
                    {
                        if (rsvp is null)
                        {
                            rsvp = PlanningRsvp.Create(weddingId, targetPg.Id, now);
                            db.Add(rsvp);
                            db.Entry(rsvp).Property("ReceptionId").CurrentValue = input.ReceptionId;
                        }
                        rsvp.Submit(PlanningRsvp.Declined, 0, now);
                        rsvp.Advance();
                    }
                    else if (rsvp is not null && input.AttendanceStatus == "PENDING")
                    {
                        db.Remove(rsvp);
                    }
                }
            }
            else if (input.MemberKey != "PRIMARY")
            {
                // Find source companion name/identity if linking from another reception
                var allPgIds = existingPgs.Select(g => g.Id).ToArray();
                var allPeople = await db.Set<PlanningParticipant>().Where(p => allPgIds.Contains(p.GuestId)).ToListAsync(ct);
                var sourcePerson = allPeople.FirstOrDefault(p =>
                    p.Role != "PRIMARY" && (p.MemberIdentityId?.ToString() == input.MemberKey || p.Id.ToString() == input.MemberKey));
                var alreadyInTarget = sourcePerson is not null && allPeople.Any(p =>
                    p.GuestId == targetPg.Id && (p.Id == sourcePerson.Id || (sourcePerson.MemberIdentityId != null && p.MemberIdentityId == sourcePerson.MemberIdentityId)));
                if (!alreadyInTarget)
                {
                    await GuestCapacity.RequireForReceptionsAsync(db, weddingId, new Dictionary<Guid, int> { [input.ReceptionId] = 1 }, ct);
                    await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.GuestPlaces, 1, ct);
                    var nextPos = (await db.Set<PlanningPlace>().Where(pl => pl.GuestId == targetPg.Id).MaxAsync(pl => (int?)pl.Position, ct) ?? 0) + 1;
                    Guid? participantId = null;
                    if (sourcePerson is not null)
                    {
                        sourcePerson.MemberIdentityId ??= sourcePerson.Id;
                        var newPerson = new PlanningParticipant
                        {
                            Id = Guid.NewGuid(),
                            GuestId = targetPg.Id,
                            MemberIdentityId = sourcePerson.MemberIdentityId,
                            FullName = sourcePerson.FullName,
                            Role = "COMPANION",
                            AttendanceStatus = "PENDING"
                        };
                        db.Add(newPerson);
                        participantId = newPerson.Id;
                    }
                    db.Add(new PlanningPlace { Id = Guid.NewGuid(), GuestId = targetPg.Id, Position = nextPos, ParticipantId = participantId });
                    targetPg.ExpectedPeople++;
                    targetPg.Version++;
                }
            }
        }
        else if (targetPg is not null)
        {
            if (input.MemberKey == "PRIMARY")
            {
                if (await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == targetPg.Id, ct))
                    throw Rule("GUEST_ALREADY_CHECKED_IN", "Không thể bỏ mời khách đã check-in khỏi tiệc này.");
                targetPg.ArchivedAt = DateTimeOffset.UtcNow;
                targetPg.InvitationToken = null;
                targetPg.Version++;
                var placeIds = await db.Set<PlanningPlace>().Where(x => x.GuestId == targetPg.Id).Select(x => x.Id).ToArrayAsync(ct);
                var assignments = await db.Set<PlanningSeatAssignment>().Where(x => placeIds.Contains(x.PlaceId)).ToListAsync(ct);
                if (assignments.Count > 0) db.RemoveRange(assignments);
            }
            else
            {
                var places = await db.Set<PlanningPlace>().Where(x => x.GuestId == targetPg.Id).ToListAsync(ct);
                var people = await db.Set<PlanningParticipant>().Where(p => p.GuestId == targetPg.Id).ToListAsync(ct);
                PlanningPlace? targetPlace = null;
                PlanningParticipant? targetPerson = null;
                if (input.MemberKey.StartsWith($"SLOT:{input.ReceptionId}:", StringComparison.Ordinal))
                {
                    if (Guid.TryParse(input.MemberKey.Split(':').LastOrDefault(), out var placeId))
                        targetPlace = places.FirstOrDefault(pl => pl.Id == placeId && pl.ParticipantId is null);
                }
                else
                {
                    targetPerson = people.FirstOrDefault(p => p.Role != "PRIMARY" &&
                        (p.MemberIdentityId?.ToString() == input.MemberKey || p.Id.ToString() == input.MemberKey));
                    if (targetPerson is not null)
                        targetPlace = places.FirstOrDefault(pl => pl.ParticipantId == targetPerson.Id);
                }
                if (targetPlace is not null)
                {
                    if (await db.Set<PlanningCheckIn>().IgnoreQueryFilters().AnyAsync(x => x.PlaceId == targetPlace.Id, ct))
                        throw Rule("GUEST_ALREADY_CHECKED_IN", "Không thể bỏ mời người đã check-in.");
                    if (await db.Set<PlanningSeatAssignment>().AnyAsync(x => x.PlaceId == targetPlace.Id, ct))
                        throw Rule("SEATED_PLACE_LOCKED", "Hãy gỡ chỗ ngồi trước khi bỏ mời thành viên này.");
                    db.Remove(targetPlace);
                    if (targetPerson is not null) db.Remove(targetPerson);
                    if (targetPg.ExpectedPeople > 1)
                    {
                        targetPg.ExpectedPeople--;
                        targetPg.Version++;
                    }
                    else
                    {
                        targetPg.ArchivedAt = DateTimeOffset.UtcNow;
                        targetPg.InvitationToken = null;
                        targetPg.Version++;
                    }
                }
            }
        }

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_guests", wg.Id, "MEMBER_RECEPTION_TOGGLED", actorId,
            metadata: JsonSerializer.Serialize(input)));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var updatedPage = await ListWeddingGuestsAsync(weddingId, 1, 500, wg.RecipientName, null, null, null, null, ct);
        return updatedPage.Items.Single(x => x.Id == weddingGuestId);
    }
}

