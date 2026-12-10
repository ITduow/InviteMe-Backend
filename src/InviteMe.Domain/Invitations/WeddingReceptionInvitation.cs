using InviteMe.Domain.Weddings;

namespace InviteMe.Domain.Invitations;

// Side-by-side storage; legacy WeddingSettings and its data remain unchanged.
public sealed class ReceptionInvitationDesign
{
    public Guid ReceptionId { get; set; }
    public Guid WeddingId { get; set; }
    public string? DraftDocumentJson { get; private set; }
    public string? PublishedSnapshotJson { get; private set; }
    public InvitationPublicationStatus Status { get; private set; } = InvitationPublicationStatus.DRAFT;
    public int Version { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public Guid? PublishedBy { get; private set; }
    public string? MessageDraftJson { get; set; }
    public string? WordingPresetsJson { get; set; }
    public int WordingVersion { get; set; }

    public void SaveDraft(string document)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(document);
        DraftDocumentJson = document; Version++;
    }
    public void Publish(string snapshot, Guid actorId, DateTimeOffset now)
    {
        if (DraftDocumentJson is null) throw new InvalidOperationException("Save a draft before publishing.");
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot);
        if (actorId == Guid.Empty) throw new ArgumentException("Publisher is required.", nameof(actorId));
        PublishedSnapshotJson = snapshot; Status = InvitationPublicationStatus.PUBLISHED;
        PublishedBy = actorId; PublishedAt = now.ToUniversalTime(); Version++;
    }
    public void Unpublish()
    {
        if (Status != InvitationPublicationStatus.PUBLISHED)
            throw new InvalidOperationException("Invitation is not published.");
        PublishedSnapshotJson = null;
        Status = InvitationPublicationStatus.DRAFT;
        PublishedBy = null;
        PublishedAt = null;
        Version++;
    }
}
