using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Authentication;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class GuestPlanningStore
{
    private sealed record PreparedCopyItem(
        Party SourceParty,
        ReceptionInvitation SourceInvitation,
        int SourceExpectedPeople,
        int TargetExpectedPeople,
        GuestGroupKind EffectiveTargetGroup,
        string? Phone,
        string? Email,
        IReadOnlyList<Guest> CopiedCompanions,
        CopyGuestPreviewRowDto PreviewRow);

    private async Task<(WeddingReception Source, WeddingReception Target, IReadOnlyList<PreparedCopyItem> Items)> BuildCopyPlanAsync(
        Guid weddingId,
        CopyGuestsRequest input,
        IReadOnlySet<GuestGroupKind>? sourceGroupScope,
        IReadOnlySet<GuestGroupKind>? targetGroupScope,
        bool canViewTargetContacts,
        CancellationToken ct)
    {
        if (db.CurrentReceptionId is not { } targetReceptionId)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc đích để sao chép khách mời.");
        if (input.SourceReceptionId == Guid.Empty || input.SourceReceptionId == targetReceptionId)
            throw Rule("INVALID_COPY_SOURCE", "Tiệc nguồn phải khác tiệc đích và thuộc cùng đám cưới.");

        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(w => w.Id == weddingId, ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit)
            throw Rule("WEDDING_CLOSED", "Wedding is closed.");

        var receptions = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && (r.Id == input.SourceReceptionId || r.Id == targetReceptionId))
            .ToListAsync(ct);

        var sourceReception = receptions.SingleOrDefault(r => r.Id == input.SourceReceptionId)
            ?? throw Missing("RECEPTION_NOT_FOUND");
        var targetReception = receptions.SingleOrDefault(r => r.Id == targetReceptionId)
            ?? throw Missing("RECEPTION_NOT_FOUND");

        if (sourceReception.Status == WeddingReceptionStatus.DELETING)
            throw Conflict("RECEPTION_DELETING");
        if (targetReception.Status == WeddingReceptionStatus.DELETING)
            throw Conflict("RECEPTION_DELETING");
        if (targetReception.Status == WeddingReceptionStatus.FINALIZED)
            throw Rule("RECEPTION_FINALIZED", "Tiệc đích đã kết thúc; không thể sao chép khách vào tiệc này.");
        if (targetReception.EndsAt <= DateTimeOffset.UtcNow)
            throw Rule("RECEPTION_CLOSED", "Tiệc đích đã kết thúc; không thể sao chép khách vào tiệc này.");

        await db.RequirePreparationAsync(weddingId, ct, targetReceptionId);

        if (input.TargetGroupOverride is { } overrideGroup && targetGroupScope is not null && !targetGroupScope.Contains(overrideGroup))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "GROUP_OUT_OF_SCOPE",
                "Nhóm khách đích đã chọn nằm ngoài phạm vi nhóm bạn được phân quyền tại tiệc đích.");

        var sourceQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Include(g => g.Party)

            .Where(g => g.WeddingId == weddingId
                && g.ArchivedAt == null
                && EF.Property<Guid?>(g, "ReceptionId") == input.SourceReceptionId
                && g.Party!.ArchivedAt == null);

        if (sourceGroupScope is not null)
        {
            if (sourceGroupScope.Count == 0)
                sourceQuery = sourceQuery.Where(_ => false);
            else
            {
                var allowedSourceGroups = sourceGroupScope.ToArray();
                sourceQuery = sourceQuery.Where(g => g.Party!.Members.All(person => person.ArchivedAt != null || allowedSourceGroups.Contains(person.Group)));
            }
        }

        Guid[]? requestedPartyIds = input.PartyIds is { Count: > 0 }
            ? input.PartyIds.Distinct().ToArray()
            : null;

        if (requestedPartyIds is not null)
            sourceQuery = sourceQuery.Where(g => requestedPartyIds.Contains(g.PartyId));

        var sourceInvitations = await sourceQuery
            .OrderBy(g => g.Party!.RecipientName)
            .ThenBy(g => g.Id)
            .ToListAsync(ct);

        if (requestedPartyIds is not null && sourceInvitations.Count != requestedPartyIds.Length)
            throw Missing("GUEST_NOT_FOUND");

        var sourcePartyIds = sourceInvitations.Select(g => g.PartyId).Distinct().ToArray();
        var membersByParty = new Dictionary<Guid, List<Guest>>();
        if (sourcePartyIds.Length > 0)
        {
            var members = await db.Set<Guest>().AsNoTracking()
                .Where(m => m.WeddingId == weddingId && m.ArchivedAt == null && sourcePartyIds.Contains(m.PartyId))
                .OrderBy(m => m.Id)
                .ToListAsync(ct);
            membersByParty = members.GroupBy(m => m.PartyId).ToDictionary(g => g.Key, g => g.ToList());
        }

        var targetActiveQuery = db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId
                && g.ArchivedAt == null
                && EF.Property<Guid?>(g, "ReceptionId") == targetReceptionId
                && g.Party!.ArchivedAt == null);
        if (targetGroupScope is not null)
        {
            if (targetGroupScope.Count == 0)
                targetActiveQuery = targetActiveQuery.Where(_ => false);
            else
            {
                var allowedTargetGroups = targetGroupScope.ToArray();
                targetActiveQuery = targetActiveQuery.Where(g => g.Party!.Members.All(person => person.ArchivedAt != null || allowedTargetGroups.Contains(person.Group)));
            }
        }

        var targetExisting = await targetActiveQuery
            .Select(g => new
            {
                GuestId = g.Id,
                g.PartyId,
                g.Party!.RecipientName,
                Phone = g.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                Email = g.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                g.Party.Group
            })
            .ToListAsync(ct);

        var defaultTargetSlots = Math.Max(1, targetReception.DefaultPartySlots);
        var prepared = new List<PreparedCopyItem>(sourceInvitations.Count);

        foreach (var inv in sourceInvitations)
        {
            var party = inv.Party!;
            var companions = (membersByParty.GetValueOrDefault(party.Id) ?? []).Where(p => p.ReceptionInvitationId == inv.Id)
                .OrderBy(p => p.InvitationOrder).ToArray();
            var sourceSlots = Math.Max(1, companions.Length + inv.AdditionalGuestAllowance);
            var effectiveGroup = input.TargetGroupOverride ?? party.Group;
            var phone = input.CopyContacts ? Optional(PartyContacts.FirstPhone(companions)) : null;
            var email = input.CopyContacts ? Optional(PartyContacts.FirstEmail(companions)) : null;

            var baseTargetPlaces = input.KeepExpectedPeople ? sourceSlots : defaultTargetSlots;
            if (!input.CopyMembers && companions.Length > 1)
                throw Rule("COPY_MEMBERS_REQUIRED", "Chọn sao chép thành viên khi sao chép một nhóm nhiều người.");
            var targetPlaces = Math.Max(baseTargetPlaces, Math.Max(1, companions.Length));

            string? errorCode = null;
            string? errorMessage = null;
            if (targetGroupScope is not null && companions.Any(m => !targetGroupScope.Contains(input.TargetGroupOverride ?? m.Group)))
            {
                errorCode = "GROUP_OUT_OF_SCOPE";
                errorMessage = "Nhóm khách của hồ sơ nguồn nằm ngoài phạm vi nhóm bạn được phép tạo ở tiệc đích. Hãy chọn nhóm đích hợp lệ.";
            }
            else if (targetPlaces > GuestPlanningLimits.MaxPartyPlacesPerReception)
            {
                errorCode = "PARTY_PLACES_LIMIT_EXCEEDED";
                errorMessage = GuestPlanningLimits.PartyPlacesLimitMessage;
            }

            var nameKey = PlanningImportMatching.NameKey(party.RecipientName);
            var phoneKey = PlanningImportMatching.PhoneKey(phone);
            var emailKey = PlanningImportMatching.EmailKey(email);
            var reasons = new List<string>();
            var duplicates = new List<LocalDuplicateCandidateDto>();
            var hasSharedContactWarning = false;

            if (phoneKey.Length > 0 || emailKey.Length > 0)
            {
                foreach (var existing in targetExisting)
                {
                    var existingPhoneKey = PlanningImportMatching.PhoneKey(existing.Phone);
                    var existingEmailKey = PlanningImportMatching.EmailKey(existing.Email);
                    var samePhone = phoneKey.Length > 0 && existingPhoneKey == phoneKey;
                    var sameEmail = emailKey.Length > 0 && existingEmailKey == emailKey;
                    if (!samePhone && !sameEmail)
                        continue;

                    var sameName = nameKey.Length > 0 && PlanningImportMatching.NameKey(existing.RecipientName) == nameKey;
                    if (sameName)
                    {
                        var matched = new List<string> { "recipientName" };
                        if (samePhone) matched.Add("phone");
                        if (sameEmail) matched.Add("email");

                        var conflicting = new List<string>();
                        if (phoneKey.Length > 0 && existingPhoneKey.Length > 0 && phoneKey != existingPhoneKey)
                            conflicting.Add("phone");
                        if (emailKey.Length > 0 && existingEmailKey.Length > 0 && emailKey != existingEmailKey)
                            conflicting.Add("email");

                        duplicates.Add(new LocalDuplicateCandidateDto(
                            existing.PartyId,
                            existing.GuestId,
                            existing.RecipientName,
                            canViewTargetContacts ? existing.Phone : null,
                            canViewTargetContacts ? existing.Email : null,
                            existing.Group,
                            matched,
                            conflicting));
                    }
                    else
                    {
                        hasSharedContactWarning = true;
                    }
                }
            }

            if (duplicates.Count > 0)
                reasons.Add("LOCAL_DUPLICATE_IN_TARGET");
            if (hasSharedContactWarning)
                reasons.Add("SHARED_CONTACT_IN_TARGET");

            var status = errorCode is not null
                ? "ERROR"
                : duplicates.Count > 0
                    ? "NEED_DECISION"
                    : reasons.Count > 0
                        ? "WARNING"
                        : "NEW";

            var previewRow = new CopyGuestPreviewRowDto(
                party.Id,
                inv.Id,
                party.RecipientName,
                party.Honorific,
                party.Side,
                party.Group,
                effectiveGroup,
                phone,
                email,
                sourceSlots,
                targetPlaces,
                companions.Select(c => c.FullName).ToArray(),
                status,
                reasons,
                duplicates,
                errorCode,
                errorMessage);

            prepared.Add(new PreparedCopyItem(
                party,
                inv,
                sourceSlots,
                targetPlaces,
                effectiveGroup,
                phone,
                email,
                companions,
                previewRow));
        }

        return (sourceReception, targetReception, prepared);
    }

    public async Task<CopyGuestsPreviewDto> PreviewCopyAsync(
        Guid weddingId,
        CopyGuestsRequest input,
        CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? sourceGroupScope = null,
        IReadOnlySet<GuestGroupKind>? targetGroupScope = null,
        bool canViewTargetContacts = true)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var (sourceReception, targetReception, items) = await BuildCopyPlanAsync(
            weddingId, input, sourceGroupScope, targetGroupScope, canViewTargetContacts, ct);

        var decisionByParty = (input.Decisions ?? [])
            .GroupBy(d => d.SourcePartyId)
            .ToDictionary(g => g.Key, g => g.First().Action);

        var proposedPlaces = items.Sum(item =>
        {
            if (item.PreviewRow.Status == "ERROR") return 0;
            var action = decisionByParty.TryGetValue(item.SourceParty.Id, out var dec) ? dec : null;
            return action == "SKIP" ? 0 : Math.Max(1, item.CopiedCompanions.Count);
        });

        var plan = await entitlements.GetAsync(weddingId, ct);
        int? quotaRemaining = plan.Limits.GuestPlaces.HasValue
            ? Math.Max(0, plan.Limits.GuestPlaces.Value - plan.Usage.GuestPlaces)
            : null;
        var receptionCapacities = await GuestCapacity.RemainingByReceptionAsync(db, weddingId, ct);
        var targetCapacityRemaining = receptionCapacities.GetValueOrDefault(targetReception.Id);
        var allocatedAll = (await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true)).Values.Sum();
        var weddingMaxCap = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleAsync(ct);
        int? weddingCapacityRemaining = weddingMaxCap.HasValue ? Math.Max(0, weddingMaxCap.Value - allocatedAll) : null;

        await tx.CommitAsync(ct);
        return new CopyGuestsPreviewDto(
            sourceReception.Id,
            sourceReception.Name,
            targetReception.Id,
            targetReception.Name,
            items.Count,
            proposedPlaces,
            quotaRemaining,
            targetCapacityRemaining,
            weddingCapacityRemaining,
            items.Select(i => i.PreviewRow).ToArray());
    }

    public async Task<CopyGuestsOutcome> CopyAsync(
        Guid weddingId,
        Guid key,
        CopyGuestsRequest input,
        Guid actorId,
        CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? sourceGroupScope = null,
        IReadOnlySet<GuestGroupKind>? targetGroupScope = null)
    {
        if (db.CurrentReceptionId is not { } targetReceptionId)
            throw Rule("RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc đích để sao chép khách mời.");

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"COPY:{targetReceptionId}:{ComputeGroupScopeHash(sourceGroupScope)}:{ComputeGroupScopeHash(targetGroupScope)}:{JsonSerializer.Serialize(input)}")));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);

        var prior = await db.Set<IdempotencyReceipt>().IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Key == key, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || db.Entry(prior).Property<Guid?>("ReceptionId").CurrentValue != targetReceptionId)
                throw Conflict("IDEMPOTENCY_KEY_REUSED");
            return new(JsonSerializer.Deserialize<CopyGuestsResultDto>(prior.ResultJson)!, true);
        }

        var (sourceReception, targetReception, items) = await BuildCopyPlanAsync(
            weddingId, input, sourceGroupScope, targetGroupScope, canViewTargetContacts: true, ct);

        var decisionByParty = (input.Decisions ?? [])
            .GroupBy(d => d.SourcePartyId)
            .ToDictionary(g => g.Key, g => g.First().Action);

        var toCreate = new List<PreparedCopyItem>();
        var skippedCount = 0;

        foreach (var item in items)
        {
            var explicitAction = decisionByParty.TryGetValue(item.SourceParty.Id, out var dec) ? dec : null;
            if (explicitAction == "SKIP")
            {
                skippedCount++;
                continue;
            }
            if (item.PreviewRow.Status == "ERROR")
                throw Rule(item.PreviewRow.ErrorCode ?? "COPY_ROW_INVALID",
                    item.PreviewRow.ErrorMessage ?? "Nhóm khách được chọn không hợp lệ để sao chép.");
            if (item.PreviewRow.Status == "NEED_DECISION" && explicitAction != "CREATE_SEPARATE")
                throw Rule("COPY_DECISION_REQUIRED",
                    $"Nhóm \"{item.SourceParty.RecipientName}\" trùng với hồ sơ đã có trong {targetReception.Name}. Hãy chọn Bỏ qua hoặc Vẫn tạo riêng.");
            toCreate.Add(item);
        }

        var totalCreatedPlaces = toCreate.Sum(x => Math.Max(1, x.CopiedCompanions.Count));
        if (totalCreatedPlaces > 0)
        {
            await GuestCapacity.RequireForReceptionsAsync(
                db,
                weddingId,
                new Dictionary<Guid, int> { [targetReceptionId] = totalCreatedPlaces },
                ct,
                distinguishWeddingCapacity: true);
            await entitlements.RequireQuotaAsync(weddingId, PlanQuota.GuestPlaces, totalCreatedPlaces, ct);
        }

        var receipt = new IdempotencyReceipt
        {
            Id = Guid.NewGuid(),
            WeddingId = weddingId,
            Key = key,
            RequestHash = hash
        };
        db.Add(receipt);

        var createdIds = new List<Guid>(toCreate.Count);
        foreach (var item in toCreate)
        {
            var newParty = new Party
            {
                Id = Guid.NewGuid(),
                WeddingId = weddingId,
                ReceptionId = targetReceptionId,
                RecipientName = PlanningText.Clean(item.SourceParty.RecipientName),
                Honorific = Optional(item.SourceParty.Honorific),
                Side = string.IsNullOrWhiteSpace(item.SourceParty.Side) ? "UNSPECIFIED" : item.SourceParty.Side,
                Group = item.EffectiveTargetGroup,
                Note = Optional(item.SourceParty.Note),
                InvitationToken = null
            };
            db.Add(newParty);

            var newCompanions = item.CopiedCompanions
                .Select(c => new Guest
                {
                    Id = Guid.NewGuid(),
                    WeddingId = weddingId,
                    PartyId = newParty.Id,
                    FullName = PlanningText.Clean(c.FullName),
                    Honorific = c.Honorific, Side = c.Side, Group = input.TargetGroupOverride ?? c.Group, Note = c.Note,
                    Phone = input.CopyContacts ? Optional(c.Phone) : null,
                    Email = input.CopyContacts ? Optional(c.Email) : null
                })
                .ToArray();
            if (newCompanions.Length > 0)
                db.AddRange(newCompanions);

            var sharedThankYouIdentityId = item.SourceInvitation.ThankYouIdentityId ?? Guid.NewGuid();
            if (item.SourceInvitation.ThankYouIdentityId is null)
            {
                var updated = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                    .Where(i => i.Id == item.SourceInvitation.Id && i.ThankYouIdentityId == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.ThankYouIdentityId, sharedThankYouIdentityId)
                        .SetProperty(i => i.Version, i => i.Version + 1), ct);
                if (updated == 0)
                {
                    // Another concurrent copy assigned it first; reuse the existing ID without overwriting.
                    sharedThankYouIdentityId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                        .Where(i => i.Id == item.SourceInvitation.Id)
                        .Select(i => i.ThankYouIdentityId)
                        .SingleAsync(ct) ?? sharedThankYouIdentityId;
                }
            }

            var newInvitation = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = weddingId,
                PartyId = newParty.Id,
                Party = newParty,
                ThankYouIdentityId = sharedThankYouIdentityId,
                InvitationToken = InvitationToken.Generate(),
                GiftTransferCode = null,
                HandDeliveredAt = null
            };
            newInvitation.AdditionalGuestAllowance = Math.Max(0, item.TargetExpectedPeople - newCompanions.Length);
            AssignNamedMembers(newInvitation, newCompanions);

            db.Add(newInvitation);
            createdIds.Add(newInvitation.Id);

            db.AuditLogs.Add(AuditLog.ForEntity(
                weddingId,
                "reception_invitations",
                newInvitation.Id,
                "GUEST_COPIED_FROM_RECEPTION",
                actorId,
                metadata: JsonSerializer.Serialize(new
                {
                    sourceReceptionId = sourceReception.Id,
                    sourcePartyId = item.SourceParty.Id,
                    sourceInvitationId = item.SourceInvitation.Id,
                    targetReceptionId = targetReception.Id,
                    expectedPeople = item.TargetExpectedPeople,
                    copiedContacts = input.CopyContacts,
                    copiedMembersCount = newCompanions.Length
                })));
        }

        var result = new CopyGuestsResultDto(
            receipt.Id,
            sourceReception.Id,
            targetReception.Id,
            toCreate.Count,
            totalCreatedPlaces,
            skippedCount,
            createdIds);

        receipt.ResultJson = JsonSerializer.Serialize(result);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(result, false);
    }
}
