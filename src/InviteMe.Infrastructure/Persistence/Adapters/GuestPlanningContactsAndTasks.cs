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
        List<ImportIssue> errors)
    {
        var creates = (input.Decisions ?? []).Where(x => x.Action == "CREATE_SEPARATE")
            .Select(x => x.RowNumber).ToHashSet();
        var confirmedShared = (input.Decisions ?? []).Where(x => x.Action == "CREATE_SEPARATE" && x.AllowSharedContact)
            .Select(x => x.RowNumber).ToHashSet();
        var newRows = input.Rows!.OfType<PlanningRow>().Where(x => creates.Contains(x.RowNumber) && !confirmedShared.Contains(x.RowNumber)).ToArray();
        var finalKeys = guests.SelectMany(guest => ContactKeys(guest.Phone, guest.Email))
            .Concat(newRows.SelectMany(row => ContactKeys(row.Phone, row.Email)))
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
                    errors.Add(new(row, key.Field, "GUEST_CONTACT_IN_USE", FormatConflict(key.Field, key, selfPartyId, selfGuestId)));
        }

        foreach (var row in newRows) Check(row.RowNumber, ContactKeys(row.Phone, row.Email));
    }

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
