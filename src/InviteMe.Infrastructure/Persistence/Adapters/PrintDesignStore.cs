using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Application.Ports.Gifts;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Authentication;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class PrintDesignStore(InviteMeDbContext db, IWeddingEntitlements plans, IBankDirectory bankDirectory,
    IQrCodeRenderer qr, GuestLinkOptions links, TimeProvider clock) : IPrintDesignStore
{
    private const int MaxPreviewGuests = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>What is printed as fixed text; compared again before every export.</summary>
    internal sealed record PrintFacts(DateTimeOffset? StartsAt, string Timezone, string? VenueName, string? VenueAddress,
        string? CoupleNames, string InvitationTitle, string[] Gifts);

    /// <summary>One gift recipient from the couple's gift box, resolved to a bank account or an uploaded picture.</summary>
    internal sealed record GiftSource(string Role, string Mode, string? BankBin, string? BankName, string? AccountNumber,
        string? AccountName, string? ImageUrl, string? UnavailableReason)
    {
        public bool Available => UnavailableReason is null;
        public string Fingerprint => $"{Role}|{Mode}|{BankBin}|{AccountNumber}|{ImageUrl}";
    }

    public async Task<PrintDesignWorkspaceDto> GetAsync(Guid weddingId, Guid receptionId, bool includeGuests,
        IReadOnlySet<GuestGroupKind>? groupScope, bool includeAccounts, CancellationToken ct)
    {
        var reception = await Reception(weddingId, receptionId, ct);
        var ownerId = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.OwnerUserId).SingleAsync(ct);
        var published = await PrintedInvitationCardStore.ResolvePublishedSnapshotAsync(db, weddingId, receptionId, ownerId, ct);
        var gifts = await GiftSourcesAsync(weddingId, published?.Document ?? await DraftDocument(weddingId, receptionId, ct), ct);
        var facts = await FactsAsync(weddingId, reception, ct);
        var rows = await db.Set<ReceptionPrintDesign>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId).OrderByDescending(x => x.UpdatedAt).ToListAsync(ct);

        var presets = published?.WordingPresets ?? InvitationWording.Defaults();
        var groups = groupScope?.ToArray();
        List<PrintPreviewGuestDto> guests = [];
        IReadOnlyList<Guid> reprints = [];
        if (includeGuests)
        {
            var invitations = await db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null &&
                            EF.Property<Guid?>(x, "ReceptionId") == receptionId &&
                            (groups == null || x.Members.All(p => p.ArchivedAt != null || groups.Contains(p.Group))))
                .ToListAsync(ct);
            guests = invitations.OrderBy(x => x.RecipientName).ThenBy(x => x.Id).Take(MaxPreviewGuests).Select(x =>
            {
                var recipient = InvitationWording.Recipient(x.Id, x.Members, x.PartyName);
                var wording = InvitationWording.Render(presets, recipient);
                return new PrintPreviewGuestDto(x.Id, recipient.RecipientName, recipient.Honorific, wording.RecipientLabel, wording.Content,
                    InvitationProfile.MissingHonorific(x.Members, x.PartyName));
            }).ToList();
            reprints = await ReprintIds(weddingId, receptionId, rows.FirstOrDefault(r => r.IsActive), groups, ct);
        }

        // Guests can already read the available accounts of a published invitation; anything else belongs to the owner.
        var sample = qr.RenderSvg(InvitationUrl(new string('0', 64)));
        PrintGiftOptionDto Option(GiftSource g) => !includeAccounts && (published is null || !g.Available)
            ? new(g.Role, g.Mode, null, null, null, null, g.Available ? sample : null, g.Available, g.UnavailableReason)
            : new(g.Role, g.Mode, g.BankName, g.AccountNumber, g.AccountName, g.ImageUrl,
                g is { Available: true, BankBin: not null }
                    ? qr.RenderSvg(VietQrPayload.Build(g.BankBin, g.AccountNumber!, g.Mode == "LINKED" ? "MG00000000" : null)) : null,
                g.Available, g.UnavailableReason);

        return new(rows.Select(r => Dto(r, facts, gifts)).ToList(), published is not null, facts.CoupleNames, facts.InvitationTitle,
            facts.StartsAt, facts.Timezone, facts.VenueName, facts.VenueAddress,
            sample, gifts.Select(Option).ToList(), guests, reprints);
    }

    public async Task<PrintDesignDto> SaveAsync(Guid weddingId, Guid receptionId, PrintCardDocument document, int expectedVersion, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var reception = await Reception(weddingId, receptionId, ct);
        var row = await Upsert(weddingId, receptionId, document.CardType, document.Size, expectedVersion, document.Serialize(), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await DtoAsync(row, reception, ct);
    }

    public async Task<PrintDesignDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizePrintDesign input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var reception = await Reception(weddingId, receptionId, ct);
        var rows = await db.Set<ReceptionPrintDesign>().Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId).ToListAsync(ct);
        var row = rows.SingleOrDefault(x => x.CardType == input.CardType && x.Size == input.Size) ?? throw Missing("PRINT_DESIGN_NOT_FOUND");
        if (row.Version != input.ExpectedVersion) throw Conflict("PRINT_DESIGN_CONFLICT");

        var ownerId = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.OwnerUserId).SingleAsync(ct);
        var published = await PrintedInvitationCardStore.ResolvePublishedSnapshotAsync(db, weddingId, receptionId, ownerId, ct)
            ?? throw Rule("INVITATION_NOT_PUBLISHED", "Xuất bản thiệp online trước khi chốt bản in, nếu không khách quét mã QR sẽ không mở được thiệp.");
        if (reception.StartsAt is null || string.IsNullOrWhiteSpace(reception.VenueName))
            throw Rule("RECEPTION_DETAILS_REQUIRED", "Nhập ngày giờ và địa điểm của tiệc trước khi chốt bản in.");
        var document = PrintCardDocument.Read(row.DraftJson);
        if (document.BlockingIssues() is { Count: > 0 } issues)
            throw Rule("PRINT_DESIGN_INVALID", "Bản in còn lỗi cần sửa: " + string.Join(", ", issues));
        var gifts = await GiftSourcesAsync(weddingId, published.Document, ct);
        RequireGifts(document, gifts);

        // Two active rows would break the unique index if both changes went out in one batch in the wrong order.
        foreach (var other in rows.Where(x => x.IsActive && x.Id != row.Id)) other.Deactivate();
        await db.SaveChangesAsync(ct);
        var facts = await FactsAsync(weddingId, reception, ct);
        row.Finalize(JsonSerializer.Serialize(WithGifts(facts, document, gifts), Json), actorId, Now());
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_print_designs", row.Id, "PRINT_DESIGN_FINALIZED", actorId,
            metadata: JsonSerializer.Serialize(new { receptionId, row.CardType, row.Size, row.FinalizedVersion })));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, facts, gifts);
    }

    public async Task<PrintDesignDto> CopyAsync(Guid weddingId, Guid receptionId, CopyPrintDesign input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        var reception = await Reception(weddingId, receptionId, ct);
        var source = await db.Set<ReceptionPrintDesign>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ReceptionId == input.SourceReceptionId && x.CardType == input.CardType && x.Size == input.Size)
            .Select(x => x.DraftJson).SingleOrDefaultAsync(ct) ?? throw Missing("PRINT_DESIGN_NOT_FOUND");
        var row = await Upsert(weddingId, receptionId, input.CardType, input.Size, input.ExpectedVersion, source, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await DtoAsync(row, reception, ct);
    }

    // ---------- used by the card export ----------

    internal static async Task<(ReceptionPrintDesign Row, PrintCardDocument Document, PrintFacts Facts, IReadOnlyList<GiftSource> Gifts)> RequirePrintableAsync(
        InviteMeDbContext db, IWeddingEntitlements plans, IBankDirectory banks, WeddingReception reception, JsonElement publishedDocument, CancellationToken ct)
    {
        var row = await db.Set<ReceptionPrintDesign>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == reception.WeddingId && x.ReceptionId == reception.Id && x.IsActive, ct)
            ?? throw Rule("PRINT_DESIGN_NOT_FINALIZED", "Chốt bản in trong Studio thiệp giấy trước khi tải file.");
        var gifts = await GiftSourcesAsync(db, plans, banks, reception.WeddingId, publishedDocument, ct);
        var facts = await FactsAsync(db, reception, ct);
        if (IsOutdated(row, facts, gifts))
            throw new ApplicationProblemException(ProblemKind.Conflict, "PRINT_DESIGN_OUTDATED",
                "Giờ, địa điểm hoặc tài khoản nhận mừng đã đổi sau khi chốt. Mở Studio thiệp giấy, xem lại và chốt lại bản in.");
        var document = PrintCardDocument.Read(row.FinalizedJson!);
        RequireGifts(document, gifts);
        return (row, document, facts, gifts);
    }

    private static void RequireGifts(PrintCardDocument document, IReadOnlyList<GiftSource> gifts)
    {
        foreach (var role in document.GiftRoles)
            if (gifts.FirstOrDefault(g => g.Role == role) is not { Available: true })
                throw Rule("GIFT_QR_UNAVAILABLE", gifts.FirstOrDefault(g => g.Role == role)?.UnavailableReason
                    ?? $"Hộp quà mừng chưa cấu hình mã QR cho {(role == "BRIDE" ? "cô dâu" : "chú rể")}.");
    }

    private static PrintFacts WithGifts(PrintFacts facts, PrintCardDocument document, IReadOnlyList<GiftSource> gifts) => facts with
    {
        Gifts = document.GiftRoles.Order(StringComparer.Ordinal)
            .Select(role => gifts.FirstOrDefault(g => g.Role == role) is { Available: true } gift ? gift.Fingerprint : role + "|missing").ToArray()
    };

    private static bool IsOutdated(ReceptionPrintDesign row, PrintFacts current, IReadOnlyList<GiftSource> gifts)
    {
        if (row.FinalizedJson is null || row.FinalizedFactsJson is null) return false;
        var now = JsonSerializer.Serialize(WithGifts(current, PrintCardDocument.Read(row.FinalizedJson), gifts), Json);
        // jsonb reorders keys, so compare values, not text.
        return !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(now), JsonSerializer.Deserialize<JsonElement>(row.FinalizedFactsJson));
    }

    private Task<IReadOnlyList<GiftSource>> GiftSourcesAsync(Guid weddingId, JsonElement? document, CancellationToken ct) =>
        GiftSourcesAsync(db, plans, bankDirectory, weddingId, document, ct);

    private static async Task<IReadOnlyList<GiftSource>> GiftSourcesAsync(InviteMeDbContext db, IWeddingEntitlements plans,
        IBankDirectory banks, Guid weddingId, JsonElement? document, CancellationToken ct)
    {
        var config = document is { } doc ? InvitationGiftSettings.Read(doc) : null;
        if (config is null)
        {
            // Without a gift box the guest page shows the linked accounts, so the paper card may print them too.
            string[] roles = ["GROOM", "BRIDE"];
            var linked = await db.Set<GiftBankAccount>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.BankHubAccountXid != null && x.ShowInInvitation)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(roles.Length).ToListAsync(ct);
            config = new("LINKED", linked.Select((account, index) => new InvitationGiftRecipient(roles[index], true, AccountId: account.Id)).ToArray());
        }
        var recipients = config.Recipients.Where(r => r.Enabled && r.Role is "BRIDE" or "GROOM").ToArray();
        if (config.Mode == "UPLOADED")
            return recipients.Where(r => r.ImageUrl is not null)
                .Select(r => new GiftSource(r.Role, "UPLOADED", null, null, null, null, r.ImageUrl, null)).ToList();
        if (config.Mode == "MANUAL")
        {
            IReadOnlyList<GiftBanks.Bank> directory;
            try { directory = await banks.GetAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException) { directory = GiftBanks.All; }
            return recipients.Where(r => r.BankBin is not null && r.AccountNumber is not null).Select(r => new GiftSource(r.Role, "MANUAL", r.BankBin,
                directory.FirstOrDefault(b => b.Bin == r.BankBin)?.Name ?? GiftBanks.Find(r.BankBin)?.Name ?? r.BankBin,
                r.AccountNumber, r.AccountName, null, null)).ToList();
        }
        var allowed = (await plans.LimitsAsync(weddingId, ct)).GiftQr;
        var accounts = await db.Set<GiftBankAccount>().AsNoTracking().Where(x => x.WeddingId == weddingId).ToListAsync(ct);
        return recipients.Select(r =>
        {
            var account = accounts.FirstOrDefault(a => a.Id == r.AccountId && a.BankHubAccountXid != null);
            var reason = !allowed ? "Gói dịch vụ hiện tại chưa có mã QR mừng cưới riêng cho từng khách."
                : account is null ? "Tài khoản nhận mừng chưa liên kết ngân hàng hoặc đã bị gỡ." : null;
            return new GiftSource(r.Role, "LINKED", account?.BankBin, account?.BankName, account?.AccountNumber, account?.AccountName, null, reason);
        }).ToList();
    }

    private Task<PrintFacts> FactsAsync(Guid weddingId, WeddingReception reception, CancellationToken ct) => FactsAsync(db, reception, ct);

    private static async Task<PrintFacts> FactsAsync(InviteMeDbContext db, WeddingReception reception, CancellationToken ct)
    {
        var title = await db.Weddings.AsNoTracking().Where(w => w.Id == reception.WeddingId).Select(w => w.Title).SingleOrDefaultAsync(ct);
        var settings = await db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == reception.WeddingId)
            .Select(s => new { WebsiteJson = s.WebsitePublishedJson ?? s.WebsiteDraftJson, s.SettingsJson }).SingleOrDefaultAsync(ct);
        var (_, _, couple) = InvitationDynamicResolver.ExtractCoupleNames(title, settings?.WebsiteJson, settingsJson: settings?.SettingsJson);
        return new(reception.StartsAt?.ToUniversalTime(), string.IsNullOrWhiteSpace(reception.Timezone) ? "Asia/Ho_Chi_Minh" : reception.Timezone,
            reception.VenueName, reception.VenueAddress, couple, reception.EffectiveInvitationTitle, []);
    }

    private async Task<JsonElement?> DraftDocument(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var own = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.ReceptionId == receptionId && x.DesignMode == ReceptionInvitationDesign.ModeCustom)
            .Select(x => x.DraftDocumentJson).SingleOrDefaultAsync(ct);
        own ??= await db.WeddingSettings.AsNoTracking().Where(x => x.WeddingId == weddingId)
            .Select(x => x.InvitationDraftDocumentJson).SingleOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(own) ? null : JsonSerializer.Deserialize<JsonElement>(own);
    }

    private async Task<IReadOnlyList<Guid>> ReprintIds(Guid weddingId, Guid receptionId, ReceptionPrintDesign? active,
        GuestGroupKind[]? groups, CancellationToken ct)
    {
        var printed = await (from record in db.Set<PrintedCardRecord>().AsNoTracking()
                             join invitation in db.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking() on record.ReceptionInvitationId equals invitation.Id
                             where record.WeddingId == weddingId && record.ReceptionId == receptionId && invitation.ArchivedAt == null &&
                                   (groups == null || invitation.Members.All(p => p.ArchivedAt != null || groups.Contains(p.Group)))
                             select new { Record = record, Invitation = invitation }).ToListAsync(ct);
        return printed.Where(x => InvitationProfile.ResolveCoverRecipient(x.Invitation.Members, x.Invitation.PartyName) is var cover &&
                (x.Record.RecipientName != cover.RecipientName || x.Record.Honorific != cover.Honorific ||
                x.Invitation.InvitationToken is null || PublicTokenPersistence.Digest(x.Invitation.InvitationToken) != x.Record.TokenDigest ||
                active is not null && (active.Id != x.Record.DesignId || active.FinalizedVersion != x.Record.DesignVersion)))
            .Select(x => x.Record.ReceptionInvitationId).ToList();
    }

    private async Task<ReceptionPrintDesign> Upsert(Guid weddingId, Guid receptionId, string cardType, string size,
        int expectedVersion, string json, CancellationToken ct)
    {
        var row = await db.Set<ReceptionPrintDesign>().SingleOrDefaultAsync(x => x.WeddingId == weddingId &&
            x.ReceptionId == receptionId && x.CardType == cardType && x.Size == size, ct);
        if ((row?.Version ?? 0) != expectedVersion) throw Conflict("PRINT_DESIGN_CONFLICT");
        if (row is null) db.Add(row = ReceptionPrintDesign.Create(weddingId, receptionId, cardType, size));
        row.SaveDraft(json, Now());
        return row;
    }

    private async Task<WeddingReception> Reception(Guid weddingId, Guid receptionId, CancellationToken ct) =>
        await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct)
        ?? throw Missing("RECEPTION_NOT_FOUND");

    private async Task<PrintDesignDto> DtoAsync(ReceptionPrintDesign row, WeddingReception reception, CancellationToken ct)
    {
        if (row.FinalizedJson is null) return Dto(row, null, []);
        var ownerId = await db.Weddings.AsNoTracking().Where(w => w.Id == row.WeddingId).Select(w => w.OwnerUserId).SingleAsync(ct);
        var published = await PrintedInvitationCardStore.ResolvePublishedSnapshotAsync(db, row.WeddingId, row.ReceptionId, ownerId, ct);
        return Dto(row, await FactsAsync(db, reception, ct), await GiftSourcesAsync(row.WeddingId, published?.Document, ct));
    }

    private static PrintDesignDto Dto(ReceptionPrintDesign row, PrintFacts? facts, IReadOnlyList<GiftSource> gifts) => new(
        row.Id, row.CardType, row.Size, row.Version, JsonSerializer.Deserialize<JsonElement>(row.DraftJson), row.IsActive,
        row.FinalizedVersion, row.FinalizedAt,
        row.FinalizedJson is null || !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(row.DraftJson),
            JsonSerializer.Deserialize<JsonElement>(row.FinalizedJson)),
        facts is not null && IsOutdated(row, facts, gifts), row.UpdatedAt);

    private string InvitationUrl(string token) =>
        $"{links.FrontendUrl.TrimEnd('/')}{GuestAccessHandler.InvitationPath}{token}";

    // PostgreSQL keeps microseconds; round so values read back compare equal.
    private DateTimeOffset Now() { var now = clock.GetUtcNow().ToUniversalTime(); return new(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero); }
}
