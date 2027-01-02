namespace InviteMe.Domain.Weddings;

// Durable owner-confirmed Reception deletion and historical evidence.
public sealed class ReceptionDeletionOperation
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid ReceptionId { get; set; } // Provenance, intentionally not a live Reception FK.
    public Guid RequestedBy { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string Stage { get; set; } = "REQUESTED";
    public int Version { get; set; } = 1;
    public int AttemptCount { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastProgressAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ReceptionDeletionOutboxMessage
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public string Kind { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
}

// A consumed delivery is a durable fact, not a refund counter. Backfill/accounting comes in Phase 2+.
public sealed class InvitationDeliveryConsumption
{
    public Guid JobId { get; set; }
    public Guid WeddingId { get; set; }
    public Guid ReceptionId { get; set; } // Historical UUID survives reception removal.
    public string Channel { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? ProviderName { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? RecipientCorrelation { get; set; }
    public string? ProviderStatus { get; set; }
    public DateTimeOffset? ProviderStatusUpdatedAt { get; set; }
}

public sealed class RevokedInvitationToken
{
    public static string Digest(string token) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token.ToLowerInvariant())));
    public string TokenDigest { get; set; } = ""; // No usable raw token retained.
    public Guid SourceReceptionId { get; set; }
    public DateTimeOffset RevokedAt { get; set; }
}

public sealed class RetiredGiftReference
{
    public string Code { get; set; } = "";
    public Guid WeddingId { get; set; }
    public Guid SourceReceptionInvitationId { get; set; }
    public string GiverNameSnapshot { get; set; } = "";
    public DateTimeOffset RetiredAt { get; set; }
}
