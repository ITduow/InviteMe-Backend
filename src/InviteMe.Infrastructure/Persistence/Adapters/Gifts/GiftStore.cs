using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Features.Invitations;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Ports.Gifts;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InviteMe.Infrastructure.Persistence.Adapters.Gifts;

/// <summary>
/// Gift book persistence. InviteMe never holds money: a QR gift is a promise with a unique code until the bank
/// notification (SePay webhook) or the couple confirms it. Writes on a gift lock its row (FOR UPDATE) so the webhook
/// and a manual confirmation cannot both pay it.
/// </summary>
public sealed class GiftStore(InviteMeDbContext db, TimeProvider clock, InviteMe.Application.Features.Billing.IWeddingEntitlements plans,
    InviteMe.Infrastructure.Notifications.WeddingNotifier notifier, IBankDirectory bankDirectory) : IGiftStore
{
    internal const long GiftCodeReservationLock = 7496205636109L;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---------- guest ----------

    public async Task<GuestGiftPageDto> GuestPageAsync(string token, CancellationToken ct)
    {
        var (wedding, guest, unallocatedParty, matchedByPartyToken) = await GuestOrParty(token, ct);
        var recipientName = guest?.Party?.RecipientName ?? unallocatedParty!.RecipientName;
        var accounts = await Accounts(wedding.Id, ct);
        var enabled = guest is not null && (await plans.LimitsAsync(wedding.Id, ct)).GiftQr;
        var config = await PublishedGift(wedding.Id, ct);
        if (config is { Mode: "MANUAL" })
        {
            var banks = await bankDirectory.GetAsync(ct);
            return new(recipientName, wedding.Title, [], [], Gift.MinAmount, Gift.MaxAmount, [], true, [], "MANUAL", [],
                config.Recipients.Where(r => r.Enabled).Select(r => new ManualGiftQrDto(r.Role, r.BankBin!, banks.FirstOrDefault(b => b.Bin == r.BankBin)?.Name ?? r.BankBin!,
                    r.AccountNumber!, "", GiftRules.AccountQrImageUrl(r.BankBin!, r.AccountNumber!, ""))).ToList());
        }
        if (config is { Mode: "UPLOADED" })
            return new(recipientName, wedding.Title, [], [], Gift.MinAmount, Gift.MaxAmount, [], true, [], "UPLOADED",
                config.Recipients.Where(r => r.Enabled && r.ImageUrl != null).Select(r => new UploadedGiftQrDto(r.Role, r.ImageUrl!)).ToList());
        if (guest is null)
            return new(recipientName, wedding.Title, [], [], Gift.MinAmount, Gift.MaxAmount, [], false, []);
        var visible = config is null ? accounts.Where(account => account.ShowInInvitation).ToList()
            : config.Recipients.Where(r => r.Enabled).Select(r => accounts.FirstOrDefault(a => a.Id == r.AccountId && a.BankHubLinked) is { } a
                ? a with { Label = r.Role == "BRIDE" ? "Cô dâu" : "Chú rể" } : null).Where(a => a != null).Select(a => a!).ToList();
        var code = enabled && visible.Count > 0 ? await InvitationTransferCode(guest, ct) : null;
        var cards = code is null ? [] : visible.Select(account => new GuestGiftQrDto(account,
            GiftRules.QrImageUrl(account.BankBin, account.AccountNumber, account.AccountName, code), code)).ToList();
        var ownedGuestIds = await OwnedGuestIdsAsync(guest, matchedByPartyToken, ct);
        // The guest's own QR codes and the presents they declared; what the desk wrote down for them stays with the couple.
        var gifts = await db.Set<Gift>().AsNoTracking()
            .Where(x => x.GuestId != null && ownedGuestIds.Contains(x.GuestId.Value) && (x.Method == Gift.Qr || x.DeclaredByGuest))
            .OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        return new(recipientName, wedding.Title, visible, GiftRules.SuggestedAmounts, Gift.MinAmount, Gift.MaxAmount,
            gifts.Select(g => GuestDto(g, accounts.FirstOrDefault(a => a.Id == g.AccountId))).ToList(), enabled, cards);
    }

    private async Task<InvitationGiftSettings?> PublishedGift(Guid weddingId, CancellationToken ct)
    {
        string? snapshot;
        var weddingPublishedSnapshot = await db.WeddingSettings.AsNoTracking()
            .Where(s => s.WeddingId == weddingId && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
            .Select(s => s.InvitationPublishedSnapshotJson).SingleOrDefaultAsync(ct);
        if (db.CurrentReceptionId is { } receptionId)
        {
            var receptionDesign = await db.Set<InviteMe.Domain.Invitations.ReceptionInvitationDesign>().AsNoTracking()
                .Where(s => s.WeddingId == weddingId && s.ReceptionId == receptionId)
                .Select(s => new { s.DesignMode, s.Status, s.PublishedSnapshotJson, s.SharedPublishedSnapshotJson, s.PinnedSharedVersion })
                .SingleOrDefaultAsync(ct);
            snapshot = InvitationDesignStore.EffectiveReceptionSnapshotJson(
                receptionDesign?.DesignMode ?? InviteMe.Domain.Invitations.ReceptionInvitationDesign.ModeShared,
                receptionDesign?.Status,
                receptionDesign?.PublishedSnapshotJson,
                receptionDesign?.SharedPublishedSnapshotJson,
                receptionDesign?.PinnedSharedVersion,
                weddingPublishedSnapshot);
        }
        else
        {
            snapshot = weddingPublishedSnapshot;
        }
        if (snapshot is null) return null;
        using var json = JsonDocument.Parse(snapshot);
        return json.RootElement.TryGetProperty("document", out var document) ? InvitationGiftSettings.Read(document) : null;
    }

    private async Task<string> InvitationTransferCode(ReceptionInvitation guest, CancellationToken ct)
    {
        if (guest.GiftTransferCode is { } saved) return saved;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PlanningPersistence.LockWedding(db, guest.WeddingId, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({GiftCodeReservationLock})", ct);
        var row = await db.Set<ReceptionInvitation>().FromSqlInterpolated($"SELECT * FROM inviteme.reception_invitations WHERE \"Id\"={guest.Id} FOR UPDATE").IgnoreQueryFilters().SingleAsync(ct);
        if (row.GiftTransferCode is null)
        {
            for (var attempt = 0; ; attempt++)
            {
                row.GiftTransferCode = GiftRules.NewInvitationCode();
                if (await db.Set<RetiredGiftReference>().AnyAsync(r => r.Code == row.GiftTransferCode, ct))
                { row.GiftTransferCode = null; if (attempt >= 5) throw Rule("GIFT_CODE_UNAVAILABLE", "Retry generating the transfer reference."); continue; }
                try { await db.SaveChangesAsync(ct); break; }
                catch (DbUpdateException e) when (attempt < 3 && UniqueViolation(e) is "uq_reception_invitations_gift_transfer_code" or "uq_planning_guests_gift_transfer_code")
                { row.GiftTransferCode = null; }
            }
        }
        await tx.CommitAsync(ct);
        return row.GiftTransferCode;
    }

    public async Task<bool> OwnTransferCodeAsync(Guid weddingId, string code, CancellationToken ct) => code.StartsWith("MG", StringComparison.Ordinal)
        ? await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(guest => guest.WeddingId == weddingId && guest.GiftTransferCode == code, ct) || await db.Set<RetiredGiftReference>().AnyAsync(r => r.WeddingId == weddingId && r.Code == code, ct)
        : await db.Set<Gift>().AnyAsync(gift => gift.WeddingId == weddingId && gift.Code == code, ct);

    public async Task<GuestGiftResult> CreateQrGiftAsync(string token, string idempotencyKey, CreateGuestGift input, CancellationToken ct)
    {
        var (wedding, guestRow, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var guest = guestRow!;
        await plans.RequireFeatureAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanFeature.GiftQr, ct);
        var config = await PublishedGift(wedding.Id, ct);
        if (config is { Mode: "UPLOADED" or "MANUAL" }) throw new ApplicationProblemException(ProblemKind.BusinessRule, "GIFT_UNTRACKED_QR", "Thiệp này không liên kết ngân hàng, không tạo giao dịch theo dõi.");
        var accounts = (await Accounts(wedding.Id, ct)).Where(account => config is null ? account.ShowInInvitation
            : account.BankHubLinked && config.Recipients.Any(r => r.Enabled && r.AccountId == account.Id)).ToList();
        if (accounts.Count == 0)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GIFT_ACCOUNT_NOT_SET", "Cô dâu chú rể chưa thêm tài khoản nhận mừng.");
        var account = input.AccountId is { } id
            ? accounts.FirstOrDefault(x => x.Id == id) ?? throw Missing("GIFT_ACCOUNT_NOT_FOUND")
            : accounts.Count == 1 ? accounts[0]
            : throw new FluentValidation.ValidationException([new FluentValidation.Results.ValidationFailure(nameof(CreateGuestGift.AccountId),
                "Chọn tài khoản nhận (nhà trai hoặc nhà gái).")]);
        var key = $"G:{guest.Id:N}:{idempotencyKey}";
        var message = GiftRules.Clean(input.Message);

        for (var attempt = 0; ; attempt++)
        {
            var existing = await db.Set<Gift>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == wedding.Id && x.IdempotencyKey == key, ct);
            if (existing is not null)
            {
                if (existing.AmountExpected != input.Amount || existing.AccountId != account.Id || existing.Message != message
                    || existing.MessagePublic != input.MessagePublic)
                    throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used for a different gift.");
                return new(GuestDto(existing, account), false, wedding.Id);
            }
            var gift = Gift.ForQr(wedding.Id, guest.Id, guest.Party!.RecipientName, account.Id, GiftRules.NewCode(), input.Amount, message,
                input.MessagePublic, key, clock.GetUtcNow());
            if (!matchedByPartyToken && db.CurrentReceptionId is { } qrRecId)
                gift.RecordedAtReception(qrRecId);
            db.Add(gift);
            try { await db.SaveChangesAsync(ct); return new(GuestDto(gift, account), true, wedding.Id); }
            catch (DbUpdateException e) when (attempt < 3 && UniqueViolation(e) is "uq_planning_gifts_code" or "uq_planning_gifts_idempotency")
            {
                db.Entry(gift).State = EntityState.Detached; // new code, or the parallel request with the same key won: replay it
            }
        }
    }

    public async Task<GuestGiftDto> GuestGiftAsync(string token, Guid giftId, CancellationToken ct)
    {
        var (wedding, guest, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var ownedGuestIds = await OwnedGuestIdsAsync(guest!, matchedByPartyToken, ct);
        var gift = await db.Set<Gift>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == giftId && x.GuestId != null && ownedGuestIds.Contains(x.GuestId.Value), ct)
            ?? throw Missing("GIFT_NOT_FOUND");
        return GuestDto(gift, (await Accounts(wedding.Id, ct)).FirstOrDefault(a => a.Id == gift.AccountId));
    }

    public async Task<GuestGiftResult> ClaimAsync(string token, Guid giftId, CancellationToken ct)
    {
        var (wedding, guest, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var ownedGuestIds = await OwnedGuestIdsAsync(guest!, matchedByPartyToken, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(wedding.Id, giftId, ct);
        // "Đã chuyển" is for transfers: a declared present waits for the couple or the desk.
        if (gift is null || gift.GuestId is null || !ownedGuestIds.Contains(gift.GuestId.Value) || gift.Method != Gift.Qr) throw Missing("GIFT_NOT_FOUND");
        var changed = gift.Claim(clock.GetUtcNow());
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(GuestDto(gift, (await Accounts(wedding.Id, ct)).FirstOrDefault(a => a.Id == gift.AccountId)), changed, wedding.Id);
    }

    public async Task<GuestGiftResult> DeclareItemAsync(string token, string idempotencyKey, DeclareGuestItem input, CancellationToken ct)
    {
        var (wedding, guestRow, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var guest = guestRow!;
        await plans.RequireFeatureAsync(wedding.Id, InviteMe.Application.Features.Billing.PlanFeature.GiftQr, ct);
        var key = $"G:{guest.Id:N}:{idempotencyKey}";
        var itemName = GiftRules.Clean(input.ItemName)!;
        var message = GiftRules.Clean(input.Message);
        var note = GiftRules.Clean(input.Note);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(wedding.Id, ct);
        var existing = await db.Set<Gift>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == wedding.Id && x.IdempotencyKey == key, ct);
        if (existing is not null)
            return existing.DeclaredByGuest && existing.ItemName == itemName && existing.ItemQuantity == input.Quantity
                   && existing.Message == message && existing.MessagePublic == input.MessagePublic && existing.Note == note
                ? new(GuestDto(existing, null), false, wedding.Id)
                : throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used for a different gift.");
        var waiting = await db.Set<Gift>().CountAsync(x => x.WeddingId == wedding.Id && x.GuestId == guest.Id && x.DeclaredByGuest
            && x.Status == Gift.Pending, ct);
        if (waiting >= Gift.MaxDeclaredPerGuest)
            throw Rule("GIFT_ITEM_LIMIT", $"Bạn đã báo {Gift.MaxDeclaredPerGuest} món quà đang chờ cô dâu chú rể xác nhận.");
        var gift = Gift.DeclaredItem(wedding.Id, guest.Id, guest.Party!.RecipientName, itemName, input.Quantity, message, input.MessagePublic,
            note, key, clock.GetUtcNow());
        if (!matchedByPartyToken && db.CurrentReceptionId is { } itemRecId)
            gift.RecordedAtReception(itemRecId);
        db.Add(gift);
        // audit_logs.actor_guest_id points to the legacy guests table: the planning guest goes in the metadata.
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "gifts", gift.Id, "GIFT_ITEM_DECLARED", null, null,
            JsonSerializer.Serialize(new { guestId = guest.Id, gift.ItemName, gift.ItemQuantity }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(GuestDto(gift, null), true, wedding.Id);
    }

    public async Task<GuestGiftResult> CancelDeclaredItemAsync(string token, Guid giftId, CancellationToken ct)
    {
        var (wedding, guest, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var ownedGuestIds = await OwnedGuestIdsAsync(guest!, matchedByPartyToken, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(wedding.Id, giftId, ct);
        if (gift is null || gift.GuestId is null || !ownedGuestIds.Contains(gift.GuestId.Value) || !gift.DeclaredByGuest) throw Missing("GIFT_NOT_FOUND");
        if (gift.Status is not (Gift.Pending or Gift.Cancelled))
            throw Rule("GIFT_CLOSED", "Quà mừng này đã được ghi nhận hoặc đã huỷ.");
        var changed = gift.CancelByGuest();
        if (changed)
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "gifts", gift.Id, "GIFT_ITEM_WITHDRAWN", null, null,
                JsonSerializer.Serialize(new { guestId = gift.GuestId ?? guest!.Id, gift.ItemName, gift.ItemQuantity }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(GuestDto(gift, null), changed, wedding.Id);
    }

    // ---------- accounts ----------

    public async Task<IReadOnlyList<GiftBankAccountDto>> AccountsAsync(Guid weddingId, CancellationToken ct)
    {
        await RequireWedding(weddingId, ct);
        return await Accounts(weddingId, ct);
    }

    public async Task<GiftBankAccountDto> AddAccountAsync(Guid weddingId, SaveGiftAccount input, Guid actor, CancellationToken ct)
    {
        var bank = (await bankDirectory.GetAsync(ct)).FirstOrDefault(b => b.Bin == input.BankBin)
            ?? throw Rule("GIFT_BANK_INVALID", "Ngân hàng không có trong danh sách VietQR hiện tại. Vui lòng chọn lại.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var accounts = await db.Set<GiftBankAccount>().Where(x => x.WeddingId == weddingId).ToListAsync(ct);
        if (accounts.Count >= GiftBankAccount.MaxPerWedding)
            throw Rule("GIFT_ACCOUNT_LIMIT", "Mỗi đám cưới tối đa 2 tài khoản nhận mừng.");
        var number = input.AccountNumber.Trim();
        if (accounts.Any(x => x.BankBin == input.BankBin && x.AccountNumber == number))
            throw new ApplicationProblemException(ProblemKind.Conflict, "GIFT_ACCOUNT_EXISTS", "Tài khoản này đã được thêm.");
        var account = GiftBankAccount.Create(weddingId, input.BankBin, bank.Name, number,
            GiftRules.Ascii(input.AccountName), GiftRules.Clean(input.Label), clock.GetUtcNow());
        db.Add(account);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", account.Id, "GIFT_ACCOUNT_ADDED", actor, null,
            JsonSerializer.Serialize(new { account.BankName, last4 = number[^Math.Min(4, number.Length)..] }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(account);
    }
    public async Task<GiftBankAccountDto> SetAccountDisplayAsync(Guid weddingId, Guid accountId, SetGiftAccountDisplay input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var account = await db.Set<GiftBankAccount>().SingleOrDefaultAsync(account => account.Id == accountId && account.WeddingId == weddingId, ct)
            ?? throw Missing("GIFT_ACCOUNT_NOT_FOUND");
        account.SetInvitationDisplay(input.ShowInInvitation!.Value, GiftRules.Clean(input.Label));
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", accountId, "GIFT_ACCOUNT_DISPLAY_CHANGED", actor));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(account);
    }

    public Task<string?> BankHubCompanyAsync(Guid weddingId, CancellationToken ct) =>
        db.Set<GiftBankHub>().AsNoTracking().Where(x => x.WeddingId == weddingId).Select(x => x.CompanyXid).SingleOrDefaultAsync(ct);

    public async Task<string> SaveBankHubCompanyAsync(Guid weddingId, string companyXid, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        if (await db.Set<GiftBankHub>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct) is { } existing) return existing.CompanyXid;
        db.Add(GiftBankHub.Create(weddingId, companyXid, clock.GetUtcNow()));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return companyXid;
    }

    public async Task<BankHubSyncDto> SyncBankHubAccountsAsync(Guid weddingId, IReadOnlyList<BankHubAccount> linked, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var accounts = await db.Set<GiftBankAccount>().Where(x => x.WeddingId == weddingId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var active = linked.Where(x => x.Active && !string.IsNullOrWhiteSpace(x.AccountNumber)).ToList();
        var notAdded = new List<string>();
        foreach (var account in accounts.Where(a => a.BankHubAccountXid is not null && active.All(x => x.Xid != a.BankHubAccountXid)))
        {
            account.LinkBankHub(null);
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", account.Id, "GIFT_ACCOUNT_BANK_HUB_UNLINKED", actor));
        }
        IReadOnlyList<GiftBanks.Bank> directory;
        try { directory = await bankDirectory.GetAsync(ct); }
        catch { directory = GiftBanks.All; }
        foreach (var hub in active)
        {
            var number = hub.AccountNumber.Trim();
            var brand = hub.BrandName?.Trim();
            var bank = directory.FirstOrDefault(x => x.Bin == hub.BankBin)
                ?? GiftBanks.Find(hub.BankBin)
                ?? directory.FirstOrDefault(x => string.Equals(x.Name, brand, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(x.Code) && string.Equals(x.Code, brand, StringComparison.OrdinalIgnoreCase)))
                ?? GiftBanks.All.FirstOrDefault(x => string.Equals(x.Name, brand, StringComparison.OrdinalIgnoreCase));
            if (bank is null && !string.IsNullOrWhiteSpace(hub.BankBin) && hub.BankBin.Length == 6 && hub.BankBin.All(char.IsAsciiDigit))
                bank = new GiftBanks.Bank(hub.BankBin, string.IsNullOrWhiteSpace(brand) ? hub.BankBin : Cut(brand, 40));
            var account = accounts.FirstOrDefault(a => a.AccountNumber == number && (bank is null || a.BankBin == bank.Bin));
            if (account is null)
            {
                if (bank is null || accounts.Count >= GiftBankAccount.MaxPerWedding) { notAdded.Add(number); continue; }
                account = GiftBankAccount.Create(weddingId, bank.Bin, bank.Name, Cut(number, 30),
                    Cut(GiftRules.Ascii(hub.HolderName ?? "") is { Length: > 0 } name ? name : bank.Name, 100), null, clock.GetUtcNow());
                db.Add(account); accounts.Add(account);
                db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", account.Id, "GIFT_ACCOUNT_ADDED", actor, null,
                    JsonSerializer.Serialize(new { account.BankName, last4 = number[^Math.Min(4, number.Length)..], bankHub = true }, Json)));
            }
            if (account.BankHubAccountXid == hub.Xid) continue;
            account.LinkBankHub(Cut(hub.Xid, 64));
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", account.Id, "GIFT_ACCOUNT_BANK_HUB_LINKED", actor));
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(accounts.Select(Dto).ToList(), notAdded);
    }

    public Task<string?> BankHubAccountXidAsync(Guid weddingId, Guid accountId, CancellationToken ct) =>
        db.Set<GiftBankAccount>().AsNoTracking().Where(x => x.Id == accountId && x.WeddingId == weddingId)
            .Select(x => x.BankHubAccountXid).SingleOrDefaultAsync(ct);

    public async Task RemoveAccountAsync(Guid weddingId, Guid accountId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        var account = await db.Set<GiftBankAccount>().SingleOrDefaultAsync(x => x.Id == accountId && x.WeddingId == weddingId, ct)
            ?? throw Missing("GIFT_ACCOUNT_NOT_FOUND");
        db.Remove(account);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_bank_accounts", account.Id, "GIFT_ACCOUNT_REMOVED", actor));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }

    // ---------- gift book ----------

    public async Task<IReadOnlyList<GiftDeskGuestSearchDto>> SearchDeskGuestsAsync(Guid weddingId, string query, CancellationToken ct)
    {
        var normalized = query.ToLowerInvariant();
        return await db.Set<ReceptionInvitation>().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && g.Party!.RecipientName.ToLower().Contains(normalized))
            .OrderBy(g => g.Party!.RecipientName).ThenBy(g => g.Id).Take(20)
            .Select(g => new GiftDeskGuestSearchDto(g.Id, g.Party!.RecipientName, g.Party.Honorific, g.Party.Side))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<GiftDto>> GiftsAsync(Guid weddingId, CancellationToken ct)
    {
        await RequireWedding(weddingId, ct);
        var now = clock.GetUtcNow();
        var receptionNames = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId)
            .ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var rows = await ReceptionGifts(weddingId).AsNoTracking()
            .OrderByDescending(x => x.PaidAt ?? x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        return rows.Select(g => Dto(g, now, g.ReceptionId is { } rid && receptionNames.TryGetValue(rid, out var rName) ? rName : null)).ToList();
    }

    private IQueryable<Gift> ReceptionGifts(Guid weddingId)
    {
        var gifts = db.Set<Gift>().Where(x => x.WeddingId == weddingId);
        if (db.CurrentReceptionId is not { } receptionId) return gifts;
        return gifts.Where(gift =>
            gift.ReceptionId == receptionId
            || (gift.ReceptionId == null && gift.GuestId != null && (
                db.Set<ReceptionInvitation>().Any(guest =>
                    guest.WeddingId == weddingId && guest.ArchivedAt == null && guest.Id == gift.GuestId)
                || (gift.DeclaredByGuest && gift.Status == Gift.Pending && db.Set<ReceptionInvitation>().Any(guest =>
                    guest.WeddingId == weddingId && guest.ArchivedAt == null &&
                    db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(src =>
                        src.Id == gift.GuestId && src.WeddingId == weddingId && src.PartyId == guest.PartyId))))));
    }

    public Task<int> NeedsReviewAsync(Guid weddingId, CancellationToken ct) =>
        db.Set<GiftTransaction>().CountAsync(x => x.WeddingId == weddingId
            && (x.Status == GiftTransaction.Unmatched || x.Status == GiftTransaction.Duplicate), ct);

    public async Task<GiftDto> RecordAsync(Guid weddingId, RecordGift input, Guid actor, string? idempotencyKey, CancellationToken ct,
        bool atReception = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, ct);
        if (db.CurrentReceptionId is not null && input.GuestId is not null && !await db.Set<ReceptionInvitation>().AnyAsync(g =>
            g.Id == input.GuestId && g.WeddingId == weddingId && g.ArchivedAt == null, ct))
            throw Missing("GUEST_NOT_FOUND");
        var effectiveReceptionId = db.CurrentReceptionId;
        if (effectiveReceptionId is null && input.GuestId is { } targetGuestId)
        {
            effectiveReceptionId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Where(g => g.Id == targetGuestId && g.WeddingId == weddingId)
                .Select(g => EF.Property<Guid?>(g, "ReceptionId"))
                .SingleOrDefaultAsync(ct);
        }
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : "H:" + idempotencyKey;
        var itemName = input.Method == Gift.Item ? GiftRules.Clean(input.ItemName) : null;
        if (key is not null && await db.Set<Gift>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.IdempotencyKey == key, ct) is { } prior)
            return prior.ReceptionId == effectiveReceptionId && (db.CurrentReceptionId is null || prior.GuestId == input.GuestId) && prior.Method == input.Method && (prior.AmountReceived ?? prior.AmountExpected) == input.Amount && prior.ItemName == itemName
                   && prior.ProofId == input.ProofId
                   && prior.ItemQuantity == (itemName is null ? null : input.Quantity ?? 1) ? Dto(prior, clock.GetUtcNow())
                : throw new ApplicationProblemException(ProblemKind.Conflict, "IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used for a different gift.");
        var giver = await GiverName(weddingId, input.GuestId, input.GiverName, ct, input.ParticipantId);
        var now = clock.GetUtcNow();
        // The photo must be one this person uploaded for this wedding and not used yet.
        var proof = input.ProofId is not { } proofId ? null : await db.Set<GiftProof>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.gift_proofs WHERE id = {proofId} AND wedding_id = {weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) is { GiftId: null } found && found.UploadedBy == actor ? found : throw Missing("GIFT_PROOF_NOT_FOUND");
        var message = GiftRules.Clean(input.Message);
        // A present is handed over at the wedding: it is received when recorded. A transfer shown at the desk, with or without a
        // photo, waits for the couple to see the money arrive.
        var gift = itemName is not null
            ? Gift.ForItem(weddingId, input.GuestId, giver, itemName, input.Quantity ?? 1, input.EstimatedValue, message, actor,
                input.ReceivedAt ?? now, now, key)
            : input.Method == Gift.Cash && input.Amount is null
                ? Gift.Envelope(weddingId, input.GuestId, giver, message, actor, now, key)
            : atReception && input.Method == Gift.Transfer
                ? Gift.FromHallTransfer(weddingId, input.GuestId, giver, input.Amount!.Value, message, proof?.Id, actor, now, key)
                : Gift.Recorded(weddingId, input.GuestId, giver, input.Method, input.Amount!.Value, message, actor, input.ReceivedAt ?? now, now, key);
        gift.GivenBy(input.ParticipantId).RecordedAtReception(effectiveReceptionId);
        if (proof is not null)
        {
            if (!atReception) gift.AttachProof(proof.Id);
            proof.AttachTo(gift.Id);
        }
        db.Add(gift);
        db.AuditLogs.Add(Audit(gift, "GIFT_RECORDED", actor));
        // Reception recorded a transfer or a sealed envelope: it waits for the couple to confirm.
        if (atReception && gift.Status == Gift.Claimed)
            await notifier.GiftAsync(weddingId, NotificationTypes.GiftDeskPending,
                new(gift.Id, gift.GiverName, gift.Method, gift.AmountExpected, ReceptionId: effectiveReceptionId), actor, ct);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(gift, now);
    }

    public async Task<GiftProofDto> SaveProofAsync(Guid weddingId, string storageKey, string contentType, int size, Guid actor, CancellationToken ct)
    {
        await RequireWedding(weddingId, ct);
        var proof = GiftProof.Create(weddingId, storageKey, contentType, size, actor, clock.GetUtcNow());
        db.Add(proof);
        await db.SaveChangesAsync(ct);
        return new(proof.Id);
    }

    public async Task<GuestGiftResult> AttachGuestProofAsync(string token, Guid giftId, string storageKey, string contentType, int size,
        CancellationToken ct)
    {
        var (wedding, guest, _, matchedByPartyToken) = await GuestOrParty(token, ct, requireInvitation: true);
        var ownedGuestIds = await OwnedGuestIdsAsync(guest!, matchedByPartyToken, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(wedding.Id, giftId, ct);
        if (gift is null || gift.GuestId is null || !ownedGuestIds.Contains(gift.GuestId.Value) || gift.Method != Gift.Qr) throw Missing("GIFT_NOT_FOUND");
        if (gift.Status is Gift.Paid or Gift.Cancelled) throw Rule("GIFT_CLOSED", "Quà mừng này đã được ghi nhận hoặc đã huỷ.");
        if (gift.ProofId is not null) throw new ApplicationProblemException(ProblemKind.Conflict, "GIFT_PROOF_EXISTS", "Bạn đã gửi ảnh chuyển khoản cho quà mừng này.");
        var now = clock.GetUtcNow();
        var proofGuestId = gift.GuestId ?? guest!.Id;
        var proof = GiftProof.FromGuest(wedding.Id, proofGuestId, gift.Id, storageKey, contentType, size, now);
        db.Add(proof);
        gift.AttachProof(proof.Id);
        gift.Claim(now);
        // audit_logs.actor_guest_id points to the legacy guests table: the planning guest goes in the metadata.
        db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "gifts", gift.Id, "GIFT_PROOF_SENT", null, null,
            JsonSerializer.Serialize(new { guestId = proofGuestId, proofId = proof.Id }, Json)));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(GuestDto(gift, (await Accounts(wedding.Id, ct)).FirstOrDefault(a => a.Id == gift.AccountId)), true, wedding.Id);
    }

    public async Task<GiftProofRef?> ProofAsync(Guid weddingId, Guid giftId, Guid? uploadedBy, CancellationToken ct) =>
        await (from g in db.Set<Gift>().AsNoTracking()
               join p in db.Set<GiftProof>().AsNoTracking() on g.ProofId equals (Guid?)p.Id
               where g.Id == giftId && g.WeddingId == weddingId && p.WeddingId == weddingId && (uploadedBy == null || p.UploadedBy == uploadedBy)
               select new GiftProofRef(p.StorageKey, p.ContentType)).SingleOrDefaultAsync(ct);

    public async Task<GiftDto> ConfirmAsync(Guid weddingId, Guid giftId, long? amount, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(weddingId, giftId, ct) ?? throw Missing("GIFT_NOT_FOUND");
        if (gift.Status is Gift.Paid or Gift.Cancelled) throw Rule("GIFT_CLOSED", "Quà mừng này đã được ghi nhận hoặc đã huỷ.");
        var now = clock.GetUtcNow();
        if (gift.Method == Gift.Item)
        {
            // A present the guest declared: it has arrived. It never has an amount.
            if (amount is not null) throw Rule("GIFT_ITEM_NO_AMOUNT", "Quà hiện vật không có số tiền.");
            gift.ReceiveItem(actor, now);
        if (db.CurrentReceptionId is { } receptionId)
            gift.RecordedAtReception(receptionId);
        }
        else
        {
            // A sealed envelope has no amount until the couple counts it.
            var received = amount ?? gift.AmountExpected
                ?? throw Rule("GIFT_AMOUNT_REQUIRED", "Nhập số tiền trong phong bì để xác nhận.");
            gift.MarkPaid(received, Gift.Manual, actor, now);
        }
        db.AuditLogs.Add(Audit(gift, "GIFT_CONFIRMED", actor));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(gift, now);
    }

    public async Task<GiftDto> CancelAsync(Guid weddingId, Guid giftId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(weddingId, giftId, ct) ?? throw Missing("GIFT_NOT_FOUND");
        if (gift.Status == Gift.Paid) throw Rule("GIFT_ALREADY_PAID", "Quà mừng đã nhận, không thể huỷ.");
        if (gift.Status != Gift.Cancelled) { gift.Cancel(actor); db.AuditLogs.Add(Audit(gift, "GIFT_CANCELLED", actor)); }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(gift, clock.GetUtcNow());
    }

    public async Task<GiftDto> ReceiveDeclaredItemAsync(Guid weddingId, Guid giftId, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var gift = await LockGift(weddingId, giftId, ct);
        if (gift is null || !gift.DeclaredByGuest || (db.CurrentReceptionId.HasValue &&
            !await ReceptionGifts(weddingId).AnyAsync(g => g.Id == giftId, ct)))
            throw Missing("GIFT_NOT_FOUND");
        // Two desks may tap the same present: the second one is told it is already written down.
        if (gift.Status != Gift.Pending) throw Rule("GIFT_CLOSED", "Quà mừng này đã được ghi nhận hoặc đã huỷ.");
        var now = clock.GetUtcNow();
        gift.ReceiveItem(actor, now);
        if (db.CurrentReceptionId is { } receptionId)
            gift.RecordedAtReception(receptionId);
        db.AuditLogs.Add(Audit(gift, "GIFT_RECEIVED_AT_DESK", actor));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(gift, now);
    }

    // ---------- bank transactions ----------

    public async Task<IReadOnlyList<GiftTransactionDto>> AllTransactionsAsync(Guid weddingId, CancellationToken ct)
    {
        await RequireWedding(weddingId, ct);
        return (await db.Set<GiftTransaction>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .OrderByDescending(x => x.TransactionAt).ThenBy(x => x.Id)
            .ToListAsync(ct)).Select(Dto).ToList();
    }

    public async Task<string> TimezoneAsync(Guid weddingId, CancellationToken ct) =>
        await db.WeddingSettings.AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => x.Timezone)
            .SingleOrDefaultAsync(ct) ?? "Asia/Ho_Chi_Minh";

    public async Task<IReadOnlyList<GiftTransactionDto>> TransactionsAsync(Guid weddingId, string status, CancellationToken ct)
    {
        await RequireWedding(weddingId, ct);
        var query = db.Set<GiftTransaction>().AsNoTracking().Where(x => x.WeddingId == weddingId);
        query = status == GiftHostHandler.NeedsReview
            ? query.Where(x => x.Status == GiftTransaction.Unmatched || x.Status == GiftTransaction.Duplicate)
            : query.Where(x => x.Status == status);
        return (await query.OrderByDescending(x => x.TransactionAt).ThenBy(x => x.Id).Take(500).ToListAsync(ct)).Select(Dto).ToList();
    }

    public async Task<GiftDto> AssignAsync(Guid weddingId, Guid transactionId, AssignGiftTransaction input, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var transaction = await db.Set<GiftTransaction>()
            .FromSqlInterpolated($"SELECT * FROM inviteme.gift_transactions WHERE id = {transactionId} AND wedding_id = {weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw Missing("GIFT_TRANSACTION_NOT_FOUND");
        if (transaction.Status is not (GiftTransaction.Unmatched or GiftTransaction.Duplicate))
            throw Rule("GIFT_TRANSACTION_RESOLVED", "Giao dịch này đã được xử lý.");
        var now = clock.GetUtcNow();
        Gift gift;
        if (input.GiftId is { } giftId)
        {
            gift = await LockGift(weddingId, giftId, ct) ?? throw Missing("GIFT_NOT_FOUND");
            if (gift.Status is Gift.Paid or Gift.Cancelled) throw Rule("GIFT_CLOSED", "Quà mừng này đã được ghi nhận hoặc đã huỷ.");
            gift.MarkPaid(transaction.Amount, Gift.Manual, actor, transaction.TransactionAt);
        }
        else
        {
            var giver = await GiverName(weddingId, input.GuestId, input.GiverName, ct);
            var guestRecId = input.GuestId is null ? null : await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == weddingId && g.Id == input.GuestId.Value)
                .Select(g => EF.Property<Guid?>(g, "ReceptionId")).SingleOrDefaultAsync(ct);
            gift = Gift.FromBankTransfer(weddingId, input.GuestId, giver, transaction.Amount, GiftRules.Clean(input.Message), actor,
                transaction.TransactionAt, now).RecordedAtReception(guestRecId);
            db.Add(gift);
        }
        transaction.Assign(gift.Id, actor, now);
        db.AuditLogs.Add(Audit(gift, "GIFT_TRANSFER_ASSIGNED", actor, transaction.Id));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(gift, now);
    }

    public async Task DismissAsync(Guid weddingId, Guid transactionId, Guid actor, CancellationToken ct)
    {
        var transaction = await db.Set<GiftTransaction>().SingleOrDefaultAsync(x => x.Id == transactionId && x.WeddingId == weddingId, ct)
            ?? throw Missing("GIFT_TRANSACTION_NOT_FOUND");
        if (transaction.Status is not (GiftTransaction.Unmatched or GiftTransaction.Duplicate))
            throw Rule("GIFT_TRANSACTION_RESOLVED", "Giao dịch này đã được xử lý.");
        transaction.Dismiss(actor, clock.GetUtcNow());
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "gift_transactions", transaction.Id, "GIFT_TRANSFER_DISMISSED", actor));
        await db.SaveChangesAsync(ct);
    }

    // ---------- webhook ----------

    public async Task<GiftWebhookResult> ProcessWebhookAsync(SePayWebhookPayload payload, string rawJson, CancellationToken ct,
        string provider = GiftTransaction.SePay)
    {
        if (await Replay(provider, payload.Id, ct) is { } replay) return replay;
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var code = GiftRules.FindCode(payload.Code, payload.Content);
        var transaction = GiftTransaction.Create(provider, payload.Id, Cut(payload.Gateway, 50),
            Cut(payload.AccountNumber, 30), code is null ? null : Cut(code, 50), Cut(payload.Content, 500), Cut(payload.TransferType, 10),
            payload.TransferAmount, payload.ReferenceCode is null ? null : Cut(payload.ReferenceCode, 100),
            GiftRules.ParseSePayDate(payload.TransactionDate, now), rawJson, now);
        var paid = false;
        // A Bank Hub account is the couple's own account: salary, bills and money going out are none of our business, so
        // only transfers carrying one of that wedding's gift codes are kept.
        var bankHub = provider == GiftTransaction.SePayBankHub;
        var notGift = new GiftWebhookResult(GiftTransaction.Ignored, null, null, false, false);
        if (!string.Equals(payload.TransferType, "in", StringComparison.OrdinalIgnoreCase) || payload.TransferAmount <= 0)
        {
            if (bankHub) return notGift;
            transaction.Resolve(GiftTransaction.Ignored, null, null);
        }
        // A code only counts when the money reached one of that wedding's receiving accounts: with Bank Hub every couple links
        // their own account, so a transfer into someone else's account must not mark this couple's gift as received.
        else if (code is not null && code.StartsWith("MG", StringComparison.Ordinal) &&
                 await InvitationRecipient(code, ct) is { } recipient)
        {
            if (await InvitationAccount(recipient.WeddingId, transaction.AccountNumber, payload.Gateway, ct) is { } receivingAccount)
            {
                if (await Replay(provider, payload.Id, ct) is { } replayed) return replayed;
                await LockWedding(recipient.WeddingId, ct);
                var liveId = recipient.GuestId;
                var liveReceptionId = recipient.ReceptionId;
                if (liveId.HasValue && !await ReceptionGuestPersistence.ActiveOrFinalized(db).AnyAsync(g => g.Id == liveId, ct))
                {
                    liveId = null;
                    liveReceptionId = null;
                }
                if (liveReceptionId.HasValue && !await db.Set<WeddingReception>().AsNoTracking().AnyAsync(r => r.Id == liveReceptionId.Value && r.WeddingId == recipient.WeddingId && r.Status != WeddingReceptionStatus.DELETING, ct))
                    liveReceptionId = null;
                var receipt = Gift.FromInvitationQr(recipient.WeddingId, liveId, recipient.Name,
                    receivingAccount.Id, code, payload.TransferAmount, transaction.TransactionAt, now)
                    .RecordedAtReception(liveReceptionId);
                db.Add(receipt);
                transaction.Resolve(GiftTransaction.Matched, recipient.WeddingId, receipt.Id);
                db.AuditLogs.Add(Audit(receipt, "GIFT_PAID_BY_BANK", null, transaction.Id));
                await notifier.GiftAsync(receipt.WeddingId, NotificationTypes.GiftReceived,
                    new(receipt.Id, receipt.GiverName, receipt.Method, payload.TransferAmount), null, ct);
                paid = true;
            }
            else if (await db.Set<GiftBankAccount>().AnyAsync(x => x.WeddingId == recipient.WeddingId && x.AccountNumber == transaction.AccountNumber, ct))
            {
                transaction.Resolve(GiftTransaction.Unmatched, recipient.WeddingId, null);
            }
            else if (bankHub)
            {
                return notGift;
            }
            else
            {
                var weddings = await db.Set<GiftBankAccount>().Where(x => x.AccountNumber == transaction.AccountNumber)
                    .Select(x => x.WeddingId).Distinct().Take(2).ToListAsync(ct);
                transaction.Resolve(weddings.Count == 1 ? GiftTransaction.Unmatched : GiftTransaction.Ignored,
                    weddings.Count == 1 ? weddings[0] : null, null);
            }
        }
        else if (code is not null && !code.StartsWith("MG", StringComparison.Ordinal) && await db.Set<Gift>()
                     .FromSqlInterpolated($"SELECT * FROM inviteme.gifts WHERE code = {code} FOR UPDATE").SingleOrDefaultAsync(ct) is { } gift
                 && await db.Set<GiftBankAccount>().AnyAsync(x => x.WeddingId == gift.WeddingId && x.AccountNumber == transaction.AccountNumber, ct))
        {
            if (gift.Status == Gift.Paid) transaction.Resolve(GiftTransaction.Duplicate, gift.WeddingId, gift.Id);
            else if (gift.Status == Gift.Cancelled) transaction.Resolve(GiftTransaction.Unmatched, gift.WeddingId, null);
            else
            {
                // Paid even after the 24h code lifetime: the money is in the couple's account anyway.
                gift.MarkPaid(payload.TransferAmount, Gift.Auto, null, transaction.TransactionAt);
                transaction.Resolve(GiftTransaction.Matched, gift.WeddingId, gift.Id);
                db.AuditLogs.Add(Audit(gift, "GIFT_PAID_BY_BANK", null, transaction.Id));
                // The money is in: the couple hears about it (Bank Hub or SePay), with the amount the bank reported.
                await notifier.GiftAsync(gift.WeddingId, NotificationTypes.GiftReceived,
                    new(gift.Id, gift.GiverName, gift.Method, payload.TransferAmount), null, ct);
                paid = true;
            }
        }
        else if (bankHub) return notGift;
        else
        {
            // No known code: show it to the couple whose account received it (only when exactly one wedding uses that account).
            var weddings = await db.Set<GiftBankAccount>().Where(x => x.AccountNumber == transaction.AccountNumber)
                .Select(x => x.WeddingId).Distinct().Take(2).ToListAsync(ct);
            transaction.Resolve(weddings.Count == 1 ? GiftTransaction.Unmatched : GiftTransaction.Ignored,
                weddings.Count == 1 ? weddings[0] : null, null);
        }
        db.Add(transaction);
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException e) when (UniqueViolation(e) == "uq_planning_gift_transactions_provider_id")
        {
            await tx.RollbackAsync(ct); db.ChangeTracker.Clear();
            return await Replay(provider, payload.Id, ct) ?? throw new InvalidOperationException("Webhook replay not found.");
        }
        return new(transaction.Status, transaction.WeddingId, transaction.GiftId, false, paid);
    }

    // ---------- helpers ----------

    private async Task<GiftBankAccount?> InvitationAccount(Guid weddingId, string number, string? gateway, CancellationToken ct)
    {
        await LockWedding(weddingId, ct);
        var accounts = await db.Set<GiftBankAccount>().Where(account => account.WeddingId == weddingId && account.AccountNumber == number).ToListAsync(ct);
        if (accounts.Count == 0) return null;
        IReadOnlyList<GiftBanks.Bank> directory;
        try { directory = await bankDirectory.GetAsync(ct); }
        catch { directory = GiftBanks.All; }
        // Account numbers can coincide across banks: both the bank and number must match.
        return accounts.SingleOrDefault(account => GiftBanks.MatchesGateway(account.BankBin, gateway, directory));
    }

    private async Task<GiftWebhookResult?> Replay(string provider, long providerId, CancellationToken ct) =>
        await db.Set<GiftTransaction>().AsNoTracking()
            .Where(x => x.Provider == provider && x.ProviderTransactionId == providerId)
            .Select(x => new GiftWebhookResult(x.Status, x.WeddingId, x.GiftId, true, false)).SingleOrDefaultAsync(ct);

    private async Task<(Guid WeddingId, Guid? GuestId, Guid? ReceptionId, string Name)?> InvitationRecipient(string code, CancellationToken ct)
    {
        var guest = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.GiftTransferCode == code)
            .Select(g => new { g.WeddingId, GuestId = g.Id, ReceptionId = EF.Property<Guid?>(g, "ReceptionId"), g.Party!.RecipientName })
            .SingleOrDefaultAsync(ct);
        if (guest is not null) return (guest.WeddingId, guest.GuestId, guest.ReceptionId, guest.RecipientName);
        var retired = await db.Set<RetiredGiftReference>().AsNoTracking().SingleOrDefaultAsync(r => r.Code == code, ct);
        return retired is null ? null : (retired.WeddingId, null, null, retired.GiverNameSnapshot);
    }

    private async Task<string> GiverName(Guid weddingId, Guid? guestId, string? giverName, CancellationToken ct, Guid? participantId = null)
    {
        await ReceptionGuestPersistence.RequireActive(db, weddingId, guestId, ct);
        // A companion gives in their own name: the person must belong to the chosen invitation of this wedding.
        if (participantId is { } personId)
        {
            var person = await (from p in db.Set<InvitationSlot>().AsNoTracking()
                                join g in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking() on p.InvitationId equals g.Id
                                where p.Id == personId && p.InvitationId == guestId && g.WeddingId == weddingId
                                select (p.Guest == null ? p.DisplayLabel : p.Guest.FullName)).SingleOrDefaultAsync(ct) ?? throw Missing("PARTICIPANT_NOT_FOUND");
            return !string.IsNullOrWhiteSpace(giverName) ? GiftRules.Clean(giverName)! : person;
        }
        // A guest id must belong to this wedding even when a giver name is typed as well.
        var guestName = guestId is null ? null
            : await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.Id == guestId && x.WeddingId == weddingId).Select(x => x.Party!.RecipientName).SingleOrDefaultAsync(ct)
              ?? throw Missing("GUEST_NOT_FOUND");
        return !string.IsNullOrWhiteSpace(giverName) ? GiftRules.Clean(giverName)! : guestName ?? throw Missing("GUEST_NOT_FOUND");
    }

    private async Task<IReadOnlyList<GiftBankAccountDto>> Accounts(Guid weddingId, CancellationToken ct) =>
        (await db.Set<GiftBankAccount>().AsNoTracking().Where(x => x.WeddingId == weddingId).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(ct)).Select(Dto).ToList();

    private GuestGiftDto GuestDto(Gift g, GiftBankAccountDto? account)
    {
        var status = g.DisplayStatus(clock.GetUtcNow());
        if (g.Method == Gift.Item)
            return new(g.Id, null, null, status, g.Message, g.MessagePublic, null, null, null, g.CreatedAt, g.ExpiresAt, g.PaidAt, null,
                g.Method, g.ItemName, g.ItemQuantity, g.Note);
        var open = status is Gift.Pending or Gift.Claimed;
        var amount = g.AmountReceived ?? g.AmountExpected;
        var notice = status switch
        {
            Gift.Paid => "Cảm ơn bạn đã gửi quà mừng tới cô dâu chú rể!",
            Gift.Claimed => "Đang chờ xác nhận tiền về tài khoản cô dâu chú rể.",
            Gift.Expired => "Mã chuyển khoản đã hết hạn. Nếu bạn đã chuyển, cô dâu chú rể vẫn sẽ nhận được; nếu chưa, hãy tạo mã mới.",
            Gift.Cancelled => "Quà mừng này đã được huỷ.",
            _ => $"Quét mã QR bằng ứng dụng ngân hàng và giữ nguyên nội dung chuyển khoản {g.Code}."
        };
        return new(g.Id, g.Code, amount, status, g.Message, g.MessagePublic, account,
            open && account is not null && g.Code is not null
                ? GiftRules.QrImageUrl(account.BankBin, account.AccountNumber, account.AccountName, g.AmountExpected!.Value, g.Code) : null,
            g.Code, g.CreatedAt, g.ExpiresAt, g.PaidAt, notice);
    }

    private static GiftDto Dto(Gift g, DateTimeOffset now, string? receptionName = null) => new(g.Id, g.GuestId, g.GiverName, g.Method, g.DisplayStatus(now),
        g.Confirmation, g.Code, g.AmountExpected, g.AmountReceived, g.AmountMismatch, g.Message, g.MessagePublic, g.AccountId, g.CreatedAt,
        g.ClaimedAt, g.PaidAt, g.ItemName, g.ItemQuantity, g.ItemValue, g.ProofId is not null, g.ParticipantId, g.DeclaredByGuest, g.Note,
        g.ReceptionId, receptionName);

    private static GiftBankAccountDto Dto(GiftBankAccount a) =>
        new(a.Id, a.BankBin, a.BankName, a.AccountNumber, a.AccountName, a.Label, a.BankHubAccountXid is not null, a.ShowInInvitation);

    private static GiftTransactionDto Dto(GiftTransaction t) => new(t.Id, t.Status, t.Amount, t.Code, t.Content, t.Gateway,
        t.AccountNumber, t.ReferenceCode, t.TransactionAt, t.ReceivedAt, t.GiftId);

    private static AuditLog Audit(Gift gift, string action, Guid? actor, Guid? transactionId = null) =>
        AuditLog.ForEntity(gift.WeddingId, "gifts", gift.Id, action, actor, null, JsonSerializer.Serialize(new
        {
            gift.Method, gift.Status, gift.AmountExpected, gift.AmountReceived, gift.Code, gift.ItemName, gift.ItemQuantity, transactionId
        }, Json));

    private Task<Gift?> LockGift(Guid weddingId, Guid giftId, CancellationToken ct) =>
        db.Set<Gift>().FromSqlInterpolated($"SELECT * FROM inviteme.gifts WHERE id = {giftId} AND wedding_id = {weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private async Task LockWedding(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id = {weddingId} FOR UPDATE").SingleOrDefaultAsync(ct)
            ?? throw Missing("WEDDING_NOT_FOUND");
        if (!wedding.CanEdit) throw Rule("WEDDING_CLOSED", "Wedding is closed.");
        await db.RequireActiveReceptionAsync(weddingId, ct);
    }

    private async Task RequireWedding(Guid weddingId, CancellationToken ct)
    {
        if (!await db.Weddings.AnyAsync(x => x.Id == weddingId, ct)) throw Missing("WEDDING_NOT_FOUND");
    }

    private async Task<HashSet<Guid>> OwnedGuestIdsAsync(ReceptionInvitation guest, bool matchedByPartyToken, CancellationToken ct)
    {
        if (!matchedByPartyToken)
            return [guest.Id];
        var legacySiblingInvIds = await (from l1 in db.Set<LegacyPartyInvitationLink>().AsNoTracking()
                                         join l2 in db.Set<LegacyPartyInvitationLink>().AsNoTracking() on l1.Token equals l2.Token
                                         where l1.WeddingId == guest.WeddingId && l1.ReceptionInvitationId == guest.Id
                                         select l2.ReceptionInvitationId).Distinct().ToListAsync(ct);
        if (legacySiblingInvIds.Count > 0)
        {
            var activeLegacyIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == guest.WeddingId && legacySiblingInvIds.Contains(g.Id) && g.ArchivedAt == null)
                .Select(g => g.Id)
                .ToListAsync(ct);
            activeLegacyIds.Add(guest.Id);
            return activeLegacyIds.ToHashSet();
        }
        var ids = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == guest.WeddingId && g.PartyId == guest.PartyId && g.ArchivedAt == null)
            .Select(g => g.Id)
            .ToListAsync(ct);
        ids.Add(guest.Id);
        return ids.ToHashSet();
    }

    // Same validity rule as RSVP and the invitation page: unknown, closed-wedding or inactive-owner tokens all give one 404.
    private async Task<(Wedding Wedding, ReceptionInvitation Guest)> Guest(string token, CancellationToken ct)
    {
        var (wedding, guest, _, _) = await GuestOrParty(token, ct, requireInvitation: true);
        return (wedding, guest!);
    }

    private async Task<(Wedding Wedding, ReceptionInvitation? Guest, Party? UnallocatedParty, bool MatchedByPartyToken)> GuestOrParty(string token, CancellationToken ct, bool requireInvitation = false)
    {
        if (token.Length != 64 || token.Any(c => !char.IsAsciiHexDigit(c))) throw Unavailable();
        if (await PublicTokenPersistence.Retired(db, token, ct)) throw Unavailable();
        var guest = await db.Set<ReceptionInvitation>().Include(x => x.Party).IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.InvitationToken == token && x.ArchivedAt == null && x.Party!.ArchivedAt == null, ct);
        Party? partyOnly = null;
        var matchedByPartyToken = false;
        if (guest is null)
        {
            var legacyLinks = await LegacyPartyTokenPersistence.FindLinksAsync(db, token, ct);
            if (legacyLinks.Count > 0)
            {
                matchedByPartyToken = true;
                var linkedInvIds = legacyLinks.Select(l => l.ReceptionInvitationId).ToArray();
                var candidates = await (from g in db.Set<ReceptionInvitation>().Include(x => x.Party).IgnoreQueryFilters().AsNoTracking()
                    join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
                    join d in db.Set<InviteMe.Domain.Invitations.ReceptionInvitationDesign>().AsNoTracking() on r.Id equals d.ReceptionId into designs
                    from d in designs.DefaultIfEmpty()
                    where linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
                    orderby (d != null && d.Status == InvitationPublicationStatus.PUBLISHED && d.PublishedSnapshotJson != null ? 0 : 1), r.StartsAt == null, r.StartsAt, r.CreatedAt, g.Id
                    select g).ToListAsync(ct);
                guest = candidates.FirstOrDefault()
                    ?? await db.Set<ReceptionInvitation>().Include(x => x.Party).IgnoreQueryFilters().AsNoTracking()
                        .Where(g => linkedInvIds.Contains(g.Id) && g.ArchivedAt == null && g.Party!.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == null)
                        .OrderBy(g => g.Id).FirstOrDefaultAsync(ct);
            }
        }
        if (guest is null && !matchedByPartyToken)
        {
            partyOnly = await db.Set<Party>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.InvitationToken == token && p.ArchivedAt == null, ct);
            if (partyOnly is { } party)
            {
                matchedByPartyToken = true;
                var candidates = await (from g in db.Set<ReceptionInvitation>().Include(x => x.Party).IgnoreQueryFilters().AsNoTracking()
                    join r in db.Set<WeddingReception>().AsNoTracking() on EF.Property<Guid?>(g, "ReceptionId") equals r.Id
                    join d in db.Set<InviteMe.Domain.Invitations.ReceptionInvitationDesign>().AsNoTracking() on r.Id equals d.ReceptionId into designs
                    from d in designs.DefaultIfEmpty()
                    where g.PartyId == party.Id && g.ArchivedAt == null && r.Status == WeddingReceptionStatus.ACTIVE
                    orderby (d != null && d.Status == InvitationPublicationStatus.PUBLISHED && d.PublishedSnapshotJson != null ? 0 : 1), r.StartsAt == null, r.StartsAt, r.CreatedAt, g.Id
                    select g).ToListAsync(ct);
                guest = candidates.FirstOrDefault()
                    ?? await db.Set<ReceptionInvitation>().Include(x => x.Party).IgnoreQueryFilters().AsNoTracking()
                        .Where(g => g.PartyId == party.Id && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == null)
                        .OrderBy(g => g.Id).FirstOrDefaultAsync(ct);
            }
        }
        if (guest is null && (requireInvitation || partyOnly is null)) throw Unavailable();
        var targetWeddingId = guest?.WeddingId ?? partyOnly!.WeddingId;
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == targetWeddingId, ct);
        if (wedding is null || !wedding.CanEdit || !await db.Users.AnyAsync(u => u.Id == wedding.OwnerUserId && u.Status == "ACTIVE", ct))
            throw Unavailable();
        var weddingDesignPublished = await db.WeddingSettings.AsNoTracking().AnyAsync(s => s.WeddingId == wedding.Id &&
            s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED &&
            s.InvitationPublishedSnapshotJson != null, ct);
        if (guest is not null)
        {
            var receptionId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.Id == guest.Id)
                .Select(x => EF.Property<Guid?>(x, "ReceptionId")).SingleAsync(ct);
            if (receptionId is { } rid)
            {
                if (db.ReceptionContext is not { Enabled: true } scope || !await db.Set<WeddingReception>().AnyAsync(r => r.Id == rid && r.WeddingId == wedding.Id && r.Status == WeddingReceptionStatus.ACTIVE, ct)) throw Unavailable();
                if (!matchedByPartyToken || !weddingDesignPublished)
                    scope.Bind(wedding.Id, rid);
            }
        }
        else if (!weddingDesignPublished)
        {
            throw Unavailable();
        }
        return (wedding, guest, guest is null ? partyOnly : null, matchedByPartyToken);
    }

    private static string? UniqueViolation(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } p ? p.ConstraintName : null;

    private static string Cut(string? text, int max) => (text ?? "").Length <= max ? text ?? "" : text![..max];
    private static ApplicationProblemException Unavailable() => new(ProblemKind.NotFound, "INVITATION_UNAVAILABLE",
        "Thiệp chưa được lưu hoặc liên kết không còn khả dụng.");
    private static ApplicationProblemException Missing(string code) => new(ProblemKind.NotFound, code, "Record is unavailable in this wedding.");
    private static ApplicationProblemException Rule(string code, string message) => new(ProblemKind.BusinessRule, code, message);
}
