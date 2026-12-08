using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Gifts;

public sealed partial class GiftStore
{
    public async Task<WebsiteGiftResult> CreateWebsiteQrAsync(string slug, string requestKey, CreateWebsiteGift input, CancellationToken ct)
    {
        slug = slug.Trim().ToLowerInvariant();
        var weddingId = await db.Weddings.AsNoTracking().Where(x => x.Slug == slug)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct) ?? throw Missing("WEBSITE_GIFT_UNAVAILABLE");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var site = await (from wedding in db.Weddings.AsNoTracking()
                          join settings in db.WeddingSettings.AsNoTracking() on wedding.Id equals settings.WeddingId
                          join owner in db.Users on wedding.OwnerUserId equals owner.Id
                          where wedding.Id == weddingId && wedding.Slug == slug && owner.Status == "ACTIVE" &&
                              (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED") &&
                              settings.WebsiteStatus == WebsitePublicationStatus.PUBLISHED && settings.WebsitePublishedJson != null
                          select new { wedding.Id, Snapshot = settings.WebsitePublishedJson! }).SingleOrDefaultAsync(ct)
            ?? throw Missing("WEBSITE_GIFT_UNAVAILABLE");
        using var document = JsonDocument.Parse(site.Snapshot);
        var accountId = StoryBuilderV4Contract.PublishedGiftAccount(document.RootElement, input.Role)
            ?? throw Missing("WEBSITE_GIFT_UNAVAILABLE");
        var account = await db.Set<GiftBankAccount>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == site.Id && x.Id == accountId, ct);
        if (account?.BankHubAccountXid is null || string.IsNullOrWhiteSpace(bankHubOptions.ApiKey) ||
            !(await plans.LimitsAsync(site.Id, ct)).GiftQr)
            throw Rule("WEBSITE_GIFT_UNAVAILABLE", "This account cannot currently track website gifts.");
        if (account.BankBin != input.BankBin || account.AccountNumber != input.AccountNumber)
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEBSITE_GIFT_ACCOUNT_CHANGED", "Refresh the website for the current receiving account.");

