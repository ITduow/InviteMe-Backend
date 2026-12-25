namespace InviteMe.Domain.Invitations;

/// <summary>
/// The couple's paper card for one reception, card type and size. Printing always uses the finalised copy, never the draft.
/// </summary>
public sealed class ReceptionPrintDesign
{
    public Guid Id { get; private set; }
    public Guid WeddingId { get; private set; }
    public Guid ReceptionId { get; private set; }
    public string CardType { get; private set; } = "";
    public string Size { get; private set; } = "";
    public string DraftJson { get; private set; } = "";
    public string? FinalizedJson { get; private set; }
    /// <summary>Time, venue and receiving accounts as they were when finalised; a difference means the print is out of date.</summary>
    public string? FinalizedFactsJson { get; private set; }
    public int FinalizedVersion { get; private set; }
    public DateTimeOffset? FinalizedAt { get; private set; }
    public Guid? FinalizedBy { get; private set; }
    /// <summary>The finalised design used for printing; at most one per reception.</summary>
    public bool IsActive { get; private set; }
    public int Version { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static ReceptionPrintDesign Create(Guid weddingId, Guid receptionId, string cardType, string size) => new()
    {
        Id = Guid.NewGuid(), WeddingId = weddingId, ReceptionId = receptionId, CardType = cardType, Size = size
    };

    public void SaveDraft(string json, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        DraftJson = json;
        UpdatedAt = now;
        Version++;
    }

    public void Finalize(string factsJson, Guid actorId, DateTimeOffset now)
    {
        FinalizedJson = DraftJson;
        FinalizedFactsJson = factsJson;
        FinalizedVersion++;
        FinalizedAt = now;
        FinalizedBy = actorId;
        IsActive = true;
        UpdatedAt = now;
        Version++;
    }

    public void Deactivate() => IsActive = false;
}

/// <summary>What was printed on a guest's card at the last export, to tell which cards must be printed again.</summary>
public sealed class PrintedCardRecord
{
    public Guid ReceptionInvitationId { get; set; }
    public Guid WeddingId { get; set; }
    public Guid ReceptionId { get; set; }
    public Guid DesignId { get; set; }
    public int DesignVersion { get; set; }
    public string RecipientName { get; set; } = "";
    public string? Honorific { get; set; }
    public string TokenDigest { get; set; } = "";
    public DateTimeOffset ExportedAt { get; set; }
}
