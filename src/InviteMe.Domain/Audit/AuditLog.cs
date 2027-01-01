namespace InviteMe.Domain.Audit;

// Schema v2 persistence model; workflow mutations are implemented by application features.
public sealed class AuditLog
{
    public Guid Id { get; private set; }
    public Guid? WeddingId { get; private set; }
    public string ActorType { get; private set; } = "";
    public Guid? ActorUserId { get; private set; }
    public Guid? LegacyActorGuestId { get; private set; }
    public string Action { get; private set; } = "";
    public string EntityType { get; private set; } = "";
    public Guid? EntityId { get; private set; }
    public string? Metadata { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static AuditLog ForWedding(Guid weddingId, Guid actorId, string action) => new()
    { Id = Guid.NewGuid(), WeddingId = weddingId, ActorType = "USER", ActorUserId = actorId, Action = action, EntityType = "weddings", EntityId = weddingId };
    public static AuditLog ForPlatform(Guid actorId, string entityType, Guid? entityId, string action, string? metadata = null) => new()
    { Id = Guid.NewGuid(), ActorType = "USER", ActorUserId = actorId, Action = action, EntityType = entityType, EntityId = entityId, Metadata = metadata };
    public static AuditLog ForInvitation(Guid weddingId, Guid invitationId, Guid? actorId, string action, string? metadata = null) => new()
    { Id = Guid.NewGuid(), WeddingId = weddingId, ActorType = actorId is null ? "SYSTEM" : "USER", ActorUserId = actorId,
      Action = action, EntityType = "invitations", EntityId = invitationId, Metadata = metadata };
    public static AuditLog ForEntity(Guid weddingId, string entityType, Guid entityId, string action,
        Guid? actorUserId, Guid? legacyActorGuestId = null, string? metadata = null) => new()
    { Id = Guid.NewGuid(), WeddingId = weddingId, EntityType = entityType, EntityId = entityId, Action = action,
        ActorType = actorUserId is not null ? "USER" : legacyActorGuestId is not null ? "WEDDING_GUEST" : "SYSTEM",
        ActorUserId = actorUserId, LegacyActorGuestId = legacyActorGuestId, Metadata = metadata };
}
