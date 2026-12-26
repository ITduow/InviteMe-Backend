namespace InviteMe.Domain.Weddings;

public enum AnnouncementTemplateStatus { DRAFT, PUBLISHED, ARCHIVED }

public sealed class AnnouncementTemplate
{
    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Tagline { get; private set; } = "";
    public string Badge { get; private set; } = "";
    public AnnouncementTemplateStatus Status { get; private set; } = AnnouncementTemplateStatus.DRAFT;
    public int SortOrder { get; private set; }
    public string ConfigJson { get; private set; } = "{}";
    public int Version { get; private set; } = 1;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static AnnouncementTemplate Create(
        Guid id,
        string key,
        string name,
        string tagline,
        string badge,
        int sortOrder,
        string configJson,
        DateTimeOffset now,
        AnnouncementTemplateStatus status = AnnouncementTemplateStatus.DRAFT)
    {
        var utc = now.ToUniversalTime();
        return new()
        {
            Id = id == Guid.Empty ? Guid.NewGuid() : id,
            Key = key,
            Name = name,
            Tagline = tagline,
            Badge = badge,
            Status = status,
            SortOrder = sortOrder,
            ConfigJson = configJson,
            Version = 1,
            CreatedAt = utc,
            UpdatedAt = utc
        };
    }

    public void Update(string name, string tagline, string badge, int sortOrder, string configJson, DateTimeOffset now)
    {
        Name = name;
        Tagline = tagline;
        Badge = badge;
        SortOrder = sortOrder;
        ConfigJson = configJson;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }

    public void Publish(DateTimeOffset now)
    {
        if (Status == AnnouncementTemplateStatus.ARCHIVED)
            throw new InvalidOperationException("Unarchive the template before publishing.");
        Status = AnnouncementTemplateStatus.PUBLISHED;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }

    public void Archive(DateTimeOffset now)
    {
        Status = AnnouncementTemplateStatus.ARCHIVED;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }

    public void Unarchive(DateTimeOffset now)
    {
        if (Status != AnnouncementTemplateStatus.ARCHIVED)
            throw new InvalidOperationException("Template is not archived.");
        Status = AnnouncementTemplateStatus.DRAFT;
        Version++;
        UpdatedAt = now.ToUniversalTime();
    }
}
