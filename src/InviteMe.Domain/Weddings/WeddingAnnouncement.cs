namespace InviteMe.Domain.Weddings;

public enum AnnouncementPublicationStatus { DRAFT, PUBLISHED, UNPUBLISHED }

public sealed class WeddingAnnouncement
{
    public Guid WeddingId { get; private set; }
    public AnnouncementPublicationStatus Status { get; private set; } = AnnouncementPublicationStatus.DRAFT;
    public string TemplateKey { get; private set; } = "classic-red";
    public string DraftJson { get; private set; } = "{}";
    public string? PublishedSnapshotJson { get; private set; }
    public int Version { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static WeddingAnnouncement Create(Guid weddingId, string templateKey, string draftJson, DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new()
        {
            WeddingId = weddingId,
            Status = AnnouncementPublicationStatus.DRAFT,
            TemplateKey = templateKey,
            DraftJson = draftJson,
            Version = 1,
            CreatedAt = utc,
            UpdatedAt = utc
        };
    }

    public void SaveDraft(string templateKey, string draftJson, DateTimeOffset now)
    {
        TemplateKey = templateKey;
        DraftJson = draftJson;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }

    public void Publish(string snapshotJson, DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        PublishedSnapshotJson = snapshotJson;
        Status = AnnouncementPublicationStatus.PUBLISHED;
        PublishedAt = utc;
        Version++;
        UpdatedAt = utc;
    }

    public void Unpublish(DateTimeOffset now)
    {
        if (Status != AnnouncementPublicationStatus.PUBLISHED)
            throw new InvalidOperationException("Announcement is not published.");
        Status = AnnouncementPublicationStatus.UNPUBLISHED;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }
}
