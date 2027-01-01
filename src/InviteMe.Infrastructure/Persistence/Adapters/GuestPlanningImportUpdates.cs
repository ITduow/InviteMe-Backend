using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Audit;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private static IEnumerable<(string Field, string Key)> ContactKeys(string? phone, string? email)
    {
        var phoneKey = PlanningImportMatching.PhoneKey(phone);
        var emailKey = PlanningImportMatching.EmailKey(email);
        if (phoneKey.Length > 0) yield return ("phone", phoneKey);
        if (emailKey.Length > 0) yield return ("email", emailKey);
    }

    private static string ContactConflictMessage(string field) => field == "phone"
        ? "SĐT đã được dùng cho một lời mời khác trong đám cưới."
        : "Email đã được dùng cho một lời mời khác trong đám cưới.";

    private async Task RequireUniqueContacts(Guid weddingId, string? phone, string? email, Guid? weddingGuestId,
        CancellationToken ct)
    {
        var keys = ContactKeys(phone, email).ToHashSet();
        if (keys.Count == 0) return;
        var currentReceptionId = db.CurrentReceptionId;
        if (!currentReceptionId.HasValue && weddingGuestId.HasValue)
        {
            currentReceptionId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == weddingGuestId.Value)
                .Select(x => EF.Property<Guid?>(x, "ReceptionId"))
                .SingleOrDefaultAsync(ct);
        }
        var contacts = await db.Set<Guest>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.ReceptionInvitationId != weddingGuestId
                && (!currentReceptionId.HasValue || db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(p => p.Id == x.ReceptionInvitationId && p.ArchivedAt == null && EF.Property<Guid?>(p, "ReceptionId") == currentReceptionId)))
            .Select(x => new { x.Phone, x.Email }).ToListAsync(ct);
        foreach (var contact in contacts.SelectMany(x => ContactKeys(x.Phone, x.Email)))
            if (keys.Contains(contact))
                throw Rule("GUEST_CONTACT_IN_USE", ContactConflictMessage(contact.Field));
    }

    private async Task EnsureLocalDuplicateConfirmedAsync(
        Guid weddingId,
        Guid? targetReceptionId,
        string recipientName,
        string? phone,
        string? email,
        Guid? excludePartyId,
        bool confirmDuplicate,
        IReadOnlySet<GuestGroupKind>? groupScope,
        CancellationToken ct)
    {
        if (db.ReceptionContext?.Enabled != true && !targetReceptionId.HasValue)
        {
            await RequireUniqueContacts(weddingId, phone, email, excludePartyId, ct);
            return;
        }

        if (confirmDuplicate || !targetReceptionId.HasValue)
            return;

        var nameKey = PlanningImportMatching.NameKey(recipientName);
        var phoneKey = PlanningImportMatching.PhoneKey(phone);
        var emailKey = PlanningImportMatching.EmailKey(email);
        if (nameKey.Length == 0 || (phoneKey.Length == 0 && emailKey.Length == 0))
            return;

        if (groupScope is { Count: 0 })
            return;

        var allowedGroups = groupScope?.ToArray();
        var activeQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId
                && g.ArchivedAt == null
                && EF.Property<Guid?>(g, "ReceptionId") == targetReceptionId.Value);

        if (excludePartyId.HasValue)
            activeQuery = activeQuery.Where(g => g.Id != excludePartyId.Value);
        if (allowedGroups is not null)
            activeQuery = activeQuery.Where(g => g.Members.All(person => person.ArchivedAt != null || allowedGroups.Contains(person.Group)));

        var localActive = await (from g in activeQuery
            join m in db.Set<Guest>().AsNoTracking() on g.Id equals m.ReceptionInvitationId
            where m.WeddingId == weddingId && m.ArchivedAt == null
            select new { GuestId = g.Id, PartyId = g.Id, RecipientName = m.FullName, m.Phone, m.Email, m.Group }).ToListAsync(ct);

        var candidates = new List<LocalDuplicateCandidateDto>();
        foreach (var existing in localActive)
        {
            if (PlanningImportMatching.NameKey(existing.RecipientName) != nameKey)
                continue;

            var existingPhoneKey = PlanningImportMatching.PhoneKey(existing.Phone);
            var existingEmailKey = PlanningImportMatching.EmailKey(existing.Email);
            var samePhone = phoneKey.Length > 0 && existingPhoneKey == phoneKey;
            var sameEmail = emailKey.Length > 0 && existingEmailKey == emailKey;
            if (!samePhone && !sameEmail)
                continue;

            var matched = new List<string> { "recipientName" };
            if (samePhone) matched.Add("phone");
            if (sameEmail) matched.Add("email");

            var conflicting = new List<string>();
            if (phoneKey.Length > 0 && existingPhoneKey.Length > 0 && phoneKey != existingPhoneKey)
                conflicting.Add("phone");
            if (emailKey.Length > 0 && existingEmailKey.Length > 0 && emailKey != existingEmailKey)
                conflicting.Add("email");

            candidates.Add(new LocalDuplicateCandidateDto(
                existing.PartyId,
                existing.GuestId,
                existing.RecipientName,
                existing.Phone,
                existing.Email,
                existing.Group,
                matched,
                conflicting));
        }

        if (candidates.Count == 0)
            return;

        var receptionName = await db.Set<InviteMe.Domain.Weddings.WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Id == targetReceptionId.Value)
            .Select(r => r.Name)
            .SingleOrDefaultAsync(ct) ?? "tiệc đang chọn";

        var matchedPhone = candidates.Any(c => c.MatchedFields.Contains("phone"));
        var matchedEmail = candidates.Any(c => c.MatchedFields.Contains("email"));
        var contactLabel = matchedPhone && matchedEmail
            ? "số điện thoại và email"
            : matchedPhone
                ? "số điện thoại"
                : "email";
        var hasOtherContactConflict = candidates.Any(c => c.ConflictingFields.Count > 0);
        var conflictSuffix = hasOtherContactConflict
            ? " Thông tin liên hệ còn lại đang khác với hồ sơ đã lưu."
            : "";

        throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Conflict,
            "LOCAL_DUPLICATE_CONFIRMATION_REQUIRED",
            $"Có nhóm trùng tên và {contactLabel} trong {receptionName}.{conflictSuffix} Bạn có thể hủy để kiểm tra hoặc chọn Vẫn tạo riêng.")
        {
            Extensions = new Dictionary<string, object?>
            {
                ["receptionId"] = targetReceptionId.Value,
                ["receptionName"] = receptionName,
                ["candidates"] = candidates
            }
        };
    }

    private static void CheckImportContacts(PlanningImport input, IReadOnlyList<ImportGuestSnapshot> guests,
        UpdatePlans updates, IReadOnlyList<ReusedAllocation>? reused = null)
    {
        var creates = (input.Decisions ?? []).Where(x => x.Action == "CREATE_SEPARATE")
            .Select(x => x.RowNumber).ToHashSet();
        var confirmedShared = (input.Decisions ?? []).Where(x => x.Action == "CREATE_SEPARATE" && x.AllowSharedContact)
            .Select(x => x.RowNumber).ToHashSet();
        var newRows = input.Rows!.OfType<PlanningRow>().Where(x => creates.Contains(x.RowNumber) && !confirmedShared.Contains(x.RowNumber)).ToArray();
        var validUpdates = updates.Plans.Where(x => x.Plan.Errors.Count == 0)
            .GroupBy(x => x.Plan.Before.Id!.Value).ToDictionary(x => x.Key, x => x.First());
        var reusedContactRows = (reused ?? [])
            .Where(x => x.SelectedFields is { Count: > 0 } && x.UpdateValues is not null)
            .GroupBy(x => (x.Party.Id, x.Row))
            .Select(g =>
            {
                var first = g.First();
                var existingPhone = PartyContacts.UniquePhone(first.Party.Members);
                var existingEmail = PartyContacts.UniqueEmail(first.Party.Members);
                var phone = first.SelectedFields!.Contains("phone") ? first.UpdateValues!.Phone : existingPhone;
                var email = first.SelectedFields!.Contains("email") ? first.UpdateValues!.Email : existingEmail;
                return (PartyId: first.Party.Id, first.Row, Before: (existingPhone, existingEmail), After: (phone, email));
            })
            .ToArray();
        var reusedPartyContacts = reusedContactRows
            .GroupBy(x => x.PartyId)
            .ToDictionary(g => g.Key, g => g.Last());
        var finalKeys = guests.SelectMany(guest =>
        {
            if (guest.PartyId is { } pid && reusedPartyContacts.TryGetValue(pid, out var reusedUpdate))
                return ContactKeys(reusedUpdate.After.phone, reusedUpdate.After.email);
            var final = validUpdates.TryGetValue(guest.Id!.Value, out var update) ? update.Plan.After : guest;
            return ContactKeys(final.Phone, final.Email);
        }).Concat(newRows.SelectMany(row => ContactKeys(row.Phone, row.Email)))
            .GroupBy(key => key).ToDictionary(group => group.Key, group => group.Count());

        var ownersByKey = new Dictionary<(string Field, string Key), List<(Guid? Id, Guid? PartyId, string Name)>>();
        foreach (var guest in guests)
        {
            foreach (var key in ContactKeys(guest.Phone, guest.Email))
            {
                if (!ownersByKey.TryGetValue(key, out var list)) ownersByKey[key] = list = [];
                list.Add((guest.Id, guest.PartyId, guest.RecipientName));
            }
        }

        string FormatConflict(string field, (string Field, string Key) key, Guid? selfPartyId, Guid? selfGuestId)
        {
            if (ownersByKey.TryGetValue(key, out var owners))
            {
                var others = owners
                    .Where(o => (selfPartyId is null || o.PartyId != selfPartyId) && (selfGuestId is null || o.Id != selfGuestId))
                    .Select(o => o.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (others.Length > 0)
                {
                    var label = field == "phone" ? "SĐT" : "Email";
                    return $"{label} đã được dùng cho {string.Join(", ", others)} trong đám cưới.";
                }
            }
            return ContactConflictMessage(field);
        }

        void Check(int row, IEnumerable<(string Field, string Key)> keys, Guid? selfPartyId = null, Guid? selfGuestId = null)
        {
            foreach (var key in keys)
                if (finalKeys.GetValueOrDefault(key) > 1)
                    updates.Errors.Add(new(row, key.Field, "GUEST_CONTACT_IN_USE", FormatConflict(key.Field, key, selfPartyId, selfGuestId)));
        }

        foreach (var row in newRows) Check(row.RowNumber, ContactKeys(row.Phone, row.Email));
        foreach (var update in validUpdates.Values)
            Check(update.Row, ContactKeys(update.Plan.After.Phone, update.Plan.After.Email)
                .Except(ContactKeys(update.Plan.Before.Phone, update.Plan.Before.Email)),
                update.Plan.Before.PartyId, update.Plan.Before.Id);
        foreach (var reusedUpdate in reusedContactRows)
            Check(reusedUpdate.Row, ContactKeys(reusedUpdate.After.phone, reusedUpdate.After.email)
                .Except(ContactKeys(reusedUpdate.Before.existingPhone, reusedUpdate.Before.existingEmail)),
                reusedUpdate.PartyId);
    }

    private sealed record UpdatePlans(List<(int Row, PlanningImportUpdatePlan Plan)> Plans,
        List<PlanningImportUpdateCheck> Checks, List<ImportIssue> Errors);

    private static UpdatePlans PlanUpdates(PlanningImport input, IReadOnlyList<ImportGuestSnapshot> guests, bool receptionScoped = false)
    {
        var result = new UpdatePlans([], [], []);
        var targets = new HashSet<Guid>(); var rowIds = new HashSet<int>();
        var rows = input.Rows!.ToDictionary(x => x!.RowNumber, x => x!);
        var matches = PlanningImportChecks.Match(input.Rows!, guests, includeAdvisoryMatches: true).ToDictionary(x => x.RowNumber);
        foreach (var decision in input.Decisions ?? [])
        {
            if (decision.Action != "UPDATE") continue;
            if (!rows.TryGetValue(decision.RowNumber, out var row) || !rowIds.Add(decision.RowNumber))
            { result.Errors.Add(new(decision.RowNumber, "rows", "INVALID_UPDATE_ROW", "Dòng cập nhật không hợp lệ hoặc trùng lặp.")); continue; }
            var guest = guests.SingleOrDefault(x => x.Id == decision.TargetGuestId);
            if (guest is null || !matches[row.RowNumber].Matches.Any(x => x.GuestId == guest.Id))
            { result.Errors.Add(new(row.RowNumber, "targetGuestId", "INVALID_UPDATE_TARGET", "Chọn khách active trong danh sách nghi trùng của Wedding.")); continue; }
            if (receptionScoped && !guest.InCurrentReception)
            { result.Errors.Add(new(row.RowNumber, "targetGuestId", "TARGET_RECEPTION_MISMATCH", "Nhóm khách chưa có lời mời ở tiệc này. Hãy dùng chế độ Cùng nhóm để mời sang tiệc này.")); continue; }
            if (!targets.Add(guest.Id!.Value))
                result.Errors.Add(new(row.RowNumber, "targetGuestId", "DUPLICATE_UPDATE_TARGET", "Hai dòng cùng cập nhật một khách. Gộp thay đổi vào một dòng hoặc bỏ qua dòng này."));
            var values = decision.UpdateValues is { } edited ? edited with { RowNumber = row.RowNumber } : row;
            if (decision.UpdateValues is not null)
            {
                var validation = new PlanningRowValidator().Validate(values);
                if (!validation.IsValid)
                {
                    result.Errors.AddRange(validation.Errors.Select(error => new ImportIssue(row.RowNumber,
                        System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(error.PropertyName), error.ErrorCode, error.ErrorMessage)));
                    continue;
                }
            }
            var plan = PlanningImportUpdates.Plan(values, decision, guest);
            if (guest.IsUnallocatedParty && plan.Fields.Contains("expectedPeople"))
            {
                var unallocatedError = new ImportIssue(row.RowNumber, "expectedPeople", "RECEPTION_REQUIRED", "Nhóm chưa được gán vào tiệc nào; hãy dùng chế độ Cùng nhóm để thêm khách vào tiệc.");
                plan = plan with { Errors = plan.Errors.Concat([unallocatedError]).ToArray() };
            }
            result.Plans.Add((row.RowNumber, plan)); result.Errors.AddRange(plan.Errors);
            result.Checks.Add(new(row.RowNumber, guest.Id.Value, plan.Fields, plan.Fields.Length == 0,
                plan.After.ExpectedPeople - guest.ExpectedPeople, plan.Errors, plan.Warnings));
        }
        return result;
    }

    // The old single-person update endpoint can only edit a solo invitation.
    private async Task UpdateSoloMemberAsync(ReceptionInvitation invitation, string? recipientName = null, string? honorific = null, string? side = null, GuestGroupKind? group = null, string? note = null, string? phone = null, string? email = null, bool setName = false, bool setHonorific = false, bool setSide = false, bool setGroup = false, bool setNote = false, bool setPhone = false, bool setEmail = false, CancellationToken ct = default)
    {
        var members = await db.Set<Guest>().Where(x => x.WeddingId == invitation.WeddingId && x.ReceptionInvitationId == invitation.Id && x.ArchivedAt == null).Take(2).ToListAsync(ct);
        if (members.Count != 1) throw Rule("MEMBER_ID_REQUIRED", "Hãy chọn thành viên cụ thể trong danh sách khách để sửa thông tin cá nhân.");
        var member = members.Single();
        if (setName && !string.IsNullOrWhiteSpace(recipientName)) member.FullName = PlanningText.Clean(recipientName);
        if (setGroup && group.HasValue) member.Group = group.Value;
        if (setSide && !string.IsNullOrWhiteSpace(side)) member.Side = side;
        if (setNote) member.Note = note;
        if (setEmail) member.Email = email;
        if (setPhone) member.Phone = phone;
        if (setHonorific) member.Honorific = honorific;
        member.Version++;
    }

    private async Task ApplyImportUpdate(Guid weddingId, PlanningImportUpdatePlan plan, Guid actor, CancellationToken ct)
    {
        var invitationQuery = db.CurrentReceptionId.HasValue
            ? db.Set<ReceptionInvitation>().Include(x => x.Members)
            : db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members);
        var guest = await invitationQuery
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == plan.Before.Id && x.ArchivedAt == null, ct)
            ?? throw Rule("TARGET_RECEPTION_MISMATCH", "Use the existing-party allocation option to invite this party to another reception.");
        if (guest.Version != plan.Before.Version) throw Conflict("GUEST_VERSION_CONFLICT");
        var after = plan.After;
        if (plan.Fields.Any(f => f is "recipientName" or "honorific") && await GuestLifecyclePersistence.Published(db, weddingId, guest.Id, ct)) throw GuestLifecyclePersistence.IdentityLocked();
        if (after.ExpectedPeople < guest.NamedGuestCount) await GuestLifecyclePersistence.RequireMemberEdit(db, guest, ct);
        if (plan.Fields.Contains("expectedPeople"))
        {
            var named = await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null, ct);
            if (after.ExpectedPeople < named) throw Rule("PEOPLE_CONFLICT", "Không thể giảm dưới số khách đã có tên.");
            guest.AdditionalGuestAllowance = after.ExpectedPeople - named;
        }
        if (plan.Fields.Any(f => f is "recipientName" or "honorific" or "phone" or "email" or "side" or "group" or "note"))
        {
            await UpdateSoloMemberAsync(guest,
                recipientName: after.RecipientName,
                honorific: Optional(after.Honorific),
                side: after.Side,
                group: after.Group,
                note: Optional(after.Note),
                phone: Optional(after.Phone),
                email: Optional(after.Email),
                setName: plan.Fields.Contains("recipientName"),
                setHonorific: plan.Fields.Contains("honorific"),
                setSide: plan.Fields.Contains("side"),
                setGroup: plan.Fields.Contains("group"),
                setNote: plan.Fields.Contains("note"),
                setPhone: plan.Fields.Contains("phone"),
                setEmail: plan.Fields.Contains("email"),
                ct: ct);
        }
        guest.Version++;
        guest.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", guest.Id, "GUEST_IMPORT_UPDATED", actor,
            metadata: JsonSerializer.Serialize(new { previousVersion = plan.Before.Version, version = guest.Version, fields = plan.Fields })));
    }

    private static PlanningImportTaskDto TaskDto(GuestImportTask task, string name, Guid? receptionId = null)
    {
        var basePath = receptionId is { } rid && task.Kind is "SEATING" or "RSVP"
            ? $"/weddings/{task.WeddingId}/receptions/{rid}"
            : $"/weddings/{task.WeddingId}";
        var section = task.Kind == "SEATING" ? "seating" : task.Kind == "RSVP" ? "rsvp" : "invitations";
        return new(task.Id, task.ReceptionInvitationId ?? Guid.Empty, name,
            task.Kind, task.Reason, $"{basePath}/{section}", task.ResolvedAt);
    }

    public async Task<IReadOnlyList<PlanningImportTaskDto>> ImportTasksAsync(Guid weddingId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        var taskSource = db.CurrentReceptionId.HasValue
            ? db.Set<GuestImportTask>().AsNoTracking()
            : db.Set<GuestImportTask>().IgnoreQueryFilters().AsNoTracking();
        var allowedGroups = groupScope?.ToArray();
        var rows = await (from t in taskSource
            join g in db.Set<ReceptionInvitation>().Include(x => x.Members).IgnoreQueryFilters() on t.ReceptionInvitationId equals g.Id into gs
            from g in gs.DefaultIfEmpty()
            where t.WeddingId == weddingId && (allowedGroups == null || (g != null && g.Members.All(person => person.ArchivedAt != null || allowedGroups.Contains(person.Group))))
            orderby t.CreatedAt descending
            select new { Task = t, Invitation = g, ReceptionId = EF.Property<Guid?>(t, "ReceptionId") ?? (g != null ? EF.Property<Guid?>(g, "ReceptionId") : null) }).ToListAsync(ct);
        return rows.Select(x => TaskDto(x.Task, x.Invitation?.RecipientName ?? "", x.ReceptionId)).ToArray();
    }
    public async Task ResolveImportTaskAsync(Guid weddingId, Guid taskId, bool resolved, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct); await LockWedding(db, weddingId, ct);
        var taskSource = db.CurrentReceptionId.HasValue
            ? db.Set<GuestImportTask>()
            : db.Set<GuestImportTask>().IgnoreQueryFilters();
        var task = await taskSource.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == taskId, ct) ?? throw Missing("IMPORT_TASK_NOT_FOUND");
        if (groupScope is not null)
        {
            if (!task.ReceptionInvitationId.HasValue || !await AllMembersInScope(task.ReceptionInvitationId.Value, groupScope.ToArray(), ct))
                throw Missing("IMPORT_TASK_NOT_FOUND");
        }
        task.ResolvedAt = resolved ? DateTimeOffset.UtcNow : null;
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
