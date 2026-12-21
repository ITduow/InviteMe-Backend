using System.Text.Json;
using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class InvitationWordingStore(InviteMeDbContext db) : IInvitationWordingStore
{
    public async Task<WordingSettingsDto> GetAsync(Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId.HasValue)
        {
            var reception = await ReceptionInvitationPersistence.Find(db, weddingId, ct);
            return new(weddingId, reception?.WordingVersion ?? 0, reception?.WordingPresetsJson is { } json ? JsonSerializer.Deserialize<WordingPreset[]>(json)! : InvitationWording.Defaults());
        }
        var settings = await db.Set<InvitationWordingSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        return settings is null ? new(weddingId, 0, InvitationWording.Defaults()) : Dto(settings);
    }
    public async Task<WordingSettingsDto> SaveAsync(Guid weddingId, SaveWordingSettings input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(db, weddingId, ct);
        if (db.CurrentReceptionId.HasValue)
        {
            var reception = await ReceptionInvitationPersistence.GetOrCreate(db, weddingId, ct);
            Version(reception.WordingVersion, input.ExpectedVersion);
            reception.WordingPresetsJson = JsonSerializer.Serialize(InvitationWording.Normalize(input.Presets!));
            reception.WordingVersion++;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return await GetAsync(weddingId, ct);
        }
        var settings = await db.Set<InvitationWordingSettings>().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        Version(settings?.Version ?? 0, input.ExpectedVersion);
        if (settings is null)
        {
            settings = new() { WeddingId = weddingId, Version = 0 };
            db.Add(settings);
        }
        settings.PresetsJson = JsonSerializer.Serialize(InvitationWording.Normalize(input.Presets!));
        settings.Version++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(settings);
    }
    public Task<WordingRecipient?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct) =>
        FindGuestAsync(weddingId, guestId, ct, null);

    public async Task<WordingRecipient?> FindGuestAsync(Guid weddingId, Guid guestId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope)
    {
        var scopeIds = groupScope?.ToArray();
        if (db.CurrentReceptionId.HasValue)
        {
            return await db.Set<ReceptionInvitation>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.ArchivedAt == null && x.Party!.ArchivedAt == null
                    && (scopeIds == null || x.Party.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group))))
                .Select(x => new WordingRecipient(x.Id, x.Party!.RecipientName, x.Party.Honorific))
                .SingleOrDefaultAsync(ct);
        }

        if (db.ReceptionContext?.IsRestrictedCoHost == true)
            return null;

        var receptionMatch = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.ArchivedAt == null && x.Party!.ArchivedAt == null
                && (scopeIds == null || x.Party.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group))))
            .Select(x => new WordingRecipient(x.Id, x.Party!.RecipientName, x.Party.Honorific))
            .SingleOrDefaultAsync(ct);
        if (receptionMatch is not null)
            return receptionMatch;

        return await db.Set<Party>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.Id == guestId && x.ArchivedAt == null
                && (scopeIds == null || x.Members.All(person => person.ArchivedAt != null || scopeIds.Contains(person.Group))))
            .Select(x => new WordingRecipient(x.Id, x.RecipientName, x.Honorific))
            .SingleOrDefaultAsync(ct);
    }

    private static WordingSettingsDto Dto(InvitationWordingSettings settings) =>
        new(settings.WeddingId, settings.Version, JsonSerializer.Deserialize<WordingPreset[]>(settings.PresetsJson)!);
}
