using System.Security.Cryptography;
using System.Text;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Invitations;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InviteMe.Infrastructure.Notifications;

public sealed class TextbeeWebhookSignatureVerifier(IOptions<TextbeeOptions> options) : ITextbeeWebhookSignatureVerifier
{
    public bool Verify(string rawBody, string? signature)
    {
        var secret = options.Value.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signature)) return false;
        var supplied = signature.Trim();
        if (supplied.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) supplied = supplied[7..];
        if (supplied.Length != 64) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(supplied); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(rawBody));
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }
}

public sealed class TextbeeDeliveryStore(InviteMeDbContext db, TimeProvider clock) : ITextbeeDeliveryStore
{
    public async Task<bool> ApplyStatusAsync(string smsBatchId, string recipient, string status, string? errorCode,
        DateTimeOffset? providerOccurredAt, DateTimeOffset? sentAt, DateTimeOffset? deliveredAt, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var invitation = await db.InvitationSendJobs.FromSqlInterpolated($"""
            SELECT * FROM inviteme.invitation_send_jobs
            WHERE channel = 'SMS' AND provider_name = 'TEXTBEE' AND provider_message_id = {smsBatchId} AND recipient = {recipient}
            FOR UPDATE
            """).IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        if (invitation is not null)
        {
            var now = clock.GetUtcNow();
            if (!CanApply(invitation.Status, status) ||
                (providerOccurredAt is { } occurred && invitation.ProviderStatusUpdatedAt is { } previous && occurred < previous))
            { await tx.CommitAsync(ct); return true; }
            invitation.Status = status;
            invitation.LeaseId = null;
            invitation.LeaseUntil = null;
            invitation.ProviderStatusUpdatedAt = status == "UNKNOWN" ? providerOccurredAt : providerOccurredAt ?? now;
            if (status == "SENT") invitation.SentAt = sentAt ?? providerOccurredAt ?? now;
            if (status == "DELIVERED") { invitation.SentAt ??= sentAt ?? now; invitation.DeliveredAt = deliveredAt ?? providerOccurredAt ?? now; }
            invitation.LastErrorCode = status == "FAILED" ? errorCode ?? "TEXTBEE_SEND_FAILED" : null;
            db.AuditLogs.Add(AuditLog.ForEntity(invitation.WeddingId, "invitation_send_jobs", invitation.Id,
                "INVITATION_SMS_PROVIDER_STATUS_UPDATED", null, metadata: System.Text.Json.JsonSerializer.Serialize(new { status, provider = "TEXTBEE" })));
            await db.SaveInvitationDeliveryAsync(ct); await tx.CommitAsync(ct); return true;
        }

        var thankYou = await db.ThankYouSendJobs.FromSqlInterpolated($"""
            SELECT * FROM inviteme.thank_you_send_jobs
            WHERE channel = 'SMS' AND provider_name = 'TEXTBEE' AND provider_message_id = {smsBatchId} AND recipient = {recipient}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (thankYou is not null)
        {
            if (!thankYou.ApplyProviderStatus(status, errorCode, providerOccurredAt, sentAt, deliveredAt, clock.GetUtcNow()))
            { await tx.CommitAsync(ct); return true; }
            db.AuditLogs.Add(AuditLog.ForEntity(thankYou.WeddingId, "thank_you_send_jobs", thankYou.Id,
                "THANK_YOU_SMS_PROVIDER_STATUS_UPDATED", null, metadata: System.Text.Json.JsonSerializer.Serialize(new { status, provider = "TEXTBEE" })));
            await InviteMe.Infrastructure.Persistence.Adapters.ReceptionDispatchPersistence.Result(db, thankYou.Id, "THANK_YOU", null, thankYou.Status,
                thankYou.ProviderName, thankYou.ProviderMessageId, thankYou.ProviderStatusUpdatedAt, thankYou.ErrorCode, ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }

        // A retained provider receipt may outlive its operational job after the gated Reception purge.
        // Match the provider's stable batch ID AND a recipient digest; never recreate operational data.
        var correlation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipient)));
        var attempt = await db.Set<InviteMe.Domain.Weddings.ReceptionDispatchReceipt>().FromSqlInterpolated($"""
            SELECT * FROM inviteme.reception_dispatch_receipts WHERE "ProviderName"='TEXTBEE' AND "ProviderMessageId"={smsBatchId}
                AND "RecipientCorrelation"={correlation} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (attempt is not null)
        {
            if (CanApply(attempt.Status, status) && !(providerOccurredAt is { } at && attempt.StatusUpdatedAt is { } previousAt && at < previousAt))
            {
                attempt.Status = status; attempt.StatusUpdatedAt = providerOccurredAt ?? clock.GetUtcNow();
                var current = await db.Set<InviteMe.Domain.Weddings.ReceptionDispatch>().FindAsync([attempt.JobId, attempt.Kind], ct);
                if (current?.AttemptId == attempt.AttemptId && attempt.Kind == "INVITATION" &&
                    await db.Set<InviteMe.Domain.Weddings.InvitationDeliveryConsumption>().FindAsync([attempt.JobId], ct) is { } consumption)
                { consumption.ProviderStatus = status; consumption.ProviderStatusUpdatedAt = attempt.StatusUpdatedAt; }
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct); return true;
        }
        var evidence = await db.Set<InviteMe.Domain.Weddings.InvitationDeliveryConsumption>().FromSqlInterpolated($"""
            SELECT * FROM inviteme.invitation_delivery_consumption
            WHERE "Channel" = 'SMS' AND "ProviderName" = 'TEXTBEE' AND "ProviderMessageId" = {smsBatchId}
                AND "RecipientCorrelation" = {correlation} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (evidence is not null)
        {
            if (CanApply(evidence.ProviderStatus ?? "UNKNOWN", status) &&
                !(providerOccurredAt is { } occurred && evidence.ProviderStatusUpdatedAt is { } previous && occurred < previous))
            {
                evidence.ProviderStatus = status;
                evidence.ProviderStatusUpdatedAt = status == "UNKNOWN" ? providerOccurredAt : providerOccurredAt ?? clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct); return true;
        }

        await tx.CommitAsync(ct); return false;
    }

    public async Task<bool> IsAwaitingReceiptAsync(string recipient, CancellationToken ct) =>
        await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(x => x.Channel == "SMS" && x.ProviderName == "TEXTBEE" && x.Status == "SENDING" && x.Recipient == recipient, ct) ||
        await db.ThankYouSendJobs.AnyAsync(x => x.Channel == "SMS" && x.ProviderName == "TEXTBEE" && x.Status == ThankYouSendJob.Sending && x.Recipient == recipient, ct);

    private static bool CanApply(string current, string next) => current switch
    {
        "PENDING" or "SENDING" or "ADMITTED" or "ACCEPTED" or "REVIEW_REQUIRED" => next is "SENT" or "DELIVERED" or "FAILED" or "UNKNOWN",
        "UNKNOWN" => next is "SENT" or "DELIVERED" or "FAILED",
        "SENT" => next is "DELIVERED" or "FAILED",
        _ => false
    };
}
