using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentValidation;
using InviteMe.Domain.Gifts;

namespace InviteMe.Application.Features.Gifts;

// ---------- guest (invitation token) ----------

/// <summary>BankHubLinked = linked through SePay Bank Hub: transfers into it are confirmed automatically.</summary>
public sealed record GiftBankAccountDto(Guid Id, string BankBin, string BankName, string AccountNumber, string AccountName, string? Label,
    bool BankHubLinked = false, bool ShowInInvitation = true, bool WebsiteReconciliationEnabled = false);
public sealed record ManualGiftQrDto(string Role, string BankBin, string BankName, string AccountNumber, string AccountName, string QrImageUrl);
public sealed record UploadedGiftQrDto(string Role, string ImageUrl);
public sealed record GuestGiftQrDto(GiftBankAccountDto Account, string QrImageUrl, string TransferContent);

/// <summary>Bank Hub page (iframe) where the couple links or unlinks an account; the link works once and expires.</summary>
public sealed record BankHubLinkDto(string HostedLinkUrl, string? ExpiresAt);

/// <summary>After Bank Hub: the receiving accounts and the linked accounts that did not fit (2 accounts at most).</summary>
public sealed record BankHubSyncDto(IReadOnlyList<GiftBankAccountDto> Accounts, IReadOnlyList<string> NotAdded);

/// <summary>An account linked in a Bank Hub company, as SePay lists it.</summary>
public sealed record BankHubAccount(string Xid, string? BankBin, string? BrandName, string AccountNumber, string? HolderName, bool Active);

/// <summary>What the gift form needs: the couple's accounts, suggested amounts and the gifts this guest already started.</summary>
public sealed record GuestGiftPageDto(string RecipientName, string WeddingTitle, IReadOnlyList<GiftBankAccountDto> Accounts,
    IReadOnlyList<long> SuggestedAmounts, long MinAmount, long MaxAmount, IReadOnlyList<GuestGiftDto> MyGifts, bool QrEnabled = true,
    IReadOnlyList<GuestGiftQrDto>? QrCards = null, string Mode = "LINKED", IReadOnlyList<UploadedGiftQrDto>? UploadedQrCards = null, IReadOnlyList<ManualGiftQrDto>? ManualQrCards = null);

/// <summary>Amount in VND (10,000 – 100,000,000). AccountId is required when the couple has two accounts.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateGuestGift(long Amount, string? Message = null, Guid? AccountId = null, bool MessagePublic = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWebsiteGift(string Role, string GiverName, long Amount, string BankBin, string AccountNumber);

public sealed record WebsiteGiftStatusDto(string Status);

public sealed record WebsiteGiftQrDto(Guid Id, string Status, long Amount, string? QrImageUrl, string TransferContent,
    DateTimeOffset ExpiresAt);

