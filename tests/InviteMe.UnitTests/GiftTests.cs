using InviteMe.Application.Features.Gifts;
using InviteMe.Domain.Gifts;

namespace InviteMe.UnitTests;

/// <summary>Guest08 / Couple08 rules: transfer code, VietQR link, amount limits, statuses and gift book totals.</summary>
public sealed class GiftTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 5, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TransferCodesAreUniqueLookingAndFoundInBankContent()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => GiftRules.NewCode()).ToList();
        Assert.All(codes, c => Assert.Matches("^MC[A-HJ-NP-Z2-9]{8}$", c));
        Assert.Equal(200, codes.Distinct().Count());
        Assert.Equal("MC7K2Q9PXA", GiftRules.FindCode(" mc7k2q9pxa ", null)); // SePay recognised it
        Assert.Equal("MC7K2Q9PXA", GiftRules.FindCode(null, "chuc mung MC7K2Q9PXA hanh phuc")); // template missing on SePay
        Assert.Null(GiftRules.FindCode(null, "chuc mung hanh phuc"));
        Assert.Null(GiftRules.FindCode("", "XMC7K2Q9PXA")); // part of a longer word
    }
    [Fact]
    public void InvitationQrHasStableIdentityAndNoPresetAmount()
    {
        var code=GiftRules.NewInvitationCode();
        Assert.Matches("^MG[A-HJ-NP-Z2-9]{8}$",code);
        var qr=GiftRules.QrImageUrl("970422","0000000001","Co Dau Demo",code);
        Assert.DoesNotContain("amount=",qr);
        Assert.Contains("addInfo="+code,qr);
        Assert.Equal(code,GiftRules.FindCode(null,"Chuc mung "+code));
        Assert.Equal(code,GiftRules.FindCode("unrelated provider value","Chuc mung "+code));
        var account=Guid.NewGuid();var guest=Guid.NewGuid();var wedding=Guid.NewGuid();
        var first=Gift.FromInvitationQr(wedding,guest,"Guest",account,code,200_000,Now,Now);
        var second=Gift.FromInvitationQr(wedding,guest,"Guest",account,code,50_000,Now,Now);
        Assert.NotEqual(first.Id,second.Id);
        Assert.Equal(first.Code,second.Code);
        Assert.Equal(Gift.Paid,first.Status);
        Assert.Equal(Gift.Auto,first.Confirmation);
        Assert.Equal(250_000,first.AmountReceived+second.AmountReceived);
        Assert.Null(first.AmountExpected);
        Assert.False(first.AmountMismatch);
    }
    [Fact]
    public void HidingQrDoesNotUnlinkTheReceivingAccount()
    {
        var account=GiftBankAccount.Create(Guid.NewGuid(),"970422","MBBank","0000000001","Bride",null,Now);
        account.LinkBankHub("linked-xid");
        Assert.True(account.ShowInInvitation);
        account.SetInvitationDisplay(false,"Cô dâu");
        Assert.False(account.ShowInInvitation);
        Assert.Equal("linked-xid",account.BankHubAccountXid);
        Assert.Equal("Cô dâu",account.Label);
    }
    [Fact]
    public void ReceiptBankMustMatchEvenWhenAccountNumbersCoincide()
    {
        Assert.True(GiftBanks.MatchesGateway("970422","MBBank"));
        Assert.True(GiftBanks.MatchesGateway("970422","MB"));
        Assert.False(GiftBanks.MatchesGateway("970422","Vietcombank"));
        Assert.False(GiftBanks.MatchesGateway("970422",null));
    }

    [Fact]
    public void BankHubIpnReadsAsTheSePayTransferItCarries()
    {
        var ipn = System.Text.Json.JsonSerializer.Deserialize<BankHubIpnPayload>("""
            {"gateway":"MBBank","transaction_date":"2026-10-29T05:24:06Z","account_number":"0123456789","bank_account_xid":"587eabfb",
             "va":null,"payment_code":null,"content":"MC7K2Q9PXA mung cuoi","transfer_type":"credit","amount":"500000",
             "reference_code":"FT123","accumulated":0,"transaction_id":"b1293181-f086-11f0-b16e-52c7e9b4f41b"}
            """, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString })!;
        var payload = BankHubWebhookHandler.ToSePay(ipn)!;
        Assert.Equal(("in", 500_000L, "0123456789", "2026-10-29 12:24:06"), (payload.TransferType, payload.TransferAmount, payload.AccountNumber, payload.TransactionDate));
        Assert.True(payload.Id > 0);
        Assert.Equal(payload.Id, BankHubWebhookHandler.ToSePay(ipn with { })!.Id); // a retried IPN is the same row
        Assert.Equal("out", BankHubWebhookHandler.ToSePay(ipn with { TransferType = "debit" })!.TransferType);

        var ids = System.Text.Json.JsonDocument.Parse("""{"a":40532,"b":"40533","c":"","d":null}""").RootElement;
        Assert.Equal(40532L, BankHubWebhookHandler.TransactionNumber(ids.GetProperty("a")));
        Assert.Equal(40533L, BankHubWebhookHandler.TransactionNumber(ids.GetProperty("b")));
        Assert.Null(BankHubWebhookHandler.TransactionNumber(ids.GetProperty("c")));
        Assert.Null(BankHubWebhookHandler.TransactionNumber(ids.GetProperty("d")));
    }

    [Fact]
    public void PresentsAreReceivedWhenRecordedAndCarryNoAmount()
    {
        var present = Gift.ForItem(Guid.NewGuid(), null, "Cô Lan", "Bộ chăn ga", 2, 800_000, null, Guid.NewGuid(), Now, Now);
        Assert.Equal((Gift.Paid, Gift.Manual, (long?)null, false), (present.Status, present.Confirmation, present.AmountReceived, present.AmountMismatch));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gift.ForItem(Guid.NewGuid(), null, "A", " ", 1, null, null, Guid.NewGuid(), Now, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gift.ForItem(Guid.NewGuid(), null, "A", "Ly", 0, null, null, Guid.NewGuid(), Now, Now));
        // A present written down by mistake can be taken back (money cannot, see below).
        present.Cancel(Guid.NewGuid());
        Assert.Equal((Gift.Cancelled, (string?)null, (DateTimeOffset?)null), (present.Status, present.Confirmation, present.PaidAt));

        var validator = new RecordGiftValidator();
        Assert.True(validator.Validate(new RecordGift(Gift.Item, GiverName: "A", ItemName: "Tranh")).IsValid);
        Assert.False(validator.Validate(new RecordGift(Gift.Item, 100_000, GiverName: "A", ItemName: "Tranh")).IsValid);
        Assert.True(validator.Validate(new RecordGift(Gift.Cash, GiverName: "A")).IsValid); // sealed envelope: counted later
        Assert.False(validator.Validate(new RecordGift(Gift.Transfer, GiverName: "A")).IsValid); // a transfer has an amount
        Assert.False(validator.Validate(new RecordGift(Gift.Cash, GiverName: "A", GiverGuestId: Guid.NewGuid())).IsValid); // person needs their invitation
        var summary = GiftBook.Summarize([new(Guid.NewGuid(), null, "A", Gift.Item, Gift.Paid, Gift.Manual, null, null, null,
            false, null, false, null, Now, null, Now, "Tranh", 3, 2_000_000)], 0, 0);
        Assert.Equal((0L, 1, 3), (summary.TotalReceived, summary.ItemCount, summary.ItemQuantity));
    }

    [Fact]
    public void VietQrLinkCarriesAmountCodeAndHolderWithoutDiacritics()
    {
        var url = GiftRules.QrImageUrl("970422", "0000000001", "Nguyễn Tuấn  Kiệt", 500_000, "MC7K2Q9PXA");
        Assert.Equal("https://img.vietqr.io/image/970422-0000000001-compact2.png?amount=500000&addInfo=MC7K2Q9PXA&accountName=NGUYEN%20TUAN%20KIET", url);
        Assert.Equal("DANG THI DUNG", GiftRules.Ascii("Đặng thị Dung"));
        Assert.Equal(new DateTimeOffset(2026, 10, 22, 5, 24, 6, TimeSpan.Zero), GiftRules.ParseSePayDate("2026-10-22 12:24:06", Now));
        Assert.Equal(Now, GiftRules.ParseSePayDate("bad", Now));
        Assert.Equal("MBBank", GiftBanks.Find("970422")!.Name);
        Assert.Null(GiftBanks.Find("123456"));
    }

    [Fact]
    public void QrGiftLifecycleAndLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NewGift(9_999));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewGift(100_000_001));
        var gift = NewGift(500_000);
        Assert.Equal((Gift.Pending, Gift.Pending), (gift.Status, gift.DisplayStatus(Now)));
        Assert.Equal(Gift.Expired, gift.DisplayStatus(Now.AddHours(24)));
        Assert.True(gift.Claim(Now)); Assert.False(gift.Claim(Now));
        gift.MarkPaid(450_000, Gift.Auto, null, Now.AddHours(30)); // late transfer still accepted, less than chosen
        Assert.Equal((Gift.Paid, Gift.Paid, 450_000L, true), (gift.Status, gift.DisplayStatus(Now.AddDays(3)), gift.AmountReceived!.Value, gift.AmountMismatch));
        Assert.Throws<InvalidOperationException>(() => gift.MarkPaid(1, Gift.Manual, Guid.NewGuid(), Now));
        Assert.Throws<InvalidOperationException>(() => gift.Cancel(Guid.NewGuid()));

        var cash = Gift.Recorded(Guid.NewGuid(), null, "Bác Ba", Gift.Cash, 1_000_000, null, Guid.NewGuid(), Now, Now);
        Assert.Equal((Gift.Paid, Gift.Manual, (string?)null, false), (cash.Status, cash.Confirmation, cash.Code, cash.AmountMismatch));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gift.Recorded(Guid.NewGuid(), null, "X", Gift.Qr, 50_000, null, Guid.NewGuid(), Now, Now));
        Assert.Equal(5_000, Gift.FromBankTransfer(Guid.NewGuid(), null, "X", 5_000, null, Guid.NewGuid(), Now, Now).AmountReceived);
    }

    [Fact]
    public void UnmatchedTransfersCanBeResolvedOnce()
    {
        var t = GiftTransaction.Create("SEPAY", 40532, "MBBank", "0000000001", null, "chuc mung", "in", 200_000, null, Now, "{}", Now);
        t.Resolve(GiftTransaction.Unmatched, Guid.NewGuid(), null);
        t.Assign(Guid.NewGuid(), Guid.NewGuid(), Now);
        Assert.Equal(GiftTransaction.Matched, t.Status);
        Assert.Throws<InvalidOperationException>(() => t.Dismiss(Guid.NewGuid(), Now));
    }

    [Fact]
    public void GiftBookTotalsAndCsv()
    {
        GiftDto G(string method, string status, long? expected, long? received, string name = "Khách") =>
            new(Guid.NewGuid(), null, name, method, status, null, method == Gift.Qr ? "MCABCDEFGH" : null, expected, received,
                status == Gift.Paid && expected is not null && received != expected, null, false, null, Now, null, received is null ? null : Now);
        var gifts = new[]
        {
            G(Gift.Qr, Gift.Paid, 500_000, 500_000), G(Gift.Qr, Gift.Paid, 500_000, 400_000),
            G(Gift.Cash, Gift.Paid, null, 1_000_000, "=cmd"), G(Gift.Transfer, Gift.Paid, null, 300_000),
            G(Gift.Qr, Gift.Claimed, 200_000, null), G(Gift.Qr, Gift.Expired, 200_000, null)
        };
        var s = GiftBook.Summarize(gifts, needsReview: 2, accounts: 1);
        Assert.Equal((2_200_000L, 4, 900_000L, 2, 1_000_000L, 1, 300_000L, 1), (s.TotalReceived, s.ReceivedCount, s.QrTotal, s.QrCount, s.CashTotal, s.CashCount, s.TransferTotal, s.TransferCount));
        Assert.Equal((1, 1, 1, 1, 2), (s.Waiting, s.Claimed, s.Expired, s.AmountMismatches, s.NeedsReview));
        Assert.Equal(2, GiftBook.Filter(gifts, new GiftLedgerFilter(Status: Gift.Paid, Method: Gift.Qr)).Count);
        var csv = System.Text.Encoding.UTF8.GetString(GiftBook.Csv(gifts)[3..]);
        Assert.StartsWith("Người mừng,Hình thức,", csv);
        Assert.Contains("'=cmd,CASH,PAID", csv);
    }

    [Fact]
    public void ReceptionScopedDeskGiftsDeclaredItemsAndRetirementKeepFinancialRecordsIntact()
    {
        var weddingId = Guid.NewGuid();
        var groomReceptionId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var participantId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var proofId = Guid.NewGuid();

        var envelope = Gift.Envelope(weddingId, guestId, "", "Mừng trăm năm hạnh phúc", actor, Now, "env-1")
            .GivenBy(participantId)
            .RecordedAtReception(groomReceptionId);
        Assert.Equal((Gift.Cash, Gift.Claimed, groomReceptionId, participantId), (envelope.Method, envelope.Status, envelope.ReceptionId, envelope.GiverGuestId));

        envelope.RetireReception();
        Assert.Null(envelope.ReceptionId);

        envelope.RetireRecipient("Gia đình chú Tư");
        Assert.Null(envelope.ReceptionInvitationId);
        Assert.Null(envelope.GiverGuestId);
        Assert.Equal((guestId, participantId, "Gia đình chú Tư"), (envelope.SourceReceptionInvitationId, envelope.SourceGuestId, envelope.GiverName));

        var transfer = Gift.FromHallTransfer(weddingId, null, "Bạn Hùng", 500_000, null, null, actor, Now, "tr-1")
            .RecordedAtReception(groomReceptionId);
        transfer.AttachProof(proofId);
        Assert.Equal(proofId, transfer.ProofId);
        Assert.Throws<InvalidOperationException>(() => transfer.AttachProof(Guid.NewGuid()));

        var declared = Gift.DeclaredItem(weddingId, guestId, "Chị Mai", "Bộ bình trà", 1, "Chúc mừng", true, "Mang tới sảnh", "decl-1", Now);
        Assert.True(declared.DeclaredByGuest);
        Assert.Equal(Gift.Pending, declared.Status);
        declared.RecordedAtReception(groomReceptionId);
        declared.ReceiveItem(actor, Now.AddHours(2));
        Assert.Equal((Gift.Paid, Gift.Manual, groomReceptionId), (declared.Status, declared.Confirmation, declared.ReceptionId));
        Assert.Throws<InvalidOperationException>(() => declared.ReceiveItem(actor, Now.AddHours(3)));
        Assert.Throws<InvalidOperationException>(() => declared.CancelByGuest());

        var withdrawn = Gift.DeclaredItem(weddingId, guestId, "Chị Mai", "Khung ảnh", 1, null, false, null, "decl-2", Now);
        Assert.True(withdrawn.CancelByGuest());
        Assert.False(withdrawn.CancelByGuest());
        Assert.Equal(Gift.Cancelled, withdrawn.Status);

        var summary = GiftBook.Summarize(
        [
            new(Guid.NewGuid(), null, "Phong bì quầy", Gift.Cash, Gift.Claimed, null, null, null, null, false, null, false, null, Now, Now, null),
            new(Guid.NewGuid(), null, "QR chờ đối soát", Gift.Qr, Gift.Claimed, null, "MCABCDEFGH", 300_000, null, false, null, false, null, Now, Now, null)
        ], needsReview: 0, accounts: 1);
        Assert.Equal((1, 1, 2), (summary.EnvelopesToCount, summary.Claimed, summary.Waiting));
    }

    private static Gift NewGift(long amount) =>
        Gift.ForQr(Guid.NewGuid(), Guid.NewGuid(), "An", Guid.NewGuid(), "MCABCDEFGH", amount, null, false, "k", Now);
}