        var name = input.GiverName.Trim();
        var key = WebsiteRequestKey(requestKey);
        for (var attempt = 0; ; attempt++)
        {
            var existing = await db.Set<Gift>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.WeddingId == site.Id && x.IdempotencyKey == key, ct);
            if (existing is not null)
            {
                if (existing.WebsiteRole != input.Role || existing.AccountId != accountId ||
                    existing.GiverName != name || existing.AmountExpected != input.Amount)
                    throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "This request key was used for a different gift.");
                var status = await WebsiteStatus(existing, ct);
                await transaction.CommitAsync(ct);
                return new(WebsiteQrDto(existing, account, status), false, site.Id);
            }

            // Normalize the time before saving so a retry sees the same expiry as the first response.
            var now = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
            var gift = Gift.ForWebsiteQr(account, input.Role, name, GiftRules.NewCode(), input.Amount, key, now);
            db.Add(gift);
            try
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new(WebsiteQrDto(gift, account, Gift.Pending), true, site.Id);
            }
            catch (DbUpdateException e) when (attempt < 3 && UniqueViolation(e) is "uq_planning_gifts_code" or "uq_planning_gifts_idempotency")
            {
                db.Entry(gift).State = EntityState.Detached;
            }
        }
    }

    public async Task<WebsiteGiftStatusDto> WebsiteGiftStatusAsync(Guid giftId, string requestKey, CancellationToken ct)
    {
        var key = WebsiteRequestKey(requestKey);
        var gift = await db.Set<Gift>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == giftId && x.WebsiteRole != null && x.IdempotencyKey == key, ct)
            ?? throw Missing("GIFT_NOT_FOUND");
        return new(await WebsiteStatus(gift, ct));
    }

    public async Task<GiftDto> LinkWebsiteGuestAsync(Guid weddingId, Guid giftId, Guid guestId, Guid actor, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var gift = await LockGift(weddingId, giftId, ct) ?? throw Missing("GIFT_NOT_FOUND");
        if (gift.WebsiteRole is null || gift.Status != Gift.Paid)
            throw Rule("WEBSITE_GIFT_NOT_RECEIVED", "Select a received website gift.");
        if (guestId == Guid.Empty) throw Missing("GUEST_NOT_FOUND");
        await ReceptionGuestPersistence.RequireActive(db, weddingId, guestId, ct);
        if (gift.GuestId != guestId)
        {
            gift.LinkWebsiteGuest(guestId);
            db.AuditLogs.Add(Audit(gift, "WEBSITE_GIFT_GUEST_LINKED", actor));
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return Dto(gift, clock.GetUtcNow());
    }

    public async Task<IReadOnlyList<WebsiteGiftGuestOption>> SearchWebsiteGuestsAsync(Guid weddingId, string search, CancellationToken ct)
    {
        var term = search.ToLowerInvariant();
        var invitations = await (from guest in ReceptionGuestPersistence.Active(db).AsNoTracking()
                                 join reception in db.Set<WeddingReception>() on EF.Property<Guid?>(guest, "ReceptionId") equals (Guid?)reception.Id into receptions
                                 from reception in receptions.DefaultIfEmpty()
                                 where guest.WeddingId == weddingId && guest.Party!.RecipientName.ToLower().Contains(term)
                                 orderby guest.Party!.RecipientName, guest.Id
                                 select new { guest.Id, guest.Party!.RecipientName, guest.Party.Phone,
                                     Type = reception == null ? null : (WeddingReceptionType?)reception.Type })
            .Take(20).ToListAsync(ct);
        return invitations.Select(x => new WebsiteGiftGuestOption(x.Id, x.RecipientName, x.Type?.ToString(),
            x.Phone is { Length: >= 4 } ? x.Phone[^4..] : null)).ToList();
    }

    private static string WebsiteRequestKey(string value) =>
        $"W:{Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value.ToUpperInvariant())))}";

    private async Task<string> WebsiteStatus(Gift gift, CancellationToken ct) =>
        gift.Status == Gift.Pending && await db.Set<GiftTransaction>().AsNoTracking().AnyAsync(
            transaction => transaction.GiftId == gift.Id && transaction.Status == GiftTransaction.Unmatched, ct)
            ? "REVIEW" : gift.DisplayStatus(clock.GetUtcNow());

    private static WebsiteGiftQrDto WebsiteQrDto(Gift gift, GiftBankAccount account, string status) =>
        new(gift.Id, status, gift.AmountExpected!.Value, status == Gift.Pending
            ? GiftRules.QrImageUrl(account.BankBin, account.AccountNumber, account.AccountName, gift.AmountExpected.Value, gift.Code!) : null,
            gift.Code!, gift.ExpiresAt);

    private async Task<bool> WebsiteReceivingAccountMatches(Gift gift, GiftTransaction transaction, CancellationToken ct)
    {
        if (gift.WebsiteBankBin is not { } bin || gift.WebsiteAccountNumber != transaction.AccountNumber) return false;
        IReadOnlyList<GiftBanks.Bank> directory;
        try { directory = await bankDirectory.GetAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { directory = GiftBanks.All; }
        return GiftBanks.MatchesGateway(bin, transaction.Gateway, directory);
    }

    private static string? WebsiteReviewReason(GiftTransaction transaction, Gift gift) =>
        transaction.Status == GiftTransaction.Duplicate || (transaction.Status == GiftTransaction.Unmatched && gift.Status == Gift.Paid) ? "DUPLICATE"
        : gift.Status == Gift.Cancelled ? "CANCELLED"
        : transaction.TransactionAt >= gift.ExpiresAt ? "LATE"
        : transaction.Amount != gift.AmountExpected ? "AMOUNT_MISMATCH" : null;
}