public sealed record WebsiteGiftResult(WebsiteGiftQrDto Gift, bool Created, Guid WeddingId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkWebsiteGiftGuest(Guid GuestId);
public sealed record WebsiteGiftGuestOption(Guid GuestId, string Name, string? ReceptionType, string? PhoneTail);

/// <summary>
/// One gift of the guest. While PENDING the guest scans QrImageUrl (VietQR) or transfers by hand to Account with
/// TransferContent. Status: PENDING, CLAIMED (guest said "đã chuyển"), PAID, CANCELLED, EXPIRED (code older than 24h).
/// </summary>
public sealed record GuestGiftDto(Guid Id, string? Code, long? Amount, string Status, string? Message, bool MessagePublic,
    GiftBankAccountDto? Account, string? QrImageUrl, string? TransferContent, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    DateTimeOffset? PaidAt, string? Notice, string Method = Gift.Qr, string? ItemName = null, int? ItemQuantity = null,
    string? Note = null);

/// <summary>
/// A present the guest will give (sent ahead or brought to the wedding): no amount, no value. Note = how it is sent.
/// It waits for the couple to confirm it, or for the reception desk to mark it received.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclareGuestItem(string ItemName, int Quantity = 1, string? Message = null, bool MessagePublic = false, string? Note = null);

/// <summary>Store result for a guest create: Created = false when the same Idempotency-Key replays an earlier request.</summary>
public sealed record GuestGiftResult(GuestGiftDto Gift, bool Created, Guid WeddingId);

// ---------- host (wedding owner) ----------

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveGiftAccount(string BankBin, string AccountNumber, string AccountName, string? Label = null);
 [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetGiftAccountDisplay(bool? ShowInInvitation, string? Label = null);

/// <summary>
/// Method CASH (envelope), TRANSFER or ITEM (a present handed over at the wedding: ItemName and Quantity, optional EstimatedValue,
/// no Amount). GiverName is required without GuestId. TRANSFER by the owner = seen in the bank app (received); TRANSFER by a
/// co-host = shown at the reception desk, waits for the couple to confirm the money (ProofId, a photo uploaded first, is optional).
/// CASH without Amount = a sealed envelope: the couple enters the amount when they confirm it.
/// ParticipantId (with GuestId) = the person of the invitation who gave, e.g. a companion; their name becomes the giver.
/// FromDesk = recorded on the reception desk screen: a transfer there is only what the guest's phone shows, so it waits for the
/// couple to confirm the money even when the owner records it.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordGift(string Method, long? Amount = null, Guid? GuestId = null, string? GiverName = null, string? Message = null,
    DateTimeOffset? ReceivedAt = null, string? ItemName = null, int? Quantity = null, long? EstimatedValue = null, Guid? ProofId = null,
    Guid? ParticipantId = null, bool FromDesk = false);

/// <summary>A transfer photo uploaded at the reception desk, to put in RecordGift.ProofId.</summary>
public sealed record GiftProofDto(Guid Id);

public sealed record GiftDeskGuestSearchDto(Guid GuestId, string RecipientName, string? Honorific, string Side);

public sealed record GiftProofFile(byte[] Content, string ContentType);

/// <summary>Where a stored transfer photo is (the image itself is in object storage).</summary>
public sealed record GiftProofRef(string StorageKey, string ContentType);

/// <summary>
/// Private storage of transfer photos (S3 bucket prefix gift-proofs/, a private folder locally). Keys are generated, never
/// taken from users; the database keeps only the key.
/// </summary>
public interface IGiftProofStorage
{
    Task<string> SaveAsync(byte[] content, string contentType, CancellationToken ct);
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
}

/// <summary>Amount really received; defaults to the amount the guest chose.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfirmGift(long? Amount = null);

/// <summary>Attach a bank transfer to an existing gift (GiftId) or record it as a new gift from GuestId / GiverName.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AssignGiftTransaction(Guid? GiftId = null, Guid? GuestId = null, string? GiverName = null, string? Message = null);

public sealed record GiftLedgerFilter(string? Status = null, string? Method = null, string? Search = null, Guid? GuestId = null,
    bool WebsiteOnly = false);

public sealed record GiftDto(Guid Id, Guid? GuestId, string GiverName, string Method, string Status, string? Confirmation, string? Code,
    long? AmountExpected, long? AmountReceived, bool AmountMismatch, string? Message, bool MessagePublic, Guid? AccountId,
    DateTimeOffset CreatedAt, DateTimeOffset? ClaimedAt, DateTimeOffset? PaidAt, string? ItemName = null, int? ItemQuantity = null,
    long? ItemValue = null, bool HasProof = false, Guid? ParticipantId = null, bool DeclaredByGuest = false, string? Note = null,
    string? WebsiteRole = null);

/// <summary>
/// Gift book totals. Received = PAID gifts. Waiting = QR gifts not paid yet (PENDING/CLAIMED, not expired);
/// Claimed = guests who said they transferred and wait for the couple; NeedsReview = bank transfers to assign.
/// </summary>
public sealed record GiftSummaryDto(long TotalReceived, int ReceivedCount, long QrTotal, int QrCount, long CashTotal, int CashCount,
    long TransferTotal, int TransferCount, int Waiting, int Claimed, int Expired, int AmountMismatches, int NeedsReview, int Accounts,
    int ItemCount = 0, int ItemQuantity = 0, int EnvelopesToCount = 0);

/// <summary>A bank notification. Status: MATCHED, UNMATCHED (no known code), DUPLICATE (gift already paid), IGNORED.</summary>
public sealed record GiftTransactionDto(Guid Id, string Status, long Amount, string? Code, string Content, string Gateway,
    string AccountNumber, string? ReferenceCode, DateTimeOffset TransactionAt, DateTimeOffset ReceivedAt, Guid? GiftId,
    string? ReviewReason = null, string? WebsiteGiverName = null, long? WebsiteAmountExpected = null);

public sealed record GiftExportFile(byte[] Content, string FileName);

/// <summary>SePay webhook body (https://developer.sepay.vn/en/sepay-webhooks/tich-hop-webhook). Unknown fields are ignored.</summary>
public sealed record SePayWebhookPayload(long Id, string? Gateway, string? TransactionDate, string? AccountNumber, string? SubAccount,
    string? Code, string? Content, string? TransferType, string? Description, long TransferAmount, long Accumulated, string? ReferenceCode);

/// <summary>Development only: what a guest's bank transfer looks like to SePay.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SimulateSePayTransfer(long Amount, string Content, Guid? AccountId = null);

/// <summary>Result of one webhook: Status of the stored transaction, Replayed = the same SePay id was already processed.</summary>
public sealed record GiftWebhookResult(string Status, Guid? WeddingId, Guid? GiftId, bool Replayed, bool Paid);

// ---------- rules ----------

public static class GiftRules
{
    public static readonly IReadOnlyList<long> SuggestedAmounts = [200_000, 500_000, 1_000_000];
    /// <summary>"MC" + 8 characters without look-alikes (no 0/O, 1/I). SePay payment-code template: prefix MC, 6-10 letters/digits.</summary>
    public const string CodePrefix = "MC";
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private static readonly Regex CodeInContent = new(@"(?<![A-Z0-9])M[CG][A-HJ-NP-Z2-9]{8}(?![A-Z0-9])", RegexOptions.CultureInvariant);
    public const string ReceivedEvent = "GiftReceived", ChangedEvent = "GiftChanged";

    public static string NewCode()
    {
        Span<char> chars = stackalloc char[10];
        chars[0] = 'M'; chars[1] = 'C';
        for (var i = 2; i < chars.Length; i++) chars[i] = CodeAlphabet[global::System.Security.Cryptography.RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        return new string(chars);
    }
    public static string NewInvitationCode() => "MG" + NewCode()[2..];

    /// <summary>The code SePay found, or one written in the transfer content (if the SePay template was not configured).</summary>
    public static string? FindCode(string? providerCode, string? content)
    {
        if (!string.IsNullOrWhiteSpace(providerCode) && CodeInContent.IsMatch(providerCode.Trim().ToUpperInvariant()))
            return CodeInContent.Match(providerCode.Trim().ToUpperInvariant()).Value;
        var match = CodeInContent.Match((content ?? "").ToUpperInvariant());
        return match.Success ? match.Value : null;
    }

    /// <summary>VietQR quick link (img.vietqr.io): any Vietnamese banking app reads amount and content from it.</summary>
    public static string QrImageUrl(string bankBin, string accountNumber, string accountName, long amount, string content) =>
        $"https://img.vietqr.io/image/{bankBin}-{accountNumber}-compact2.png?amount={amount.ToString(CultureInfo.InvariantCulture)}" +
        $"&addInfo={Uri.EscapeDataString(content)}&accountName={Uri.EscapeDataString(Ascii(accountName))}";
    public static string QrImageUrl(string bankBin, string accountNumber, string accountName, string content) =>
        $"https://img.vietqr.io/image/{bankBin}-{accountNumber}-compact.png?addInfo={Uri.EscapeDataString(content)}&accountName={Uri.EscapeDataString(Ascii(accountName))}";

    public static string AccountQrImageUrl(string bankBin, string accountNumber, string accountName) =>
        $"https://img.vietqr.io/image/{bankBin}-{accountNumber}-compact.png" +
        (string.IsNullOrWhiteSpace(accountName) ? "" : $"?accountName={Uri.EscapeDataString(Ascii(accountName))}");

    /// <summary>Banks write the account holder in capitals without diacritics.</summary>
    public static string Ascii(string text)
    {
        var normalized = text.Trim().Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return Regex.Replace(sb.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant(), @"\s+", " ");
    }

    public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : Regex.Replace(text.Trim(), @"[\u0000-\u0008\u000B\u000C\u000E-\u001F]", "");

    /// <summary>SePay sends Vietnam time as "yyyy-MM-dd HH:mm:ss".</summary>
    public static DateTimeOffset ParseSePayDate(string? value, DateTimeOffset fallback) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new DateTimeOffset(local, TimeSpan.FromHours(7)).ToUniversalTime() : fallback;
}

/// <summary>Banks the couple can pick (Napas BIN used by VietQR). Covers the banks SePay connects plus common ones.</summary>
public static class GiftBanks
{
    public sealed record Bank(string Bin, string Name, string? Code = null, string? Logo = null);
    public static readonly IReadOnlyList<Bank> All =
    [
        new("970436", "Vietcombank"), new("970415", "VietinBank"), new("970418", "BIDV"), new("970405", "Agribank"),
        new("970422", "MBBank"), new("970407", "Techcombank"), new("970416", "ACB"), new("970432", "VPBank"),
        new("970423", "TPBank"), new("970403", "Sacombank"), new("970426", "MSB"), new("970448", "OCB"),
        new("970452", "KienLongBank"), new("970424", "ShinhanBank"), new("970441", "VIB"), new("970437", "HDBank")
    ];
    public static Bank? Find(string? bin) => All.FirstOrDefault(x => x.Bin == bin);
    private static string CleanBankToken(string? text) => string.IsNullOrWhiteSpace(text) ? "" : Regex.Replace(text.ToUpperInvariant(), "[^A-Z0-9]", "");
    public static bool MatchesGateway(string bin, string? gateway, IReadOnlyList<Bank>? directory = null)
    {
        if (string.IsNullOrWhiteSpace(gateway)) return false;
        var normalized = CleanBankToken(gateway);
        if (normalized.Length == 0) return false;
        if (normalized == bin) return true;
        var candidates = new[] { Find(bin), directory?.FirstOrDefault(x => x.Bin == bin) }.Where(x => x is not null).Select(x => x!);
        foreach (var bank in candidates)
        {
            var cleanName = CleanBankToken(bank.Name);
            var cleanCode = CleanBankToken(bank.Code);
            if (cleanName.Length > 0 && (normalized == cleanName || (normalized.Length >= 4 && cleanName == normalized + "BANK") || (cleanName.Length >= 4 && normalized == cleanName + "BANK")))
                return true;
            if (cleanCode.Length > 0 && normalized == cleanCode)
                return true;
        }
        return bin switch
        {
            "970422" => normalized is "MB" or "MBB" or "MBBANK",
            "970436" => normalized is "VCB" or "VIETCOMBANK",
            "970415" => normalized is "ICB" or "CTG" or "VIETINBANK",
            "970418" => normalized is "BIDV",
            "970405" => normalized is "VBA" or "AGRI" or "AGRIBANK",
            "970407" => normalized is "TCB" or "TECHCOMBANK",
            "970416" => normalized is "ACB",
            "970432" => normalized is "VPB" or "VPBANK",
            "970423" => normalized is "TPB" or "TPBANK",
            "970403" => normalized is "STB" or "SACOMBANK",
            "970426" => normalized is "MSB",
            "970448" => normalized is "OCB",
            "970452" => normalized is "KLB" or "KIENLONGBANK",
            "970424" => normalized is "SHBVN" or "SHINHAN" or "SHINHANBANK",
            "970441" => normalized is "VIB",
            "970437" => normalized is "HDB" or "HDBANK",
            "970443" => normalized is "SHB",
            "970431" => normalized is "EIB" or "EXIMBANK",
            "970449" => normalized is "LPB" or "LPBANK" or "LIENVIETPOSTBANK",
            "970440" => normalized is "SEAB" or "SEABANK",
            "970428" => normalized is "NAB" or "NAMABANK",
            "970454" => normalized is "VCCB" or "BVBANK" or "VIETCAPITALBANK",
            "970425" => normalized is "ABB" or "ABBANK",
            "970409" => normalized is "BAB" or "BACABANK",
            "970412" => normalized is "PVCB" or "PVCOMBANK",
            "970414" => normalized is "OJB" or "OCEANBANK" or "MBV",
            "970438" => normalized is "BVB" or "BAOVIETBANK",
            "970433" => normalized is "VIETBANK",
            "970427" => normalized is "VAB" or "VIETABANK",
            "970430" => normalized is "PGB" or "PGBANK",
            "970400" => normalized is "SGICB" or "SAIGONBANK",
            "970429" => normalized is "SCB",
            "970419" => normalized is "NCB",
            "970406" => normalized is "DOB" or "DONGABANK" or "VIKKI",
            "970439" => normalized is "PBVN" or "PUBLICBANK",
            "970457" => normalized is "WVN" or "WOORI" or "WOORIBANK",
            "970458" => normalized is "UOB",
            "970410" => normalized is "SCVN" or "STANDARDCHARTERED",
            "458761" => normalized is "HSBC",
            "546034" => normalized is "CAKE",
            "546035" => normalized is "UBANK",
            "963388" => normalized is "TIMO",
            _ => false
        };
    }
}

// ---------- validation ----------

public sealed class CreateWebsiteGiftValidator : AbstractValidator<CreateWebsiteGift>
{
    public CreateWebsiteGiftValidator()
    {
        RuleFor(x => x.Role).Must(role => role is "bride" or "groom");
        RuleFor(x => x.GiverName).Must(name => !string.IsNullOrWhiteSpace(name) &&
            name.Trim().Length <= Gift.GiverNameMaxLength && !name.Any(char.IsControl));
        RuleFor(x => x.Amount).InclusiveBetween(Gift.MinAmount, Gift.MaxAmount);
        RuleFor(x => x.BankBin).NotEmpty().MaximumLength(10);
        RuleFor(x => x.AccountNumber).NotEmpty().MaximumLength(30);
    }
}

public sealed class CreateGuestGiftValidator : AbstractValidator<CreateGuestGift>
{
    public CreateGuestGiftValidator()
    {
        RuleFor(x => x.Amount).InclusiveBetween(Gift.MinAmount, Gift.MaxAmount)
            .WithMessage("Số tiền mừng từ 10.000đ đến 100.000.000đ.");
        RuleFor(x => x.Message).MaximumLength(Gift.MessageMaxLength);
        RuleFor(x => x.AccountId).Must(x => x is null || x != Guid.Empty);
    }
}

public sealed class DeclareGuestItemValidator : AbstractValidator<DeclareGuestItem>
{
    public DeclareGuestItemValidator()
    {
        RuleFor(x => x.ItemName).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Nhập tên món quà.").MaximumLength(Gift.ItemNameMaxLength);
        RuleFor(x => x.Quantity).InclusiveBetween(1, Gift.MaxItemQuantity);
        RuleFor(x => x.Message).MaximumLength(Gift.MessageMaxLength);
        RuleFor(x => x.Note).MaximumLength(Gift.NoteMaxLength);
    }
}

public sealed class SaveGiftAccountValidator : AbstractValidator<SaveGiftAccount>
{
    public SaveGiftAccountValidator()
    {
        RuleFor(x => x.BankBin).NotEmpty().Matches("^[0-9]{6}$").WithMessage("Invalid bank BIN.");
        RuleFor(x => x.AccountNumber).NotEmpty().Matches("^[0-9A-Za-z]{4,30}$").WithMessage("Account number: 4-30 letters or digits.");
        RuleFor(x => x.AccountName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Label).MaximumLength(30);
    }
}

public sealed class RecordGiftValidator : AbstractValidator<RecordGift>
{
    public RecordGiftValidator()
    {
        RuleFor(x => x.Method).Must(x => x is Gift.Cash or Gift.Transfer or Gift.Item)
            .WithMessage("Method must be CASH, TRANSFER or ITEM.");
        When(x => x.Method == Gift.Item, () =>
        {
            RuleFor(x => x.ItemName).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Nhập tên món quà.").MaximumLength(Gift.ItemNameMaxLength);
            RuleFor(x => x.Quantity).InclusiveBetween(1, Gift.MaxItemQuantity).When(x => x.Quantity is not null);
            RuleFor(x => x.EstimatedValue).InclusiveBetween(0, Gift.MaxAmount).When(x => x.EstimatedValue is not null);
            RuleFor(x => x.Amount).Null().WithMessage("Quà hiện vật không có số tiền; dùng EstimatedValue nếu muốn ghi giá trị.");
        }).Otherwise(() =>
        {
            RuleFor(x => x.Amount).NotNull().When(x => x.Method != Gift.Cash).WithMessage("Nhập số tiền.");
            RuleFor(x => x.Amount).InclusiveBetween(Gift.MinAmount, Gift.MaxAmount).When(x => x.Amount is not null);
            RuleFor(x => x).Must(x => x.ItemName is null && x.Quantity is null && x.EstimatedValue is null)
                .WithMessage("ItemName, Quantity and EstimatedValue are only for ITEM.");
        });
        RuleFor(x => x.ProofId).Must(x => x is null || x != Guid.Empty);
        RuleFor(x => x.ParticipantId).Must(x => x is null || x != Guid.Empty);
        RuleFor(x => x).Must(x => x.ParticipantId is null || x.GuestId is not null).WithMessage("Chọn thiệp của người mừng (GuestId).");
        RuleFor(x => x).Must(x => x.ProofId is null || x.Method == Gift.Transfer).WithMessage("Ảnh chuyển khoản chỉ dùng cho TRANSFER.");
        RuleFor(x => x.GuestId).Must(x => x is null || x != Guid.Empty);
        RuleFor(x => x).Must(x => x.GuestId is not null || !string.IsNullOrWhiteSpace(x.GiverName)).WithMessage("Choose a guest or enter the giver name.");
        RuleFor(x => x.GiverName).MaximumLength(Gift.GiverNameMaxLength);
        RuleFor(x => x.Message).MaximumLength(Gift.MessageMaxLength);
    }
}

public sealed class ConfirmGiftValidator : AbstractValidator<ConfirmGift>
{
    public ConfirmGiftValidator() => RuleFor(x => x.Amount).InclusiveBetween(1, Gift.MaxAmount).When(x => x.Amount is not null);
}

public sealed class AssignGiftTransactionValidator : AbstractValidator<AssignGiftTransaction>
{
    public AssignGiftTransactionValidator()
    {
        RuleFor(x => x).Must(x => x.GiftId is not null || x.GuestId is not null || !string.IsNullOrWhiteSpace(x.GiverName))
            .WithMessage("Choose a gift, a guest or enter the giver name.");
        RuleFor(x => x).Must(x => x.GiftId is null || (x.GuestId is null && x.GiverName is null)).WithMessage("Use either giftId or guest details.");
        RuleFor(x => x.GiverName).MaximumLength(Gift.GiverNameMaxLength);
        RuleFor(x => x.Message).MaximumLength(Gift.MessageMaxLength);
    }
}

public sealed class GiftLedgerFilterValidator : AbstractValidator<GiftLedgerFilter>
{
    public GiftLedgerFilterValidator()
    {
        RuleFor(x => x.Status).Must(x => x is null || x == Gift.Expired || Gift.Statuses.Contains(x))
            .WithMessage("Status must be PENDING, CLAIMED, PAID, CANCELLED or EXPIRED.");
        RuleFor(x => x.Method).Must(x => x is null or Gift.Qr or Gift.Cash or Gift.Transfer or Gift.Item);
        RuleFor(x => x.Search).MaximumLength(100);
    }
}

public sealed class SimulateSePayTransferValidator : AbstractValidator<SimulateSePayTransfer>
{
    public SimulateSePayTransferValidator()
    {
        RuleFor(x => x.Amount).InclusiveBetween(1_000, 499_000_000);
        RuleFor(x => x.Content).NotNull().MaximumLength(200);
    }
}
