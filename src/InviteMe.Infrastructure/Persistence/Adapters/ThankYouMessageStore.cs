using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class ThankYouMessageStore(InviteMeDbContext db, TimeProvider clock,
    InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements) : IThankYouMessageStore
{
    private sealed record ThankYouRecipientIdentity(Guid GuestId, Guid PartyId, Guid? IdentityId, string Name, string? Email, string? Phone);
    private sealed record ThankYouPriorStatus(Guid GuestId, Guid PartyId, Guid? ThankYouIdentityId, string Status);
    private static ApplicationProblemException Missing() => new(ProblemKind.NotFound, "THANK_YOU_MESSAGE_NOT_FOUND", "Thank-you message is unavailable in this wedding.");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task EnsureReceptionsEndedAsync(Guid weddingId, bool confirmed, CancellationToken ct)
    {
        var endsAt = await db.Set<WeddingReception>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Status == WeddingReceptionStatus.ACTIVE)
            .Select(x => x.EndsAt).ToListAsync(ct);
        var now = clock.GetUtcNow();
        if (endsAt.Any(x => x.HasValue && x.Value > now))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_RECEPTIONS_NOT_ENDED",
                "Thank-you messages can be sent after all wedding receptions have ended.");
        if (!confirmed)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_RECEPTIONS_END_CONFIRMATION_REQUIRED",
                "Confirm that all wedding receptions have ended before sending thank-you messages.");
    }

    private async Task EnsureNotAlreadyThankedAsync(Guid weddingId,
        IReadOnlyList<ThankYouRecipientIdentity> recipients, CancellationToken ct, bool allowSeparateDuplicates = false)
    {
        var seen = new HashSet<Guid>();
        var seenContactKeys = new HashSet<string>(StringComparer.Ordinal);
        var hasDuplicate = false;
        foreach (var recipient in recipients)
        {
            if (!seen.Add(recipient.IdentityId ?? recipient.PartyId)) hasDuplicate = true;
            if (!allowSeparateDuplicates)
            {
                var nameKey = NormalizePersonName(recipient.Name);
                var email = recipient.Email?.Trim().ToLowerInvariant();
                var phone = new string((recipient.Phone ?? "").Where(char.IsDigit).ToArray());
                if (nameKey.Length > 0 && !string.IsNullOrWhiteSpace(email) && !seenContactKeys.Add($"{nameKey}|EMAIL|{email}"))
                    hasDuplicate = true;
                if (nameKey.Length > 0 && phone.Length >= 7 && !seenContactKeys.Add($"{nameKey}|PHONE|{phone}"))
                    hasDuplicate = true;
            }
        }
        if (hasDuplicate)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_DUPLICATE_RECIPIENT",
                "Có người nhận trùng tên và liên hệ trong đợt gửi này. Vui lòng chọn Gửi một thư hoặc Gửi riêng từng lời mời trước khi gửi.");

        var guestIds = recipients.Select(x => x.GuestId).ToArray();
        var partyIds = recipients.Select(x => x.PartyId).Distinct().ToArray();
        var identityIds = recipients.Where(x => x.IdentityId.HasValue).Select(x => x.IdentityId!.Value).Distinct().ToArray();
        var previouslyQueued = await (from job in db.ThankYouSendJobs.AsNoTracking()
                                      join guest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                                          on (job.GuestId ?? job.SourceGuestId) equals guest.Id
                                      where job.WeddingId == weddingId && job.Status != "SIMULATED" &&
                                          (guestIds.Contains(guest.Id) ||
                                           partyIds.Contains(guest.PartyId) ||
                                           (guest.ThankYouIdentityId.HasValue && identityIds.Contains(guest.ThankYouIdentityId.Value)))
                                      select new { GuestId = guest.Id, guest.PartyId, guest.ThankYouIdentityId }).Distinct().ToListAsync(ct);
        if (previouslyQueued.Count == 0) return;

        var duplicateNames = recipients.Where(x => previouslyQueued.Any(previous => previous.GuestId == x.GuestId ||
                previous.PartyId == x.PartyId ||
                (x.IdentityId.HasValue && previous.ThankYouIdentityId == x.IdentityId)))
            .Select(x => x.Name).Distinct().ToArray();
        throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_ALREADY_QUEUED",
            duplicateNames.Length == 0
                ? "One or more guests already have a thank-you message queued or recorded. Retry the existing batch if needed."
                : $"A thank-you message is already queued or recorded for: {string.Join(", ", duplicateNames)}. Retry the existing batch if needed.");
    }

    private static string NormalizePersonName(string value)
    {
        var source = value.Trim().Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var normalized = new StringBuilder(source.Length);
        foreach (var character in source)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                normalized.Append(char.ToLowerInvariant(character));
        return string.Join(' ', new string(normalized.ToString().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<string?> EnsureReceptionScopeAsync(Guid weddingId, Guid? receptionId,
        IReadOnlyList<Guid> guestIds, CancellationToken ct)
    {
        if (!receptionId.HasValue) return null;
        var reception = await db.Set<WeddingReception>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == receptionId &&
                (x.Status == WeddingReceptionStatus.ACTIVE || x.Status == WeddingReceptionStatus.FINALIZED))
            .Select(x => new { x.Name }).SingleOrDefaultAsync(ct);
        if (reception is null)
            throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "The selected reception is unavailable.");
        var matchingCount = await ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking()
            .Where(x => x.WeddingId == weddingId && guestIds.Contains(x.Id) &&
                EF.Property<Guid?>(x, "ReceptionId") == receptionId)
            .CountAsync(ct);
        if (matchingCount != guestIds.Distinct().Count())
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this reception.");
        return reception.Name;
    }

    public async Task<InviteMe.Application.Features.Guests.Planning.PlanningGuestPage> RecipientsAsync(Guid weddingId, Guid? receptionId,
        InviteMe.Application.Common.Models.PageRequest page, CancellationToken ct)
    {
        if (receptionId.HasValue && !await db.Set<WeddingReception>().AnyAsync(r => r.Id == receptionId && r.WeddingId == weddingId &&
            (r.Status == WeddingReceptionStatus.ACTIVE || r.Status == WeddingReceptionStatus.FINALIZED), ct))
            throw Missing();
        var query = ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.Party!.ArchivedAt == null);
        if (receptionId.HasValue)
        {
            query = query.Where(g => EF.Property<Guid?>(g, "ReceptionId") == receptionId);
        }
        else
        {
            query = query.Where(g => g.Id == ReceptionGuestPersistence.ActiveOrFinalized(db)
                .Where(other => other.WeddingId == weddingId && other.Party!.ArchivedAt == null
                    && (other.PartyId == g.PartyId || (g.ThankYouIdentityId != null && other.ThankYouIdentityId == g.ThankYouIdentityId)))
                .OrderBy(other => other.Id)
                .Select(other => other.Id)
                .FirstOrDefault());
        }
        var count = await query.CountAsync(ct);
        var rawRows = await query.OrderBy(g => g.Party!.RecipientName).ThenBy(g => g.Id).Skip((page.Page - 1) * page.PageSize).Take(page.PageSize)
            .Select(g => new
            {
                g.PartyId,
                Dto = new InviteMe.Application.Features.Guests.Planning.PlanningGuestDto(g.Id, g.Version, g.Party!.RecipientName,
                    g.Party.Honorific != null && g.Party.Honorific != ""
                        ? g.Party.Honorific
                        : g.Party.Members.Where(m => m.ArchivedAt == null && m.Honorific != null && m.Honorific != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Honorific).FirstOrDefault(),
                    g.Members.Count(p => p.ArchivedAt == null), g.Party.Side, g.Party.Group,
                    g.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                    g.Party.Note,
                    g.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                    null, g.ArchivedAt, false, null,
                    EF.Property<Guid?>(g, "ReceptionId"), g.ThankYouIdentityId, null, g.PartyId)
            }).ToListAsync(ct);
        var guestIds = rawRows.Select(x => x.Dto.Id).ToArray();
        var partyIds = rawRows.Select(x => x.PartyId).Distinct().ToArray();
        var identityIds = rawRows.Where(x => x.Dto.ThankYouIdentityId.HasValue).Select(x => x.Dto.ThankYouIdentityId!.Value).Distinct().ToArray();
        var statuses = await (from job in db.ThankYouSendJobs.AsNoTracking()
                              join guest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                                  on (job.GuestId ?? job.SourceGuestId) equals guest.Id
                              where job.WeddingId == weddingId && job.Status != "SIMULATED" &&
                                  (guestIds.Contains(guest.Id) ||
                                   partyIds.Contains(guest.PartyId) ||
                                   (guest.ThankYouIdentityId.HasValue && identityIds.Contains(guest.ThankYouIdentityId.Value)))
                              select new ThankYouPriorStatus(guest.Id, guest.PartyId, guest.ThankYouIdentityId, job.Status)).ToListAsync(ct);
        var withStatuses = rawRows.Select(row => row.Dto with
        {
            ThankYouSendStatus = RecipientThankYouStatus(row.Dto.Id, row.PartyId, row.Dto.ThankYouIdentityId, statuses)
        }).ToArray();
        return new(withStatuses, page.Page, page.PageSize, count);
    }

    private static string? RecipientThankYouStatus(Guid guestId, Guid partyId, Guid? identityId,
        IReadOnlyList<ThankYouPriorStatus> statuses)
    {
        var matching = statuses.Where(x => x.GuestId == guestId ||
            x.PartyId == partyId ||
            (identityId.HasValue && x.ThankYouIdentityId == identityId)).Select(x => x.Status).ToArray();
        if (matching.Any(x => x is "UNKNOWN" or "REVIEW_REQUIRED")) return "REVIEW_REQUIRED";
        if (matching.Any(x => x is "PENDING" or "SENDING" or "ACCEPTED")) return "QUEUED";
        if (matching.Any(x => x is "SENT" or "DELIVERED")) return "SENT";
        if (matching.Any(x => x == "FAILED")) return "FAILED";
        return null;
    }

    public async Task<Guid> LinkRecipientProfilesAsync(Guid weddingId, Guid actor, IReadOnlyList<Guid> guestIds, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var guests = await db.Set<ReceptionInvitation>().Include(x => x.Party!).ThenInclude(p => p.Members).IgnoreQueryFilters()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && guestIds.Contains(x.Id)).ToListAsync(ct);
        if (guests.Count != guestIds.Count)
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more guest profiles are unavailable.");

        var normalizedNames = guests.Select(x => NormalizePersonName(x.Party!.RecipientName)).Distinct(StringComparer.Ordinal).ToArray();
        var repeatedContact = guests
            .SelectMany(guest => new[]
            {
                PartyContacts.FirstEmail(guest.Party!.Members) is { } em ? $"EMAIL|{em.ToLowerInvariant()}" : null,
                PartyContacts.FirstPhone(guest.Party!.Members) is { } phone && phone.Count(char.IsDigit) >= 7
                    ? $"PHONE|{new string(phone.Where(char.IsDigit).ToArray())}"
                    : null
            })
            .Where(x => x is not null)
            .GroupBy(x => x!, StringComparer.Ordinal)
            .Any(group => group.Count() > 1);
        if (normalizedNames.Length != 1 || !repeatedContact)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_RECIPIENT_PROFILES_NOT_DUPLICATES",
                "Only guest profiles with the same name and a shared email address or phone number can be linked.");

        var oldIdentityIds = guests.Where(x => x.ThankYouIdentityId.HasValue)
            .Select(x => x.ThankYouIdentityId!.Value).Distinct().ToArray();
        var identityId = oldIdentityIds.FirstOrDefault();
        if (identityId == Guid.Empty) identityId = Guid.NewGuid();
        if (oldIdentityIds.Length > 1)
        {
            var linked = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Where(x => x.WeddingId == weddingId && x.ThankYouIdentityId.HasValue && oldIdentityIds.Contains(x.ThankYouIdentityId.Value))
                .ToListAsync(ct);
            foreach (var guest in linked) { guest.ThankYouIdentityId = identityId; guest.Version++; }
        }
        foreach (var guest in guests)
        {
            if (guest.ThankYouIdentityId != identityId) { guest.ThankYouIdentityId = identityId; guest.Version++; }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_invitations", identityId, "THANK_YOU_RECIPIENT_PROFILES_LINKED", actor,
            metadata: JsonSerializer.Serialize(new { guestCount = guests.Count, guestIds })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return identityId;
    }

    public async Task<IReadOnlyList<ThankYouGuestContext>> GuestsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, CancellationToken ct)
    {
        var guests = await ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null && guestIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PartyId, x.ThankYouIdentityId, x.Party!.RecipientName,
                Email = x.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                Phone = x.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                Group = (GuestGroupKind?)x.Party.Group, x.Party.Side }).ToListAsync(ct);
        var partyIds = guests.Select(x => x.PartyId).Distinct().ToArray();
        var identityIds = guests.Where(x => x.ThankYouIdentityId.HasValue).Select(x => x.ThankYouIdentityId!.Value).Distinct().ToArray();
        var siblingInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && (partyIds.Contains(x.PartyId) || (x.ThankYouIdentityId.HasValue && identityIds.Contains(x.ThankYouIdentityId.Value))))
            .Select(x => new { x.Id, x.PartyId, x.ThankYouIdentityId }).ToListAsync(ct);
        var siblingIds = siblingInvitations.Select(x => x.Id).ToArray();
        var rsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && siblingIds.Contains(x.GuestId))
            .ToDictionaryAsync(x => x.GuestId, ct);
        var participantCounts = await db.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId.HasValue && siblingIds.Contains(x.ReceptionInvitationId.Value) && x.ArchivedAt == null && x.AttendanceStatus == "ATTENDING")
            .GroupBy(x => x.ReceptionInvitationId!.Value).Select(x => new { Id = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var gifts = await db.Set<Gift>().AsNoTracking().Where(x => x.WeddingId == weddingId && x.GuestId != null && siblingIds.Contains(x.GuestId.Value))
            .Select(x => new { GuestId = x.GuestId!.Value, x.Message, x.MessagePublic, x.Status, x.AmountReceived }).ToListAsync(ct);
        return guests.Select(g =>
        {
            var groupInvIds = siblingInvitations
                .Where(s => s.PartyId == g.PartyId || (g.ThankYouIdentityId.HasValue && s.ThankYouIdentityId == g.ThankYouIdentityId))
                .Select(s => s.Id).ToHashSet();
            rsvps.TryGetValue(g.Id, out var rsvp);
            var publicWish = gifts.Where(x => groupInvIds.Contains(x.GuestId) && x.MessagePublic && !string.IsNullOrWhiteSpace(x.Message))
                .OrderByDescending(x => x.Status == Gift.Paid).Select(x => x.Message).FirstOrDefault();
            var paidAmount = gifts.Where(x => groupInvIds.Contains(x.GuestId) && x.Status == Gift.Paid).Sum(x => x.AmountReceived ?? 0);
            return new ThankYouGuestContext(g.Id, g.RecipientName, g.Email, g.Phone,
                g.Group?.Vietnamese(),
                g.Side, rsvp?.Status ?? "PENDING", rsvp?.ConfirmedPartySize ?? participantCounts.GetValueOrDefault(g.Id, 0),
                publicWish, paidAmount > 0 ? paidAmount : null);
        }).ToArray();
    }

    public async Task<ThankYouMessageDto> CreateAsync(ThankYouMessage message, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(message.WeddingId, message.CreatedBy, ct);
        await ReceptionGuestPersistence.RequireActiveOrFinalized(db, message.WeddingId, message.GuestId, ct);
        var name = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == message.GuestId).Select(g => g.Party!.RecipientName).SingleAsync(ct);
        message.SnapshotRecipient(message.GuestId!.Value, name);
        db.ThankYouMessages.Add(message);
        db.AuditLogs.Add(AuditLog.ForEntity(message.WeddingId, "thank_you_messages", message.Id, "THANK_YOU_MESSAGE_GENERATED", message.CreatedBy,
            metadata: JsonSerializer.Serialize(new { message.GuestId, message.Tone, message.Model, message.UsedFallback, message.IncludesGiftAmount })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await DtoAsync(message, ct);
    }

    public async Task<IReadOnlyList<ThankYouMessageDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var rows = await (from message in db.ThankYouMessages.AsNoTracking()
                          join liveGuest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on message.GuestId equals liveGuest.Id into recipients
                          from guest in recipients.DefaultIfEmpty()
                          join wg in db.Set<Party>().AsNoTracking() on guest.PartyId equals wg.Id into wgs
                          from wg in wgs.DefaultIfEmpty()
                          where message.WeddingId == weddingId
                          orderby message.CreatedAt descending
                          select new { message, RecipientName = wg == null ? message.RecipientNameSnapshot ?? "Guest" : wg.RecipientName }).Take(500).ToListAsync(ct);
        return rows.Select(x => Dto(x.message, x.RecipientName)).ToArray();
    }

    public async Task<ThankYouMessageDto> GetAsync(Guid weddingId, Guid messageId, CancellationToken ct)
    {
        var row = await (from message in db.ThankYouMessages.AsNoTracking()
                         join liveGuest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on message.GuestId equals liveGuest.Id into recipients
                         from guest in recipients.DefaultIfEmpty()
                         join wg in db.Set<Party>().AsNoTracking() on guest.PartyId equals wg.Id into wgs
                         from wg in wgs.DefaultIfEmpty()
                         where message.WeddingId == weddingId && message.Id == messageId
                         select new { message, RecipientName = wg == null ? message.RecipientNameSnapshot ?? "Guest" : wg.RecipientName }).SingleOrDefaultAsync(ct) ?? throw Missing();
        return Dto(row.message, row.RecipientName);
    }

    public async Task<ThankYouMessageDto> EditAsync(Guid weddingId, Guid messageId, Guid actor, EditThankYouMessage input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var entity = await db.ThankYouMessages.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == messageId, ct) ?? throw Missing();
        if (!entity.GuestId.HasValue) throw Missing();
        await ReceptionGuestPersistence.RequireActiveOrFinalized(db, weddingId, entity.GuestId, ct);
        if (entity.Version != input.ExpectedVersion) throw Conflict("CONCURRENCY_CONFLICT", "Message changed. Reload it before saving.");
        try { entity.Edit(input.Content.Trim(), input.IncludeGiftAmount, input.IncludeGiftAmount ? entity.GiftAmount : null, clock.GetUtcNow()); }
        catch (ArgumentException) { throw new FluentValidation.ValidationException("Invalid thank-you message content or gift amount option."); }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "thank_you_messages", entity.Id, "THANK_YOU_MESSAGE_EDITED", actor,
            metadata: JsonSerializer.Serialize(new { entity.Version, entity.IncludesGiftAmount })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await GetAsync(weddingId, messageId, ct);
    }

    public async Task<ThankYouMessageDto> ApproveAsync(Guid weddingId, Guid messageId, Guid actor, int expectedVersion, CancellationToken ct)
    {
        if (expectedVersion <= 0) throw new FluentValidation.ValidationException("ExpectedVersion must be positive.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var entity = await db.ThankYouMessages.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == messageId, ct) ?? throw Missing();
        if (!entity.GuestId.HasValue) throw Missing();
        await ReceptionGuestPersistence.RequireActiveOrFinalized(db, weddingId, entity.GuestId, ct);
        if (entity.Version != expectedVersion) throw Conflict("CONCURRENCY_CONFLICT", "Message changed. Reload it before approving.");
        try { entity.Approve(actor, clock.GetUtcNow()); }
        catch (InvalidOperationException) { throw Conflict("THANK_YOU_MESSAGE_LOCKED", "Only a draft can be approved."); }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "thank_you_messages", entity.Id, "THANK_YOU_MESSAGE_APPROVED", actor,
            metadata: JsonSerializer.Serialize(new { entity.Version, entity.IncludesGiftAmount })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await GetAsync(weddingId, messageId, ct);
    }

    public async Task<ThankYouBatchQueued> QueueAsync(Guid weddingId, Guid actor, string key, IReadOnlyList<Guid> messageIds,
        IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl, bool confirmReceptionsEnded, CancellationToken ct,
        bool allowSeparateDuplicates = false)
    {
        if (receptionId.HasValue)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_WEDDING_WIDE_ONLY",
                "Thank-you messages are sent once to the wedding-wide guest list, not separately by reception.");
        var ids = messageIds.Order().ToArray();
        var canonical = allowSeparateDuplicates
            ? JsonSerializer.Serialize(new { ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), receptionId, allowSeparateDuplicates })
            : JsonSerializer.Serialize(new { ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), receptionId });
        var requestHash = Hash(canonical); var idempotencyHash = Hash(key);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var prior = await db.ThankYouSendBatches.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.IdempotencyHash == idempotencyHash, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != requestHash) throw Conflict("IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was already used for another request.");
            await tx.CommitAsync(ct); return new(prior.Id, true);
        }
        var rawRows = await (from message in db.ThankYouMessages
                             join guest in ReceptionGuestPersistence.ActiveOrFinalized(db).Include(x => x.Party!).ThenInclude(p => p.Members) on message.GuestId equals guest.Id
                             where message.WeddingId == weddingId && ids.Contains(message.Id) && message.Status == "APPROVED" && guest.ArchivedAt == null && guest.Party!.ArchivedAt == null
                             select new { Message = message, Guest = guest }).ToListAsync(ct);
        if (rawRows.Count != ids.Length) throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_APPROVAL_REQUIRED", "Every selected message must be approved and belong to this wedding.");
        var rows = rawRows.OrderBy(x => x.Guest.Id).DistinctBy(x => x.Guest.PartyId).ToList();
        await EnsureReceptionsEndedAsync(weddingId, confirmReceptionsEnded, ct);
        await EnsureNotAlreadyThankedAsync(weddingId, rows.Select(x => new ThankYouRecipientIdentity(
            x.Guest.Id, x.Guest.PartyId, x.Guest.ThankYouIdentityId, x.Guest.Party!.RecipientName, PartyContacts.FirstEmail(x.Guest.Party.Members), PartyContacts.FirstPhone(x.Guest.Party.Members))).ToArray(), ct, allowSeparateDuplicates);
        if (rows.Any(x => (x.Guest.InvitationToken ?? x.Guest.Party!.InvitationToken) is not { Length: 64 }))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_INVITATION_TOKEN_REQUIRED", "Every guest must have an active personal link before sending.");
        if (channels.Contains("EMAIL") && rows.Any(x => string.IsNullOrWhiteSpace(PartyContacts.FirstEmail(x.Guest.Party!.Members))) ||
            channels.Contains("SMS") && rows.Any(x => string.IsNullOrWhiteSpace(PartyContacts.FirstPhone(x.Guest.Party!.Members))))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_CONTACT_REQUIRED", "Every selected guest needs contact details for the chosen channels.");

        var weddingTitle = await db.Weddings.Where(x => x.Id == weddingId).Select(x => x.Title).SingleAsync(ct);
        var batch = ThankYouSendBatch.Create(weddingId, idempotencyHash, requestHash, clock.GetUtcNow());
        db.ThankYouSendBatches.Add(batch);
        var voices = await ThankYouVoicePersistence.LoadAsync(db, weddingId, rows.Select(x => x.Guest.Id).ToArray(), ct);
        foreach (var row in rows)
        {
            var voice = voices[row.Guest.Id];
            var effectiveToken = row.Guest.InvitationToken ?? row.Guest.Party!.InvitationToken;
            var rendered = ThankYouMessageContent.Render(row.Message.Content, voice, row.Message.GiftAmount);
            var link = $"{frontendUrl.TrimEnd('/')}/thank-you/{effectiveToken}";
            foreach (var channel in channels)
            {
                var content = channel == "EMAIL" ? rendered : $"Xin cảm ơn {Short(voice.Name, 32)} vì lời chúc và tình cảm của {voice.GuestPronoun}! Xem thư: {link}";
                if (channel == "SMS" && SmsSegmentCounter.CountSegments(content) > 3)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_SMS_TOO_LONG", "The thank-you SMS and personal link exceed three SMS segments.");
                var job = ThankYouSendJob.Create(batch.Id, weddingId, row.Message.Id, row.Guest.Id, channel,
                    channel == "EMAIL" ? PartyContacts.FirstEmail(row.Guest.Party!.Members)! : NormalizeSmsPhone(PartyContacts.FirstPhone(row.Guest.Party!.Members)), content, clock.GetUtcNow());
                job.SnapshotRecipient(row.Guest.Id, row.Guest.Party.RecipientName); db.ThankYouSendJobs.Add(job);
            }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "thank_you_send_batches", batch.Id, "THANK_YOU_MESSAGES_QUEUED", actor,
            metadata: JsonSerializer.Serialize(new { guestCount = rows.Count, channels,
                scope = "ALL_WEDDING_RECEPTIONS", confirmReceptionsEnded })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(batch.Id, false);
    }

    public async Task<ThankYouBatchQueued> QueueTemplateAsync(Guid weddingId, Guid actor, string key, Guid templateId,
        IReadOnlyList<Guid> guestIds, IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl,
        string? smsContent, bool confirmReceptionsEnded, CancellationToken ct, bool allowSeparateDuplicates = false)
    {
        if (receptionId.HasValue)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_WEDDING_WIDE_ONLY",
                "Thank-you messages are sent once to the wedding-wide guest list, not separately by reception.");
        var ids = guestIds.Order().ToArray();
        var canonical = smsContent is null
            ? (allowSeparateDuplicates
                ? JsonSerializer.Serialize(new { templateId, guestIds = ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), receptionId, allowSeparateDuplicates })
                : JsonSerializer.Serialize(new { templateId, guestIds = ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), receptionId }))
            : (allowSeparateDuplicates
                ? JsonSerializer.Serialize(new { templateId, guestIds = ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), smsContent, receptionId, allowSeparateDuplicates })
                : JsonSerializer.Serialize(new { templateId, guestIds = ids, channels = channels.Order(StringComparer.Ordinal).ToArray(), smsContent, receptionId }));
        var requestHash = Hash(canonical); var idempotencyHash = Hash(key);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var prior = await db.ThankYouSendBatches.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.IdempotencyHash == idempotencyHash, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != requestHash) throw Conflict("IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was already used for another request.");
            await tx.CommitAsync(ct); return new(prior.Id, true);
        }

        var template = await db.Set<ThankYouTemplate>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == templateId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "THANK_YOU_TEMPLATE_NOT_FOUND", "Template is unavailable in this wedding.");
        if (template.Status != "APPROVED")
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_APPROVAL_REQUIRED", "Approve the shared template before sending.");
        var rawGuests = await ReceptionGuestPersistence.ActiveOrFinalized(db)
            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null && ids.Contains(x.Id))
            .Select(x => new { x.Id, x.PartyId, x.Party!.RecipientName,
                Email = x.Party.Members.Where(m => m.ArchivedAt == null && m.Email != null && m.Email != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Email).FirstOrDefault(),
                Phone = x.Party.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault(),
                Token = x.InvitationToken ?? x.Party.InvitationToken, x.ThankYouIdentityId }).ToListAsync(ct);
        if (rawGuests.Count != ids.Length)
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this wedding.");
        var guests = rawGuests.OrderBy(x => x.Id).DistinctBy(x => x.PartyId).ToList();
        await EnsureReceptionsEndedAsync(weddingId, confirmReceptionsEnded, ct);
        await EnsureNotAlreadyThankedAsync(weddingId, guests.Select(x => new ThankYouRecipientIdentity(
            x.Id, x.PartyId, x.ThankYouIdentityId, x.RecipientName, x.Email, x.Phone)).ToArray(), ct, allowSeparateDuplicates);
        if (channels.Contains("EMAIL") && guests.Any(x => x.Token is not { Length: 64 }))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_INVITATION_TOKEN_REQUIRED", "Every guest must have an active personal link before sending.");
        if (channels.Contains("EMAIL") && guests.Any(x => string.IsNullOrWhiteSpace(x.Email)) ||
            channels.Contains("SMS") && guests.Any(x => string.IsNullOrWhiteSpace(x.Phone)))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_CONTACT_REQUIRED", "Every selected guest needs contact details for the chosen channels.");

        var selectedPartyIds = guests.Select(x => x.PartyId).Distinct().ToArray();
        var selectedIdentityIds = guests.Where(x => x.ThankYouIdentityId.HasValue).Select(x => x.ThankYouIdentityId!.Value).Distinct().ToArray();
        var siblingInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && (selectedPartyIds.Contains(x.PartyId) || (x.ThankYouIdentityId.HasValue && selectedIdentityIds.Contains(x.ThankYouIdentityId.Value))))
            .Select(x => new { x.Id, x.PartyId, x.ThankYouIdentityId }).ToListAsync(ct);
        var siblingIds = siblingInvitations.Select(x => x.Id).ToArray();
        var paidByInvitation = await db.Set<Gift>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.GuestId != null && siblingIds.Contains(x.GuestId.Value) && x.Status == Gift.Paid)
            .GroupBy(x => x.GuestId!.Value)
            .Select(x => new { GuestId = x.Key, Amount = x.Sum(g => g.AmountReceived ?? 0) })
            .ToDictionaryAsync(x => x.GuestId, x => x.Amount, ct);
        var batch = ThankYouSendBatch.Create(weddingId, idempotencyHash, requestHash, clock.GetUtcNow());
        db.ThankYouSendBatches.Add(batch);
        var weddingTitle = await db.Weddings.Where(x => x.Id == weddingId).Select(x => x.Title).SingleAsync(ct);
        var voices = await ThankYouVoicePersistence.LoadAsync(db, weddingId, guests.Select(x => x.Id).ToArray(), ct);
        foreach (var guest in guests)
        {
            var voice = voices[guest.Id];
            var paidAmount = siblingInvitations
                .Where(s => s.PartyId == guest.PartyId || (guest.ThankYouIdentityId.HasValue && s.ThankYouIdentityId == guest.ThankYouIdentityId))
                .Sum(s => paidByInvitation.GetValueOrDefault(s.Id));
            var letter = ThankYouContent.Render(template.Content, voice,
                template.IncludesGiftAmount && paidAmount > 0 ? paidAmount : null);
            foreach (var channel in channels)
            {
                var content = channel == "EMAIL" ? letter : ThankYouSmsText.Render(ThankYouSmsText.Validate(smsContent), voice, weddingTitle);
                if (channel == "SMS" && SmsSegmentCounter.CountSegments(content) > 3)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_SMS_TOO_LONG", "The thank-you SMS exceeds three SMS segments.");
                var job = ThankYouSendJob.CreateForTemplate(batch.Id, weddingId, template.Id, guest.Id,
                    channel, channel == "EMAIL" ? guest.Email!.Trim() : NormalizeSmsPhone(guest.Phone), content, letter, clock.GetUtcNow());
                job.SnapshotRecipient(guest.Id, guest.RecipientName); db.ThankYouSendJobs.Add(job);
            }
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "thank_you_send_batches", batch.Id, "THANK_YOU_MESSAGES_QUEUED", actor,
            metadata: JsonSerializer.Serialize(new { templateId, guestCount = guests.Count, channels,
                includeGiftAmount = template.IncludesGiftAmount, scope = "ALL_WEDDING_RECEPTIONS", confirmReceptionsEnded })));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(batch.Id, false);
    }

    public async Task<IReadOnlyList<ThankYouSmsPreviewItem>> PreviewSmsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds,
        Guid? receptionId, string frontendUrl, string? smsContent, CancellationToken ct)
    {
        var text = ThankYouSmsText.Validate(smsContent);
        await EnsureReceptionScopeAsync(weddingId, receptionId, guestIds, ct);
        var guests = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && guestIds.Contains(x.Id))
            .Select(x => new { x.Id,
                Phone = x.Party!.Members.Where(m => m.ArchivedAt == null && m.Phone != null && m.Phone != "").OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id).Select(m => m.Phone).FirstOrDefault() }).ToListAsync(ct);
        if (guests.Count != guestIds.Count) throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more guests are unavailable.");
        var weddingTitle = await db.Weddings.Where(x => x.Id == weddingId).Select(x => x.Title).SingleAsync(ct);
        var voices = await ThankYouVoicePersistence.LoadAsync(db, weddingId, guestIds, ct);
        return guests.Select(guest =>
        {
            var voice = voices[guest.Id];
            var content = ThankYouSmsText.Render(text, voice, weddingTitle);
            var length = SmsSegmentCounter.Measure(content);
            return new ThankYouSmsPreviewItem(guest.Id, voice.Name, content, length.Encoding, length.Units, length.Segments, !string.IsNullOrWhiteSpace(guest.Phone));
        }).ToArray();
    }

    public async Task<IReadOnlyList<ThankYouSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct)
    {
        var batches = await db.ThankYouSendBatches.AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .Select(x => new { x.Id, x.CreatedAt, x.ReceptionId, x.ReceptionTypeSnapshot })
            .ToListAsync(ct);
        if (batches.Count == 0) return [];
        var batchIds = batches.Select(b => b.Id).ToArray();
        var jobsByBatch = (await db.ThankYouSendJobs.AsNoTracking()
            .Where(x => batchIds.Contains(x.BatchId))
            .Select(x => new { x.BatchId, x.Channel, x.Status })
            .ToListAsync(ct))
            .ToLookup(x => x.BatchId);
        var summaries = new List<ThankYouSendBatchSummaryDto>(batches.Count);
        foreach (var batch in batches)
        {
            var jobs = jobsByBatch[batch.Id].ToArray();
            var sent = jobs.Count(x => x.Status is "SENT" or "DELIVERED");
            var failed = jobs.Count(x => x.Status == "FAILED");
            var accepted = jobs.Count(x => x.Status == "ACCEPTED");
            var delivered = jobs.Count(x => x.Status == "DELIVERED");
            var unknown = jobs.Count(x => x.Status is "UNKNOWN" or "REVIEW_REQUIRED");
            var simulated = jobs.Count(x => x.Status == "SIMULATED");
            var pending = jobs.Count(x => x.Status is "PENDING" or "SENDING");
            var status = pending + accepted > 0 ? "PENDING" : unknown > 0 ? "NEEDS_REVIEW" : failed == jobs.Length ? "FAILED" :
                failed > 0 ? "PARTIAL_FAILED" : simulated == jobs.Length ? "SIMULATED" : simulated > 0 ? "COMPLETED" : "SENT";
            var channels = jobs.Select(x => x.Channel).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToArray();
            summaries.Add(new(batch.Id, status, channels, jobs.Length, sent, failed, pending, batch.CreatedAt,
                accepted, delivered, unknown, simulated, batch.ReceptionId, batch.ReceptionTypeSnapshot));
        }
        return summaries;
    }

    public async Task<ThankYouSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct)
    {
        var batch = await db.ThankYouSendBatches.AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == batchId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "THANK_YOU_BATCH_NOT_FOUND", "Send batch is unavailable in this wedding.");
        var jobs = await db.ThankYouSendJobs.AsNoTracking().Where(x => x.BatchId == batchId)
            .OrderBy(x => x.Id).Select(x => new ThankYouSendJobDto(x.Id, x.MessageId, x.TemplateId, x.GuestId ?? x.SourceGuestId ?? Guid.Empty, x.Channel,
                x.Recipient, x.Status, x.AttemptCount, x.SentAt, x.ErrorCode, x.ProviderAcceptedAt, x.DeliveredAt)).ToListAsync(ct);
        var sent = jobs.Count(x => x.Status is "SENT" or "DELIVERED"); var failed = jobs.Count(x => x.Status == "FAILED");
        var accepted = jobs.Count(x => x.Status == "ACCEPTED"); var delivered = jobs.Count(x => x.Status == "DELIVERED");
        var unknown = jobs.Count(x => x.Status is "UNKNOWN" or "REVIEW_REQUIRED"); var simulated = jobs.Count(x => x.Status == "SIMULATED");
        var pending = jobs.Count(x => x.Status is "PENDING" or "SENDING");
        var status = pending + accepted > 0 ? "PENDING" : unknown > 0 ? "NEEDS_REVIEW" : failed == jobs.Count ? "FAILED" :
            failed > 0 ? "PARTIAL_FAILED" : simulated == jobs.Count ? "SIMULATED" : simulated > 0 ? "COMPLETED" : "SENT";
        return new(batch.Id, status, jobs.Count, sent, failed, pending, batch.CreatedAt, jobs, accepted, delivered,
            unknown, simulated, batch.ReceptionId, batch.ReceptionTypeSnapshot);
    }

    public async Task<int> RetryAsync(Guid weddingId, Guid batchId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        var batch = await db.ThankYouSendBatches.SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == batchId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "THANK_YOU_BATCH_NOT_FOUND", "Send batch is unavailable in this wedding.");
        var jobs = await db.ThankYouSendJobs.Where(x => x.BatchId == batch.Id && x.Status == ThankYouSendJob.Failed && x.GuestId != null && ReceptionGuestPersistence.ActiveOrFinalized(db).Any(g => g.Id == x.GuestId)).ToListAsync(ct);
        foreach (var job in jobs) job.Retry(clock.GetUtcNow());
        if (jobs.Count > 0)
        {
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "thank_you_send_batches", batchId, "THANK_YOU_MESSAGES_RETRY_REQUESTED", actor,
                metadata: JsonSerializer.Serialize(new { count = jobs.Count })));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct); return jobs.Count;
    }

    public async Task<ThankYouPublicLetterDto?> PublicLetterAsync(string token, CancellationToken ct)
    {
        if (token.Length != 64 || !token.All(Uri.IsHexDigit)) return null;
        if (await PublicTokenPersistence.Retired(db, token, ct)) return null;
        var shared = await (from target in ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking()
                            join wedding in db.Weddings.AsNoTracking() on target.WeddingId equals wedding.Id
                            join owner in db.Users.AsNoTracking() on wedding.OwnerUserId equals owner.Id
                            join sibling in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on target.PartyId equals sibling.PartyId
                            join job in db.ThankYouSendJobs.AsNoTracking() on sibling.Id equals job.GuestId
                            join template in db.Set<ThankYouTemplate>().AsNoTracking() on job.TemplateId equals template.Id
                            where (target.InvitationToken == token || target.Party!.InvitationToken == token) &&
                                  target.ArchivedAt == null && target.Party!.ArchivedAt == null &&
                                  wedding.Status != "ARCHIVED" && owner.Status == "ACTIVE" &&
                                  template.Status == "APPROVED" && (job.Status == ThankYouSendJob.Sent || job.Status == "DELIVERED") && job.LetterSnapshot != null
                            orderby job.SentAt descending, job.Channel
                            select new { target.WeddingId, GuestId = target.Id, wedding.Title, Letter = job.LetterSnapshot!, SentAt = job.SentAt!.Value })
            .FirstOrDefaultAsync(ct);
        if (shared is not null)
        {
            var name = (await ThankYouVoicePersistence.LoadAsync(db, shared.WeddingId, [shared.GuestId], ct))[shared.GuestId].Name;
            return new(name, shared.Title, shared.Letter, shared.SentAt);
        }
        var personal = await (from target in ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking()
                      join wedding in db.Weddings.AsNoTracking() on target.WeddingId equals wedding.Id
                      join owner in db.Users.AsNoTracking() on wedding.OwnerUserId equals owner.Id
                      join sibling in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on target.PartyId equals sibling.PartyId
                      join message in db.ThankYouMessages.AsNoTracking() on sibling.Id equals message.GuestId
                      join job in db.ThankYouSendJobs.AsNoTracking() on message.Id equals job.MessageId
                      where (target.InvitationToken == token || target.Party!.InvitationToken == token) &&
                            target.ArchivedAt == null && target.Party!.ArchivedAt == null &&
                            wedding.Status != "ARCHIVED" && owner.Status == "ACTIVE" &&
                            message.Status == "APPROVED" && (job.Status == ThankYouSendJob.Sent || job.Status == "DELIVERED")
                      orderby job.SentAt descending, job.Channel
                      select new { target.WeddingId, GuestId = target.Id, wedding.Title, message.Content, message.GiftAmount, SentAt = job.SentAt!.Value })
            .FirstOrDefaultAsync(ct);
        if (personal is null) return null;
        var voice = (await ThankYouVoicePersistence.LoadAsync(db, personal.WeddingId, [personal.GuestId], ct))[personal.GuestId];
        return new(voice.Name, personal.Title, ThankYouMessageContent.Render(personal.Content, voice, personal.GiftAmount), personal.SentAt);
    }

    public async Task<IReadOnlyList<ThankYouDeliveryMessage>> ClaimDueAsync(Guid leaseId, int limit, string frontendUrl, CancellationToken ct,
        bool smsEnabled = true, string? smsProviderName = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE inviteme.thank_you_send_jobs AS job
            SET status = 'REVIEW_REQUIRED', error_code = 'SMS_SEND_OUTCOME_UNKNOWN', lease_id = NULL, lease_expires_at = NULL
            FROM inviteme.weddings AS wedding
            WHERE job.wedding_id = wedding.id AND wedding.status <> 'ARCHIVED'
              AND job.status = 'SENDING' AND job.channel = 'SMS' AND job.provider_name = 'TEXTBEE' AND job.lease_expires_at <= {now}
            """, ct);
        var jobs = await db.ThankYouSendJobs.FromSqlInterpolated($"""
            SELECT job.* FROM inviteme.thank_you_send_jobs AS job
            JOIN inviteme.weddings AS wedding ON wedding.id = job.wedding_id
            WHERE wedding.status <> 'ARCHIVED'
              AND EXISTS (SELECT 1 FROM inviteme.reception_invitations g WHERE g."Id" = job.guest_id AND g."ArchivedAt" IS NULL
                  AND (g.reception_id IS NULL OR EXISTS (SELECT 1 FROM inviteme.wedding_receptions r WHERE r."Id" = g.reception_id AND r."Status" IN ('ACTIVE', 'FINALIZED'))))
              AND NOT EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=job.id AND d."Kind"='THANK_YOU' AND d."Resolution"='UNCERTAIN' AND d."ResolvedAt" IS NULL)
              AND (job.status <> 'SENDING' OR NOT EXISTS (SELECT 1 FROM inviteme.reception_invitations g WHERE g."Id"=job.guest_id AND g.reception_id IS NOT NULL)
                  OR EXISTS (SELECT 1 FROM inviteme.reception_dispatches d WHERE d."JobId"=job.id AND d."Kind"='THANK_YOU' AND d."LeaseId"=job.lease_id AND d."AdmittedAt" IS NULL))
              AND ((job.status = 'PENDING' AND job.next_attempt_at <= {now}) OR
                   (job.status = 'SENDING' AND job.lease_expires_at <= {now} AND (job.channel = 'EMAIL' OR job.provider_name = 'MOCK')))
              AND (job.channel = 'EMAIL' OR (job.channel = 'SMS' AND {smsEnabled}))
            ORDER BY job.next_attempt_at, job.id LIMIT {limit} FOR UPDATE OF job SKIP LOCKED
            """).ToListAsync(ct);
        foreach (var job in jobs)
        {
            job.Claim(leaseId, now, TimeSpan.FromMinutes(2));
            job.SetProviderNameForClaim(job.Channel == "SMS" ? (smsProviderName ?? "UNKNOWN") : "SMTP");
            var receptionId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == job.GuestId).Select(g => EF.Property<Guid?>(g, "ReceptionId")).SingleOrDefaultAsync(ct);
            await ReceptionDispatchPersistence.Start(db, job.WeddingId, receptionId, job.Id, "THANK_YOU", leaseId, now, ct, job.Recipient, job.ProviderName);
        }
        if (jobs.Count > 0) await db.SaveChangesAsync(ct);
        var rows = await (from job in db.ThankYouSendJobs.AsNoTracking()
                          join guest in ReceptionGuestPersistence.ActiveOrFinalized(db).AsNoTracking() on job.GuestId equals guest.Id
                          join wedding in db.Weddings.AsNoTracking() on job.WeddingId equals wedding.Id
                          where jobs.Select(x => x.Id).Contains(job.Id)
                          select new { job, Token = guest.InvitationToken ?? guest.Party!.InvitationToken, wedding.Title }).ToListAsync(ct);
        await tx.CommitAsync(ct);
        return rows.Select(x => new ThankYouDeliveryMessage(x.job.Id, x.job.WeddingId, x.job.MessageId, x.job.TemplateId, x.job.GuestId!.Value,
            x.job.Channel, x.job.Recipient, x.job.ContentSnapshot,
            $"Lời cảm ơn từ {Short(x.Title, 120)}", $"{frontendUrl.TrimEnd('/')}/thank-you/{x.Token}" )).ToArray();
    }

    public async Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct)
    {
        var row = await (from job in db.ThankYouSendJobs.AsNoTracking()
            join guest in db.Set<ReceptionInvitation>().IgnoreQueryFilters() on job.GuestId equals guest.Id
            where job.Id == jobId select new { job.WeddingId, ReceptionId = EF.Property<Guid?>(guest, "ReceptionId") }).SingleOrDefaultAsync(ct);
        return row is not null && await ReceptionDispatchPersistence.Admit(db, row.WeddingId, row.ReceptionId, jobId, "THANK_YOU", leaseId,
            clock.GetUtcNow(), () => db.ThankYouSendJobs.AsNoTracking().AnyAsync(j => j.Id == jobId && j.LeaseId == leaseId && j.Status == "SENDING" && j.LeaseExpiresAt > clock.GetUtcNow(), ct), ct);
    }

    public async Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerId, CancellationToken ct)
    {
        var job = await db.ThankYouSendJobs.SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == ThankYouSendJob.Sending, ct);
        if (job is null) return;
        job.MarkSent(leaseId, providerId, clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "thank_you_send_jobs", job.Id, "THANK_YOU_MESSAGE_SENT", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, job.AttemptCount })));
        await ReceptionDispatchPersistence.Result(db, job.Id, "THANK_YOU", leaseId, job.Status, job.ProviderName, job.ProviderMessageId, job.ProviderStatusUpdatedAt, job.ErrorCode, ct);
        await db.SaveChangesAsync(ct);
    }

    public Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerId, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, status: "ACCEPTED", providerName, providerId, null, ct);

    public Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerId, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, status: "SIMULATED", "MOCK", providerId, null, ct);

    public Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct) =>
        UpdateSmsLeaseAsync(jobId, leaseId, status: "UNKNOWN", null, null, code, ct);

    private async Task UpdateSmsLeaseAsync(Guid jobId, Guid leaseId, string status, string? providerName,
        string? providerId, string? errorCode, CancellationToken ct)
    {
        var job = await db.ThankYouSendJobs.SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == ThankYouSendJob.Sending, ct);
        if (job is null) return;
        var now = clock.GetUtcNow();
        if (status == "ACCEPTED") job.MarkAccepted(leaseId, providerName!, providerId!, now);
        else if (status == "SIMULATED") job.MarkSimulated(leaseId, providerId!, now);
        else job.MarkUnknown(leaseId, errorCode ?? "SMS_SEND_OUTCOME_UNKNOWN", now);
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "thank_you_send_jobs", job.Id,
            status == "ACCEPTED" ? "THANK_YOU_SMS_ACCEPTED" : status == "SIMULATED" ? "THANK_YOU_SMS_SIMULATED" : "THANK_YOU_SMS_OUTCOME_UNKNOWN", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, status, provider = job.ProviderName })));
        await ReceptionDispatchPersistence.Result(db, job.Id, "THANK_YOU", leaseId, job.Status, job.ProviderName, job.ProviderMessageId, job.ProviderStatusUpdatedAt, job.ErrorCode, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct)
    {
        var job = await db.ThankYouSendJobs.SingleOrDefaultAsync(x => x.Id == jobId && x.LeaseId == leaseId && x.Status == ThankYouSendJob.Sending, ct);
        if (job is null) return;
        job.MarkFailed(leaseId, code, retry, clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(job.WeddingId, "thank_you_send_jobs", job.Id, "THANK_YOU_MESSAGE_DELIVERY_FAILED", null,
            metadata: JsonSerializer.Serialize(new { job.Channel, job.AttemptCount, errorCode = code })));
        await ReceptionDispatchPersistence.Result(db, job.Id, "THANK_YOU", leaseId, job.Status, job.ProviderName, job.ProviderMessageId, job.ProviderStatusUpdatedAt, job.ErrorCode, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordAiSmsRunAsync(Guid weddingId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actor, ct);
        await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.AiThankYouRuns, 1, ct);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "ai_thank_you_runs", Guid.NewGuid(), "AI_THANK_YOU_RUN", actor,
            metadata: JsonSerializer.Serialize(new { kind = "SMS" })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task LockWedding(Guid weddingId, Guid actor, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (wedding is null || wedding.OwnerUserId != actor)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage thank-you messages.");
        if (!wedding.CanEdit) throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding is closed.");
    }

    private async Task<ThankYouMessageDto> DtoAsync(ThankYouMessage message, CancellationToken ct)
    {
        var name = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == message.GuestId && x.WeddingId == message.WeddingId)
            .Select(x => x.Party!.RecipientName).SingleOrDefaultAsync(ct) ?? message.RecipientNameSnapshot ?? "Guest";
        return Dto(message, name);
    }
    private static ThankYouMessageDto Dto(ThankYouMessage x, string name) => new(x.Id, x.WeddingId, x.GuestId ?? x.SourceGuestId ?? Guid.Empty, name, x.Tone,
        x.Content, x.IncludesGiftAmount, x.GiftAmount, x.Status, x.Model, x.UsedFallback, x.Version, x.CreatedAt, x.UpdatedAt, x.ApprovedAt);
    private static string Short(string value, int max) => value.Length <= max ? value : value[..max];
    private static ApplicationProblemException Conflict(string code, string detail) => new(ProblemKind.Conflict, code, detail);
    private static string NormalizeSmsPhone(string? value)
    {
        try { return VietnamesePhoneNumber.ToE164(value ?? ""); }
        catch (ArgumentException) { throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_PHONE_INVALID", "A selected guest has an invalid SMS phone number."); }
    }
}
