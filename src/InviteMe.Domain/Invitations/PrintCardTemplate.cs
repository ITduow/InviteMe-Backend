namespace InviteMe.Domain.Invitations;

/// <summary>
/// A ready-made paper card in the public catalogue, with one layout per card type and size. Couples only ever see the published copy.
/// </summary>
public sealed class PrintCardTemplate
{
    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public string Slug { get; private set; } = "";
    /// <summary>JSON array of card documents, one per card type and size.</summary>
    public string DraftJson { get; private set; } = "[]";
    public string? PublishedName { get; private set; }
    public string? PublishedJson { get; private set; }
    public int PublishedVersion { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public bool HasUnpublishedChanges { get; private set; } = true;
    public bool IsVisible { get; private set; }
    public int Version { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static PrintCardTemplate Create(string name, string slug, string draftJson, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), Name = name.Trim(), Slug = slug, DraftJson = draftJson, UpdatedAt = now, Version = 1
    };

    public void Update(string name, string draftJson, DateTimeOffset now)
    {
        Name = name.Trim();
        DraftJson = draftJson;
        HasUnpublishedChanges = true;
        Touch(now);
    }

    public void Publish(DateTimeOffset now)
    {
        PublishedName = Name;
        PublishedJson = DraftJson;
        PublishedVersion++;
        PublishedAt = now;
        HasUnpublishedChanges = false;
        IsVisible = true;
        Touch(now);
    }

    /// <summary>Cards already made from a hidden template keep working because they hold their own copy.</summary>
    public void SetVisible(bool visible, DateTimeOffset now)
    {
        if (visible && PublishedJson is null) throw new InvalidOperationException("Publish the template before showing it.");
        IsVisible = visible;
        Touch(now);
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version++;
    }
}
