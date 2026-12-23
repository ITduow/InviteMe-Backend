using InviteMe.Domain.Weddings;

namespace InviteMe.Domain.Invitations;

// Side-by-side storage; legacy WeddingSettings and its data remain unchanged.
public sealed class ReceptionInvitationDesign
{
    public const string ModeShared = "SHARED";
    public const string ModeCustom = "CUSTOM";

    public Guid ReceptionId { get; set; }
    public Guid WeddingId { get; set; }
    public string DesignMode { get; private set; } = ModeShared;
    public string? DraftDocumentJson { get; private set; }
    public string? PublishedSnapshotJson { get; private set; }
    public string? SharedPublishedSnapshotJson { get; private set; }
    public int? PinnedSharedVersion { get; private set; }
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
        DraftDocumentJson = document;
        DesignMode = ModeCustom;
        Version++;
    }

    public void PinSharedSnapshot(string? snapshot, int? sharedVersion)
    {
        SharedPublishedSnapshotJson = snapshot;
        PinnedSharedVersion = snapshot is null ? null : sharedVersion;
    }

    public void SwitchToCustom(string? seedDraftJson)
    {
        if (DraftDocumentJson is null && !string.IsNullOrWhiteSpace(seedDraftJson))
            DraftDocumentJson = seedDraftJson;
        DesignMode = ModeCustom;
        Version++;
    }

    public void SwitchToShared(string? sharedSnapshotJson, int? sharedVersion)
    {
        DesignMode = ModeShared;
        SharedPublishedSnapshotJson = sharedSnapshotJson;
        PinnedSharedVersion = sharedSnapshotJson is null ? null : sharedVersion;
        if (Status == InvitationPublicationStatus.PUBLISHED)
        {
            PublishedSnapshotJson = null;
            Status = InvitationPublicationStatus.DRAFT;
            PublishedBy = null;
            PublishedAt = null;
        }
        Version++;
    }

    public void Publish(string snapshot, Guid actorId, DateTimeOffset now)
    {
        if (DraftDocumentJson is null) throw new InvalidOperationException("Save a draft before publishing.");
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot);
        if (actorId == Guid.Empty) throw new ArgumentException("Publisher is required.", nameof(actorId));
        DesignMode = ModeCustom;
        PublishedSnapshotJson = snapshot; Status = InvitationPublicationStatus.PUBLISHED;
        PublishedBy = actorId; PublishedAt = now.ToUniversalTime(); Version++;
    }

    public void UpdateWidgets(string? draft, string? published, string? shared, int? sharedVersion)
    {
        if (draft is not null) DraftDocumentJson = draft;
        if (published is not null) PublishedSnapshotJson = published;
        if (shared is not null) PinSharedSnapshot(shared, sharedVersion);
        Version++;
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
