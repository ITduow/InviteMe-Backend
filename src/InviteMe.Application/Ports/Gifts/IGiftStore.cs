using InviteMe.Application.Features.Gifts;

namespace InviteMe.Application.Ports.Gifts;

/// <summary>
/// Guest08 / Couple08 gift persistence (planning_gift_accounts, planning_gifts, planning_gift_transactions).
/// Guest methods authenticate with the planning guest's invitation token (same rule as RSVP: unknown, closed or
/// inactive-owner links give 404 INVITATION_UNAVAILABLE).
/// </summary>
public interface IGiftStore
{
    Task<WebsiteGiftResult> CreateWebsiteQrAsync(string slug, string requestKey, CreateWebsiteGift input, CancellationToken ct);
    Task<WebsiteGiftStatusDto> WebsiteGiftStatusAsync(Guid giftId, string requestKey, CancellationToken ct);
    Task<GiftDto> LinkWebsiteGuestAsync(Guid weddingId, Guid giftId, Guid guestId, Guid actor, CancellationToken ct);
    Task<IReadOnlyList<WebsiteGiftGuestOption>> SearchWebsiteGuestsAsync(Guid weddingId, string search, CancellationToken ct);
    Task<GuestGiftPageDto> GuestPageAsync(string token, CancellationToken ct);
    Task<GuestGiftResult> CreateQrGiftAsync(string token, string idempotencyKey, CreateGuestGift input, CancellationToken ct);
    Task<GuestGiftDto> GuestGiftAsync(string token, Guid giftId, CancellationToken ct);
    /// <summary>Created = true when the gift changed to CLAIMED.</summary>
    Task<GuestGiftResult> ClaimAsync(string token, Guid giftId, CancellationToken ct);
    /// <summary>A present the guest will give (PENDING, no amount); the couple is notified. Created = false on an idempotent replay.</summary>
    Task<GuestGiftResult> DeclareItemAsync(string token, string idempotencyKey, DeclareGuestItem input, CancellationToken ct);
    /// <summary>The guest withdraws a present they declared and have not handed over. Created = true when it changed.</summary>
    Task<GuestGiftResult> CancelDeclaredItemAsync(string token, Guid giftId, CancellationToken ct);

    Task<IReadOnlyList<GiftBankAccountDto>> AccountsAsync(Guid weddingId, CancellationToken ct);
    /// <summary>The Bank Hub company of the wedding, or null before the first link.</summary>
    Task<string?> BankHubCompanyAsync(Guid weddingId, CancellationToken ct);
    /// <summary>Keeps the first company saved for the wedding (a concurrent link may have saved one already) and returns it.</summary>
    Task<string> SaveBankHubCompanyAsync(Guid weddingId, string companyXid, CancellationToken ct);
    /// <summary>Marks the receiving accounts SePay lists as linked (adding new ones up to the limit) and unmarks the others.</summary>
    Task<BankHubSyncDto> SyncBankHubAccountsAsync(Guid weddingId, IReadOnlyList<BankHubAccount> linked, Guid actor, CancellationToken ct);
    /// <summary>The Bank Hub id of one linked receiving account, or null.</summary>
    Task<string?> BankHubAccountXidAsync(Guid weddingId, Guid accountId, CancellationToken ct);
    Task<GiftBankAccountDto> AddAccountAsync(Guid weddingId, SaveGiftAccount input, Guid actor, CancellationToken ct);
    Task<GiftBankAccountDto> SetAccountDisplayAsync(Guid weddingId, Guid accountId, SetGiftAccountDisplay input, Guid actor, CancellationToken ct);
    Task<bool> OwnTransferCodeAsync(Guid weddingId, string code, CancellationToken ct);
    Task RemoveAccountAsync(Guid weddingId, Guid accountId, Guid actor, CancellationToken ct);

    /// <summary>Every gift of the wedding, newest first (a wedding has a few hundred at most).</summary>
    Task<IReadOnlyList<GiftDto>> GiftsAsync(Guid weddingId, CancellationToken ct);
    Task<int> NeedsReviewAsync(Guid weddingId, CancellationToken ct);
    Task<IReadOnlyList<GiftTransactionDto>> AllTransactionsAsync(Guid weddingId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GiftTransactionDto>>([]);
    Task<string> TimezoneAsync(Guid weddingId, CancellationToken ct) =>
        Task.FromResult("Asia/Ho_Chi_Minh");
    Task<IReadOnlyList<GiftDeskGuestSearchDto>> SearchDeskGuestsAsync(Guid weddingId, string query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GiftDeskGuestSearchDto>>([]);
    /// <summary>atReception = recorded at the desk. The handler only lets envelopes and presents through there; should a TRANSFER
    /// ever arrive, it stays a claim the couple confirms, never money already received.</summary>
    Task<GiftDto> RecordAsync(Guid weddingId, RecordGift input, Guid actor, string? idempotencyKey, CancellationToken ct, bool atReception = false);
    Task<GiftProofDto> SaveProofAsync(Guid weddingId, string storageKey, string contentType, int size, Guid actor, CancellationToken ct);
    /// <summary>uploadedBy: only a photo this user uploaded (null = any photo of the gift).</summary>
    Task<GiftProofRef?> ProofAsync(Guid weddingId, Guid giftId, Guid? uploadedBy, CancellationToken ct);
    /// <summary>The guest sends the photo of their transfer for their QR gift; the gift becomes CLAIMED (Created = changed).</summary>
    Task<GuestGiftResult> AttachGuestProofAsync(string token, Guid giftId, string storageKey, string contentType, int size, CancellationToken ct);
    Task<GiftDto> ConfirmAsync(Guid weddingId, Guid giftId, long? amount, Guid actor, CancellationToken ct);
    Task<GiftDto> CancelAsync(Guid weddingId, Guid giftId, Guid actor, CancellationToken ct);
    /// <summary>The reception desk got a present the guest declared on the invitation: it is received.</summary>
    Task<GiftDto> ReceiveDeclaredItemAsync(Guid weddingId, Guid giftId, Guid actor, CancellationToken ct);

    /// <summary>Status NEEDS_REVIEW = UNMATCHED + DUPLICATE; otherwise one transaction status.</summary>
    Task<IReadOnlyList<GiftTransactionDto>> TransactionsAsync(Guid weddingId, string status, CancellationToken ct);
    Task<GiftDto> AssignAsync(Guid weddingId, Guid transactionId, AssignGiftTransaction input, Guid actor, CancellationToken ct);
    Task DismissAsync(Guid weddingId, Guid transactionId, Guid actor, CancellationToken ct);

    /// <summary>Stores one bank notification once (by provider transaction id) and pays the gift whose code it carries.</summary>
    Task<GiftWebhookResult> ProcessWebhookAsync(SePayWebhookPayload payload, string rawJson, CancellationToken ct,
        string provider = InviteMe.Domain.Gifts.GiftTransaction.SePay);
}
